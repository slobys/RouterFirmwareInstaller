# Windows PowerShell STA against a disposable, WAN-blocked OpenWrt VM.
param(
    [Parameter(Mandatory)][int]$SshPort,
    [Parameter(Mandatory)][string]$Identity,
    [Parameter(Mandatory)][string]$KnownHosts,
    [Parameter(Mandatory)][string]$FixtureDirectory,
    [ValidateSet('NaiLink','PassWall2','PassWall','OpenClash','ShadowSocksR Plus+')][string]$Plugin = 'NaiLink',
    [string]$RouterAddress = '127.0.0.1',
    [switch]$ProbeOnly,
    [switch]$RemoveAfterInstall,
    [switch]$RemoveOnly,
    [string]$Binary
)

$ErrorActionPreference = 'Stop'
if (!$Binary) { $Binary = Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe' }
if (!$ProbeOnly -and $RouterAddress -ne '127.0.0.1') { throw 'Installation tests require a local disposable fixture.' }
$packageName = @{ NaiLink = 'luci-app-daed-router'; PassWall2 = 'luci-app-passwall2'; PassWall = 'luci-app-passwall';
    OpenClash = 'luci-app-openclash'; 'ShadowSocksR Plus+' = 'luci-app-ssr-plus' }[$Plugin]
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

function Click($button) {
    $button.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
}

function Assert($value, [string]$message) {
    if (!$value) { throw $message }
}

function Pump {
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(40)
    $timer.add_Tick({ $timer.Stop(); $frame.Continue = $false })
    $timer.Start()
    [Windows.Threading.Dispatcher]::PushFrame($frame)
}

function Remote([string]$command) {
    $known = (Resolve-Path -LiteralPath $KnownHosts).Path
    $key = (Resolve-Path -LiteralPath $Identity).Path
    $result = & ssh.exe -F none -o BatchMode=yes -o StrictHostKeyChecking=yes -o GlobalKnownHostsFile=none -o "UserKnownHostsFile=$known" -i $key -p $SshPort root@127.0.0.1 $command
    if ($LASTEXITCODE -ne 0) { throw "Fixture SSH command failed with $LASTEXITCODE" }
    $result
}

$null = [IO.Directory]::CreateDirectory($FixtureDirectory)
$root = (Resolve-Path -LiteralPath $FixtureDirectory).Path
$key = (Resolve-Path -LiteralPath $Identity).Path
$device = @{ Id = [Guid]::NewGuid().ToString('N'); Name = '测试软路由'; Host = $RouterAddress; Port = $SshPort; User = 'root'; Identity = $key }
$state = @{ Devices = @($device); Folders = @() }
[IO.File]::WriteAllText((Join-Path $root 'workspace.json'), ($state | ConvertTo-Json -Depth 6))

if (!$ProbeOnly) {
    Remote '! ip route show | grep -q "^default" && ! ip -6 route show | grep -q "^default" && ! ping -c 1 -W 1 1.1.1.1 && echo STOCK_WAN_OFF'
    if ($RemoveOnly) {
        Remote "apk info --exists $packageName"
    } elseif ($Plugin -ne 'NaiLink') {
        Remote "! apk info --exists $packageName"
        $settingsBefore = Remote 'sha256sum /etc/config/dhcp /etc/config/uhttpd'
    } else {
        Remote '! apk info --exists daed-router && ! apk info --exists kmod-sched-bpf && test ! -e /usr/lib/debug/boot/vmlinux-6.12.112'
    }
}

$app = [Windows.Application]::new()
$app.ShutdownMode = 'OnExplicitShutdown'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Binary).Path)
$flags = [Reflection.BindingFlags]'Public, NonPublic, Instance, Static'
$catalog = $assembly.GetType('RouterFirmwareInstaller.FirmwareCatalog', $true).GetMethod('Load').Invoke($null, $null)
$files = [Activator]::CreateInstance($assembly.GetType('RouterFirmwareInstaller.FirmwareFiles', $true))
$ctor = $assembly.GetType('RouterFirmwareInstaller.InstallerWindow', $true).GetConstructors($flags) |
    Where-Object { $_.GetParameters().Length -eq 3 }
$installer = $ctor.Invoke(@($catalog.PSObject.BaseObject, $files.PSObject.BaseObject, $root.PSObject.BaseObject))
$window = $installer.Window
$timer = $null
try {
    $window.ShowActivated = $false
    $window.ShowInTaskbar = $false
    $window.WindowStartupLocation = 'Manual'
    $window.Left = -16000
    $window.Top = -16000
    $window.Show()
    Click ($window.FindName('SshButton'))
    Pump
    $workspaceView = $window.FindName('SshWorkspace').Content
    $plugins = $workspaceView.FindName('Plugins')
    Assert (!$plugins.IsEnabled) 'Plugin center must require a connected device'
    $terminal = $workspaceView.FindName('Devices').SelectedItem.Terminal
    $connectTimer = [Windows.Threading.DispatcherTimer]::new()
    $connectTimer.add_Tick({ $connectTimer.Stop(); $script:connection = $terminal.ConnectAsync() })
    $connectTimer.Start()
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while (!$plugins.IsEnabled -and [DateTime]::UtcNow -lt $deadline) { Pump }
    $terminalOutput = $workspaceView.FindName('Pane').Content.FindName('Output').Text
    Assert $plugins.IsEnabled "SSH connection did not enable the real plugin entry. $terminalOutput"

    $script:started = $false
    $script:completed = $false
    $script:removing = $false
    $script:backupPath = $null
    $script:failed = $null
    $script:lastStatus = ''
    $deadline = [DateTime]::UtcNow.AddMinutes(8)
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(150)
    $timer.add_Tick({
        $dialog = $window.OwnedWindows | Where-Object { $_.Title -eq '插件中心' -and $_.IsLoaded } | Select-Object -First 1
        if (!$dialog) { return }
        try {
            $confirmation = $dialog.OwnedWindows | Where-Object { $_.IsVisible -and $_.Title -eq "卸载 $Plugin" } | Select-Object -First 1
            if ($confirmation) {
                $confirm = ($confirmation.Content.Children | Where-Object { $_ -is [Windows.Controls.StackPanel] }).Children |
                    Where-Object Content -eq '卸载插件'
                Click $confirm
                return
            }
            $body = $dialog.Content
            $selector = $body.Children | Where-Object { $_ -is [Windows.Controls.ComboBox] }
            if ($selector.SelectedItem.Name -ne $Plugin) {
                if ($selector.IsEnabled) { $selector.SelectedItem = $selector.Items | Where-Object Name -eq $Plugin }
                return
            }
            $status = ($body.Children | Where-Object { $_ -is [Windows.Controls.ScrollViewer] }).Content
            $actions = ($body.Children | Where-Object { $_ -is [Windows.Controls.WrapPanel] }).Children
            $install = $actions | Where-Object { $_.Content -eq '开始安装' }
            $open = $actions | Where-Object { $_.Content -eq '打开 LuCI' }
            $remove = $actions | Where-Object { $_.Content -eq '卸载' }
            if ($status.Text -ne $script:lastStatus) {
                $script:lastStatus = $status.Text
                [Console]::WriteLine($status.Text)
            }
            if ($script:removing) {
                if ($status.Text -match '已卸载。\s*配置备份位于 (/root/luzhou-plugin-backups/[a-z0-9.-]+/config\.tar\.gz)') {
                    $script:backupPath = $Matches[1]
                    $script:completed = $true
                    $timer.Stop()
                    $dialog.Close()
                } elseif ($remove.IsEnabled -and $status.GetValue([Windows.Controls.TextBlock]::ForegroundProperty) -eq $dialog.Resources['Error'] -or
                    [DateTime]::UtcNow -gt $deadline) {
                    throw "Uninstall did not finish. $($status.Text)"
                }
                return
            }
            if (!$script:started -and $install.IsEnabled) {
                if ($ProbeOnly) {
                    $script:completed = $true
                    $timer.Stop()
                    $dialog.Close()
                    return
                }
                $script:started = $true
                Click $install
            } elseif ($open.IsVisible -and $open.IsEnabled) {
                Assert ($RemoveOnly -or ($script:started -and $status.Text -like "$Plugin 已安装*")) 'The installation should finish through the real button'
                if ($RemoveAfterInstall -or $RemoveOnly) {
                    $script:removing = $true
                    $script:removeAction = $remove
                    $null = $dialog.Dispatcher.BeginInvoke([Action]{ Click $script:removeAction })
                    return
                }
                $script:completed = $true
                $timer.Stop()
                $dialog.Close()
            } elseif (($script:started -and $install.IsEnabled) -or
                ([DateTime]::UtcNow -gt $deadline) -or (!$script:started -and $status.Text -match '失败|暂无匹配')) {
                throw "Installer did not finish. $($status.Text)"
            }
        }
        catch {
            $script:failed = $_
            $timer.Stop()
            $dialog.Close()
        }
    })
    $timer.Start()
    Click $plugins
    if ($script:failed) { throw $script:failed }
    Assert $script:completed 'Plugin dialog failed to reach the expected state'
    if ($ProbeOnly) { return }

    Remote '! ip route show | grep -q "^default" && ! ip -6 route show | grep -q "^default"'
    if ($RemoveAfterInstall -or $RemoveOnly) {
        Remote "! apk info --exists $packageName && test -s '$script:backupPath' && tar -tzf '$script:backupPath' && echo REMOVED_WAN_OFF"
    } elseif ($Plugin -eq 'PassWall2') {
        Remote 'apk info --exists luci-app-passwall2=26.12.1-r1 luci-i18n-passwall2-zh-cn xray-core dnsmasq-full kmod-nft-tproxy kmod-nft-socket && test "$(uci -q get passwall2.@global[0].enabled)" = 0 && ! /etc/init.d/passwall2 enabled && ! pidof xray && /etc/init.d/dnsmasq running && /etc/init.d/dnsmasq enabled && test -z "$(find /tmp -maxdepth 1 -type d -name "luzhou-passwall2.*")" && xray version && echo INSTALLED_WAN_OFF'
        $settingsAfter = Remote 'sha256sum /etc/config/dhcp /etc/config/uhttpd'
        Assert (!(Compare-Object $settingsBefore $settingsAfter)) 'DHCP or uHTTPd configuration changed'
    } elseif ($Plugin -eq 'NaiLink') {
        Remote 'apk info --exists daed-router luci-app-daed-router kmod-sched-bpf kmod-sched-core kmod-veth v2ray-geoip v2ray-geosite && test "$(cat /usr/share/daed-router/version)" = 0.6.92-1 && test "$(uci -q get daed.main.enabled)" = 0 && ! /etc/init.d/daed enabled && ! pidof daed && test -r /usr/share/luci/menu.d/luci-app-daed-router.json && test -r /usr/lib/debug/boot/vmlinux-6.12.112 && test -z "$(find /tmp -name "luzhou-nailink.*")" && echo INSTALLED_WAN_OFF'
        Remote '/usr/bin/daed --version; /usr/libexec/daed/check --check'
    } else {
        Remote "apk info --exists $packageName && dnsmasq --version && echo INSTALLED_WAN_OFF"
    }
}
finally {
    if ($timer) { $timer.Stop() }
    $window.Close()
    $files.Dispose()
    $app.Shutdown()
}
