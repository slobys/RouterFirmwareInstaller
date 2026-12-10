# Windows PowerShell STA. For SSH coverage, start flash-ssh-loopback.py in a fresh fixture directory.
param(
    [string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'),
    [string]$SshFixture
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

function Pump {
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(25)
    $timer.add_Tick({ param($sender, $eventArgs) $sender.Stop(); $frame.Continue = $false })
    $timer.Start()
    [Windows.Threading.Dispatcher]::PushFrame($frame)
}

function Wait-For([scriptblock]$condition, [string]$description, [int]$timeout = 12) {
    $deadline = [DateTime]::UtcNow.AddSeconds($timeout)
    while (!(& $condition)) {
        if ([DateTime]::UtcNow -gt $deadline) { throw $description }
        Pump
    }
}

function Click($button) {
    $button.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
}

function Connect-Terminal {
    $script:connection = $null
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.add_Tick({ param($sender, $eventArgs) $sender.Stop(); $script:connection = $terminal.ConnectAsync() })
    $timer.Start()
    Wait-For { $script:connection -and ($terminal.Connected -or $script:connection.IsCompleted -or
        $terminal.View.FindName('Prompt').IsVisible) } 'SSH connection timed out'
    if (!$terminal.Connected -or $terminal.View.FindName('Prompt').Visibility -eq 'Visible') {
        if ($script:connection.IsCompleted) { $null = $script:connection.GetAwaiter().GetResult() }
        throw "Expected SSH to connect with its saved password without a prompt. $($terminal.View.FindName('Output').Text)"
    }
}

function Read-Profile($hostName) {
    $store = [Activator]::CreateInstance($storeType, $settingsPath)
    $store.Data.Devices | Where-Object Host -eq $hostName
}

function Assert-Password($profile) {
    if (!$profile.Remember -or !$profile.PasswordCipher) { throw 'Expected a saved encrypted password' }
    $secret = $profile.ReadPassword()
    if ($null -eq $secret) { throw 'Windows could not decrypt the stored password' }
    try {
        if ($secretReader.Invoke($null, @($secret)) -cne $testPassword) { throw 'Saved firmware password differs' }
    }
    finally { $secret.Dispose() }
}

function Complete-Write($address) {
    $window.FindName('FirstBootAddress').Text = $address
    $window.FindName('FirstBootPassword').Password = $testPassword
    $window.FindName('FirstBootConfirmation').Password = $testPassword
    $parsed = [object[]]@($null, $null)
    if (!$installerType.GetMethod('TryReadFirstBoot', $flags).Invoke($installer, $parsed) -or !$parsed[0]) {
        throw 'Expected actual first-boot settings from the firmware page'
    }
    $installerType.GetMethod('ShowWriteComplete', $flags).Invoke($installer, @($disk, $parsed[0]))
}

function Open-WrittenDevice([bool]$save) {
    $script:dialogError = $null
    $timer = [Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(40)
    $timer.add_Tick({
        param($sender, $eventArgs)
        $sender.Stop()
        $dialog = $window.OwnedWindows | Where-Object IsVisible | Select-Object -First 1
        if (!$dialog) { $script:dialogError = 'Expected the add-device dialog'; return }
        try {
            $password = $dialog.Content.Children | Where-Object { $_ -is [Windows.Controls.PasswordBox] }
            $fields = @($dialog.Content.Children | Where-Object { $_ -is [Windows.Controls.TextBox] })
            if ($password.Password -cne $testPassword -or $fields[1].Text -or $fields[2].Text -ne 'root') {
                throw 'Password-only flash should prefill the password and root, with the host still editable'
            }
            if (!$save) { $dialog.Close(); return }
            $fields[1].Text = $testHost
            $fields[3].Text = $testPort
            $button = $dialog.Content.Children | Where-Object { $_ -is [Windows.Controls.StackPanel] } |
                ForEach-Object Children | Where-Object { $_ -is [Windows.Controls.Button] -and $_.IsDefault }
            Click $button
        }
        catch { $script:dialogError = $_; $dialog.Close() }
    })
    $timer.Start()
    try { Click ($window.FindName('ConnectWrittenRouter')) }
    finally { $timer.Stop() }
    if ($script:dialogError) { throw $script:dialogError }
}

$app = [Windows.Application]::new()
$app.ShutdownMode = 'OnExplicitShutdown'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Binary).Path)
$flags = [Reflection.BindingFlags]'Public, NonPublic, Instance'
$catalog = $assembly.GetType('RouterFirmwareInstaller.FirmwareCatalog', $true).GetMethod('Load').Invoke($null, $null)
$files = [Activator]::CreateInstance($assembly.GetType('RouterFirmwareInstaller.FirmwareFiles', $true))
$disk = [Activator]::CreateInstance($assembly.GetType('RouterFirmwareInstaller.MediaDisk', $true))
$disk.Name = 'Simulated media'
$disk.Size = 64000000000L
$storeType = $assembly.GetType('RouterFirmwareInstaller.SshWorkspaceStore', $true)
$secretReader = $assembly.GetType('RouterFirmwareInstaller.SshSecret', $true).GetMethod('Read')
$settingsPath = Join-Path ([IO.Path]::GetTempPath()) ('rfi-flash-ssh-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($settingsPath)
$testPassword = 'Local-fixture-SSH!42'
$testHost = '127.0.0.1'
$testPort = if ($SshFixture) { [int](Get-Content -LiteralPath (Join-Path $SshFixture 'port')) } else { 2222 }
$window = $null
$terminal = $null
try {
    $installerType = $assembly.GetType('RouterFirmwareInstaller.InstallerWindow', $true)
    $ctor = $installerType.GetConstructors($flags) | Where-Object { $_.GetParameters().Length -eq 3 }
    $installer = $ctor.Invoke(@($catalog.PSObject.BaseObject, $files.PSObject.BaseObject, $settingsPath.PSObject.BaseObject))
    $window = $installer.Window
    $window.ShowActivated = $false
    $window.ShowInTaskbar = $false
    $window.WindowStartupLocation = 'Manual'
    $window.Left = -16000
    $window.Top = -16000
    $window.Show()
    $window.FindName('OpenWrtTab').IsChecked = $true
    $devices = $window.FindName('DeviceList')
    $devices.SelectedItem = $devices.Items | Where-Object { $_.Title -like '*NanoPi R4S*' } | Select-Object -First 1
    $window.FindName('ImageList').SelectedIndex = 0

    Complete-Write ''
    Open-WrittenDevice $false
    if (Test-Path (Join-Path $settingsPath 'workspace.json')) { throw 'Cancel should not save a device' }
    Open-WrittenDevice $true
    Assert-Password (Read-Profile $testHost)
    if ((Get-Content -LiteralPath (Join-Path $settingsPath 'workspace.json') -Raw).Contains($testPassword)) {
        throw 'Workspace leaked plaintext firmware password'
    }
    Complete-Write ''
    Open-WrittenDevice $true
    $knownDevice = @(Read-Profile $testHost)
    if ($knownDevice.Count -ne 1) { throw 'Saving the same flashed device must update its existing record' }
    Assert-Password $knownDevice[0]
    Complete-Write '192.0.2.42/24'
    Assert-Password (Read-Profile '192.0.2.42')
    Write-Output 'Password-only handoff, cancel/retry, saved device reuse and explicit address sync passed.'

    if ($SshFixture) {
        $legacy = Join-Path $settingsPath 'router_known_hosts'
        Set-Content -LiteralPath $legacy -Value 'stale legacy entry' -Encoding ascii
        $view = $window.FindName('SshWorkspace').Content
        $list = $view.FindName('Devices')
        $list.SelectedItem = $list.Items | Where-Object Address -eq $testHost | Select-Object -First 1
        $terminal = $list.SelectedItem.Terminal
        foreach ($name in @('drop-next-connection', 'slow-monitor', 'delay-keepalive')) {
            $null = New-Item -ItemType File -Path (Join-Path $SshFixture $name)
        }
        Connect-Terminal
        $directory = $terminal.View.FindName('WorkingDirectory')
        Wait-For { $directory.Text -eq '/fixture' } 'The 9.5-second system sample did not populate the current directory' 19
        $null = New-Item -ItemType File -Path (Join-Path $SshFixture 'fail-monitor')
        Wait-For { [string]$directory.ToolTip -like '*Fixture sample unavailable*' } 'Missing diagnostic for the failed system sample' 18
        if ($directory.Text -ne '/fixture') { throw 'A failed sample cleared the last known working directory' }
        $workspace = $installerType.GetField('ssh', $flags).GetValue($installer)
        $monitor = $workspace.GetType().GetField('systemMonitor', $flags).GetValue($workspace)
        $monitor.GetType().GetField('timer', $flags).GetValue($monitor).Stop()

        $null = New-Item -ItemType File -Path (Join-Path $SshFixture 'drop-next-connection')
        $listing = $terminal.Files().ListAsync('/fixture', [Threading.CancellationToken]::None)
        Wait-For { $listing.IsCompleted } 'The file list did not finish after its first connection was dropped'
        $page = $listing.GetAwaiter().GetResult()
        if ($page.Path -ne '/fixture' -or $page.Entries[0].Name -ne 'example.txt') { throw 'Unexpected file list' }

        Wait-For { Test-Path -LiteralPath (Join-Path $SshFixture 'keepalive-end') } 'The delayed keepalive response was not seen' 24
        if (!$terminal.Connected) { throw 'The terminal dropped while a keepalive response was delayed' }
        Remove-Item -LiteralPath (Join-Path $SshFixture 'delay-keepalive')
        Write-Output 'Pre-login retry, delayed monitor, retained directory, file retry and delayed keepalive passed.'
        $maintenance = $terminal.Files().GetType().GetMethod('RunMaintenanceAsync', $flags)
        $cancel = [Threading.CancellationToken]::None
        $remote = $maintenance.Invoke($terminal.Files(), @('true', $cancel, [string[]]@()))
        Wait-For { $remote.IsCompleted } 'Attached file channel did not return'
        if ($remote.GetAwaiter().GetResult().Trim() -ne 'FILE_OK') { throw 'Attached file channel did not authenticate' }

        $rotation = Join-Path $SshFixture 'rotate'
        $null = New-Item -ItemType File -Path $rotation
        $changedRemote = $maintenance.Invoke($terminal.Files(), @('true', $cancel, [string[]]@()))
        Wait-For { $changedRemote.IsCompleted } 'Changed-key file channel did not return'
        if (!$changedRemote.IsFaulted -or (Select-String -LiteralPath (Join-Path $SshFixture 'auth.log') -Pattern '^1 ')) {
            throw 'Changed key should block a file channel before submitting the password'
        }
        $terminal.Disconnect()
        Wait-For { $connection.IsCompleted -and !$terminal.IsRunning } 'SSH did not disconnect'
        if (Get-ChildItem -LiteralPath $settingsPath -Filter 'session-host-keys-*') { throw 'Session key survived disconnect' }

        Connect-Terminal
        $terminal.Disconnect()
        Wait-For { $connection.IsCompleted -and !$terminal.IsRunning } 'Rotated SSH session did not disconnect'
        if ((Get-Content -LiteralPath $legacy) -ne 'stale legacy entry' -or
            (Get-ChildItem -LiteralPath $settingsPath -Filter 'session-host-keys-*')) { throw 'SSH host-key state was persisted' }
        Write-Output 'Loopback password authentication, attached file channel, active key change and clean reconnect passed.'
    }
}
finally {
    if ($terminal -and $terminal.IsRunning) { $terminal.Disconnect() }
    if ($window) { $window.Close() }
    $files.Dispose()
    $app.Shutdown()
}
