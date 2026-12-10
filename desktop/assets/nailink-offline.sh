# Invoked after the shared OpenWrt probe.
installed() { apk info --exists "$@" >/dev/null; }

select_profile() {
    profile=''
    problem=''
    case "$identity:${taints:--}" in
        d5a6851a61fede0217808c7f9c83f0acdf9e4fc3aaafc437f4b8653b482516db:-) profile=stock-x86_64; return ;;
        aa0ab08f6c815fa0166dcb4eb633b7d7be723fd3fe670f1e869ff6461903df8c:-) profile=stock-aarch64_generic; return ;;
        23671c833a92d0bf151a693b4edbc1814e59086ad19c6b03e626f4b6693bde68:busybox) profile=istore-r4s-known; return ;;
    esac

    [ "$firmware:$release:$target:$arch" = 'iStoreOS:25.12.6:rockchip/armv8:aarch64_generic' ] &&
        [ "$(cat /tmp/sysinfo/board_name 2>/dev/null || :)" = 'friendlyarm,nanopi-r4s' ] || return 0
    if [ "$kernel:$kernel_package" != '6.12.112:6.12.112~5eacf764ba9415e5d7ff4aecb2e45c4d-r1' ]; then
        problem='该 R4S 的内核 ABI 暂无匹配的 NaiLink 离线配置。'
    elif [ ! -s /sys/kernel/btf/vmlinux ]; then
        problem='此 iStoreOS 构建需要提供内核自带的 BTF。'
    elif ! installed kmod-sched-core kmod-sched-bpf kmod-veth; then
        problem='此 iStoreOS 构建缺少 NaiLink 所需的原生内核模块。'
    else
        profile=istore-r4s-native
    fi
}

check_stage() {
    case "$1" in /tmp/luzhou-nailink.????????) ;; *) fail '无效的安装暂存目录。' ;; esac
    [ -d "$1" ] && [ ! -L "$1" ] || fail '安装暂存目录已不存在。'
}

mode=$1
case "$mode" in
    probe)
        identify
        select_profile
        installed=$(cat /usr/share/daed-router/version 2>/dev/null || :)
        printf '%s\n' "$identity" "${taints:--}" "$firmware $release ($revision) · $target · $arch" "$installed" "$profile" "$problem"
        exit 0
        ;;
    create)
        [ "$(id -u)" = 0 ] || fail '请使用 root SSH 会话。'
        available=$(df -Pk /tmp | awk 'NR==2 {print $4}')
        [ "${available:-0}" -ge 40960 ] || fail '路由器临时空间不足，至少需要 40 MiB。'
        mktemp -d /tmp/luzhou-nailink.XXXXXXXX
        exit
        ;;
    clean)
        if [ ! -e "$2" ] && [ ! -L "$2" ]; then exit 0; fi
        check_stage "$2"
        rm -rf -- "$2"
        exit
        ;;
    preflight|install) ;;
    *) fail '未知的 NaiLink 安装操作。' ;;
esac

stage=$2
expected_identity=$3
expected_taints=$4
manifest_digest=$5
runtime=$6
shift 6

identify
[ "$identity" = "$expected_identity" ] && [ "${taints:--}" = "$expected_taints" ] ||
    fail '固件构建或内核在准备期间发生变化。'
select_profile
[ -n "$profile" ] || fail "${problem:-当前固件构建暂无匹配的 NaiLink 离线依赖。}"
check_stage "$stage"
cd "$stage"
printf '%s  SHA256SUMS\n' "$manifest_digest" | sha256sum -c - >/dev/null ||
    fail '路由器上的校验清单不完整。'
sha256sum -c SHA256SUMS >/dev/null || fail '路由器收到的安装文件校验失败。'
installed luci-base && installed rpcd ||
    fail '请选择自带 LuCI 的固件，以便安装后打开管理页面。'

# Treat any existing installation as a distinct operation, including unmanaged copies.
for name in daed-router luci-app-daed-router daed luci-app-daed; do
    if installed "$name"; then fail '已检测到代理插件，当前入口只处理 NaiLink 首装。'; fi
done
for path in /usr/bin/daed /etc/config/daed /etc/init.d/daed /etc/daed; do
    if [ -e "$path" ] || [ -L "$path" ]; then fail '检测到已有 NaiLink 文件，已保留原有配置。'; fi
done

chmod 700 ./btf-probe
publish_btf=0
if ! DAED_BTF_PROBE="$stage/btf-probe" sh ./daed-check --check >check.json; then
    case "$profile" in
        stock-*) ;;
        *) cat check.json >&2; fail 'iStoreOS 原生 BTF 未通过 NaiLink 内核探针。' ;;
    esac
    if ! DAED_BTF_PROBE="$stage/btf-probe" DAED_BTF_CANDIDATE="$stage/kernel.btf" sh ./daed-check --check >check.json; then
        cat check.json >&2
        fail 'NaiLink 内核探针未通过。'
    fi
    publish_btf=1
fi

# Native iStoreOS uses its installed kernel packages. Never substitute a different build's modules.
set -- "./$runtime" ./luci-app-daed-router-0.6.92.apk
dependencies='v2ray-geoip v2ray-geosite'
if [ "$profile" != istore-r4s-native ]; then dependencies="kmod-sched-core kmod-sched-bpf kmod-veth $dependencies"; fi
for package in $dependencies; do
    if ! installed "$package"; then
        set -- "$@" ./"$package"-*.apk
    fi
done
apk_offline() { apk --no-network --repositories-file /dev/null add --allow-untrusted "$@"; }
transaction=$(apk_offline --simulate "$@" 2>&1) || { printf '%s\n' "$transaction" >&2; fail '离线依赖预检失败，当前固件缺少此安装包未涵盖的依赖。'; }
printf '%s\n' "$transaction" | awk '
    sub(/^\([[:space:]]*[0-9]+\/[0-9]+\)[[:space:]]+/, "") && $1!="Installing" {exit 1}
' || { printf '%s\n' "$transaction" >&2; fail '预检会变动已有软件包，已取消安装。'; }
if [ "$mode" = preflight ]; then
    printf 'READY\n'
    exit 0
fi

available=$(df -Pk / | awk 'NR==2 {print $4}')
[ "${available:-0}" -ge 65536 ] || fail '路由器系统空间不足，至少需要 64 MiB。'
command -v flock >/dev/null || fail '当前固件缺少安装锁工具。'
mkdir -p /var/lock
exec 9>/var/lock/daed-install.lock
flock -n 9 || fail '另一项 NaiLink 安装或维护操作正在进行。'
if installed daed-router || [ -e /etc/config/daed ]; then
    fail 'NaiLink 已在准备期间安装，请刷新安装状态。'
fi

btf_path="/usr/lib/debug/boot/vmlinux-$kernel"
btf_added=0
btf_temp=''
committed=0
cleanup_btf() {
    if [ "$committed" = 0 ] && [ "$btf_added" = 1 ]; then rm -f -- "$btf_path"; fi
    if [ -n "$btf_temp" ]; then rm -f -- "$btf_temp"; fi
}
trap cleanup_btf EXIT
trap 'exit 1' HUP INT TERM
if [ "$publish_btf" = 1 ]; then
    mkdir -p "${btf_path%/*}"
    btf_temp=$(mktemp "${btf_path%/*}/.luzhou-nailink.XXXXXXXX")
    cp ./kernel.btf "$btf_temp"
    chmod 644 "$btf_temp"
    ln -T "$btf_temp" "$btf_path" || fail '内核 BTF 已存在，保留原有文件。'
    btf_added=1
fi

apk_offline "$@" >&2 || fail 'APK 安装事务失败，请查看详情。'
committed=1
installed daed-router luci-app-daed-router &&
    [ "$(cat /usr/share/daed-router/version)" = 0.6.92-1 ] &&
    [ -x /usr/bin/daed ] && [ -r /usr/share/luci/menu.d/luci-app-daed-router.json ] ||
    fail '未能确认 NaiLink 版本和 LuCI 文件。'
[ "$(uci -q get daed.main.enabled)" = 0 ] || fail 'NaiLink 配置状态与仅安装模式不一致。'
/etc/init.d/daed disable
/etc/init.d/rpcd reload
printf 'INSTALLED 0.6.92-1\n'
