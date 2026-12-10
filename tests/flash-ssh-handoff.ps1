# Windows PowerShell STA. For SSH coverage, start flash-ssh-loopback.py in a fresh fixture directory.
param(
    [string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'),
    [string]$SshFixture,
    [switch]$TestTerminalPaste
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

function Test-TerminalPaste {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class TerminalPasteInput
{
    [DllImport("user32.dll")] public static extern uint GetClipboardSequenceNumber();
}
'@
    $clipboard = [Windows.DataObject]::new()
    $formats = @()
    $original = [Windows.Clipboard]::GetDataObject()
    if ($original) {
        $formats = @($original.GetFormats($false))
        foreach ($format in $formats) {
            $data = $original.GetData($format, $false)
            if ($null -eq $data) { throw "Cannot preserve clipboard format $format" }
            $clipboard.SetData($format, $data, $false)
        }
    }
    $sequence = 0
    $inputLog = Join-Path (Resolve-Path -LiteralPath $SshFixture).Path 'terminal-input.log'
    $previousContext = [Threading.SynchronizationContext]::Current
    $output = $terminal.View.FindName('Output')
    $draft = $terminal.View.FindName('Command')
    $staged = $terminal.View.FindName('TerminalPasteDraft')
    $panel = $terminal.View.FindName('TerminalPastePanel')
    $menu = $output.TextArea.ContextMenu
    function Press-TestKey($target, [Windows.Input.Key]$key) {
        $source = [Windows.PresentationSource]::FromVisual($target)
        $event = [Windows.Input.KeyEventArgs]::new([Windows.Input.Keyboard]::PrimaryDevice, $source, 0, $key)
        $event.RoutedEvent = [Windows.Input.Keyboard]::PreviewKeyDownEvent
        $target.RaiseEvent($event)
        Pump
    }
    function Type-TestText($target, [string]$value, $routedEvent) {
        $composition = [Windows.Input.TextComposition]::new([Windows.Input.InputManager]::Current, $target, $value)
        $event = [Windows.Input.TextCompositionEventArgs]::new([Windows.Input.Keyboard]::PrimaryDevice, $composition)
        $event.RoutedEvent = $routedEvent
        $target.RaiseEvent($event)
        Pump
    }
    function Paste-Menu {
        $menu.PlacementTarget = $output.TextArea
        $menu.IsOpen = $true
        Pump
        if (!$menu.Items[1].IsEnabled) { throw 'The live upper terminal paste menu is disabled' }
        try { $menu.Items[1].RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.MenuItem]::ClickEvent)) }
        finally { $menu.IsOpen = $false }
        Pump
    }
    try {
        [Threading.SynchronizationContext]::SetSynchronizationContext([Windows.Threading.DispatcherSynchronizationContext]::new($window.Dispatcher))
        Click ($window.FindName('SshButton'))
        Pump
        if (!$output.IsVisible) { throw 'The upper terminal is not visible' }
        $pasteShortcut = $output.TextArea.InputBindings | Where-Object { $_.Key -eq 'V' -and $_.Modifiers -eq 'Control' }
        if (!$pasteShortcut -or !$pasteShortcut.Command.CanExecute($null, $output.TextArea)) {
            throw 'Ctrl+V does not have an active paste binding on the upper terminal'
        }
        $draft.Text = 'existing draft must remain'

        Type-TestText $output.TextArea 'a' ([Windows.Input.TextCompositionManager]::PreviewTextInputEvent)
        Wait-For { (Test-Path -LiteralPath $inputLog) -and [IO.File]::ReadAllText($inputLog) -ceq 'a' } 'Typing in the upper terminal did not reach the shell'
        Press-TestKey $output.TextArea Enter
        Wait-For { [IO.File]::ReadAllText($inputLog) -ceq "a`n" } 'Enter did not submit the text typed in the upper terminal'

        [Windows.Clipboard]::SetText("printf menu`r`n")
        $sequence = [TerminalPasteInput]::GetClipboardSequenceNumber()
        Paste-Menu
        Wait-For { [IO.File]::ReadAllText($inputLog) -eq "a`nprintf menu" } 'Menu paste should send text to the upper shell without Enter'
        if ($draft.Text -ne 'existing draft must remain') { throw 'Upper menu paste edited the lower draft' }
        Press-TestKey $output.TextArea Enter
        Wait-For { [IO.File]::ReadAllText($inputLog) -eq "a`nprintf menu`n" } 'Enter did not submit the pasted line'

        [Windows.Clipboard]::SetText('printf shortcut')
        $sequence = [TerminalPasteInput]::GetClipboardSequenceNumber()
        $pasteShortcut.Command.Execute($null, $output.TextArea)
        Wait-For { [IO.File]::ReadAllText($inputLog) -eq "a`nprintf menu`nprintf shortcut" } 'Ctrl+V did not reach the live shell'
        Press-TestKey $output.TextArea Enter
        Wait-For { [IO.File]::ReadAllText($inputLog).EndsWith("printf shortcut`n") } 'Ctrl+V line was not submitted by Enter'
        Write-Output 'Upper SSH typing, menu paste, shortcut and Enter passed.'

        $draft.Clear()
        Type-TestText $draft.TextArea 'b' ([Windows.Input.TextCompositionManager]::TextInputEvent)
        if ($draft.Text -cne 'b' -or ![IO.File]::ReadAllText($inputLog).EndsWith("printf shortcut`n")) {
            throw 'Typing in the lower editor did not stay local'
        }
        Press-TestKey $draft.TextArea Enter
        Wait-For { [IO.File]::ReadAllText($inputLog).EndsWith("printf shortcut`nb`n") } 'Enter did not send the lower editor command'
        Wait-For { $draft.Document.TextLength -eq 0 } "Lower editor retained its submitted text ($($draft.Document.TextLength) characters)"
        Write-Output 'Lower SSH typing and Enter passed.'
        [Windows.Clipboard]::SetText('printf editor')
        $sequence = [TerminalPasteInput]::GetClipboardSequenceNumber()
        [Windows.Input.ApplicationCommands]::Paste.Execute($null, $draft.TextArea)
        if ($draft.Text -ne 'printf editor' -or ![IO.File]::ReadAllText($inputLog).EndsWith("b`n")) {
            throw 'Ctrl+V in the lower editor did not stay local'
        }
        Click ($terminal.View.FindName('Send'))
        Wait-For { [IO.File]::ReadAllText($inputLog).EndsWith("b`nprintf editor`n") } 'The execute button did not send the lower editor command'
        Wait-For { $draft.Document.TextLength -eq 0 } 'The execute button did not clear the submitted lower editor text'
        $draft.Text = 'existing draft must remain'

        $before = [IO.File]::ReadAllText($inputLog)
        [Windows.Clipboard]::SetText("printf first`r`nprintf second")
        $sequence = [TerminalPasteInput]::GetClipboardSequenceNumber()
        $pasteShortcut.Command.Execute($null, $output.TextArea)
        Wait-For { $panel.IsVisible -and $staged.Text.Replace("`r`n", "`n") -eq "printf first`nprintf second" } 'Multiline paste must appear in the upper panel'
        if ([IO.File]::ReadAllText($inputLog) -ne $before) { throw 'Multiline paste sent text before confirmation' }
        Press-TestKey $staged Escape
        if ($panel.IsVisible -or [IO.File]::ReadAllText($inputLog) -ne $before) { throw 'Escape sent or retained the staged paste' }
        Paste-Menu
        if (!$panel.IsVisible) { throw 'Multiline menu paste did not show a preview' }
        Press-TestKey $staged Enter
        Wait-For { !$panel.IsVisible -and [IO.File]::ReadAllText($inputLog).Substring($before.Length).StartsWith('__rfi_') } 'Enter did not submit the multiline paste through SSH'
        if ($draft.Text -ne 'existing draft must remain') { throw 'Upper terminal paste changed the lower draft' }
        Write-Output 'Both SSH inputs passed Windows typing, clipboard paste, and explicit execution. Multiline confirmation and cancellation passed.'
    }
    finally {
        [Threading.SynchronizationContext]::SetSynchronizationContext($previousContext)
        if ($sequence -ne 0 -and [TerminalPasteInput]::GetClipboardSequenceNumber() -eq $sequence) {
            try {
                if ($formats.Count) { [Windows.Clipboard]::SetDataObject($clipboard, $true) }
                else { [Windows.Clipboard]::Clear() }
            }
            catch { Write-Warning "Clipboard restore failed: $_" }
        }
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
        if ($TestTerminalPaste) { Test-TerminalPaste }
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
