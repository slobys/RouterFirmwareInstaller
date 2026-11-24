#!/bin/sh
# Run on the router. Print the fields used by the local firmware panel.
LC_ALL=C
export LC_ALL

board_info=$(ubus call system board 2>/dev/null)
if [ -z "$board_info" ] || ! command -v jsonfilter >/dev/null 2>&1; then
    printf '%s\n' '无法读取 OpenWrt 板型，请在面板中手动选型号。' >&2
    exit 1
fi

board_field() {
    jsonfilter -s "$board_info" -e "$1" 2>/dev/null
}

printf 'machine=%s\n' "$(uname -m)"
printf 'target=%s\n' "$(board_field '@.release.target')"
printf 'board=%s\n' "$(board_field '@.board_name')"
printf 'model=%s\n' "$(board_field '@.model')"
printf 'distro=%s\n' "$(board_field '@.release.distribution')"
printf 'version=%s\n' "$(board_field '@.release.version')"
printf 'revision=%s\n' "$(board_field '@.release.revision')"
sed -n "s/^DISTRIB_ARCH=['\"]\{0,1\}\([A-Za-z0-9_.+-]*\)['\"]\{0,1\}$/abi=\1/p" /etc/openwrt_release 2>/dev/null

case "$(board_field '@.release.target')" in
    x86/*)
        if [ -d /sys/firmware/efi ]; then
            printf 'boot=uefi\n'
        elif [ -d /sys/firmware ]; then
            printf 'boot=bios\n'
        fi
        ;;
esac

awk '($2 == "/rom" || $2 == "/") && $3 == "squashfs" { print "filesystem=squashfs"; found=1; exit }
     $2 == "/" && $3 == "ext4" { ext4=1 }
     END { if (!found && ext4) print "filesystem=ext4" }' /proc/mounts
