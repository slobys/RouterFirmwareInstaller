export const firmwareNames = {openwrt: 'OpenWrt', istore: 'iStoreOS', immortalwrt: 'ImmortalWrt'};

const archRules = [
  [/^(x86_64|amd64)$/, 'x86-64'], [/^(i[3-6]86|x86|pentium|geode)/, 'x86 32 位'],
  [/^(aarch64|arm64)/, 'ARM64'], [/^armeb/, 'ARM 32 位（大端）'], [/^arm/, 'ARM 32 位'],
  [/^mips64el/, 'MIPS64（小端）'], [/^mips64/, 'MIPS64'], [/^mipsel/, 'MIPS 32 位（小端）'],
  [/^mips/, 'MIPS 32 位'], [/^riscv64/, 'RISC-V 64'], [/^loongarch64/, 'LoongArch64'],
  [/^(powerpc64|ppc64)/, 'PowerPC 64'], [/^(powerpc|ppc)/, 'PowerPC 32'],
];

export function architecture(value = '') {
  return archRules.find(([rule]) => rule.test(value.toLowerCase()))?.[1] || '';
}

export function deviceArch(device) {
  if (device.target === 'x86/64') return 'x86-64';
  if (device.target.startsWith('x86/')) return 'x86 32 位';
  if (['rockchip/armv8', 'bcm27xx/bcm2711', 'bcm27xx/bcm2712'].includes(device.target) && !device.abi) return 'ARM64';
  return architecture(device.abi || device.arch);
}

const compact = value => value.normalize('NFKC').toLowerCase()
  .replaceAll('树莓派', 'raspberrypi').replaceAll('友善电子', 'friendlyarm')
  .replaceAll('friendlyelec', 'friendlyarm').replaceAll('小米', 'xiaomi').replaceAll('红米', 'redmi')
  .replace(/[^\p{L}\p{N}]/gu, '');

export function findDevices(devices, query) {
  const phrase = compact(query);
  if (!phrase) return [];
  const terms = query.trim().split(/\s+/).map(compact).filter(Boolean);
  return devices.map(device => {
    const identifiers = [device.id, ...device.names, ...device.boards, ...(device.aliases || [])].map(compact);
    const fields = [...identifiers, ...[device.target, device.abi, deviceArch(device), ...(device.tags || [])]
      .filter(Boolean).map(compact)];
    let rank = 0;
    if (identifiers.includes(phrase)) rank = 4;
    else if (identifiers.some(value => value.startsWith(phrase))) rank = 3;
    else if (fields.some(value => value.includes(phrase))) rank = 2;
    else if (terms.every(term => fields.some(value => value.includes(term)))) rank = 1;
    return {device, rank};
  }).filter(item => item.rank > 0).sort((a, b) => b.rank - a.rank ||
    Number(Boolean(b.device.images.length)) - Number(Boolean(a.device.images.length)) ||
    a.device.names[0].localeCompare(b.device.names[0])).map(item => item.device);
}

export function parseProbe(raw) {
  const keys = ['machine', 'target', 'board', 'model', 'distro', 'version', 'revision', 'abi', 'boot', 'filesystem'];
  const input = raw.trim();
  let fields;
  if (input.startsWith('{')) {
    const info = JSON.parse(input);
    fields = {target: info.release?.target, board: info.board_name, model: info.model,
      distro: info.release?.distribution, version: info.release?.version, revision: info.release?.revision};
  } else {
    fields = Object.fromEntries(input.split(/\r?\n/).map(line => line.match(/^([a-z_]+)=(.*)$/)).filter(Boolean)
      .map(([, key, value]) => [key, value]));
  }
  const probe = Object.fromEntries(keys.map(key => [key, typeof fields[key] === 'string' ? fields[key].trim() : '']));
  if (!probe.board && !probe.target && !probe.machine) {
    throw new Error('没有读到板型、平台或 CPU 架构。请复制脚本输出或 ubus call system board 的完整 JSON。');
  }
  return probe;
}

export function detectDevices(devices, probe) {
  const target = probe.target.toLowerCase();
  const board = probe.board.toLowerCase();
  if (!target) return [];
  return devices.filter(device => {
    if (device.target !== target) return false;
    if (target.startsWith('x86/') && ['generic', 'x86_64'].includes(device.id)) return true;
    return board && device.boards.some(known => known.toLowerCase() === board);
  });
}

function compareVersions(first, second) {
  const version = /^(\d+)\.(\d+)\.(\d+)(?:-(\d{10}))?$/;
  const a = first.match(version);
  const b = second.match(version);
  if (!a || !b) return null;
  for (let i = 1; i <= 3; i++) {
    if (a[i] !== b[i]) return Math.sign(Number(a[i]) - Number(b[i]));
  }
  if (Boolean(a[4]) !== Boolean(b[4])) return null;
  return a[4] ? Math.sign(Number(a[4]) - Number(b[4])) : 0;
}

export const imageLabels = {
  'combined-efi': 'UEFI 磁盘镜像', combined: '磁盘镜像', factory: '首次安装镜像',
  sysupgrade: 'Sysupgrade 镜像', 'board-image': '板卡镜像', sdcard: 'SD 卡镜像',
};

export function assess({family, source, device, probe, boot, filesystem, reviewed}) {
  const block = message => ({images: [], message});
  const x86 = device.target.startsWith('x86/');
  const wantedArch = deviceArch(device);
  const cpuArch = architecture(probe?.machine);
  if (probe && x86 && cpuArch && cpuArch !== wantedArch && !(cpuArch === 'x86-64' && wantedArch === 'x86 32 位')) {
    return block(`目标要求 ${wantedArch}，设备探测到 ${cpuArch}。请核对固件平台。`);
  }
  if (probe && wantedArch === 'ARM64' && cpuArch && cpuArch !== 'ARM64') {
    return block(`目标要求 ARM64，设备探测到 ${cpuArch}。请核对固件平台。`);
  }
  if (probe?.abi && device.abi && probe.abi !== device.abi) {
    return block(`设备 ABI 为 ${probe.abi}，镜像目录 ABI 为 ${device.abi}。请先核对是否有官方迁移说明。`);
  }
  if (probe && probe.distro.toLowerCase() !== firmwareNames[family].toLowerCase()) {
    return block('当前系统和所选固件来源不同，或当前来源未知。请先查阅目标设备的首次安装或迁移说明。');
  }
  if (x86 && !['uefi', 'bios'].includes(boot)) return block('请确认设备使用 UEFI 或传统 BIOS 启动。');
  const upgradeFilesystems = new Set(device.images.filter(image => image.type === 'sysupgrade').map(image => image.filesystem));
  if (probe && !filesystem && (x86 || upgradeFilesystems.size > 1)) {
    return block('请补充当前根文件系统类型。升级镜像应保持与当前安装一致。');
  }

  let images;
  if (x86) {
    const diskOnly = probe || family === 'immortalwrt';
    images = device.images.filter(image => image.type === (boot === 'uefi' ? 'combined-efi' : 'combined') &&
      (!diskOnly || /\.img(?:\.gz)?$/.test(image.name)));
  } else if (probe) {
    images = device.images.filter(image => ['sysupgrade', 'board-image'].includes(image.type));
  } else if (family === 'istore') {
    images = device.images;
  } else {
    images = device.images.filter(image => ['factory', 'sdcard', 'combined', 'combined-efi'].includes(image.type));
    if (['rockchip/armv8', 'bcm27xx/bcm2711', 'bcm27xx/bcm2712'].includes(device.target) && !images.length) {
      images = device.images.filter(image => image.type === 'sysupgrade' && image.name.endsWith('.img.gz'));
    }
  }
  if (filesystem) images = images.filter(image => image.filesystem === filesystem);
  images = images.map(image => ({...image, version: image.version || source.version,
    url: image.url || `${source.base}${device.target}/${encodeURIComponent(image.name)}`}));

  if (probe) {
    const installed = family === 'istore' && /^\d{10}$/.test(probe.revision) && /^\d+\.\d+\.\d+$/.test(probe.version)
      ? `${probe.version}-${probe.revision}` : probe.version;
    const compatible = images.filter(image => {
      const cmp = compareVersions(image.version, installed);
      return cmp !== null && cmp >= 0;
    });
    if (images.length && !compatible.length) return block('当前版本高于目录版本，或版本格式无法可靠比较。请到官方目录核对版本和升级路径。');
    images = compatible;
  }
  if (!images.length) return block('目录中没有符合当前用途和选项的镜像。请核对设备的官方安装说明。');
  if (!reviewed) return block(probe ? '请核对机型、当前分区布局和固件来源，再显示候选镜像。' : '请先核对设备的硬件版本、启动介质和官方安装说明。');
  return {images, message: probe ? '已匹配镜像候选。还需在设备上通过原生镜像检查。' : '已找到该机型的安装候选。请按设备说明选择镜像和写入介质。'};
}
