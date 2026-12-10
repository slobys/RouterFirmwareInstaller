# Run in Windows PowerShell STA against the built desktop EXE. No media is opened.
param([string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

function Update-View($window) {
    $window.UpdateLayout()
    $frame = [Windows.Threading.DispatcherFrame]::new()
    $null = $window.Dispatcher.BeginInvoke([Windows.Threading.DispatcherPriority]::ApplicationIdle,
        [Action]{ $frame.Continue = $false })
    [Windows.Threading.Dispatcher]::PushFrame($frame)
}

function Get-PaintedBackground([Windows.Controls.ListBox]$list) {
    $border = [Windows.Media.VisualTreeHelper]::GetChild($list, 0)
    if ($border -isnot [Windows.Controls.Border]) { throw "Expected a list surface for $($list.Name)" }
    if ($null -eq $border.Background) { return [Windows.Media.Colors]::Transparent }
    $border.Background.Color
}

$app = [Windows.Application]::new()
$app.ShutdownMode = 'OnExplicitShutdown'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Binary).Path)
$flags = [Reflection.BindingFlags]'Public, NonPublic, Instance'
$catalog = $assembly.GetType('RouterFirmwareInstaller.FirmwareCatalog', $true).GetMethod('Load').Invoke($null, $null)
$files = [Activator]::CreateInstance($assembly.GetType('RouterFirmwareInstaller.FirmwareFiles', $true))
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('rfi-list-theme-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($testRoot)
$window = $null
$writing = $null
try {
    $type = $assembly.GetType('RouterFirmwareInstaller.InstallerWindow', $true)
    $ctor = $type.GetConstructors($flags) | Where-Object { $_.GetParameters().Length -eq 3 }
    $installer = $ctor.Invoke(@($catalog.PSObject.BaseObject, $files.PSObject.BaseObject, $testRoot.PSObject.BaseObject))
    $window = $installer.Window
    $window.ShowActivated = $false
    $window.ShowInTaskbar = $false
    $window.WindowStartupLocation = 'Manual'
    $window.Left = -16000
    $window.Top = -16000
    $window.Show()

    $theme = $type.GetField('theme', $flags).GetValue($installer)
    $applyTheme = $theme.GetType().GetMethod('Apply')
    $themeNames = $theme.GetType().GetField('Names').GetValue($null)
    $writing = $type.GetField('writing', $flags)
    $update = $type.GetMethod('UpdateActions', $flags)
    $devices = $window.FindName('DeviceList')
    $images = $window.FindName('ImageList')
    $window.FindName('OpenWrtTab').IsChecked = $true
    $devices.SelectedItem = $devices.Items | Where-Object { $_.Title -like '*NanoPi R4S*' } | Select-Object -First 1
    $images.SelectedIndex = 0
    Update-View $window
    if (!$devices.SelectedItem -or !$images.SelectedItem) { throw 'Expected a real OpenWrt R4S and a selected image' }
    $lists = @($devices, $images)
    $selections = @($devices.SelectedItem, $images.SelectedItem)
    $scroll = [Windows.Controls.ScrollViewer]([Windows.Media.VisualTreeHelper]::GetChild(
        [Windows.Media.VisualTreeHelper]::GetChild($devices, 0), 0))
    if (!$scroll.CanContentScroll -or $scroll.ScrollableHeight -le 0) { throw 'Device catalog is not scrollable' }
    $devices.ScrollIntoView($devices.Items[100])
    Update-View $window
    if ($scroll.VerticalOffset -le 0 -or !$devices.ItemContainerGenerator.ContainerFromIndex(100) -or
        $devices.ItemContainerGenerator.ContainerFromIndex($devices.Items.Count - 1)) {
        throw 'Expected virtualized scrolling through the real device catalog'
    }
    $devices.ScrollIntoView($devices.SelectedItem)
    Update-View $window

    foreach ($name in $themeNames) {
        $applyTheme.Invoke($theme, @($name.PSObject.BaseObject))
        $selectedColor = $window.FindResource('Selected').Color
        $ink = $window.FindResource('Ink').Color
        if (!$devices.IsEnabled -or !$images.IsEnabled) { throw 'Expected both lists to start enabled' }
        $backgrounds = @($lists | ForEach-Object { Get-PaintedBackground $_ })

        # Enter and leave the same locked state used by WriteAsync around the media worker.
        $writing.SetValue($installer, $true)
        $update.Invoke($installer, $null)
        Update-View $window
        $backgroundChanged = $false
        for ($i = 0; $i -lt $lists.Count; $i++) {
            $list = $lists[$i]
            $selected = $list.ItemContainerGenerator.ContainerFromItem($selections[$i])
            $color = Get-PaintedBackground $list
            Write-Output ("{0} / {1}: {2} -> {3}" -f $name, $list.Name, $backgrounds[$i], $color)
            $backgroundChanged = $backgroundChanged -or $color -ne $backgrounds[$i]
            if ($list.IsEnabled -or $selected.IsEnabled -or !$selected.IsSelected) {
                throw "$name $($list.Name) changed its selection or lock during writing"
            }
            $row = $selected.Template.FindName('Row', $selected)
            $mark = $selected.Template.FindName('SelectedMark', $selected)
            if ($row.Background.Color -ne $selectedColor -or $mark.Visibility -ne 'Visible' -or $selected.Foreground.Color -ne $ink) {
                throw "$name $($list.Name) lost its themed selected appearance during writing"
            }
        }
        if ($backgroundChanged) { throw "$name list background changed during writing" }
        $writing.SetValue($installer, $false)
        $update.Invoke($installer, $null)
        Update-View $window
        if (!$devices.IsEnabled -or !$images.IsEnabled -or $devices.SelectedItem -ne $selections[0] -or
            $images.SelectedItem -ne $selections[1]) { throw 'Selection and interaction should return after writing' }
    }
}
finally {
    if ($writing) { $writing.SetValue($installer, $false) }
    if ($window) { $window.Close() }
    $files.Dispose()
    $app.Shutdown()
}
