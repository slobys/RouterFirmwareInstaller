# Invoked through the authenticated SSH file channel. All assets are pinned by the client.
set -eu
export LC_ALL=C
umask 077

fail() { printf '%s\n' "$*" >&2; exit 1; }
firmware_value() {
    awk -F "'" -v key="$1" '$1==key"=" && NF==3 && $3=="" {value=$2; count++}
        END {if (count!=1) exit 1; print value}' /etc/openwrt_release
}

identify() {
    [ "$(id -u)" = 0 ] || fail '此安装需要软路由的 root SSH 会话。'
    [ -r /etc/openwrt_release ] && command -v apk >/dev/null &&
        command -v uci >/dev/null || fail '当前仅支持清单列出的 OpenWrt 系 APK 固件。'
    firmware=$(firmware_value DISTRIB_ID) || fail '无法识别固件。'
    release=$(firmware_value DISTRIB_RELEASE) || fail '无法读取固件版本。'
    revision=$(firmware_value DISTRIB_REVISION) || fail '无法读取固件构建。'
    target=$(firmware_value DISTRIB_TARGET) || fail '无法读取固件目标。'
    arch=$(firmware_value DISTRIB_ARCH) || fail '无法读取软件包架构。'
    taints=$(firmware_value DISTRIB_TAINTS) || fail '无法确认固件构建标记。'
    # --print-arch reports the binary's default, which can differ from the database architecture.
    if [ -r /etc/apk/arch ]; then
        grep -Fxq -- "$arch" /etc/apk/arch || fail 'APK 配置中的包架构与固件不一致。'
    else
        [ "$(apk --print-arch)" = "$arch" ] || fail 'APK 与固件的包架构不一致。'
    fi
    kernel=$(uname -r)
    kernel_package=$(apk list --installed kernel | awk -v arch="$arch" '$1 ~ /^kernel-[0-9]/ {version=substr($1,8); actual=$2; count++}
        END {if (count!=1 || actual!=arch) exit 1; print version}') || fail '无法确认已安装内核的包架构和 ABI。'
    identity=$(printf '%s\n' "$firmware" "$release" "$revision" "$target" "$arch" apk "$kernel" "$kernel_package" | sha256sum)
    identity=${identity%% *}
}

