# Invoked over authenticated SSH. This file follows the shared OpenWrt probe.

package="luci-app-$plugin"
translation="luci-i18n-$plugin-zh-cn"
service=$plugin
modules='kmod-nft-socket kmod-nft-tproxy kmod-nft-nat'
case "$plugin" in
    passwall|passwall2) expected_version=26.12.1-r1 ;;
    ssr-plus) expected_version=198-r6; service=shadowsocksr ;;
    openclash) expected_version=0.48.002; translation=''; modules="$modules kmod-tun kmod-inet-diag" ;;
    *) fail '未知的插件。' ;;
esac

installed() {
    apk list --installed "$1" | awk -v p="$1-" 'index($1,p)==1 && substr($1,length(p)+1) ~ /^[0-9]/ {found=1}
        END {exit !found}'
}

luci_version() {
    apk list --installed "$package" | awk -v p="$package-" 'index($1,p)==1 && substr($1,length(p)+1) ~ /^[0-9]/ {print substr($1,length(p)+1)}'
}

select_profile() {
    profile=''
    installed luci-base && installed rpcd && installed firewall4 || return 0
    case "$identity:${taints:--}" in
        d5a6851a61fede0217808c7f9c83f0acdf9e4fc3aaafc437f4b8653b482516db:-|\
        aa0ab08f6c815fa0166dcb4eb633b7d7be723fd3fe670f1e869ff6461903df8c:-)
            profile="stock-$arch"
            ;;
        9402d417ede2a4cae77fddba308b5443c77ad3a312e940f817720d25bcd72098:-)
            profile="immortal-$arch"
            ;;
        *)
            for dependency in dnsmasq-full $modules; do installed "$dependency" || return 0; done
            dnsmasq --version | grep -Eq '(^|[[:space:]])nftset([[:space:]]|$)' || return 0
            case "$firmware:$release" in
                iStoreOS:25.12.*|OpenWrt:25.12.6) profile="existing-$arch" ;;
            esac
            ;;
    esac
}

check_stage() {
    case "$1" in "/tmp/luzhou-$plugin."????????) ;; *) fail '无效的安装暂存目录。' ;; esac
    [ -d "$1" ] && [ ! -L "$1" ] || fail '安装暂存目录已不存在。'
}

mode=$1
case "$mode" in
    probe)
        identify
        select_profile
        version=$(luci_version)
        printf '%s\n' "$identity" "${taints:--}" "$firmware $release · $target · $arch" "$version" "$profile"
        exit
        ;;
    create)
        [ "$(id -u)" = 0 ] || fail '请使用 root SSH 会话。'
        case "$2" in ''|*[!0-9]*) fail '无效的安装文件大小。' ;; esac
        required=$(( ($2 + 1023) / 1024 + 8192 ))
        available=$(df -Pk /tmp | awk 'NR==2 {print $4}')
        [ "${available:-0}" -ge "$required" ] || fail '路由器临时空间不足，无法暂存安装包。'
        mktemp -d "/tmp/luzhou-$plugin.XXXXXXXX"
        exit
        ;;
    clean)
        if [ ! -e "$2" ] && [ ! -L "$2" ]; then exit 0; fi
        check_stage "$2"
        rm -rf -- "$2"
        exit
        ;;
    preflight|install) ;;
    *) fail '未知的插件安装操作。' ;;
esac

stage=$2
identify
[ "$identity" = "$3" ] && [ "${taints:--}" = "$4" ] || fail '固件构建或内核在准备期间发生变化。'
select_profile
[ -n "$profile" ] || fail '当前设备缺少匹配的固件或防火墙依赖。'
check_stage "$stage"
cd "$stage"
printf '%s  SHA256SUMS\n' "$5" | sha256sum -c - >/dev/null || fail '路由器上的校验清单不完整。'
sha256sum -c SHA256SUMS >/dev/null || fail '路由器收到的安装文件校验失败。'

if [ "$mode" = install ]; then
    command -v flock >/dev/null || fail '当前固件缺少安装锁工具。'
    mkdir -p /var/lock
    exec 9>"/var/lock/luzhou-$plugin.lock"
    flock -n 9 || fail '另一项插件维护操作正在进行。'
fi
installed "$package" && fail '插件已安装。'
for existing in "/etc/config/$service" "/etc/init.d/$service"; do
    if [ -e "$existing" ] || [ -L "$existing" ]; then fail '检测到已有插件文件或配置，此入口仅用于首装。'; fi
done
if [ "$plugin" = openclash ] && { [ -e /etc/openclash/core/clash_meta ] || [ -L /etc/openclash/core/clash_meta ]; }; then
    fail '检测到已有 OpenClash 核心，已保留原有文件。'
fi

available=$(df -Pk / | awk 'NR==2 {print $4}')
required_mib=64
if [ "$plugin" = openclash ]; then required_mib=96; fi
[ "${available:-0}" -ge "$((required_mib * 1024))" ] || fail "路由器系统空间不足，至少需要 $required_mib MiB。"
dns_change=0
dns_running=0
dns_enabled=0
if ! installed dnsmasq-full; then
    case "$profile" in stock-*|immortal-*) ;; *) fail '该固件需要已安装支持 nftset 的 dnsmasq-full。' ;; esac
    dns_change=1
    installed dnsmasq && [ -r /etc/config/dhcp ] || fail '无法确认现有 DNS/DHCP 服务。'
    if /etc/init.d/dnsmasq running; then dns_running=1; fi
    if /etc/init.d/dnsmasq enabled; then dns_enabled=1; fi
fi

# Use the verified package list. Let APK solve additions against the device's installed packages.
set --
while read -r digest filename; do
    case "$filename" in *.apk) ;; *) fail '无效的插件软件包清单。' ;; esac
    dependency=$(printf '%s\n' "$filename" | sed 's/-[0-9][^-]*\(-r[0-9][0-9]*\)\{0,1\}\.apk$//')
    if ! installed "$dependency"; then set -- "$@" "./$filename"; fi
done < SHA256SUMS

apk_offline() { apk --no-network --repositories-file /dev/null --no-progress add --allow-untrusted "$@"; }
apk_offline --simulate "$@" >transaction.log 2>&1 || { cat transaction.log >&2; fail '插件离线依赖预检失败。'; }
awk -v dns_change="$dns_change" '
    sub(/^\([[:space:]]*[0-9]+\/[0-9]+\)[[:space:]]+/, "") &&
        $1 ~ /^(Purging|Removing|Replacing|Upgrading|Downgrading|Reinstalling)$/ &&
        !(dns_change && $1=="Purging" && $2=="dnsmasq") {exit 1}
' transaction.log || { cat transaction.log >&2; fail '预检会变动已有软件包，已取消安装。'; }
if [ "$mode" = preflight ]; then printf 'READY\n'; exit 0; fi

# Upstream LuCI defaults touch DHCP and uHTTPd settings. Keep the device's existing settings.
for config in dhcp uhttpd firewall; do
    [ -z "$(uci -q changes "$config")" ] || fail '请先提交 LuCI 中未保存的 DHCP、uHTTPd 或防火墙设置。'
done
for config in dhcp uhttpd; do
    if [ -f "/etc/config/$config" ]; then cp -p "/etc/config/$config" "$config.before"; fi
done
restore_settings() {
    for config in dhcp uhttpd; do
        if [ -f "$config.before" ] && ! cmp -s "$config.before" "/etc/config/$config"; then
            temp=$(mktemp "/etc/config/.luzhou-$plugin.XXXXXXXX") || return 1
            if ! cp -p "$config.before" "$temp" || ! mv -f "$temp" "/etc/config/$config"; then
                rm -f -- "$temp"
                return 1
            fi
        fi
    done
}
trap 'restore_settings' EXIT
apk_offline "$@" >&2 || fail '插件的 APK 安装事务失败，请查看详情。'
restore_settings || fail '无法还原 DHCP 或 uHTTPd 设置。'
trap - EXIT
if [ "$dns_change" = 1 ]; then
    if [ "$dns_enabled" = 0 ]; then /etc/init.d/dnsmasq disable; fi
    if [ "$dns_running" = 1 ]; then
        /etc/init.d/dnsmasq restart >&2 || fail '安装完成，但 DNS/DHCP 服务重启失败。'
    else
        /etc/init.d/dnsmasq stop >&2 || fail '无法恢复 DNS/DHCP 原有的停用状态。'
    fi
fi

for dependency in $translation dnsmasq-full $modules; do
    installed "$dependency" || fail "未能确认依赖 $dependency 已安装。"
done
[ "$(luci_version)" = "$expected_version" ] || fail '未能确认 LuCI 插件版本。'
case "$plugin" in
    passwall|passwall2)
        [ "$(uci -q get "$service.@global[0].enabled")" = 0 ] || fail '插件开关与仅安装模式不一致。'
        xray version >&2 || fail 'Xray 核心无法运行。'
        /etc/init.d/"${service}_server" disable
        ;;
    ssr-plus)
        global_server=$(uci -q get 'shadowsocksr.@global[0].global_server' || :)
        [ -z "$global_server" ] || [ "$global_server" = nil ] || fail 'ShadowSocksR Plus+ 已有启用的配置。'
        xray version >&2 || fail 'Xray 核心无法运行。'
        ;;
    openclash)
        [ "$(uci -q get openclash.config.enable)" = 0 ] || fail 'OpenClash 开关与仅安装模式不一致。'
        [ -x /usr/bin/mihomo ] || fail 'Mihomo 核心不可用。'
        mkdir -p /etc/openclash/core
        core=$(mktemp /etc/openclash/core/.luzhou.XXXXXXXX)
        if ! cp -p /usr/bin/mihomo "$core" || ! ln -T "$core" /etc/openclash/core/clash_meta; then
            rm -f -- "$core"
            fail '无法安装独立的 OpenClash 核心文件。'
        fi
        rm -f -- "$core"
        /etc/openclash/core/clash_meta -v >&2 || fail 'Mihomo 核心无法运行。'
        ;;
esac
/etc/init.d/"$service" disable
/etc/init.d/rpcd reload
printf 'INSTALLED %s\n' "$expected_version"
