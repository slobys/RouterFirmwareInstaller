# Windows PowerShell STA. Use a test workspace and real right-clicks.
param([string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class MenuTestInput
{
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(System.Drawing.Point point);
}
'@ -ReferencedAssemblies System.Drawing

function Assert($condition, [string]$message) {
    if (!$condition) { throw $message }
}

function Pump {
    $frame = [System.Windows.Threading.DispatcherFrame]::new()
    $timer = [System.Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(35)
    $timer.add_Tick({ $timer.Stop(); $frame.Continue = $false })
    $timer.Start()
    [System.Windows.Threading.Dispatcher]::PushFrame($frame)
}

function Wait-For([scriptblock]$check, [string]$message) {
    $until = [DateTime]::UtcNow.AddSeconds(3)
    do {
        Pump
        if (& $check) { return }
    } while ([DateTime]::UtcNow -lt $until)
    throw $message
}

function Click($button) {
    $button.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Button]::ClickEvent))
    Pump
}

function Press-Key([byte]$key) {
    [MenuTestInput]::keybd_event($key, 0, 0, [UIntPtr]::Zero)
    [MenuTestInput]::keybd_event($key, 0, 2, [UIntPtr]::Zero)
    Pump
}

function Assert-Theme($menu, $owner) {
    $frame = $menu.Template.FindName('MenuFrame', $menu)
    Assert ($frame -and $frame.Background.Color -eq $owner.FindResource('Panel').Color -and
        $frame.CornerRadius.TopLeft -gt 0) 'The popup did not render the themed rounded frame'
    foreach ($row in $menu.Items | Where-Object { $_ -is [System.Windows.Controls.MenuItem] }) {
        $ink = if ($row.IsEnabled) { 'Ink' } else { 'Muted' }
        Assert ($row.Foreground.Color -eq $owner.FindResource($ink).Color -and
            $row.FontSize -eq $owner.FindResource('MenuFontSize')) "Incorrect ink or font size on menu item $($row.Header)"
    }
}

function Open-WithMouse($control, $owner, [double]$x = 17, [double]$y = 12) {
    $menu = $control.ContextMenu
    $name = if ($control.Name) { $control.Name } elseif ($control.TemplatedParent.Name) {
        $control.TemplatedParent.Name
    } else { $control.GetType().Name }
    Assert ($null -ne $menu) "Missing explicit menu for $name"
    $handle = [System.Windows.Interop.WindowInteropHelper]::new($owner).Handle
    $point = $control.PointToScreen([System.Windows.Point]::new($x, $y))
    $pixel = [System.Drawing.Point]::new([int]$point.X, [int]$point.Y)
    $hit = [MenuTestInput]::WindowFromPoint($pixel)
    Assert ($hit -eq $handle) "Target $name at $pixel expected window $handle, hit $hit"
    [System.Windows.Forms.Cursor]::Position = $pixel
    Wait-For { $control.IsMouseOver } "The pointer did not reach $name"
    [MenuTestInput]::mouse_event(8, 0, 0, 0, [UIntPtr]::Zero)
    [MenuTestInput]::mouse_event(16, 0, 0, 0, [UIntPtr]::Zero)
    Wait-For { $menu.IsOpen -and $menu.ActualWidth -gt 0 } "$name did not open its menu on the first right-click"
    Assert-Theme $menu $owner
    $menu
}

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('rfi-context-menu-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($testRoot)
$sample = "printf '%s' '收藏预览'"
$workspace = @{
    Devices = @(@{ Id = [Guid]::NewGuid().ToString('N'); Name = '测试设备'; Host = '127.0.0.1'; Port = 22; User = 'test' })
    Folders = @(@{ Name = '测试收藏'; Commands = @(@{ Name = '测试命令'; Text = $sample }) })
}
[IO.File]::WriteAllText((Join-Path $testRoot 'workspace.json'), ($workspace | ConvertTo-Json -Depth 6))
$app = [System.Windows.Application]::new()
$app.ShutdownMode = 'OnExplicitShutdown'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Binary).Path)
$flags = [Reflection.BindingFlags]'Public, NonPublic, Instance, Static'
$catalog = $assembly.GetType('RouterFirmwareInstaller.FirmwareCatalog', $true).GetMethod('Load').Invoke($null, $null)
$files = [Activator]::CreateInstance($assembly.GetType('RouterFirmwareInstaller.FirmwareFiles', $true))
$ctor = $assembly.GetType('RouterFirmwareInstaller.InstallerWindow', $true).GetConstructors($flags) |
    Where-Object { $_.GetParameters().Length -eq 3 }
$installer = $ctor.Invoke(@($catalog.PSObject.BaseObject, $files.PSObject.BaseObject, $testRoot.PSObject.BaseObject))
$window = $installer.Window
$cursor = [System.Windows.Forms.Cursor]::Position
try {
    $window.Topmost = $true
    $window.Show()
    $null = $window.Activate()
    Click ($window.FindName('SshButton'))
    $workspaceView = $window.FindName('SshWorkspace').Content
    $workspaceView.FindName('FavoritesTab').IsChecked = $true
    Pump
    $favorites = $workspaceView.FindName('Pane').Content
    $favorites.FindName('Commands').SelectedIndex = 0
    $preview = $favorites.FindName('Preview')
    Assert ($preview.Text -eq $sample) 'The selected test command did not appear'
    $themeMenu = $window.FindName('ThemeButton').ContextMenu
    foreach ($theme in @('深夜', '晴蓝')) {
        Click ($themeMenu.Items | Where-Object { $_ -is [System.Windows.Controls.MenuItem] -and $_.Tag -eq $theme })
        $null = $preview.Focus()
        $preview.Select(0, 6)
        $menu = Open-WithMouse $preview $window
        $rows = @($menu.Items | Where-Object { $_ -is [System.Windows.Controls.MenuItem] })
        Assert (($rows.Header -join ',') -eq '复制,全选') 'A read-only preview must only list copy and select all'
        Assert ($rows[0].IsEnabled -and $preview.SelectedText -eq 'printf') 'Opening the menu lost the selected text or disabled copy'
        $shortcut = $rows[0].Template.FindName('MenuShortcut', $rows[0])
        Assert ($shortcut.Content -eq 'Ctrl+C' -and $shortcut.IsVisible) 'Copy shortcut was not rendered'
        $preview.Select(0, 0)
        $null = $preview.Focus()
        $menu.IsOpen = $false
        $menu = Open-WithMouse $preview $window
        Assert (!$rows[0].IsEnabled -and $rows[1].IsEnabled) 'Copy must require a selection and select all must remain available'
        Assert ([MenuTestInput]::GetForegroundWindow() -eq [System.Windows.Interop.WindowInteropHelper]::new($window).Handle) 'The test window must own keyboard input'
        Press-Key 0x28 # Down
        Assert ($rows[1].IsHighlighted) 'Down did not highlight the enabled menu item'
        Press-Key 0x0D # Enter
        Wait-For { !$menu.IsOpen -and $preview.SelectedText -eq $sample } 'Keyboard selection of the menu did not select all'
    }

    $workspaceView.FindName('FilesTab').IsChecked = $true
    Pump
    $filePane = $workspaceView.FindName('Pane').Content
    $path = $filePane.FindName('PathBox')
    $entries = $filePane.FindName('Entries')
    Assert (!$path.IsEnabled -and !$entries.IsEnabled) 'Disconnected controls should stay disabled'
    # Exercise the WPF controls without opening a connection or sending file actions.
    $path.IsEnabled = $entries.IsEnabled = $true
    $menu = Open-WithMouse $path $window
    Assert ($menu.Items.Count -eq 5) 'The remote path is missing its themed editing menu'
    $menu.IsOpen = $false
    Pump
    $menu = Open-WithMouse $entries $window 20 65
    Assert ($menu.Items.Count -gt 5) 'The file list lost its existing actions'
    $menu.IsOpen = $false
    Pump

    $workspaceView.FindName('TerminalTab').IsChecked = $true
    Pump
    $terminal = $workspaceView.FindName('Pane').Content
    foreach ($theme in @('深夜', '晴蓝')) {
        Click ($themeMenu.Items | Where-Object { $_ -is [System.Windows.Controls.MenuItem] -and $_.Tag -eq $theme })
        foreach ($name in @('Output', 'Command')) {
            $area = $terminal.FindName($name).TextArea
            $menu = Open-WithMouse $area $window 24
            Assert ($menu.Items[0].Header -eq '复制' -and $menu.Items[1].Header -ceq '粘贴') 'Terminal menus should use the standard paste label'
            $shortcut = $menu.Items[1].Template.FindName('MenuShortcut', $menu.Items[1])
            Assert ($shortcut.Content -eq 'Ctrl+V' -and $shortcut.IsVisible) 'The paste shortcut was not rendered'
            $menu.IsOpen = $false
            Pump
        }
    }
    # Supply clipboard text as a WPF paste event without overwriting the desktop clipboard.
    $draft = $terminal.FindName('Command')
    $outputBeforePaste = $terminal.FindName('Output').Text
    $draft.Text = 'before replace after'
    $draft.Select(7, 7)
    $format = [System.Windows.DataFormats]::UnicodeText
    $data = [System.Windows.DataObject]::new($format, "第一行`n第二行")
    $pasting = [System.Windows.DataObjectPastingEventArgs]::new($data, $false, $format)
    $draft.TextArea.RaiseEvent($pasting)
    Assert ($draft.Text -ceq ('before 第一行' + [Environment]::NewLine + '第二行 after')) 'Pasting must replace the draft selection and preserve multiple lines'
    Assert ($terminal.FindName('Output').Text -ceq $outputBeforePaste) 'Pasting must leave the transcript intact'

    $script:dialogChecked = $false
    $script:dialogError = $null
    $dialogTimer = [System.Windows.Threading.DispatcherTimer]::new()
    $dialogTimer.Interval = [TimeSpan]::FromMilliseconds(80)
    $dialogTimer.add_Tick({
        $dialog = $window.OwnedWindows | Where-Object { $_.IsLoaded -and $_.Title -eq '添加 SSH 设备' } | Select-Object -First 1
        if (!$dialog) { return }
        $dialogTimer.Stop()
        try {
            $inputs = $dialog.Content.Children
            $inputField = $inputs | Where-Object { $_ -is [System.Windows.Controls.TextBox] } | Select-Object -First 1
            $passwordField = $inputs | Where-Object { $_ -is [System.Windows.Controls.PasswordBox] } | Select-Object -First 1
            $menu = Open-WithMouse $inputField $dialog
            Assert ($menu.Items.Count -eq 5) 'The SSH device editor should have its themed text menu'
            $menu.IsOpen = $false
            Pump
            $menu = Open-WithMouse $passwordField $dialog
            Assert ($menu.Items.Count -eq 1 -and $menu.Items[0].Command -eq [System.Windows.Input.ApplicationCommands]::Paste) 'Password menu must only allow paste'
            $menu.IsOpen = $false
            $script:dialogChecked = $true
        }
        catch { $script:dialogError = $_ }
        finally { $dialog.Close() }
    })
    $dialogTimer.Start()
    Click ($workspaceView.FindName('AddDevice'))
    if ($script:dialogError) { throw $script:dialogError }
    Assert $script:dialogChecked 'The SSH device dialog was not checked'

    Click ($window.FindName('FirmwareButton'))
    $search = $window.FindName('SearchBox')
    $menu = Open-WithMouse $search $window
    Assert ($menu.Items[0].Header -eq '剪切' -and $menu.Items[2].Header -eq '粘贴') 'Editable search menu is missing actions'
    $menu.IsOpen = $false
    $password = $window.FindName('FirstBootPassword')
    Assert ($password.ContextMenu.Items.Count -eq 1 -and $password.ContextMenu.Items[0].Header -eq '粘贴') 'Password menu must only allow paste'

    Write-Output ('PASS: favorites in light/dark, keyboard select all, file path and list, terminal, SSH device dialog, search and password. DPI scale: {0}' -f
        [System.Windows.Media.VisualTreeHelper]::GetDpi($window).DpiScaleX)
}
finally {
    if ($dialogTimer) { $dialogTimer.Stop() }
    $window.Close()
    [System.Windows.Forms.Cursor]::Position = $cursor
    $files.Dispose()
    $app.Shutdown()
    [IO.Directory]::Delete($testRoot, $true)
}
