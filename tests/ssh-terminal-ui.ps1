# Windows PowerShell STA test using an isolated workspace and a real tooltip.
param([string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase, System.Windows.Forms

function Assert($condition, [string]$message) {
    if (!$condition) { throw $message }
}

function Pump-Dispatcher {
    $frame = [System.Windows.Threading.DispatcherFrame]::new()
    $timer = [System.Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(25)
    $timer.add_Tick({$timer.Stop(); $frame.Continue = $false})
    $timer.Start()
    [System.Windows.Threading.Dispatcher]::PushFrame($frame)
}

function Wait-Until([scriptblock]$check, [string]$message) {
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ([DateTime]::UtcNow -lt $deadline) {
        Pump-Dispatcher
        if (& $check) { return }
    }
    throw $message
}

function Click([System.Windows.Controls.Button]$button) {
    $button.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Button]::ClickEvent))
}

function Send-TerminalFixture($transcript, $filter, [string]$text) {
    $clean = $filter.GetType().GetMethod('Clean')
    $append = $transcript.GetType().GetMethod('Append')
    # Split CSI, SGR and CRLF across reads, as the SSH stream can do.
    foreach ($ch in $text.ToCharArray()) {
        $fragment = $clean.Invoke($filter, @([char[]]@($ch), 1))
        $null = $append.Invoke($transcript, @($fragment, $true))
    }
}

function Assert-TokenStyle($view, [int]$lineNumber, [string]$token, [System.Windows.Media.Color]$color,
    [System.Windows.FontWeight]$weight = [System.Windows.FontWeights]::Normal) {
    $line = $view.Document.GetLineByNumber($lineNumber)
    $visual = $view.GetOrConstructVisualLine($line)
    $start = $view.Document.GetText($line).IndexOf($token, [StringComparison]::Ordinal)
    Assert ($start -ge 0) "Missing token '$token' in the sample"
    $end = $start + $token.Length
    $covered = 0
    foreach ($element in $visual.Elements) {
        $overlap = [Math]::Min($end, $element.RelativeTextOffset + $element.DocumentLength) -
            [Math]::Max($start, $element.RelativeTextOffset)
        if ($overlap -le 0) { continue }
        $actual = $element.TextRunProperties.ForegroundBrush.Color
        Assert ($actual -eq $color) "Token '$token' uses $actual instead of $color"
        $actualWeight = $element.TextRunProperties.Typeface.Weight
        Assert ($actualWeight -eq $weight) "Token '$token' uses weight $actualWeight instead of $weight"
        $covered += $overlap
    }
    Assert ($covered -eq $token.Length) "Token '$token' was only partially measured"
}

function Test-FrameColor([System.Windows.Media.Imaging.BitmapSource]$bitmap, [System.Windows.Media.Color]$color) {
    if ($null -eq $bitmap) { return $false }
    $width = [Math]::Min($bitmap.PixelWidth, 180)
    $height = [Math]::Min($bitmap.PixelHeight, 45)
    $pixels = New-Object byte[] ($width * $height * 4)
    $bitmap.CopyPixels([System.Windows.Int32Rect]::new(0, 0, $width, $height), $pixels, $width * 4, 0)
    for ($i = 0; $i -lt $pixels.Length; $i += 4) {
        if ($pixels[$i] -eq $color.B -and $pixels[$i + 1] -eq $color.G -and $pixels[$i + 2] -eq $color.R) { return $true }
    }
    return $false
}

function Assert-NeutralGlyphEdges($bitmap, $background, $ink) {
    $width = 180
    $height = 45
    $pixels = New-Object byte[] ($width * $height * 4)
    $bitmap.CopyPixels([System.Windows.Int32Rect]::new(0, 0, $width, $height), $pixels, $width * 4, 0)
    $hasEdge = $false
    for ($i = 0; $i -lt $pixels.Length; $i += 4) {
        $red = [int]$pixels[$i + 2] - $background.R
        $green = [int]$pixels[$i + 1] - $background.G
        $blue = [int]$pixels[$i] - $background.B
        if ($red -lt -1 -or $green -lt -1 -or $blue -lt -1) { throw 'Glyphs darkened the graphite background' }
        $redCoverage = $red / ($ink.R - $background.R)
        $greenCoverage = $green / ($ink.G - $background.G)
        $blueCoverage = $blue / ($ink.B - $background.B)
        if ([Math]::Abs($redCoverage - $blueCoverage) -gt 0.02 -or
            [Math]::Abs($greenCoverage - $blueCoverage) -gt 0.02) { throw 'Dark transcript has colored glyph fringes' }
        if ($redCoverage -gt 0.1 -and $redCoverage -lt 0.9) { $hasEdge = $true }
    }
    Assert $hasEdge 'Dark transcript glyphs still have smooth edge coverage'
}

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('rfi-terminal-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($testRoot)
$commandText = @('# 多行命令', "printf '%s\n' '中文预览'", ('# ' + ('example ' * 35)), 'pwd') -join [char]10
$workspace = @{
    Devices = @(@{Id = [Guid]::NewGuid().ToString('N'); Name = '测试设备'; Host = '127.0.0.1'; Port = 22; User = 'test'})
    Folders = @(@{Name = '临时收藏'; Commands = @(@{Name = '预览命令'; Text = $commandText})})
}
[IO.File]::WriteAllText((Join-Path $testRoot 'workspace.json'), ($workspace | ConvertTo-Json -Depth 6))
$app = [System.Windows.Application]::new()
$app.ShutdownMode = 'OnExplicitShutdown'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Binary).Path)
$flags = [Reflection.BindingFlags]'Public, NonPublic, Instance, Static'
$catalog = $assembly.GetType('RouterFirmwareInstaller.FirmwareCatalog', $true).GetMethod('Load').Invoke($null, $null)
$files = [Activator]::CreateInstance($assembly.GetType('RouterFirmwareInstaller.FirmwareFiles', $true))
$ctor = $assembly.GetType('RouterFirmwareInstaller.InstallerWindow', $true).GetConstructors($flags) |
    Where-Object {$_.GetParameters().Length -eq 3}
$installer = $ctor.Invoke(@($catalog.PSObject.BaseObject, $files.PSObject.BaseObject, $testRoot.PSObject.BaseObject))
$window = $installer.GetType().GetProperty('Window').GetValue($installer)
$savedCursor = [System.Windows.Forms.Cursor]::Position
try {
    $window.ShowInTaskbar = $false
    $window.Show()
    $null = $window.Activate()
    Click ($window.FindName('SshButton'))
    $workspaceView = $window.FindName('SshWorkspace').Content
    $pane = $workspaceView.FindName('Pane').Content
    $window.UpdateLayout()
    $expectedFormatting = @{ Output = 'Display'; Command = 'Ideal' }
    foreach ($editorName in @('Output', 'Command')) {
        $editor = $pane.FindName($editorName)
        $textView = $editor.TextArea.TextView
        $formatting = [System.Windows.Media.TextOptions]::GetTextFormattingMode($textView)
        $rendering = [System.Windows.Media.TextOptions]::GetTextRenderingMode($textView)
        Assert ($formatting -eq $expectedFormatting[$editorName] -and $rendering -eq 'Grayscale') "Unexpected $editorName text presentation: $formatting/$rendering"
    }
    $command = $pane.FindName('Command')
    $command.Text = "iiiiiiii`nWWWWWWWW`n" + ('列 ' * 600)
    $window.UpdateLayout()
    $command.TextArea.TextView.EnsureVisualLines()
    $view = $command.TextArea.TextView
    $narrowLine = $view.GetVisualLine(1).TextLines[0].WidthIncludingTrailingWhitespace
    $wideLine = $view.GetVisualLine(2).TextLines[0].WidthIncludingTrailingWhitespace
    Assert ([Math]::Abs($narrowLine - $wideLine) -lt 0.01) 'ASCII glyphs still occupy equal terminal cells'
    Assert ($view.GetVisualLine(3).TextLines.Count -gt 1 -and $command.Document.LineCount -eq 3) 'Chinese text wraps without inserting line breaks'
    $command.Clear()
    $row = $workspaceView.FindName('Devices').SelectedItem
    $terminal = $row.GetType().GetProperty('Terminal', $flags).GetValue($row)
    $transcript = $terminal.GetType().GetField('transcript', $flags).GetValue($terminal)
    $ansi = [string][char]27
    $plain = "iiiiiiii`nWWWWWWWW`n" + ('设备 ' * 100) + ' ERROR'
    $styled = $plain.Substring(0, $plain.Length - 5) + $ansi + '[31mERROR' + $ansi + '[0m'
    $null = $transcript.GetType().GetMethod('Append').Invoke($transcript, @($styled, $true))
    $window.UpdateLayout()
    $output = $pane.FindName('Output')
    $view = $output.TextArea.TextView
    $glyphLayer = $view.Layers | Where-Object {$_.GetType().Name -eq 'TextLayer'}
    $view.EnsureVisualLines()
    $first = $view.GetVisualLine(1).TextLines[0].WidthIncludingTrailingWhitespace
    $second = $view.GetVisualLine(2).TextLines[0].WidthIncludingTrailingWhitespace
    Assert ([Math]::Abs($first - $second) -lt 0.01) 'Output keeps equal character cells'
    Assert ($view.GetVisualLine(3).TextLines.Count -gt 1 -and $output.Text -ceq $plain) 'Output wraps without changing the text copied from the transcript'
    $lineMiddle = $view.DefaultLineHeight / 2
    $lineStart = $view.TranslatePoint([System.Windows.Point]::new(0, $lineMiddle), $output)
    $lineEnd = $view.TranslatePoint([System.Windows.Point]::new($first, $lineMiddle), $output)
    $columnWidth = ($lineEnd.X - $lineStart.X) / 8
    Assert ([Math]::Abs($columnWidth / ($first / 8) - 1.125) -lt 0.01) 'Output uses wider character cells on screen'
    $hit = $output.GetPositionFromPoint([System.Windows.Point]::new($lineStart.X + 6 * $columnWidth, $lineStart.Y))
    Assert ($hit.Line -eq 1 -and $hit.Column -eq 7) 'Hit testing follows the wider layout'

    $windowWidth = $window.Width
    $outputSize = $window.Resources['TerminalFontSize']
    $window.Width = $window.MinWidth
    $window.Resources['TerminalFontSize'] = 30.0
    $window.UpdateLayout()
    $view.EnsureVisualLines()
    $wrapped = $view.GetVisualLine(3).TextLines
    Assert ($output.FontSize -eq 30 -and $wrapped.Count -gt 1 -and $output.Text -ceq $plain) 'Output still wraps at the minimum width and maximum font size'
    foreach ($textLine in $wrapped) {
        Assert ($textLine.Width -le $view.ActualWidth + 1) 'Wrapped rows fit inside the visible output'
    }
    $window.Resources['TerminalFontSize'] = $outputSize
    $window.Width = $windowWidth
    $window.UpdateLayout()

    $spans = $transcript.GetType().GetField('spans', $flags).GetValue($transcript)
    Assert ($spans.Count -gt 0) 'Output keeps ANSI color spans'
    $nativeLayer = $view.Layers | Where-Object {$_.GetType().Name -eq 'TerminalNativeTextLayer'}
    Assert ($null -ne $nativeLayer -and -not ($command.TextArea.TextView.Layers |
        Where-Object {$_.GetType().Name -eq 'TerminalNativeTextLayer'})) 'Only the transcript has a native renderer'
    $frameProperty = $nativeLayer.GetType().GetField('image', $flags)
    Wait-Until {$glyphLayer.Opacity -eq 0 -and $null -ne $frameProperty.GetValue($nativeLayer)} 'Native text did not replace the WPF glyph layer'
    $selectionColor = $window.FindResource('TerminalSelection').Color
    $output.Select(0, 8)
    Wait-Until {Test-FrameColor ($frameProperty.GetValue($nativeLayer)) $selectionColor} 'Native frame did not preserve the selection background'
    Assert ($output.SelectedText -ceq 'iiiiiiii') 'The native frame keeps exact text selection'
    $output.Select(0, 0)
    Wait-Until {!(Test-FrameColor ($frameProperty.GetValue($nativeLayer)) $selectionColor)} 'Native frame kept a stale selection'
    $columns = ('scroll test row · 0123456789' + [char]10) * 80
    $null = $transcript.GetType().GetMethod('Append').Invoke($transcript, @(([string][char]10 + $columns), $false))
    Wait-Until {$view.VerticalOffset -gt 0 -and $glyphLayer.Opacity -eq 0} 'Native transcript did not follow new output'
    $output.ScrollToHome()
    Wait-Until {$view.VerticalOffset -eq 0 -and $glyphLayer.Opacity -eq 0} 'Native transcript did not redraw after scrolling back'
    Assert ($output.Text.EndsWith($columns)) 'Scrolling did not change the transcript'

    $null = $transcript.GetType().GetMethod('Clear').Invoke($transcript, @($true))
    $rightToLeft = [string][char]0x05D0 + [char]0x05D1 + [char]0x05D2
    $null = $transcript.GetType().GetMethod('Append').Invoke($transcript, @($rightToLeft, $false))
    Wait-Until {$glyphLayer.Opacity -eq 1} 'Right-to-left text did not return to the layout renderer'
    Assert ($output.Text -ceq $rightToLeft) 'Fallback did not preserve the original characters'
    $null = $transcript.GetType().GetMethod('Clear').Invoke($transcript, @($true))
    $record = $terminal.GetType().GetMethod('ShowConnectionEvent', $flags)
    $status = $pane.FindName('Status')
    $record.Invoke($terminal, @('正在连接测试设备', 'Muted'))
    $window.UpdateLayout()
    $heightConnecting = $pane.FindName('OutputFrame').ActualHeight
    Assert $status.IsVisible 'Connecting should be visible above output'
    $record.Invoke($terminal, @('SSH 连接成功 · test@127.0.0.1:22', $null))
    $window.UpdateLayout()
    $text = $pane.FindName('Output').Text
    Assert ($status.Visibility -eq 'Collapsed' -and $pane.FindName('OutputFrame').ActualHeight -gt $heightConnecting) 'Successful connection must free vertical space'
    Assert ($text -match '\[\d{2}:\d{2}:\d{2}\] SSH 连接成功') 'Timestamped success stays in the transcript'

    $popup = $pane.FindName('QuickCommandPopup')
    foreach ($theme in @('深夜', '晴蓝')) {
        $menu = $window.FindName('ThemeButton').ContextMenu
        $choice = $menu.Items | Where-Object {$_ -is [System.Windows.Controls.MenuItem] -and $_.Tag -eq $theme}
        $choice.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.MenuItem]::ClickEvent))
        $backgroundColor = $window.FindResource('TerminalSurface').Color
        Wait-Until {$glyphLayer.Opacity -eq 0 -and
            (Test-FrameColor ($frameProperty.GetValue($nativeLayer)) $backgroundColor)} "Native frame did not refresh in theme $theme"
        Click ($pane.FindName('QuickCommands'))
        Wait-Until {$popup.IsOpen -and $pane.FindName('QuickCommandTags').Children.Count -eq 1} 'Quick commands did not open'
        $tag = $pane.FindName('QuickCommandTags').Children[0]
        Wait-Until {$tag.ActualWidth -gt 0 -and $tag.ActualHeight -gt 0} 'Quick command did not receive layout'
        # Move through the popup so WPF receives a fresh hover even when the pointer already covers the new tag.
        [System.Windows.Controls.ToolTipService]::SetInitialShowDelay($tag, 100)
        $close = $pane.FindName('CloseQuickCommands')
        $neutral = $close.PointToScreen([System.Windows.Point]::new($close.ActualWidth / 2, $close.ActualHeight / 2))
        [System.Windows.Forms.Cursor]::Position = [System.Drawing.Point]::new([int]$neutral.X, [int]$neutral.Y)
        Wait-Until {!$tag.IsMouseOver} "The cursor did not leave the command preview in theme $theme"
        $point = $tag.PointToScreen([System.Windows.Point]::new($tag.ActualWidth / 2, $tag.ActualHeight / 2))
        [System.Windows.Forms.Cursor]::Position = [System.Drawing.Point]::new([int]$point.X, [int]$point.Y)
        Wait-Until {$tag.IsMouseOver} "The cursor did not reach the command preview in theme $theme"
        $tooltip = $tag.ToolTip
        Wait-Until {$tooltip.IsOpen} "Hover did not open the command tooltip in theme $theme"
        Assert ($tooltip.Content.Text -ceq $commandText) 'Hover displays the corresponding multiline command'
        Assert ([System.Windows.Media.TextOptions]::GetTextHintingMode($tooltip) -eq 'Animated') 'Detached tooltips use the shared text raster policy'
        Assert ($tooltip.Content.Foreground.Color -eq $window.FindResource('Ink').Color -and
            $tooltip.Background.Color -eq $window.FindResource('Panel').Color -and
            $tooltip.Content.Foreground.Color -ne $tooltip.Background.Color) 'Tooltip text and background both follow the theme'
        Assert ($tooltip.Content.TextWrapping -eq 'Wrap' -and $tooltip.Content.ActualHeight -gt $tooltip.Content.FontSize) 'The command preview wraps onto multiple lines'
        $popup.IsOpen = $false
        Pump-Dispatcher
    }
    $record.Invoke($terminal, @('SSH 连接已断开。', 'Error'))
    Assert ($status.IsVisible -and $status.Text.Contains('已断开')) 'Disconnect feedback should still be visible'
    $layout = $installer.GetType().GetField('layout', $flags).GetValue($installer)
    $layout.Terminal.Background = 1
    $layout.Terminal.TextColor = '#BBC9DC'
    $layout.Terminal.Apply($window, $false)
    $terminal.RefreshAppearance()
    $null = $transcript.GetType().GetMethod('Clear').Invoke($transcript, @($true))
    $null = $transcript.GetType().GetMethod('Append').Invoke($transcript, @('OPKG Command', $true))
    $savedInk = [System.Windows.Media.ColorConverter]::ConvertFromString('#BBC9DC')
    Wait-Until {Test-FrameColor ($frameProperty.GetValue($nativeLayer)) $savedInk} 'Native frame lost the configured foreground color'
    Assert ($output.Foreground.Color.ToString() -eq '#FFBBC9DC' -and $glyphLayer.Opacity -eq 0) 'Deep blue keeps the configured text color in the native renderer'

    $layout.Terminal.Background = 2
    $layout.Terminal.TextColor = $null
    $layout.Terminal.Apply($window, $false)
    $terminal.RefreshAppearance()
    $null = $transcript.GetType().GetMethod('Clear').Invoke($transcript, @($true))
    $null = $transcript.GetType().GetMethod('Append').Invoke($transcript, @('OPKG Command', $true))
    $ink = $window.FindResource('TerminalInk').Color
    $graphite = $window.FindResource('TerminalSurface').Color
    Wait-Until {$glyphLayer.Opacity -eq 0 -and (Test-FrameColor ($frameProperty.GetValue($nativeLayer)) $ink) -and
        (Test-FrameColor ($frameProperty.GetValue($nativeLayer)) $graphite)} 'Graphite lost the background or the default foreground'
    Assert-NeutralGlyphEdges ($frameProperty.GetValue($nativeLayer)) $graphite $ink

    $null = $transcript.GetType().GetMethod('Clear').Invoke($transcript, @($true))
    $filter = [Activator]::CreateInstance($assembly.GetType('RouterFirmwareInstaller.SshText', $true), @($true, $true))
    $connected = $terminal.GetType().GetField('connected', $flags)
    $connected.SetValue($terminal, $true)
    $inputKey = $terminal.GetType().GetMethod('PromptInput', $flags)
    Assert ($null -eq $inputKey.Invoke($terminal, @([System.Windows.Input.Key]::Right))) 'Arrow keys stay local during ordinary output'
    Send-TerminalFixture $transcript $filter "startup log`r`n$ansi[?25l│`r`n◆  Review repairs?`r`n│  ● Yes / ○ No`r`n└`r`n"
    Assert ($inputKey.Invoke($terminal, @([System.Windows.Input.Key]::Left)) -ceq "$ansi[D" -and
        $inputKey.Invoke($terminal, @([System.Windows.Input.Key]::Right)) -ceq "$ansi[C" -and
        $inputKey.Invoke($terminal, @([System.Windows.Input.Key]::Enter)) -ceq "`r") 'The active prompt sends terminal Left, Right and Enter'
    Send-TerminalFixture $transcript $filter "Doctor: maintenance admission (10s elapsed)`r`n"
    Send-TerminalFixture $transcript $filter "$ansi[999D$ansi[4A$ansi[2B$ansi[2K$ansi[G│  ○ Yes / $ansi[32m● No$ansi[0m$ansi[2B"
    $frame = $output.Text
    Assert ($frame.Contains("Doctor: maintenance admission (10s elapsed)`n") -and $frame.Contains('│  ○ Yes / ● No') -and
        !$frame.Contains('● Yes / ○ No')) 'Right redraws the current choice without overwriting an elapsed log'
    Assert ($transcript.GetType().GetField('spans', $flags).GetValue($transcript).Count -gt 0) 'Repainted options retain SGR styling'

    Send-TerminalFixture $transcript $filter "Doctor: maintenance admission (20s elapsed)`r`n$ansi[999D$ansi[4A$ansi[2B$ansi[2K$ansi[G│  ● Yes / ○ No$ansi[2B"
    Assert ($output.Text.Contains('│  ● Yes / ○ No') -and !$output.Text.Contains('○ Yes / ● No')) "Left reuses the same displayed row. Actual transcript: $($output.Text)"
    Send-TerminalFixture $transcript $filter "$ansi[999D$ansi[4A$ansi[1B$ansi[J◇  Review repairs?`r`n│  Yes`r`n$ansi[?25hcomplete`r`n"
    $expected = "startup log`nDoctor: maintenance admission (10s elapsed)`nDoctor: maintenance admission (20s elapsed)`n│`n◇  Review repairs?`n│  Yes`ncomplete`n"
    Assert ($output.Text -ceq $expected) 'Submitting commits a single frame and keeps both elapsed lines and subsequent output'
    Assert ($null -eq $inputKey.Invoke($terminal, @([System.Windows.Input.Key]::Left))) 'Local arrow behavior returns after the prompt commits'
    $connected.SetValue($terminal, $false)

    $longOutput = '设备 output ' * 80
    $hiddenOutput = "$ansi[?25l" + $longOutput + "$ansi[?25h"
    $null = $transcript.GetType().GetMethod('Clear').Invoke($transcript, @($true))
    $null = $transcript.GetType().GetMethod('Append').Invoke($transcript, @($hiddenOutput, $true))
    Assert ($output.Text -ceq $longOutput) 'Long output remains intact if it outgrows the inline prompt buffer'

    $lines = @(
        'Config (cli): ~/.openclaw/openclaw.json',
        'Gateway: bind=lan (0.0.0.0), port=18789 (service args)',
        'Check target: ws://127.0.0.1:18789',
        'Dashboard: http://192.0.2.238:18789/',
        'Runtime: running (pid 3726014, state active, sub running, last exit 0, reason 0)',
        'Connectivity check: ok',
        'Capability: read-only',
        'Listening: *:18789',
        'Plugin version drift: 5 active official plugins not on gateway 2026.11.6',
        'Health: not ready',
        'Connect: permission denied',
        'Target IPv6: [::1]:18789',
        "$ansi[38;2;255;153;51mFailure$ansi[0m",
        'Error: Gateway request rejected',
        'Warnings: 0',
        'Runtime details: 5 active workers',
        'Port: 22',
        'Requests: 18789',
        "$ansi[1mREMOTE BOLD$ansi[0m",
        'Validation: PASS',
        'Validation: did not pass',
        'Runtime state: not active',
        'Connectivity: FAIL',
        'Validation: not passed'
    )
    $sample = $lines -join [char]10
    $expectedSample = $sample.Replace($lines[12], 'Failure').Replace($lines[18], 'REMOTE BOLD')
    $null = $transcript.GetType().GetMethod('Clear').Invoke($transcript, @($true))
    $null = $transcript.GetType().GetMethod('Append').Invoke($transcript, @($sample, $true))
    foreach ($background in @(1, 0)) {
        $layout.Terminal.Background = $background
        $layout.Terminal.TextColor = if ($background -eq 1) { '#BBC9DC' } else { $null }
        $layout.Terminal.Apply($window, $false)
        $terminal.RefreshAppearance()
        $window.UpdateLayout()
        Assert ($output.Text -ceq $expectedSample) 'Semantic formatting keeps the original transcript'
        $ink = $output.Foreground.Color
        $boldWeight = [System.Windows.FontWeights]::Bold
        $blue = $window.FindResource('TerminalSyntaxBlue').Color
        $address = $window.FindResource('TerminalSyntaxAddress').Color
        $red = $window.FindResource('TerminalSyntaxRed').Color
        $green = $window.FindResource('TerminalSyntaxSuccess').Color
        $addressHex = if ($background -eq 1) { '#F4766D' } else { '#D00A07' }
        Assert ($address -eq [System.Windows.Media.ColorConverter]::ConvertFromString($addressHex) -and
            $address -ne $red) 'Address red follows the terminal background'
        Assert ($green -eq [System.Windows.Media.Color]::FromRgb(0, 159, 107)) 'Successful states use the specified green'
        Assert-TokenStyle $view 1 'Config (cli)' $ink
        Assert-TokenStyle $view 1 '~/.openclaw/openclaw.json' ($window.FindResource('TerminalSyntaxPath').Color)
        Assert-TokenStyle $view 2 'bind' $ink
        Assert-TokenStyle $view 2 'lan' $blue
        Assert-TokenStyle $view 2 'port' $ink
        Assert-TokenStyle $view 2 '18789' $address
        Assert-TokenStyle $view 3 'ws://127.0.0.1:18789' $address
        Assert-TokenStyle $view 4 'http://192.0.2.238:18789/' $address
        Assert-TokenStyle $view 5 'Runtime' $ink
        Assert-TokenStyle $view 5 'running' $green
        Assert-TokenStyle $view 5 'active' $green
        Assert-TokenStyle $view 6 'ok' $green
        Assert-TokenStyle $view 7 'read-only' $blue
        Assert-TokenStyle $view 8 '*:18789' $address
        Assert-TokenStyle $view 9 'Plugin version drift' $ink
        Assert-TokenStyle $view 9 '5 active official plugins not on gateway 2026.11.6' ($window.FindResource('TerminalSyntaxAmber').Color)
        Assert-TokenStyle $view 10 'not ready' $red
        Assert-TokenStyle $view 11 'permission denied' $red
        Assert-TokenStyle $view 12 '[::1]:18789' $address
        if ($background -eq 1) {
            Assert-TokenStyle $view 13 'Failure' ([System.Windows.Media.Color]::FromRgb(255, 153, 51))
        }
        Assert-TokenStyle $view 14 'Error' $ink
        Assert-TokenStyle $view 14 'Gateway request rejected' $red
        Assert-TokenStyle $view 15 '0' $blue
        Assert-TokenStyle $view 16 'active' $ink
        Assert-TokenStyle $view 17 '22' $address
        Assert-TokenStyle $view 18 '18789' $blue
        Assert-TokenStyle $view 19 'REMOTE BOLD' $ink $boldWeight
        Assert-TokenStyle $view 20 'PASS' $green
        Assert-TokenStyle $view 21 'did not pass' $red
        Assert-TokenStyle $view 22 'not active' $red
        Assert-TokenStyle $view 23 'FAIL' $red
        Assert-TokenStyle $view 24 'not passed' $red
    }
    $layout.Terminal.Monochrome = $true
    $layout.Terminal.Apply($window, $false)
    $terminal.RefreshAppearance()
    Assert-TokenStyle $view 9 '5 active official plugins' ($output.Foreground.Color)
    Assert-TokenStyle $view 6 'ok' ($output.Foreground.Color)
    Assert-TokenStyle $view 19 'REMOTE BOLD' ($output.Foreground.Color) $boldWeight

    $layout.Terminal.Monochrome = $false
    $layout.Terminal.Apply($window, $false)
    $null = $transcript.GetType().GetMethod('Clear').Invoke($transcript, @($true))
    $fontSample = "port=18789" + [char]10 + "name=18789"
    $null = $transcript.GetType().GetMethod('Append').Invoke($transcript, @($fontSample, $true))
    $typography = $assembly.GetType('RouterFirmwareInstaller.UiTypography', $true)
    foreach ($font in $typography.GetMethod('TerminalFonts').Invoke($null, $null)) {
        $layout.TerminalFont = $font
        $typography.GetMethod('SetFontResources').Invoke($null, @($window, $layout))
        $terminal.RefreshAppearance()
        $window.UpdateLayout()
        $emphasized = $view.GetOrConstructVisualLine($output.Document.GetLineByNumber(1)).TextLines[0]
        $regular = $view.GetOrConstructVisualLine($output.Document.GetLineByNumber(2)).TextLines[0]
        Assert ([Math]::Abs($emphasized.Width - $regular.Width) -lt 0.01) "Result colors keep tabular columns aligned in $font"
    }

    Write-Output 'SSH transcript, diagnostic highlighting, inline prompt redraw, keyboard routing, and command hover passed.'
}
finally {
    [System.Windows.Forms.Cursor]::Position = $savedCursor
    $window.Close()
    $files.Dispose()
    $app.Shutdown()
}
