"""Build the local firmware catalog from the publishers' HTTPS indexes."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
import hashlib
from html.parser import HTMLParser
import json
from pathlib import Path
import re
from time import sleep
from urllib.error import HTTPError, URLError
from urllib.parse import urlparse
from urllib.request import urlopen


OPENWRT = 'https://downloads.openwrt.org/'
IMMORTALWRT = 'https://downloads.immortalwrt.org/'
ISTORE = 'https://fw.koolcenter.com/iStoreOS/'
ISTORE_SITE = 'https://site.istoreos.com/firmware/'
OUTPUT = Path(__file__).parent / 'web' / 'catalog.json'
SEGMENT = r'[A-Za-z0-9_-]+'
FILE_NAME = r'[A-Za-z0-9_.+-]+'
VERSION = r'[0-9]+\.[0-9]+\.[0-9]+'

# Exact board IDs are tied to the corresponding release profile, not CPU model.
ISTORE_BOARDS = {
    'r2s': ('FriendlyElec NanoPi R2S', 'rockchip/armv8', 'friendlyarm,nanopi-r2s'),
    'r3s': ('FriendlyElec NanoPi R3S', 'rockchip/armv8', 'friendlyarm,nanopi-r3s'),
    'r4s': ('FriendlyElec NanoPi R4S', 'rockchip/armv8', 'friendlyarm,nanopi-r4s'),
    'r4se': ('FriendlyElec NanoPi R4SE', 'rockchip/armv8', 'friendlyarm,nanopi-r4se'),
    'r5s': ('FriendlyElec NanoPi R5S / R5C', 'rockchip/armv8', 'friendlyarm,nanopi-r5s', 'friendlyarm,nanopi-r5c'),
    'r6s': ('FriendlyElec NanoPi R6S / R6C', 'rockchip/armv8', 'friendlyarm,nanopi-r6s', 'friendlyarm,nanopi-r6c'),
    'rpi4': ('Raspberry Pi 4', 'bcm27xx/bcm2711', 'raspberrypi,4-model-b'),
    'rpi5': ('Raspberry Pi 5', 'bcm27xx/bcm2712', 'raspberrypi,5-model-b'),
    'x86_64': ('通用 x86-64', 'x86/64'),
    'x86_64_efi': ('通用 x86-64', 'x86/64'),
}

# Names confirmed in the corresponding iStoreOS device instructions. These
# aliases are for search and never participate in automatic board matching.
ISTORE_ALIASES = {
    'r2s': ['R2C', 'NanoPi R2C', '友善电子 R2S', '友善电子 R2C'],
    'r5s': ['NanoPi R5C'],
    'r6s': ['R6C', 'NanoPi R6C'],
    'h6xk': ['H66K', 'H68K', 'H69K', 'Hinlink H66K', 'Hinlink H68K', 'Hinlink H69K'],
    'r6xs': ['电犀牛 R66S', '电犀牛 R68S'],
    'rpi4': ['树莓派 4', 'Raspberry Pi 4'],
    'rpi5': ['树莓派 5', 'Raspberry Pi 5'],
    'x86_64': ['AMD64', '通用 x86', 'x86 虚拟机'],
    'x86_64_efi': ['UEFI', 'x86 UEFI', 'x86 EFI'],
}

ISTORE_VARIANTS = {
    'r2s': ['R2S', 'R2C'], 'r5s': ['R5S', 'R5C'], 'r6s': ['R6S', 'R6C'],
    'h6xk': ['H66K', 'H68K', 'H69K'], 'r6xs': ['R66S', 'R68S'],
}

# These devices are documented by the publisher outside its firmware index.
ISTORE_GUIDES = {
    'ax9000': ('小米 AX9000', 'arm64', 'https://doc.istoreos.com/zh/guide/istoreos/install_ax9000.html', ['Xiaomi AX9000']),
    'r86s': ('R86S-B3 / G3 / U3', '', 'https://site.istoreos.com/device/', ['R86S-B3', 'R86S-G3', 'R86S-U3']),
}


class IndexLinks(HTMLParser):
    def __init__(self, page):
        super().__init__()
        self.links = []
        self.feed(page)

    def handle_starttag(self, tag, attrs):
        if tag == 'a' and (href := dict(attrs).get('href')):
            self.links.append(href)


def read(url):
    for attempt in range(3):
        try:
            with urlopen(url, timeout=12) as reply:
                final = urlparse(reply.geturl())
                if final.scheme != 'https' or final.netloc != urlparse(url).netloc:
                    raise ValueError(f'发布目录重定向到其他来源：{url}')
                return reply.read()
        except HTTPError as error:
            if error.code < 500 and error.code != 429:
                raise
            if attempt == 2:
                raise RuntimeError(f'无法读取 {url}：{error}') from error
        except (URLError, TimeoutError, ConnectionError) as error:
            if attempt == 2:
                raise RuntimeError(f'无法读取 {url}：{error}') from error
        sleep(attempt + 1)


def folders(page):
    return sorted({href[:-1] for href in IndexLinks(page.decode()).links
                   if re.fullmatch(SEGMENT + '/', href)})


def stable_openwrt(page):
    for href in IndexLinks(page.decode()).links:
        if match := re.fullmatch(r'releases/(' + VERSION + r')/targets/', href):
            return match[1]
    raise ValueError('未能读取 OpenWrt 官方首页的稳定版链接。')


def stable_immortalwrt():
    version = json.loads(read(IMMORTALWRT + '.versions.json'))['stable_version']
    if not re.fullmatch(VERSION, version):
        raise ValueError('ImmortalWrt 官方稳定版号无效。')
    return version


def target_profiles(base, version, target):
    source = base + target + '/profiles.json'
    try:
        raw = read(source)
    except HTTPError as error:
        if error.code == 404:
            return {'target': target, 'source': source, 'status': 'missing-profile'}, []
        raise
    metadata = json.loads(raw)
    if metadata['target'] != target or metadata['version_number'] != version:
        raise ValueError(f'官方元数据身份不符：{source}')
    abi = metadata['arch_packages']
    entries = []
    for identifier, profile in sorted(metadata['profiles'].items()):
        titles = [' '.join(str(title.get(field, '')) for field in ('vendor', 'model', 'variant')).strip()
                  for title in profile.get('titles', [])]
        images = []
        for image in profile.get('images', []):
            name, sha256 = image['name'], image['sha256']
            if not re.fullmatch(FILE_NAME, name) or not re.fullmatch('[a-f0-9]{64}', sha256):
                raise ValueError(f'镜像文件名或摘要异常：{source}')
            images.append({key: image[key] for key in ('name', 'sha256', 'type', 'filesystem', 'size') if key in image})
        entries.append({'id': identifier, 'target': target, 'abi': abi,
                        'names': [title for title in titles if title] or [identifier],
                        'boards': profile.get('supported_devices', []), 'images': images})
    return {'target': target, 'abi': abi, 'source': source, 'profiles': len(entries),
            'status': 'indexed', 'sourceSha256': hashlib.sha256(raw).hexdigest()}, entries


def release_catalog(pool, publisher, version):
    base = f'{publisher}releases/{version}/targets/'
    families = folders(read(base))
    subtargets = pool.map(lambda family: folders(read(base + family + '/')), families)
    targets = [f'{family}/{child}' for family, children in zip(families, subtargets) for child in children]
    if not targets:
        raise ValueError(f'没有在发布目录中找到目标平台：{base}')
    results = list(pool.map(lambda target: target_profiles(base, version, target), targets))
    return {'base': base, 'version': version, 'targets': [row for row, _ in results],
            'devices': [entry for _, entries in results for entry in entries]}


def istore_entry(folder):
    base = ISTORE + folder + '/'
    source = base + 'version.latest.v2'
    try:
        raw = read(source)
    except HTTPError as error:
        if error.code == 404:
            return {'id': folder, 'source': base, 'status': 'missing-metadata'}, None
        raise
    metadata = raw.decode().splitlines()
    file_match = re.fullmatch(r'\[([^]]+)\]\((' + FILE_NAME + r')\)', metadata[0].strip()) if metadata else None
    sha_match = re.fullmatch(r'SHA256:\s*([a-fA-F0-9]{64})', metadata[1].strip()) if len(metadata) > 1 else None
    if not file_match or file_match[1] != file_match[2] or not sha_match:
        return {'id': folder, 'source': source, 'status': 'unrecognized-metadata'}, None
    name = file_match[2]
    version = re.match(r'istoreos-(' + VERSION + r'(?:-[0-9]+)?)-', name)
    if not version or not name.endswith('.img.gz'):
        return {'id': folder, 'source': source, 'status': 'unrecognized-metadata'}, None
    title, target, *boards = ISTORE_BOARDS.get(folder, (folder.upper(), ''))
    image_type = 'board-image'
    if name.endswith('-combined-efi.img.gz'):
        image_type = 'combined-efi'
    elif name.endswith('-combined.img.gz'):
        image_type = 'combined'
    image = {'name': name, 'sha256': sha_match[1].lower(), 'type': image_type, 'url': base + name,
             'filesystem': 'squashfs' if '-squashfs' in name else '', 'version': version[1]}
    row = {'id': folder, 'source': source, 'status': 'indexed', 'sourceSha256': hashlib.sha256(raw).hexdigest()}
    entry = {'id': folder, 'target': target, 'names': [title], 'boards': boards, 'images': [image], 'source': base}
    return row, entry


def nuxt_data(path, key):
    """Read the data emitted by the iStoreOS website without running its JS."""
    raw = read(ISTORE_SITE + path + '_payload.json')
    table = json.loads(raw)
    data = table[table[0]['data']]
    if isinstance(data, list) and data[0] in ('ShallowReactive', 'Reactive'):
        data = table[data[1]]

    def expand(index):
        if index < 0:
            return None
        value = table[index]
        if isinstance(value, dict):
            return {name: expand(ref) for name, ref in value.items()}
        if isinstance(value, list):
            return [expand(ref) for ref in value]
        return value

    return expand(data[key]), hashlib.sha256(raw).hexdigest()


def istore_site_profile(record):
    folder = record['name']
    guide = ISTORE_SITE + folder + '/'
    try:
        data, _ = nuxt_data(folder + '/', 'firmware-device:' + folder)
        device = data['detail']['device']
    except HTTPError as error:
        if error.code != 404:
            raise
        device = {}
    if device and device.get('name') != folder:
        raise ValueError(f'iStoreOS 型号详情与目录不符：{guide}')

    title = device.get('title') or record['title'].removesuffix(' iStoreOS固件')
    brand = device.get('brand', '')
    if brand and brand.casefold() not in title.casefold():
        title = f'{brand} {title}'
    aliases = [*(device.get('alias') or []), *(record.get('alias') or []), *ISTORE_ALIASES.get(folder, [])]
    return {
        'names': [title], 'guide': guide, 'aliases': list(dict.fromkeys(aliases)),
        'arch': device.get('arch', ''), 'listedVersion': record.get('lastRelease', ''),
        'tags': record.get('tags') or [], 'variants': ISTORE_VARIANTS.get(folder, []),
    }


def istore_r4s_base(entry):
    # The publisher links this special initial image from the R4S instructions.
    source = ISTORE + 'r4s-1g/sha256sum'
    try:
        raw = read(source)
    except HTTPError as error:
        if error.code != 404:
            raise
        raw = b''
    entry.update(names=['NanoPi R4S 1GB'], guide=ISTORE_SITE + 'r4s/', arch='arm64',
                 aliases=['R4S 1G', 'NanoPi R4S 1G', '友善电子 R4S 1GB'],
                 installNote='R4S 1GB 首次安装要先写入基础固件，启动后按官网说明升级。')
    match = re.fullmatch(r'([a-f0-9]{64})\s+((?:istoreos-(' + VERSION +
                         r'-\d{10})-r4s-1g-squashfs)\.img\.gz)', raw.decode().strip())
    if match:
        entry['images'] = [{'name': match[2], 'sha256': match[1], 'type': 'factory', 'filesystem': 'squashfs',
                            'version': match[3], 'url': entry['source'] + match[2]}]
        return {'source': source, 'status': 'indexed', 'sourceSha256': hashlib.sha256(raw).hexdigest()}
    return {}


def istore_catalog(pool):
    site, site_digest = nuxt_data('', 'firmware-catalog')
    records = {row['name']: row for row in site['items']
               if row['firmware'].lower() == 'istoreos' and re.fullmatch(SEGMENT, row['name'])}
    if not records:
        raise ValueError('没有找到 iStoreOS 官网的设备目录。')
    site_profiles = dict(zip(records, pool.map(istore_site_profile, records.values())))
    directory = set(folders(read(ISTORE)))
    folders_to_index = sorted(directory | records.keys())
    results = list(pool.map(istore_entry, folders_to_index))
    devices = []
    for row, entry in results:
        folder = row['id']
        if folder in ('Tools', 'Virtual', 'alpha') and folder not in site_profiles:
            continue
        title, target, *boards = ISTORE_BOARDS.get(folder, (folder.upper(), ''))
        source = ISTORE + folder + '/' if folder in directory else ISTORE_SITE
        entry = entry or {'id': folder, 'target': target, 'names': [title], 'boards': boards,
                          'images': [], 'source': source}
        if folder in site_profiles:
            profile = site_profiles[folder]
            if folder in ISTORE_BOARDS:
                profile['aliases'].extend(profile['names'])
                profile['names'] = entry['names']
            entry.update(profile)
        if folder == 'r4s-1g':
            row.update(istore_r4s_base(entry))
        devices.append(entry)

    for identifier, (title, arch, guide, aliases) in ISTORE_GUIDES.items():
        if identifier not in folders_to_index:
            devices.append({'id': identifier, 'names': [title], 'aliases': aliases, 'guide': guide,
                            'arch': arch, 'target': '', 'boards': [], 'images': []})

    x86 = [device for device in devices if device['id'] in ('x86_64', 'x86_64_efi')]
    if x86:
        devices = [device for device in devices if device not in x86]
        devices.append({'id': 'x86_64', 'target': 'x86/64', 'names': ['通用 x86-64'], 'boards': [], 'source': ISTORE,
                        'aliases': [alias for device in x86 for alias in device.get('aliases', [])],
                        'guides': {('uefi' if device['id'] == 'x86_64_efi' else 'bios'): device.get('guide', device['source'])
                                   for device in x86}, 'images': [image for device in x86 for image in device['images']]})
    if not any(device['images'] for device in devices):
        raise ValueError('没有找到带 SHA-256 的 iStoreOS 镜像。')
    return {'base': ISTORE, 'site': ISTORE_SITE, 'siteSha256': site_digest, 'siteEntries': len(records),
            'indexes': [row for row, _ in results], 'devices': devices}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--openwrt', help='指定 OpenWrt 正式版，例如 25.12.6。默认从官网首页读取稳定版。')
    parser.add_argument('--immortalwrt', help='指定 ImmortalWrt 正式版，默认使用官方选择器的稳定版。')
    parser.add_argument('--only', choices=('openwrt', 'istore', 'immortalwrt'), help='仅更新指定来源，保留本地目录的其他来源。')
    args = parser.parse_args()
    for flag in ('openwrt', 'immortalwrt'):
        version = getattr(args, flag)
        if version and not re.fullmatch(VERSION, version):
            parser.error(f'--{flag} 只接受正式版号。')
        if version and args.only and args.only != flag:
            parser.error(f'--{flag} 与 --only {args.only} 冲突。')
    catalog = json.loads(OUTPUT.read_text(encoding='utf-8')) if args.only else {}
    refreshed = []
    with ThreadPoolExecutor(max_workers=6) as pool:
        if not args.only or args.only == 'openwrt':
            catalog['openwrt'] = release_catalog(pool, OPENWRT, args.openwrt or stable_openwrt(read(OPENWRT)))
            refreshed.append('openwrt')
        if not args.only or args.only == 'istore':
            catalog['istore'] = istore_catalog(pool)
            refreshed.append('istore')
        if not args.only or args.only == 'immortalwrt':
            catalog['immortalwrt'] = release_catalog(pool, IMMORTALWRT, args.immortalwrt or stable_immortalwrt())
            refreshed.append('immortalwrt')
    catalog['generated'] = datetime.now().astimezone().isoformat(timespec='seconds')
    temp = OUTPUT.with_suffix('.tmp')
    temp.write_text(json.dumps(catalog, ensure_ascii=False, separators=(',', ':')) + '\n', encoding='utf-8')
    temp.replace(OUTPUT)
    for family in refreshed:
        source = catalog[family]
        if family == 'istore':
            verified = sum(bool(device['images']) for device in source['devices'])
            print(f"iStoreOS: {source['siteEntries']} website entries, {len(source['devices'])} searchable, {verified} with SHA-256")
        else:
            print(f"{family} {source['version']}: {len(source['targets'])} targets, {len(source['devices'])} profiles")


if __name__ == '__main__':
    main()
