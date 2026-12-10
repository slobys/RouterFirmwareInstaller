# Run from Windows PowerShell in STA mode after build-windows.ps1.
param([string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

function Assert($condition, [string]$message) {
    if (!$condition) { throw $message }
}

function Find-Visual([System.Windows.DependencyObject]$root, [scriptblock]$match) {
    if (& $match $root) { return $root }
    for ($i = 0; $i -lt [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($root); $i++) {
        $child = Find-Visual ([System.Windows.Media.VisualTreeHelper]::GetChild($root, $i)) $match
        if ($null -ne $child) { return $child }
    }
}

$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Binary).Path)
$flags = [Reflection.BindingFlags]'Public, NonPublic, Instance, Static'
function New-InstallerObject([string]$name, [object[]]$arguments) {
    $ctor = $assembly.GetType("RouterFirmwareInstaller.$name", $true).GetConstructors($flags) |
        Where-Object {$_.GetParameters().Length -eq $arguments.Count} | Select-Object -First 1
    for ($i = 0; $i -lt $arguments.Count; $i++) {
        $arguments[$i] = $arguments[$i].PSObject.BaseObject
    }
    $ctor.Invoke($arguments)
}

$sample = @'
---
name: fixture
description: HIDDEN-METADATA
---

# 文档标题

带有 **粗体**、*斜体* 和 `命令` 的段落。

3. 第一项
   - 子列表
4. 第二项

> 引用内容

```sh
echo '<tag>'
```

| 属性 | 值 |
| --- | --- |
| 状态 | 正常 |

[网页](https://example.invalid) [禁止自动打开](file:///C:/Windows)

<b>字面 HTML</b>
'@

$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('rfi-markdown-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($testRoot)
$app = [System.Windows.Application]::new()
$app.ShutdownMode = 'OnExplicitShutdown'
$files = New-InstallerObject 'FirmwareFiles' @()
$window = $null
$timer = $null
try {
    $catalog = $assembly.GetType('RouterFirmwareInstaller.FirmwareCatalog', $true).GetMethod('Load').Invoke($null, $null)
    $installer = New-InstallerObject 'InstallerWindow' @($catalog, $files, $testRoot)
    $installer.GetType().GetField('startupCheckStarted', $flags).SetValue($installer, $true)
    $window = $installer.GetType().GetProperty('Window', $flags).GetValue($installer)
    $window.WindowStartupLocation = 'Manual'
    $window.Left = -16000
    $window.Top = -16000
    $window.ShowInTaskbar = $false
    $window.Show()
    $assembly.GetType('RouterFirmwareInstaller.EmbeddedSshEditor', $true).GetMethod('EnsureLoaded').Invoke($null, $null)
    $layout = $installer.GetType().GetField('layout', $flags).GetValue($installer)
    $snapshot = New-InstallerObject 'SshFileSnapshot' @('fixture', $false, [Text.Encoding]::UTF8.GetBytes($sample))
    $editorType = $assembly.GetType('RouterFirmwareInstaller.SshFileEditor', $true)
    $writeType = $editorType.GetMethod('Show').GetParameters()[6].ParameterType
    $noWrite = [System.Management.Automation.LanguagePrimitives]::ConvertTo({throw 'Read-only preview must not write'}, $writeType)

    $script:dialogFailure = $null
    $script:checked = $false
    $timer = [System.Windows.Threading.DispatcherTimer]::new()
    $timer.Interval = [TimeSpan]::FromMilliseconds(40)
    $timer.add_Tick({
        $dialog = $app.Windows | Where-Object {$_.Title -eq '远端文件编辑' -and $_.IsVisible} | Select-Object -First 1
        if (!$dialog) { return }
        $timer.Stop()
        try {
            $reader = Find-Visual $dialog { param($node) $node -is [System.Windows.Controls.FlowDocumentScrollViewer] }
            Assert ($reader -and $reader.IsVisible) 'A Markdown file should open in the preview'
            $menu = $reader.ContextMenu
            $menuSource = [System.Windows.DependencyPropertyHelper]::GetValueSource($reader, [System.Windows.FrameworkElement]::ContextMenuProperty)
            Assert ($menu -and $menu.Style -eq $dialog.FindResource('ThemedContextMenu')) "Markdown menu style mismatch (value source $($menuSource.BaseValueSource))"
            Assert ($menu.Items[0].Command -eq [System.Windows.Input.ApplicationCommands]::Copy -and
                $menu.Items[0].CommandTarget -eq $reader) 'The Markdown copy command should target the reader'
            Assert ($menu.Items[2].Command.CanExecute($null, $reader)) 'Select all should be available in the Markdown reader'
            $document = $reader.Document
            $body = [System.Windows.Documents.TextRange]::new($document.ContentStart, $document.ContentEnd).Text
            Assert ($document.Blocks.FirstBlock -is [System.Windows.Documents.Paragraph]) 'First visible block is a heading'
            Assert ($document.Blocks.FirstBlock.FontWeight -eq [System.Windows.FontWeights]::SemiBold) 'The heading is formatted'
            Assert ($body.Contains('文档标题') -and !$body.Contains('# 文档标题')) 'The heading marker is removed'
            Assert (!$body.Contains('HIDDEN-METADATA') -and !$body.Contains('**粗体**')) 'YAML and inline delimiters are not part of the preview'
            $para = $document.Blocks.FirstBlock.NextBlock
            Assert ([bool]($para.Inlines | Where-Object {$_.FontWeight -eq [System.Windows.FontWeights]::Bold})) 'Strong emphasis is formatted'
            Assert ([bool]($para.Inlines | Where-Object {$_.FontStyle -eq [System.Windows.FontStyles]::Italic})) 'Italic emphasis is formatted'
            $list = $document.Blocks | Where-Object {$_ -is [System.Windows.Documents.List]} | Select-Object -First 1
            Assert ($list.StartIndex -eq 3 -and $list.ListItems.Count -eq 2) 'Ordered list numbering is preserved'
            Assert ([bool]($list.ListItems.FirstListItem.Blocks | Where-Object {$_ -is [System.Windows.Documents.List]})) 'Nested list stays nested'
            Assert ([bool]($document.Blocks | Where-Object {$_ -is [System.Windows.Documents.Table]})) 'Tables use native cells'
            Assert ($body.Contains("echo '<tag>'") -and $body.Contains('字面 HTML')) 'Code and literal HTML remain visible as text'
            $links = @($document.Blocks | Where-Object {$_ -is [System.Windows.Documents.Paragraph]} |
                ForEach-Object {$_.Inlines} | Where-Object {$_ -is [System.Windows.Documents.Hyperlink]})
            Assert ($links.Count -eq 1 -and $links[0].NavigateUri.Scheme -eq 'https') 'Only web links are actionable'

            $source = Find-Visual $dialog { param($node) $node -is [System.Windows.Controls.RadioButton] -and $node.Content -eq '源码' }
            $source.IsChecked = $true
            $dialog.UpdateLayout()
            $editor = Find-Visual $dialog { param($node) $node.GetType().FullName -eq 'ICSharpCode.AvalonEdit.TextEditor' }
            Assert ($editor.IsVisible -and $editor.Text -ceq $sample -and $editor.IsReadOnly) 'Switching views preserves all source bytes and read-only state'
            Assert ($editor.TextArea.ContextMenu.Items[1].InputGestureText -eq 'Ctrl+C') 'The source menu should display the copy shortcut'
            Assert ([System.Windows.Media.TextOptions]::GetTextFormattingMode($editor.TextArea.TextView) -eq 'Ideal' -and
                [System.Windows.Media.TextOptions]::GetTextRenderingMode($editor.TextArea.TextView) -eq 'Grayscale' -and
                $editor.WordWrap) 'The file editor inherits smooth text rendering and still wraps source lines'
            $script:checked = $true
        }
        catch { $script:dialogFailure = $_ }
        finally { $dialog.Close() }
    })
    $timer.Start()
    $null = $editorType.GetMethod('Show').Invoke($null, @($window, $layout, 'fixture', '/test', 'SKILL.md', $snapshot, $noWrite))
    if ($script:dialogFailure) { throw $script:dialogFailure }
    Assert $script:checked 'The editor regression test inspected the actual dialog'
    Write-Output 'Markdown default view, formatting, links and original source passed.'
}
finally {
    if ($timer) { $timer.Stop() }
    if ($window) { $window.Close() }
    $files.Dispose()
    $app.Shutdown()
}
