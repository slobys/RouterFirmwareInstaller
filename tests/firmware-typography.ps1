# Windows PowerShell STA regression test after building the desktop EXE.
param([string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

function Get-TextBlocks([System.Windows.DependencyObject]$root) {
    if ($root -is [System.Windows.Controls.TextBlock]) { $root }
    for ($i = 0; $i -lt [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($root); $i++) {
        Get-TextBlocks ([System.Windows.Media.VisualTreeHelper]::GetChild($root, $i))
    }
}

function Get-GlyphFaces([System.Windows.Media.Drawing]$drawing) {
    if ($drawing -is [System.Windows.Media.GlyphRunDrawing]) { $drawing.GlyphRun.GlyphTypeface }
    if ($drawing -is [System.Windows.Media.DrawingGroup]) {
        foreach ($child in $drawing.Children) { Get-GlyphFaces $child }
    }
}

function Wait-ForDrawing {
    $frame = [System.Windows.Threading.DispatcherFrame]::new()
    $null = [System.Windows.Threading.Dispatcher]::CurrentDispatcher.BeginInvoke(
        [System.Windows.Threading.DispatcherPriority]::ApplicationIdle,
        [Action]{$frame.Continue = $false})
    [System.Windows.Threading.Dispatcher]::PushFrame($frame)
}

function Test-TextEdges([System.Windows.Window]$owner, [int]$dpi, [bool]$editable) {
    $surface = [System.Windows.Controls.Border]::new()
    $surface.Background = [System.Windows.Media.Brushes]::White
    $surface.Padding = [System.Windows.Thickness]::new(4)
    $surface.UseLayoutRounding = $owner.UseLayoutRounding
    $surface.SnapsToDevicePixels = $owner.SnapsToDevicePixels
    [System.Windows.Media.TextOptions]::SetTextFormattingMode($surface, [System.Windows.Media.TextOptions]::GetTextFormattingMode($owner))
    [System.Windows.Media.TextOptions]::SetTextRenderingMode($surface, [System.Windows.Media.TextOptions]::GetTextRenderingMode($owner))
    [System.Windows.Media.TextOptions]::SetTextHintingMode($surface, [System.Windows.Media.TextOptions]::GetTextHintingMode($owner))
    if ($editable) {
        $text = [System.Windows.Controls.TextBox]::new()
        $text.Background = $surface.Background
        $text.BorderThickness = [System.Windows.Thickness]::new(0)
        $text.Padding = [System.Windows.Thickness]::new(0)
    } else {
        $text = [System.Windows.Controls.TextBlock]::new()
    }
    $text.Text = '连接设备 文字'
    $text.FontFamily = $owner.FontFamily
    $text.FontSize = 15
    $text.Foreground = [System.Windows.Media.Brushes]::Black
    $surface.Child = $text

    $scale = $dpi / 96.0
    [System.Windows.Media.VisualTreeHelper]::SetRootDpi($surface, [System.Windows.DpiScale]::new($scale, $scale))
    $size = [System.Windows.Size]::new(144, 36)
    $surface.Measure($size)
    $surface.Arrange([System.Windows.Rect]::new($size))
    $width = [int]($size.Width * $scale)
    $height = [int]($size.Height * $scale)
    $bitmap = [System.Windows.Media.Imaging.RenderTargetBitmap]::new(
        $width, $height, $dpi, $dpi, [System.Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($surface)
    $pixels = New-Object byte[] ($width * $height * 4)
    $bitmap.CopyPixels($pixels, $width * 4, 0)

    $edges = [System.Collections.Generic.HashSet[int]]::new()
    $ink = 0
    for ($i = 0; $i -lt $pixels.Length; $i += 4) {
        $value = $pixels[$i]
        if ($pixels[$i + 1] -ne $value -or $pixels[$i + 2] -ne $value) {
            throw "Unexpected colored text pixel at ${dpi} DPI in $($text.GetType().Name)"
        }
        if ($value -le 32) { $ink++ }
        if ($value -ge 32 -and $value -le 223) { $null = $edges.Add($value) }
    }
    # The old static raster path only produces about 20 values in this off-screen fixture.
    # Use a loose floor here so different system fonts and DPI roundings don't require exact pixel hashes.
    if ($edges.Count -lt 64 -or $ink -lt 64) {
        throw "${dpi} DPI $($text.GetType().Name) has $($edges.Count) edge tones and $ink solid ink pixels"
    }
    Write-Output "${dpi} DPI $($text.GetType().Name): $($edges.Count) edge tones, no color fringes"
}

$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Binary).Path)
$flags = [Reflection.BindingFlags]'Public, NonPublic, Instance, Static'
$catalog = $assembly.GetType('RouterFirmwareInstaller.FirmwareCatalog', $true).GetMethod('Load').Invoke($null, $null)
$files = [Activator]::CreateInstance($assembly.GetType('RouterFirmwareInstaller.FirmwareFiles', $true))
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('rfi-typography-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($testRoot)
$prefs = '{"UiFontSize":20}'
[IO.File]::WriteAllText((Join-Path $testRoot 'layout.json'), $prefs)
$app = [System.Windows.Application]::new()
$app.ShutdownMode = 'OnExplicitShutdown'
$window = $null
try {
    $type = $assembly.GetType('RouterFirmwareInstaller.InstallerWindow', $true)
    $ctor = $type.GetConstructors($flags) | Where-Object {$_.GetParameters().Length -eq 3}
    $installer = $ctor.Invoke(@($catalog.PSObject.BaseObject, $files.PSObject.BaseObject, $testRoot.PSObject.BaseObject))
    $window = $type.GetProperty('Window').GetValue($installer)
    $window.WindowStartupLocation = 'Manual'
    $window.Left = -16000
    $window.Top = -16000
    $window.Width = $window.MinWidth
    $window.ShowActivated = $false
    $window.ShowInTaskbar = $false
    $window.Show()
    $window.UpdateLayout()
    Wait-ForDrawing
    foreach ($dpi in @(96, 120, 144)) {
        Test-TextEdges $window $dpi $false
        Test-TextEdges $window $dpi $true
    }
    if ([System.Windows.Media.TextOptions]::GetTextFormattingMode($window) -ne 'Ideal' -or
        [System.Windows.Media.TextOptions]::GetTextRenderingMode($window) -ne 'Grayscale' -or
        [System.Windows.Media.TextOptions]::GetTextHintingMode($window) -ne 'Animated') {
        throw 'Expected natural font metrics and smooth grayscale antialiasing'
    }
    $createDialog = $assembly.GetType('RouterFirmwareInstaller.InstallerDialog', $true).GetMethod('Create', $flags)
    foreach ($owner in @($window, $null)) {
        $dialog = $createDialog.Invoke($null, @($owner, '字体设置', 400.0))
        try {
            if ([System.Windows.Media.TextOptions]::GetTextRenderingMode($dialog) -ne 'Grayscale' -or
                [System.Windows.Media.TextOptions]::GetTextHintingMode($dialog) -ne 'Animated') {
                throw 'Themed dialogs should follow the shared grayscale antialiasing policy'
            }
        }
        finally { $dialog.Close() }
    }
    $installed = @([System.Windows.Media.Fonts]::SystemFontFamilies | ForEach-Object {$_.Source})
    $visibleLabels = @(Get-TextBlocks $window | Where-Object {$_.IsVisible})
    foreach ($title in @('制作启动介质', '设备目录', '搜索设备', '写入介质')) {
        $label = @($visibleLabels | Where-Object {$_.Text -eq $title})
        if ($label.Count -ne 1) { throw "Expected one visible label: $title" }
        $adorner = [System.Windows.Documents.AdornerLayer]::GetAdornerLayer($label[0]).GetAdorners($label[0]) |
            Where-Object {$_.GetType().Name -eq 'NativeLabelAdorner'}
        if ($null -eq $adorner -or !$adorner.HasNativePixels -or $label[0].Opacity -ne 0) {
            throw "Expected visible native pixels in place of the WPF drawing for: $title"
        }
        $faces = @(Get-GlyphFaces ([System.Windows.Media.VisualTreeHelper]::GetDrawing($label[0])))
        if ($label[0].FontWeight -ne [System.Windows.FontWeights]::Normal -or $faces.Count -eq 0 -or
            ($faces | Where-Object {$_.Weight -ne [System.Windows.FontWeights]::Normal})) {
            throw "Expected the rendered regular Chinese font face: $title"
        }
        if ('Microsoft YaHei UI' -in $installed -and
            ($faces | Where-Object {'Microsoft YaHei UI' -notin $_.FamilyNames.Values})) {
            throw "Expected Microsoft YaHei UI glyphs for: $title"
        }
    }
    $device = $visibleLabels | Where-Object {$_.Text -like '*NanoPi R4S*' -and $_.Text -match '^Friendly'} | Select-Object -First 1
    if (!$device) { throw 'Expected an actual mixed-case device name in the catalog' }
    $deviceFaces = @(Get-GlyphFaces ([System.Windows.Media.VisualTreeHelper]::GetDrawing($device)))
    $latinFamilies = @($deviceFaces | ForEach-Object {$_.FamilyNames.Values})
    if ('Segoe UI Variable' -notin $latinFamilies -and 'Segoe UI' -notin $latinFamilies) {
        throw 'Expected system UI font glyphs for Latin text'
    }
    $search = $window.FindName('SearchBox')
    if ([System.Windows.Media.TextOptions]::GetTextFormattingMode($search) -ne 'Display') {
        throw 'The search field must align text to device pixels'
    }
    $search.Text = '通用 x86'
    $search.Select(0, 2)
    $window.UpdateLayout()
    Wait-ForDrawing
    if ($search.SelectedText -cne '通用' -or $search.Opacity -ne 1 -or $window.FindName('SearchHint').IsVisible) {
        throw 'The search field should keep its original editable text and selection behavior'
    }
    Write-Output 'Chinese and Latin UI glyphs, natural metrics and grayscale antialiasing passed at minimum width and maximum UI font size.'
}
finally {
    if ($window) { $window.Close() }
    $files.Dispose()
    $app.Shutdown()
}
