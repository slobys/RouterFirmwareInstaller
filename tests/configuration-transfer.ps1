param([string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'))

$ErrorActionPreference = 'Stop'
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('rfi-transfer-' + [Guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($testRoot)
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$wpf = Join-Path (Split-Path $compiler) 'WPF'
$check = Join-Path $testRoot 'ConfigurationTransferCheck.exe'
& $compiler /nologo /platform:x64 /codepage:65001 "/out:$check" "/reference:$wpf\PresentationFramework.dll" `
    "/reference:$wpf\PresentationCore.dll" "/reference:$wpf\WindowsBase.dll" /reference:Microsoft.CSharp.dll `
    /reference:System.Xaml.dll /reference:System.Web.Extensions.dll (Join-Path $PSScriptRoot 'ConfigurationTransferCheck.cs')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $check (Resolve-Path -LiteralPath $Binary).Path $testRoot
exit $LASTEXITCODE
