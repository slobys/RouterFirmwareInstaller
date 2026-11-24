# 软路由固件安装器

面向首次安装的 Windows 客户端。按目标设备筛选 OpenWrt、iStoreOS 或 ImmortalWrt 官方镜像，下载并校验，再在客户端内制作 TF 卡或 U 盘。

## Windows 客户端

在 Windows 10/11 x64 双击 `dist/RouterFirmwareInstaller.exe`。客户端使用 Windows 自带的 .NET Framework 和磁盘接口，EXE 内置镜像目录。

1. 在设备目录切换固件来源，滚动浏览完整目录，或按 `Ctrl+F` 搜型号、平台，回车选择首个结果。比如 R4S 4GB 选对应来源的 NanoPi R4S，R4S 1GB 首次刷机要选 `NanoPi R4S 1GB`。x86 需按目标机器选择 UEFI 或传统 BIOS。目录支持「树莓派」「友善电子」「小米」等常用搜索名称。
2. 如果同一型号提供 SquashFS 和 ext4，镜像列表会说明用途。NanoPi 等板卡首次安装可优先选 SquashFS。x86 常用 ext4，便于扩容，需要保留恢复默认设置的方式时可选 SquashFS。选镜像后点 **下载并校验**。已有文件时，可拖入镜像区或点 **选择本地文件**。准备期间可以取消。
3. SHA-256 校验通过后，在右下角选 U 盘或读卡器里的 TF 卡。刚插入时可点 **刷新**。核对名称、磁盘编号和容量，勾选同意清空所选介质，再点 **开始写入**。
4. 通过 Windows 管理员授权后，在客户端查看写入和读回校验的进度。看到 **写入完成** 后，点 **安全弹出**。等客户端显示可以拔出介质，再按该型号的官方说明开机。R4S 断电插入 TF 卡后再上电，x86 用对应的方式从 U 盘启动。

### 首次启动设置

选择支持的镜像后，在写盘前展开 **首次启动设置**。内网管理地址支持 `192.168.8.1/24`，只填地址时使用 `/24`。新后台密码需输入两次。地址和密码可以各自留空。设置地址时，客户端把 LAN 设为静态地址，DHCP 地址池会避开管理地址、网段地址和广播地址。DHCP 服务的启用状态沿用固件默认值。

| 固件版本 | x86-64 | NanoPi |
| --- | --- | --- |
| iStoreOS `25.12.6-2026110611` | UEFI / BIOS、SquashFS | R4S 4GB、R5S、R6S |
| OpenWrt `25.12.6` | UEFI / BIOS、SquashFS / ext4 | R4S 4GB、R5S、R6S，SquashFS / ext4 |
| ImmortalWrt `25.12.2` | UEFI / BIOS、SquashFS / ext4 | R4S 4GB、R5S、R6S，SquashFS / ext4 |

客户端按官方镜像名称和 SHA-256 匹配预设，在本机制作临时写盘副本，密码以带随机盐的 Linux SHA-512 crypt 哈希保存。iStoreOS 使用独立的配置分区，OpenWrt 和 ImmortalWrt 使用原生启动配置归档。写完后从该介质首次启动，并通过 LAN 口访问预设的管理地址。如果 x86 还需要把系统从临时 U 盘迁移到内置盘，迁移工具决定是否保留这份设置。 [iStoreOS 配置分区实现](https://github.com/istoreos/istoreos/blob/istoreos-25.12/package/base-files/files/usr/sbin/mount_root) · [OpenWrt x86 启动配置导入](https://github.com/openwrt/openwrt/blob/v25.12.6/target/linux/x86/base-files/lib/preinit/79_move_config) · [ImmortalWrt Rockchip 启动配置导入](https://github.com/immortalwrt/immortalwrt/blob/v25.12.2/target/linux/rockchip/armv8/base-files/lib/preinit/79_move_config)

更新支持版本时，先更新固件目录并准备官方 `.img.gz` 缓存，再在 Linux 开发环境用 `python3 desktop/assets/generate_presets.py <缓存目录>` 逐个校验和生成预设资源。这个开发步骤使用 e2fsprogs、squashfs-tools 和 mtools。Windows EXE 内置生成的资源。

首次启动预设已对表中的 25 个官方镜像变体验证镜像生成、配置文件读回和配置区域外的逐字节一致性。真机写入和首次启动待实测。

直接制作支持目录中已确认的 `.img` 和 `.img.gz` 启动镜像。介质列表仅显示 Windows 识别为 USB 或 SD、逻辑扇区为 512 字节的可写磁盘，并排除系统盘和启动盘。其它型号也可搜索，并能打开官方安装资料。eMMC、专用引导器或厂商恢复流程由机型的官方说明指导。

重新生成 Windows EXE：

```powershell
.\build-windows.ps1
```

该 EXE 使用构建时的目录快照，更新目录后需要重新构建。

应用标志以折线和分叉组成 `R`，呼应软路由的网络路径。`desktop/assets/router-firmware-logo.png` 是透明底 512 px 标志，`router-firmware.ico` 包含 16 至 256 px 的 Windows 图标尺寸。构建会把图标写进 EXE，并在客户端标题区使用同一标志。

## 本地网页面板

需要 Python 3.10 或以上。在项目目录运行：

```powershell
python run_panel.py
```

脚本会打开 `http://127.0.0.1:8765/`。用 `Ctrl+C` 结束服务。端口冲突时可加 `--port 8766`。目录快照已包含在项目中，查询设备和验证本地文件可离线使用，下载镜像需要联网。

## 按型号选镜像

1. 选择 **OpenWrt**、**iStoreOS** 或 **ImmortalWrt**，翻页浏览全部型号，或输入完整型号或简称，例如 `H68K`、`SEED AC2`、`GL-MT3000`、`R4S 1GB`。如果其他固件目录也有匹配，面板会提供切换入口。Intel N100、N150、N305、J4125、N5105、N6005 可先查找通用 `x86/64`。
2. 根据目标机器或虚拟机选 UEFI / 传统 BIOS。板卡要核对硬件版本、存储介质和分区布局。
3. 有发布方 SHA-256 的镜像可在面板下载和校验，摘要在本机浏览器内计算。显示 **官网查看** 的型号可打开官方页面查版本、下载和安装步骤。
4. 按设备官方文档进行首次安装。磁盘、SD 卡和 eMMC 的写入方式由设备决定。有些设备只有设备专用的刷机流程，面板会指向设备资料。

## 识别现有系统

1. 打开 **识别现有系统**。在目标路由器的 SSH 终端运行面板复制的只读探测命令，再粘贴输出。也可粘贴 `ubus call system board` 的 JSON，补填缺失的选项。
2. 面板按 `target/subtarget` 和精确板型 ID 匹配，同系统来源才进入升级流程。探测命令还读取 `uname -m`、软件包 ABI 和可识别的根文件系统。x86 会尝试识别当前启动方式。
3. 备份配置并把下载、校验过的镜像交给设备原生升级入口。也可在设备上用 `sysupgrade -T /tmp/固件文件名` 预检查。兼容性检查失败时应停在预检查阶段。

跨固件、布局迁移、恢复分区、启动器修改和实际磁盘写入需遵循设备的相应流程。该网页入口负责选型和预检，已运行系统的升级交给设备原生后台。跨大版本升级时，是否保留配置应查阅发行说明。

## 常见设备与自动化边界

| 平台 | 代表设备 | 面板依据 | 还需确认 |
| --- | --- | --- | --- |
| x86-64 | N100、N150、N305、J4125、多网口工控机、x86 虚拟机 | `x86/64`、UEFI / BIOS、根文件系统 | 网卡驱动、虚拟磁盘类型、目标磁盘 |
| x86 32 位 | 旧 PC、部分早期 Atom | `x86/generic`、`x86/legacy`、`x86/geode` 的目录配置 | CPU 指令能力和实际启动方式 |
| Rockchip ARM64 | NanoPi R2S、R4S、R4SE、R5S、R6S | `rockchip/armv8` 和具体板型 | 4GB / Enterprise 等变体，SD、eMMC 或 NVMe 的设备流程 |
| Broadcom ARM | Raspberry Pi 3、4、5 | `bcm27xx` 的子平台与板型 | 位数、具体 Pi 或计算模块型号、启动介质 |
| MediaTek / Qualcomm ARM | OpenWrt One、GL-MT3000、AX3000T、部分 IPQ 系列设备 | `mediatek/filogic`、`qualcommax` 等和具体板型 | 闪存布局、硬件修订、首次安装入口 |
| MIPS / MIPSel | 部分旧款 TP-Link、MT7621 路由器 | `ath79`、`ramips` 等、包 ABI 与设备 ID | 硬件修订、闪存容量、厂商恢复方式 |
| ARM 通用虚拟机、RISC-V、LoongArch、PowerPC | ARM QEMU 和其它平台 | 官方索引提供的平台、设备和镜像类型 | 启动环境和设备专用流程 |

例如，OpenWrt 25.12.6 将 NanoPi R4S 4GB 和 R4S Enterprise 列成不同镜像配置。AX3000T 的原厂分区布局和 OpenWrt U-Boot 布局也对应不同板型 ID。依据实际设备数据筛选能减少查表和选错文件的成本。首次安装仍需按设备说明操作，已运行 OpenWrt 或 iStoreOS 的设备则更适合复用原生升级检查。

- [OpenWrt 官方发布目录](https://downloads.openwrt.org/releases/25.12.6/targets/)
- [OpenWrt x86 安装说明](https://openwrt.org/docs/guide-user/installation/openwrt_x86)
- [NanoPi R4S 设备资料](https://openwrt.org/toh/friendlyarm/nanopi_r4s_v1)
- [iStoreOS 官方设备和固件下载](https://site.istoreos.com/firmware/)
- [ImmortalWrt 官方发布目录](https://downloads.immortalwrt.org/releases/25.12.2/targets/)
- [ImmortalWrt 官方固件选择器](https://firmware-selector.immortalwrt.org/)

## 更新目录与验证

```powershell
python update_catalog.py
```

OpenWrt 从官网首页读取稳定版，ImmortalWrt 使用官方固件选择器标记的稳定版，两者都对照正式发布目录的 `target/subtarget` 和 `profiles.json`。可运行 `python update_catalog.py --only immortalwrt` 单独更新 ImmortalWrt。iStoreOS 同步官网固件索引和型号详情，再合并 KoolCenter 发布目录。目录搜索使用官方名称、型号别名和变体。面板按具体板型 ID 和平台匹配，直接下载使用发布方提供了文件名与 SHA-256 的镜像。

ImmortalWrt 目录于 2026-11-24 同步，25.12.2 枚举 94 个目标，其中 89 个提供 `profiles.json`，共 1,928 个配置。缺少设备索引的 5 个目标保留在目录元数据中。OpenWrt 和 iStoreOS 沿用 2026-11-23 快照，分别包含 1,941 个和 43 个可搜索配置。iStoreOS R4S 1GB 的基础固件独立显示。

- [iStoreOS 官方安装支持列表](https://doc.istoreos.com/zh/guide/istoreos/install.html)
- [R4S 1GB 官方安装说明](https://site.istoreos.com/firmware/r4s/)

本地验证了 x86 UEFI / BIOS 筛选、R4S / R4SE 和 AX3000T 布局匹配、跨固件阻止进入升级流程、实际 OpenWrt 镜像的 SHA-256 校验、错文件拦截，以及 390 px 宽的面板布局。iStoreOS R4S 镜像链接已确认可访问。固件启动和真机刷写尚未验证。

Windows 版验证了 R4S 1GB 匹配、x86 启动方式筛选、已有文件校验和错误文件拦截。用客户端实际下载并校验了 iStoreOS R4S 和 OpenWrt x86 UEFI 镜像。实体介质写入及设备启动待实测。

v0.5.0 在 Windows 标准账户下验证了介质枚举和客户端确认流程。使用三个固件来源的官方镜像及一个首次启动预设，验证了测试文件写入、进度和读回校验，并覆盖了介质变更、镜像损坏和容量不足的失败路径。

v0.4.4 用 Windows 成品下载并校验了 ImmortalWrt NanoPi R4S 和 x86-64 官方镜像，测试了板型区分、UEFI / BIOS 筛选和切换固件来源时清除写盘确认。ImmortalWrt 的 10 个首次启动预设都已生成并读回配置。网页端在 390 px 视口验证了第三个来源、跨目录搜索链接和已安装系统的来源校验。

v0.4.5 验证了 125% 和 150% 的 Windows 界面渲染、完整目录和超过 100 条的搜索结果，以及网页目录分页。OpenWrt x86 虚拟机启动后应用了预设的内网地址。
