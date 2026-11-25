<p align="center">
  <img src="desktop/assets/router-firmware-logo.png" width="96" height="96" alt="软路由固件安装器的 R 形标志">
</p>

# 软路由固件安装器

为软路由制作启动 U 盘或 TF 卡。按型号查找 OpenWrt、iStoreOS 和 ImmortalWrt 的官方固件，在同一个窗口下载、校验、写入和安全弹出。

## 下载

适用于 Windows 10 / 11 x64。下载后双击 `RouterFirmwareInstaller.exe` 即可打开。

[下载 Windows 版](https://github.com/slobys/RouterFirmwareInstaller/releases/latest/download/RouterFirmwareInstaller.exe) · [发布说明与校验文件](https://github.com/slobys/RouterFirmwareInstaller/releases/latest)

Windows 版 EXE 暂未签名。Windows 可能显示 SmartScreen 提示，部分电脑的安全策略可能阻止运行。可用发布页里的 `SHA256SUMS.txt` 核对下载文件。 [Microsoft SmartScreen 说明](https://learn.microsoft.com/zh-cn/windows/apps/package-and-deploy/smartscreen-reputation)

## 第一次怎么用

1. **选设备和镜像。** 选择固件来源，再搜索具体型号。x86 还要确认 UEFI 或传统 BIOS。镜像列表会解释 SquashFS 和 ext4 的用途。
2. **下载并校验。** 已有镜像时，可选择本地文件。支持的镜像还可以预设内网管理地址、后台密码和宽带拨号。
3. **写入介质。** 插入 U 盘或 TF 卡，按名称和容量核对目标盘。确认后点 **开始写入**，再完成 Windows 管理员授权。**写入会清空所选介质。**
4. **弹出并启动。** 看到 **写入完成** 后点 **安全弹出**。等界面提示可以拔出，再按该机型的安装说明启动。

目录里能搜到的机型不一定支持客户端直接写入。界面只提供官方安装说明时，请按该机型的流程操作。首次启动设置支持部分 x86-64 和 NanoPi R4S 4GB、R5S、R6S 镜像，以客户端显示为准。

软路由负责宽带拨号时，在 **首次启动设置** 中勾选 **首次启动时自动宽带拨号（PPPoE）**，填入运营商提供的账号和密码。启动前把桥接光猫接到 WAN 口。x86 没有默认 WAN 时，只会选用唯一未分配的有线网口。光猫已负责拨号时，保持该选项关闭。拨号凭据会写入介质，请妥善保管。

<details>
<summary>从源码构建或运行网页面板</summary>

在 Windows PowerShell 运行构建脚本，生成 `dist/RouterFirmwareInstaller.exe`。

```powershell
.\build-windows.ps1
```

在 Python 3.10 或以上版本运行本地网页面板，可选固件和识别已安装的系统。

```powershell
python run_panel.py
```

</details>
