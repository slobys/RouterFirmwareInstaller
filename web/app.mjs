import {architecture, assess, detectDevices, deviceArch, findDevices, firmwareNames, imageLabels, parseProbe} from './match.mjs';

const $ = id => document.getElementById(id);
const family = () => document.querySelector('input[name="family"]:checked').value;
const isDetecting = () => document.querySelector('input[name="mode"]:checked').value === 'probe';
const defaults = new Set(['generic', 'friendlyarm_nanopi-r4s', 'friendlyarm_nanopi-r5s', 'friendlyarm_nanopi-r6s',
  'rpi-4', 'rpi-5', 'glinet_gl-mt3000', 'xiaomi_mi-router-ax3000t', 'x86_64', 'r4s', 'r4se', 'r5s', 'r6s', 'rpi4', 'rpi5']);
const docs = {
  openwrt: 'https://openwrt.org/docs/guide-user/installation/generic.sysupgrade',
  x86: 'https://openwrt.org/docs/guide-user/installation/openwrt_x86',
  istore: 'https://site.istoreos.com/firmware/',
};
const selectors = {
  openwrt: 'https://firmware-selector.openwrt.org/',
  immortalwrt: 'https://firmware-selector.immortalwrt.org/',
};

let catalog;
let selected;
let probe;
let verifySelection;
let devicePage = 0;
const devicesPerPage = 60;

function element(tag, content, className) {
  const node = document.createElement(tag);
  node.textContent = content;
  if (className) node.className = className;
  return node;
}

function link(content, url, className) {
  const anchor = element('a', content, className);
  anchor.href = url;
  anchor.target = '_blank';
  anchor.rel = 'noreferrer';
  return anchor;
}

function guide(device) {
  const active = family();
  if (active === 'istore') return device.guides?.[$('boot').value] || device.guide || device.source || docs.istore;
  if (active === 'openwrt' && device.target.startsWith('x86/')) return docs.x86;
  return `${selectors[active]}?${new URLSearchParams({id: device.id,
    target: device.target, version: catalog[active].version})}`;
}

function resetVerification() {
  verifySelection = undefined;
  $('verify').hidden = true;
  $('verify-file').value = '';
  $('verify-result').textContent = '';
}

function updateHandoff(mode) {
  const handoff = $('handoff');
  handoff.hidden = false;
  handoff.replaceChildren(element('h3', mode ? '在设备上完成升级' : '按设备说明开始安装'));
  if (mode) {
    const note = element('p', '先在设备后台备份配置。把已校验的镜像上传到设备原生升级页面，检查通过后再执行升级。', 'helper');
    const test = element('p', '通过 SSH 操作时，可用 sysupgrade -T /tmp/固件文件名 预检查。配置保留按发布说明决定。', 'helper');
    const active = family();
    const official = active === 'immortalwrt' ? link('打开官方固件选择器 ↗', guide(selected))
      : link('查看官方升级说明 ↗', docs[active]);
    handoff.append(note, test, official);
  } else {
    handoff.append(element('p', '按官方说明确认启动介质和分区要求。写入磁盘或 SD 卡前，用容量和设备名称核对目标盘。', 'helper'),
      link('打开设备安装资料 ↗', guide(selected)));
  }
}

function imageCard(image) {
  const card = element('article', '', 'image-card');
  card.append(element('h3', `${imageLabels[image.type] || image.type} · ${image.version}`));
  card.append(element('p', [image.filesystem, image.size ? `${(image.size / (1024 * 1024)).toFixed(1)} MiB` : ''].filter(Boolean).join(' · '), 'spec'));
  card.append(element('p', image.name, 'filename'));
  const actions = element('div', '', 'actions');
  const verify = element('button', '校验文件');
  verify.type = 'button';
  verify.addEventListener('click', () => {
    resetVerification();
    verifySelection = image;
    $('verify-image').textContent = image.name;
    $('verify').hidden = false;
    $('verify-file').focus();
  });
  actions.append(link('官方下载 ↗', image.url, 'button-link'), verify);
  card.append(actions);
  const digest = element('details', '');
  digest.append(element('summary', '官方 SHA-256'), element('code', image.sha256, 'filename'));
  card.append(digest);
  return card;
}

function renderResults(message) {
  resetVerification();
  $('image-list').replaceChildren();
  $('handoff').hidden = true;
  $('device-detail').hidden = !selected;
  $('source-link').href = catalog[family()].site || catalog[family()].base;
  if (!selected) {
    $('match-status').textContent = message || (isDetecting() ? '粘贴目标路由器的探测结果。' : '搜索并选择设备型号。');
    return;
  }

  const x86 = selected.target.startsWith('x86/');
  $('device-name').textContent = selected.names.join(' / ');
  $('device-spec').textContent = [selected.target, deviceArch(selected), selected.abi, selected.variants?.join(' / ')].filter(Boolean).join(' · ')
    || '请按官方资料核对硬件版本与 CPU 架构';
  $('device-guide').href = guide(selected);
  const catalogOnly = family() === 'istore' && selected.images.length === 0;
  $('device-guide').textContent = family() === 'immortalwrt' ? '打开官方固件选择器 ↗'
    : family() === 'istore' ? '查看该型号官方资料 ↗' : '查看设备说明 ↗';
  $('review-check').hidden = catalogOnly;
  $('boot-field').hidden = !x86;
  $('filesystem-field').hidden = !x86 && new Set(selected.images.map(image => image.filesystem).filter(Boolean)).size < 2;
  $('layout-note').hidden = !x86 && !selected.installNote;
  $('layout-note').textContent = selected.installNote || '启动方式以目标设备或虚拟机设置为准。若探测结果与实际启动设置不同，请先核对。';
  if (catalogOnly) {
    const version = selected.listedVersion ? `官网列出 ${selected.listedVersion}。` : '';
    $('match-status').textContent = `${version}请打开官方资料，核对该型号的安装说明和下载入口。`;
    return;
  }
  $('review-label').textContent = isDetecting() ? '我已核对机型、分区布局和当前固件来源' : '我已按官方资料核对硬件版本和安装介质';
  const result = assess({family: family(), source: catalog[family()], device: selected, probe,
    boot: $('boot').value, filesystem: $('filesystem').value,
    reviewed: $('reviewed').checked});
  $('match-status').textContent = result.message;
  $('image-list').replaceChildren(...result.images.map(imageCard));
  if (result.images.length) updateHandoff(isDetecting());
}

function chooseDevice(device) {
  selected = device;
  $('boot').value = ['uefi', 'bios'].includes(probe?.boot) ? probe.boot : '';
  $('filesystem').value = ['squashfs', 'ext4'].includes(probe?.filesystem) ? probe.filesystem : '';
  $('boot').disabled = Boolean($('boot').value);
  $('filesystem').disabled = Boolean($('filesystem').value);
  $('reviewed').checked = false;
  renderResults();
}

function isCommonDevice(device) {
  return defaults.has(device.id) && (device.id !== 'generic' || device.target === 'x86/64');
}

function searchDevices(resetPage = true) {
  if (resetPage) devicePage = 0;
  let phrase = $('query').value.trim().toLowerCase();
  if (/^(n100|n150|n200|n305|j4125|n5105|n6005)$/.test(phrase)) phrase = 'x86';
  const active = family();
  const devices = phrase ? findDevices(catalog[active].devices, phrase) : [...catalog[active].devices].sort((a, b) =>
    Number(isCommonDevice(b)) - Number(isCommonDevice(a)) || a.names[0].localeCompare(b.names[0]));
  const totalPages = Math.max(1, Math.ceil(devices.length / devicesPerPage));
  devicePage = Math.min(Math.max(0, devicePage), totalPages - 1);
  const offset = devicePage * devicesPerPage;
  const visible = devices.slice(offset, offset + devicesPerPage);
  if (selected && !devices.includes(selected)) chooseDevice(undefined);
  $('search-summary').textContent = devices.length ? `${phrase ? '找到' : '全部'} ${devices.length.toLocaleString()} 个型号`
    : '目录中没有匹配设备。可检查拼写或查看官方目录。';
  $('device-pages').hidden = totalPages <= 1;
  $('devices-prev').disabled = devicePage === 0;
  $('devices-next').disabled = devicePage >= totalPages - 1;
  $('devices-page').textContent = `${devicePage + 1} / ${totalPages}`;
  const other = $('other-family');
  other.replaceChildren();
  if (phrase) {
    for (const [key, name] of Object.entries(firmwareNames)) {
      if (key === active) continue;
      const count = findDevices(catalog[key].devices, phrase).length;
      if (!count) continue;
      const alternative = element('button', `在 ${name} 中查看 ${count} 个匹配结果`, 'secondary');
      alternative.type = 'button';
      alternative.addEventListener('click', () => {
        document.querySelector(`input[name="family"][value="${key}"]`).click();
        $('query').focus();
      });
      other.append(alternative);
    }
  }
  other.hidden = !other.childElementCount;
  const items = visible.map(device => {
    const button = element('button', device.names.join(' / '));
    button.type = 'button';
    button.setAttribute('aria-pressed', String(device === selected));
    const status = active === 'istore' ? (device.images.length ? '提供 SHA-256' : '官网查看') : '';
    button.append(element('small', [device.variants?.join(' / ') || device.target || device.id,
      deviceArch(device), status].filter(Boolean).join(' · ')));
    button.addEventListener('click', () => {
      $('device-list').querySelector('[aria-pressed="true"]')?.setAttribute('aria-pressed', 'false');
      button.setAttribute('aria-pressed', 'true');
      chooseDevice(device);
    });
    return button;
  });
  $('device-list').replaceChildren(...items);
  $('device-list').scrollTop = 0;
}

function matchProbe() {
  const matches = detectDevices(catalog[family()].devices, probe);
  if (matches.length === 1) {
    chooseDevice(matches[0]);
  } else {
    selected = undefined;
    renderResults(matches.length > 1 ? '板型对应多个镜像配置，请到官方目录核对硬件修订和分区布局。'
      : '本目录未命中板型与平台。CPU 架构只能用于缩小搜索范围。');
  }
}

function showProbe() {
  const output = $('detected-board');
  output.hidden = false;
  selected = undefined;
  try {
    probe = parseProbe($('probe-input').value);
  } catch (error) {
    probe = undefined;
    output.replaceChildren(element('p', error instanceof SyntaxError ? 'JSON 格式不完整，请重新复制整段输出。' : error.message, 'result-error'));
    renderResults();
    return;
  }
  const arch = architecture(probe.machine) || architecture(probe.abi) || '待确认';
  output.replaceChildren(element('h3', probe.model || probe.board || '探测到的设备'),
    element('p', [arch, probe.board, probe.target, probe.distro, probe.version, probe.revision].filter(Boolean).join(' · '), 'spec'));
  matchProbe();
}

async function verifyFile() {
  const file = $('verify-file').files[0];
  const image = verifySelection;
  const result = $('verify-result');
  result.className = 'helper';
  result.textContent = '';
  if (!file || !image) return;
  if (file.size > 512 * 1024 * 1024) {
    result.textContent = '浏览器校验支持至 512 MiB。请用系统 SHA-256 工具核对大文件。';
    return;
  }
  result.textContent = '正在计算 SHA-256…';
  try {
    const digest = await crypto.subtle.digest('SHA-256', await file.arrayBuffer());
    if (image !== verifySelection || file !== $('verify-file').files[0]) return;
    const actual = Array.from(new Uint8Array(digest), byte => byte.toString(16).padStart(2, '0')).join('');
    result.textContent = actual === image.sha256 ? 'SHA-256 一致。文件与所选官方镜像相符。'
      : `SHA-256 不符。请停止使用此文件。实际摘要为 ${actual}`;
    result.className = actual === image.sha256 ? 'spec result-pass' : 'spec result-error';
  } catch {
    if (image !== verifySelection || file !== $('verify-file').files[0]) return;
    result.textContent = '校验失败。请确认使用本机地址访问面板，或改用系统 SHA-256 工具。';
  }
}

async function start() {
  const response = await fetch('./catalog.json');
  if (!response.ok) throw new Error('固件目录未找到');
  catalog = await response.json();
  $('catalog-date').textContent = `目录快照 ${catalog.generated.slice(0, 10)}`;
  $('openwrt-version').textContent = `${catalog.openwrt.version} · ${catalog.openwrt.devices.length.toLocaleString()} 个镜像配置`;
  $('istore-version').textContent = `${catalog.istore.devices.length} 个可搜索目录配置`;
  $('immortalwrt-version').textContent = `${catalog.immortalwrt.version} · ${catalog.immortalwrt.devices.length.toLocaleString()} 个镜像配置`;
  $('sources').disabled = false;
  $('modes').disabled = false;

  $('query').addEventListener('input', () => searchDevices());
  $('devices-prev').addEventListener('click', () => { devicePage--; searchDevices(false); });
  $('devices-next').addEventListener('click', () => { devicePage++; searchDevices(false); });
  document.querySelectorAll('[data-query]').forEach(button => button.addEventListener('click', () => {
    $('query').value = button.dataset.query;
    searchDevices();
    $('query').focus();
  }));
  $('sources').addEventListener('change', () => {
    if (isDetecting() && probe) matchProbe();
    else { chooseDevice(undefined); searchDevices(); }
  });
  $('modes').addEventListener('change', () => {
    $('probe-panel').hidden = !isDetecting();
    $('lookup-panel').hidden = isDetecting();
    if (isDetecting() && $('probe-input').value.trim()) showProbe();
    else {
      probe = undefined;
      chooseDevice(undefined);
      if (!isDetecting()) searchDevices();
    }
  });
  $('detect').addEventListener('click', showProbe);
  $('probe-input').addEventListener('input', () => {
    probe = undefined;
    $('detected-board').hidden = true;
    chooseDevice(undefined);
  });
  $('copy-probe').addEventListener('click', async () => {
    const note = $('probe-note');
    note.hidden = false;
    try {
      const reply = await fetch('./probe-router.sh');
      if (!reply.ok) throw new Error();
      await navigator.clipboard.writeText(`(\n${(await reply.text()).trimEnd()}\n)\n`);
      note.textContent = '已复制。在目标路由器的 SSH 终端粘贴执行。';
    } catch {
      note.textContent = '复制失败。可下载脚本，或直接在目标路由器运行 ubus call system board。';
    }
  });
  ['boot', 'filesystem'].forEach(id => $(id).addEventListener('change', () => {
    $('reviewed').checked = false;
    renderResults();
  }));
  $('reviewed').addEventListener('change', () => renderResults());
  $('verify-file').addEventListener('change', verifyFile);
  searchDevices();
  renderResults();
}

start().catch(() => { $('match-status').textContent = '无法读取目录。请用本地服务打开面板，或运行 update_catalog.py 重新生成目录。'; });
