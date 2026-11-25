$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$build = Join-Path $root '.build/windows'
$dist = Join-Path $root 'dist'
$null = New-Item -ItemType Directory -Path $build, $dist -Force
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) { throw 'The .NET Framework x64 C# compiler was not found.' }

$output = Join-Path $dist 'RouterFirmwareInstaller.exe'
$staged = Join-Path $build 'RouterFirmwareInstaller.exe'
$catalog = Join-Path $root 'web/catalog.json'
$manifest = Join-Path $root 'desktop/installer.manifest'
$layout = Join-Path $root 'desktop/InstallerWindow.xaml'
$overlay = Join-Path $root 'desktop/assets/istore-overlay.img.gz'
$presets = Join-Path $root 'desktop/assets/firstboot-profiles.json.gz'
$logo = Join-Path $root 'desktop/assets/router-firmware-logo.png'
$icon = Join-Path $root 'desktop/assets/router-firmware.ico'
$fontDirectory = Join-Path $root 'desktop/assets/fonts'
$fontResources = Join-Path $build 'RouterFirmwareInstaller.g.resources'
$resources = [System.Resources.ResourceWriter]::new($fontResources)
try {
    foreach ($font in @('regular.ttf', 'semibold.ttf')) {
        $resources.AddResource("fonts/$font", [IO.File]::OpenRead((Join-Path $fontDirectory $font)), $true)
    }
}
finally { $resources.Dispose() }
$framework = Split-Path -Parent $compiler
$wpf = Join-Path $framework 'WPF'
$sources = @('FirmwareCatalog.cs', 'FirmwareFiles.cs', 'FirstBoot.cs', 'InstallerWindow.cs', 'RawMedia.cs', 'WindowsMedia.cs') |
    ForEach-Object { Join-Path $root "desktop/$_" }
$compilerArgs = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
    "/reference:$wpf\PresentationFramework.dll", "/reference:$wpf\PresentationCore.dll", "/reference:$wpf\WindowsBase.dll",
    "/reference:$framework\System.Xaml.dll", '/reference:System.Net.Http.dll',
    '/reference:System.Web.Extensions.dll', '/reference:System.Management.dll', "/out:$staged", "/win32manifest:$manifest", "/win32icon:$icon",
    "/resource:$layout,InstallerLayout", "/resource:$catalog,FirmwareCatalog",
    "/resource:$overlay,FirstBootOverlay", "/resource:$presets,FirstBootProfiles", "/resource:$logo,InstallerLogo",
    "/resource:$fontResources,RouterFirmwareInstaller.g.resources", "/resource:$fontDirectory/OFL.txt,UiFontLicense") + $sources
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "Windows build failed with exit code $LASTEXITCODE." }
Copy-Item -LiteralPath $staged -Destination $output -Force
Get-FileHash -LiteralPath $output -Algorithm SHA256 | Format-List
