# Loaded after the shared OpenWrt probe.
mode=$1
plugin=$2
case "$plugin" in
    nailink)
        packages='luci-app-daed-router daed-router'
        files='etc/config/daed etc/daed'
        lock=daed-install
        ;;
    passwall|passwall2)
        packages="luci-i18n-$plugin-zh-cn luci-app-$plugin"
        files="etc/config/$plugin etc/config/${plugin}_server etc/$plugin"
        lock="luzhou-$plugin"
        ;;
    openclash)
        packages='luci-app-openclash'
        files='etc/config/openclash etc/openclash'
        lock=luzhou-openclash
        ;;
    ssr-plus)
        packages='luci-i18n-ssr-plus-zh-cn luci-app-ssr-plus'
        files='etc/config/shadowsocksr etc/ssrplus'
        lock=luzhou-ssr-plus
        ;;
    *) fail '未知的插件。' ;;
esac

identify
[ "$identity" = "$3" ] && [ "${taints:--}" = "$4" ] || fail '软路由固件在准备期间发生变化。'
[ -z "$(uci -q changes firewall)" ] || fail '请先提交 LuCI 中未保存的防火墙设置。'
case "$mode" in
    plan) ;;
    remove)
        command -v flock >/dev/null || fail '当前固件缺少维护锁工具。'
        mkdir -p /var/lock
        exec 9>"/var/lock/$lock.lock"
        flock -n 9 || fail '另一项插件维护操作正在进行。'
        ;;
    *) fail '未知的卸载操作。' ;;
esac

expected=${5:-}
set --
versions=''
for name in $packages; do
    current=$(apk list --installed "$name" | awk -v p="$name-" 'index($1,p)==1 && substr($1,length(p)+1) ~ /^[0-9]/ {print $1}')
    if [ -n "$current" ]; then
        set -- "$@" "$name"
        versions="$versions $current"
    fi
done
[ "$#" -gt 0 ] || fail '设备上已找不到所选插件。'
digest=$(printf '%s\n' "$versions" | sha256sum)
digest=${digest%% *}

apk_remove() { apk --no-network --repositories-file /dev/null --no-progress del "$@"; }
plan=$(apk_remove --simulate "$@" 2>&1) || { printf '%s\n' "$plan" >&2; fail '卸载预检失败。'; }
removed=$(printf '%s\n' "$plan" | awk '
    sub(/^\([[:space:]]*[0-9]+\/[0-9]+\)[[:space:]]+/, "") {
        if ($1!="Purging" && $1!="Removing") exit 1
        print $2
    }
') || fail '卸载会改变其他软件包，已停止。'
[ "$(printf '%s\n' "$removed" | sort)" = "$(printf '%s\n' "$@" | sort)" ] ||
    fail '依赖检查未通过。卸载只允许移除所选插件及其专用软件包。'
if [ "$mode" = plan ]; then printf 'READY %s\n' "$digest"; exit 0; fi
[ "$digest" = "$expected" ] || fail '软件包在准备期间发生变化，请重新检测。'

# Stop the writer before archiving NaiLink's SQLite files. Recover its service if preparation fails.
restart_daed() {
    if [ -x /etc/init.d/daed ] && ! pidof daed >/dev/null; then /etc/init.d/daed start >&2 || :; fi
}
if [ "$plugin" = nailink ] && pidof daed >/dev/null; then
    [ -x /etc/init.d/daed ] && /etc/init.d/daed running || fail '检测到非服务方式运行的 NaiLink，请先停止该进程。'
    trap restart_daed EXIT
    /etc/init.d/daed stop >&2 || fail '无法停止 NaiLink 并备份数据库。'
    for second in 1 2 3 4 5; do
        if ! pidof daed >/dev/null; then break; fi
        sleep 1
    done
    if pidof daed >/dev/null; then fail 'NaiLink 尚未退出，无法安全备份数据库。'; fi
fi

backup='-'
set --
for path in $files; do
    if [ -e "/$path" ] || [ -L "/$path" ]; then set -- "$@" "$path"; fi
done
if [ "$#" -gt 0 ]; then
    mkdir -p /root/luzhou-plugin-backups
    backup_dir=$(mktemp -d "/root/luzhou-plugin-backups/$plugin.XXXXXXXX")
    tar -czf "$backup_dir/config.tar.gz" -C / "$@" || fail '生成配置备份失败，卸载未执行。'
    tar -tzf "$backup_dir/config.tar.gz" >/dev/null || fail '无法读取配置备份，卸载未执行。'
    backup="$backup_dir/config.tar.gz"
fi

# The package's pre-removal script handles stopping and removing its own service.
set --
for name in $packages; do
    if apk info --exists "$name" >/dev/null; then set -- "$@" "$name"; fi
done
apk_remove "$@" >&2 || fail "APK 卸载失败。配置备份 $backup"
trap - EXIT
for name do
    if apk info --exists "$name" >/dev/null; then fail "仍存在软件包 $name。配置备份 $backup"; fi
done
case "$plugin" in
    passwall|passwall2|openclash) firewall_section=$plugin ;;
    ssr-plus) firewall_section=shadowsocksr ;;
    *) firewall_section='' ;;
esac
if [ -n "$firewall_section" ] &&
    [ "$(uci -q get "firewall.$firewall_section.path" || :)" = "/var/etc/$firewall_section.include" ] &&
    [ -z "$(uci -q changes firewall)" ]; then
    uci -q delete "firewall.$firewall_section"
    uci commit firewall
fi
if [ -x /etc/init.d/rpcd ]; then /etc/init.d/rpcd reload >&2; fi
printf 'REMOVED %s\n' "$backup"
