"""Verify official disk images and build the installer's small offline preset profiles.

Run on Linux with e2fsprogs, squashfs-tools and mtools. The Windows app only
uses the generated resource. Pass a directory containing the original .img.gz
files named in web/catalog.json. No physical block device is accessed.
"""

import argparse
import base64
import gzip
import hashlib
import json
from pathlib import Path
import struct
import subprocess
import tempfile
import zlib


ASSETS = Path(__file__).resolve().parent
CATALOG = ASSETS.parents[1] / 'web' / 'catalog.json'
SECTOR = 512
ARCHIVE_BYTES = 10 + 5 + (512 + 4096 + 1024) + 8
BOARD_IDS = {'friendlyarm_nanopi-r4s', 'friendlyarm_nanopi-r5s', 'friendlyarm_nanopi-r6s'}
ISTORE_IDS = {'r4s', 'r5s', 'r6s', 'x86_64'}
DISTRIBUTIONS = {'openwrt': 'OpenWrt', 'istore': 'iStoreOS', 'immortalwrt': 'ImmortalWrt'}


def selected_images():
    catalog = json.loads(CATALOG.read_text(encoding='utf-8'))
    for family in DISTRIBUTIONS:
        for device in catalog[family]['devices']:
            if family == 'istore':
                chosen = device['id'] in ISTORE_IDS
            else:
                chosen = (device['target'] == 'rockchip/armv8' and device['id'] in BOARD_IDS or
                          device['target'] == 'x86/64' and device['id'] == 'generic')
            if chosen:
                for image in device['images']:
                    if image['type'] in ('sysupgrade', 'board-image', 'combined', 'combined-efi') and image['name'].endswith('.img.gz'):
                        yield family, device, image


def read_at(disk, offset, count):
    disk.seek(offset)
    raw = disk.read(count)
    if len(raw) != count:
        raise ValueError(f'Truncated disk at byte {offset}')
    return raw


def partitions(disk):
    mbr = read_at(disk, 0, SECTOR)
    if mbr[-2:] != b'\x55\xaa':
        raise ValueError('No MBR signature')
    if mbr[450] == 0xEE:
        gpt = read_at(disk, SECTOR, SECTOR)
        header_size, checksum = struct.unpack_from('<II', gpt, 12)
        if gpt[:8] != b'EFI PART' or not 92 <= header_size <= SECTOR:
            raise ValueError('Invalid GPT header')
        if zlib.crc32(gpt[:16] + b'\0' * 4 + gpt[20:header_size]) != checksum:
            raise ValueError('GPT header checksum mismatch')
        lba, count, width, checksum = struct.unpack_from('<QIII', gpt, 72)
        if not 0 < count <= 256 or width != 128:
            raise ValueError('Unexpected GPT entry geometry')
        table = read_at(disk, lba * SECTOR, count * width)
        if zlib.crc32(table) != checksum:
            raise ValueError('GPT entry checksum mismatch')
        entries = []
        for index in range(count):
            entry = table[index * width:(index + 1) * width]
            if not any(entry[:16]):
                break
            first, last = struct.unpack_from('<QQ', entry, 32)
            if last < first:
                raise ValueError('Invalid GPT partition bounds')
            entries.append((first * SECTOR, (last - first + 1) * SECTOR))
    else:
        entries = [(first * SECTOR, size * SECTOR) for first, size in
                   (struct.unpack_from('<II', mbr, 454 + index * 16) for index in range(4)) if first and size]
    if len(entries) < 2 or any(start < 64 * SECTOR or length <= 0 for start, length in entries):
        raise ValueError('Unexpected disk layout')
    if any(start + length > following[0] for (start, length), following in zip(entries, entries[1:])):
        raise ValueError('Overlapping disk partitions')
    return entries


def unpack(source, output, digest):
    with source.open('rb') as firmware:
        if hashlib.file_digest(firmware, 'sha256').hexdigest() != digest:
            raise ValueError(f'{source.name}: SHA-256 differs from the publisher catalog')
        firmware.seek(0)
        with output.open('wb') as disk:
            gzip_body = zlib.decompressobj(wbits=31)
            while chunk := firmware.read(1024 * 1024):
                while chunk:
                    disk.write(gzip_body.decompress(chunk, 4 * 1024 * 1024))
                    if gzip_body.eof:  # Official images can have a fwtool record after the gzip member.
                        return disk.tell()
                    chunk = gzip_body.unconsumed_tail
    raise ValueError(f'{source.name}: truncated gzip member')


def root_reader(disk, raw, root, scratch):
    if read_at(disk, root[0], 4) == b'hsqs':
        return lambda name: subprocess.check_output(['unsquashfs', '-o', str(root[0]), '-cat', raw, name],
                                                   stderr=subprocess.DEVNULL).decode()
    root_file = scratch / 'root.img'
    root_file.write_bytes(read_at(disk, root[0], root[1]))
    return lambda name: subprocess.check_output(['debugfs', '-R', f'cat /{name}', root_file],
                                               stderr=subprocess.DEVNULL).decode()


def verify_init(read, family, device, name):
    identity = read('etc/openwrt_release')
    distro = DISTRIBUTIONS[family]
    if f"DISTRIB_ID='{distro}'" not in identity or f"DISTRIB_TARGET='{device['target']}'" not in identity:
        raise ValueError(f'{name}: firmware release or target mismatch')
    if 'uci_apply_defaults' not in read('etc/init.d/boot'):
        raise ValueError(f'{name}: no first-boot defaults entry point')
    if family == 'istore':
        boot = read('lib/functions/istoreos-boot.sh')
        mount = read('usr/sbin/mount_root')
        if '_getpartofdisk $bootdisk 3' not in boot or 'OVERLAY_LABEL="etc"' not in mount:
            raise ValueError(f'{name}: overlay startup method changed')
    else:
        backup = read('lib/preinit/79_move_config')
        mount = read('lib/preinit/80_mount_root')
        common = read('lib/upgrade/common.sh')
        if ('export_partdevice partdev 1' not in backup or 'mv -f ' not in backup or
                'BACKUP_FILE=sysupgrade.tgz' not in common or 'tar xzf /sysupgrade.tgz' not in mount):
            raise ValueError(f'{name}: native boot archive import changed')


def supports_pppoe(read):
    def optional(path):
        try:
            return read(path)
        except subprocess.CalledProcessError:
            return ''

    handler = optional('lib/netifd/proto/ppp.sh')
    if 'add_protocol pppoe' not in handler:
        return False
    return ('P:ppp-mod-pppoe' in optional('lib/apk/db/installed').splitlines() or
            'Package: ppp-mod-pppoe' in optional('usr/lib/opkg/status').splitlines())


def add_boot_archive(original, scratch, mcopy):
    partition = scratch / 'boot.img'
    partition.write_bytes(original)
    # Every sector of the file has a distinct marker so fragmented FAT/ext4
    # allocation can be mapped without shipping a Windows filesystem writer.
    chunks = [(hashlib.sha256(f'router-preset-sector-{index}'.encode()).digest() * 16)[:min(SECTOR, ARCHIVE_BYTES - index * SECTOR)]
              for index in range((ARCHIVE_BYTES + SECTOR - 1) // SECTOR)]
    marker = b''.join(chunks)
    (scratch / 'marker.bin').write_bytes(marker)
    if original[1080:1082] == b'\x53\xef':
        subprocess.run(['debugfs', '-w', '-R', 'write marker.bin /sysupgrade.tgz', 'boot.img'], cwd=scratch, check=True,
                       capture_output=True)
        subprocess.run(['e2fsck', '-fn', 'boot.img'], cwd=scratch, check=True, capture_output=True)
        copy = subprocess.check_output(['debugfs', '-R', 'cat /sysupgrade.tgz', 'boot.img'], cwd=scratch, stderr=subprocess.DEVNULL)
        filesystem = 'ext4'
    else:
        subprocess.run([mcopy, '-i', 'boot.img', 'marker.bin', '::sysupgrade.tgz'], cwd=scratch, check=True, capture_output=True)
        subprocess.run([mcopy, '-i', 'boot.img', '::sysupgrade.tgz', 'readback.bin'], cwd=scratch, check=True, capture_output=True)
        copy = (scratch / 'readback.bin').read_bytes()
        filesystem = 'FAT'
    if copy != marker:
        raise ValueError('Could not read back the stage file from the modified boot filesystem')

    patched = partition.read_bytes()
    if len(patched) != len(original):
        raise ValueError('Boot partition geometry changed')
    offsets = [patched.index(chunk) for chunk in chunks]
    if any(offset % SECTOR or patched.count(chunk) != 1 for offset, chunk in zip(offsets, chunks)):
        raise ValueError('Ambiguous archive data sector')

    patches = []
    first_change = None
    for offset in range(0, len(original) + SECTOR, SECTOR):
        changed = original[offset:offset + SECTOR] != patched[offset:offset + SECTOR]
        if changed and first_change is None:
            first_change = offset
        if not changed and first_change is not None:
            patches.append({'offset': first_change, 'data': base64.b64encode(patched[first_change:offset]).decode('ascii')})
            first_change = None
    return filesystem, offsets, patches


def build_profile(family, device, image, images, mcopy):
    name = image['name']
    with tempfile.TemporaryDirectory(prefix='inspect-', dir=images) as directory:
        scratch = Path(directory)
        raw = scratch / 'disk.img'
        raw_size = unpack(images / name, raw, image['sha256'])
        with raw.open('rb') as disk:
            layout = partitions(disk)
            read = root_reader(disk, raw, layout[1], scratch)
            verify_init(read, family, device, name)
            profile = {'name': name, 'sha256': image['sha256'], 'rawSize': raw_size, 'pppoe': supports_pppoe(read)}
            if family == 'istore':
                start, length = layout[2]
                if read_at(disk, start, 8) != b'RESET000' or read_at(disk, layout[1][0], 4) != b'hsqs':
                    raise ValueError(f'{name}: expected factory default overlay partition')
                if length < 16 * 1024 * 1024:
                    raise ValueError(f'{name}: overlay is too small')
                profile.update(method='overlay', offset=start, length=length)
                print(f'{name} overlay {start} + {length} (raw {raw_size})', flush=True)
            else:
                start, length = layout[0]
                filesystem, slots, patches = add_boot_archive(read_at(disk, start, length), scratch, mcopy)
                profile.update(method='backup', offset=start, length=length, slots=slots, patches=patches)
                print(f'{name} {filesystem}, {len(patches)} modified ranges (raw {raw_size})', flush=True)
            return profile


def main():
    options = argparse.ArgumentParser(description=__doc__)
    options.add_argument('images', type=Path)
    options.add_argument('--mcopy', default='mcopy')
    args = options.parse_args()
    images = args.images.resolve()
    mcopy = str(Path(args.mcopy).absolute()) if '/' in args.mcopy else args.mcopy
    profiles = [build_profile(family, device, image, images, mcopy) for family, device, image in selected_images()]
    serialized = json.dumps(profiles, separators=(',', ':')).encode('utf-8')
    target = ASSETS / 'firstboot-profiles.json.gz'
    target.write_bytes(gzip.compress(serialized, mtime=0))
    print(f'{len(profiles)} verified disk profiles in {target.name} ({target.stat().st_size} bytes)')


if __name__ == '__main__':
    main()
