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
$sshLayout = Join-Path $root 'desktop/SshPanel.xaml'
$sshWorkspace = Join-Path $root 'desktop/SshWorkspace.xaml'
$sshFiles = Join-Path $root 'desktop/SshFilesPane.xaml'
$sshFavorites = Join-Path $root 'desktop/SshFavoritesPane.xaml'
$sshAskpass = Join-Path $build 'SshAskpass.exe'
$editorVersion = '6.3.1.120'
$editorCache = Join-Path $build "avalonedit-$editorVersion"
$null = New-Item -ItemType Directory -Path $editorCache -Force
$editorPackage = Join-Path $editorCache "avalonedit.$editorVersion.nupkg"
$editorDigest = '8AC3E5AA2BB6178D92CBE72C7900A683FAB0AEE66A8EAFA481611C444DBEE3E3'
if (!(Test-Path -LiteralPath $editorPackage) -or (Get-FileHash -LiteralPath $editorPackage).Hash -ne $editorDigest) {
    Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/avalonedit/$editorVersion/avalonedit.$editorVersion.nupkg" -OutFile $editorPackage
}
if ((Get-FileHash -LiteralPath $editorPackage).Hash -ne $editorDigest) { throw 'AvalonEdit package SHA-256 mismatch.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$editorDll = Join-Path $editorCache 'ICSharpCode.AvalonEdit.dll'
$editorArchive = [IO.Compression.ZipFile]::OpenRead($editorPackage)
try { [IO.Compression.ZipFileExtensions]::ExtractToFile($editorArchive.GetEntry('lib/net462/ICSharpCode.AvalonEdit.dll'), $editorDll, $true) }
finally { $editorArchive.Dispose() }
$markdownCache = Join-Path $build 'markdown'
$null = New-Item -ItemType Directory -Path $markdownCache -Force
$markdownPackages = @(
    @('Markdig', '1.6.0', '5A41668881B286AA531AD37B5C9D4C88BF68DA5DF1CEC9F128F4FCE08E510BB2'),
    @('System.Memory', '4.6.3', '26078AEB758C9AE985E8BF851F973026061DA6A5EB4837204D0C2D2204C72955'),
    @('System.Buffers', '4.6.1', 'B00451E91D016FBEC091AD1E361F3A7015E1D91D4047F7E48A74455B2A673D79'),
    @('System.Numerics.Vectors', '4.6.1', '2BC500A86DCB02F2032D6D877F9E2D6E9E4A79080E57239B4198679D4031F2C7'),
    @('System.Runtime.CompilerServices.Unsafe', '6.1.2', '5F6A7F53AF3465F92BEB6DA873EBE0E496206C313313B98BADEE4355A6B25937')
)
$markdownArgs = foreach ($entry in $markdownPackages) {
    $assembly, $release, $digest = $entry
    $id = $assembly.ToLowerInvariant()
    $package = Join-Path $markdownCache "$id.$release.nupkg"
    if (!(Test-Path -LiteralPath $package) -or (Get-FileHash -LiteralPath $package).Hash -ne $digest) {
        Invoke-WebRequest -UseBasicParsing -Uri "https://api.nuget.org/v3-flatcontainer/$id/$release/$id.$release.nupkg" -OutFile $package
    }
    if ((Get-FileHash -LiteralPath $package).Hash -ne $digest) { throw "$assembly package SHA-256 mismatch." }
    $dll = Join-Path $markdownCache "$assembly.dll"
    $archive = [IO.Compression.ZipFile]::OpenRead($package)
    try { [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry("lib/net462/$assembly.dll"), $dll, $true) }
    finally { $archive.Dispose() }
    "/reference:$dll"
    "/resource:$dll,Markdown.$assembly.dll"
}
$overlay = Join-Path $root 'desktop/assets/istore-overlay.img.gz'
$presets = Join-Path $root 'desktop/assets/firstboot-profiles.json.gz'
$logo = Join-Path $root 'desktop/assets/router-firmware-logo.png'
$icon = Join-Path $root 'desktop/assets/router-firmware.ico'
$fontDirectory = Join-Path $root 'desktop/assets/fonts'
$fontResources = Join-Path $build 'RouterFirmwareInstaller.g.resources'
$resources = [System.Resources.ResourceWriter]::new($fontResources)
try {
    foreach ($font in @('regular.ttf', 'semibold.ttf', 'DejaVuSansMono.ttf', 'DejaVuSansMono-Bold.ttf')) {
        $resources.AddResource("fonts/$($font.ToLowerInvariant())", [IO.File]::OpenRead((Join-Path $fontDirectory $font)), $true)
    }
}
finally { $resources.Dispose() }
$framework = Split-Path -Parent $compiler
$wpf = Join-Path $framework 'WPF'
& $compiler '/nologo' '/target:winexe' '/platform:x64' '/optimize+' "/out:$sshAskpass" (Join-Path $root 'desktop/SshAskpass.cs')
if ($LASTEXITCODE -ne 0) { throw "SSH askpass build failed with exit code $LASTEXITCODE." }
$sources = @('FirmwareCatalog.cs', 'FirmwareFiles.cs', 'FirmwareLibrary.cs', 'FirstBoot.cs', 'InstallerWindow.cs', 'RawMedia.cs', 'WindowsMedia.cs',
    'SshSession.cs', 'SshPanel.cs', 'SshWorkspace.cs', 'SshWorkspaceStore.cs', 'SshDialogs.cs', 'SshRemoteFiles.cs',
    'SshFilesPane.cs', 'WindowsFileIconConverter.cs', 'SshFileEditor.cs', 'MarkdownPreview.cs', 'SshFavoritesPane.cs',
    'SshFileBatch.cs', 'SshContextMenu.cs', 'SshEditor.cs', 'SshSystemMonitor.cs', 'OfflinePluginInstaller.cs',
    'NaiLinkInstaller.cs', 'LuciPluginInstaller.cs', 'OfflinePluginDialog.cs',
    'InstallerLayout.cs', 'InstallerTheme.cs', 'InstallerDialog.cs', 'LocalFolderPicker.cs', 'TerminalAppearance.cs',
    'TerminalNativeRaster.cs', 'TerminalNativeTextLayer.cs', 'NativeUiDrawing.cs', 'UiTypography.cs', 'InstallerUpdates.cs',
    'PortableConfiguration.cs') |
    ForEach-Object { Join-Path $root "desktop/$_" }
$compilerArgs = @('/nologo', '/target:winexe', '/platform:x64', '/optimize+', '/codepage:65001',
    "/reference:$wpf\PresentationFramework.dll", "/reference:$wpf\PresentationCore.dll", "/reference:$wpf\WindowsBase.dll",
    "/reference:$framework\System.Xaml.dll", '/reference:System.Net.Http.dll',
    '/reference:System.Web.Extensions.dll', '/reference:System.Management.dll', '/reference:System.Security.dll',
    "/reference:$editorDll", "/resource:$editorDll,AvalonEditAssembly", "/resource:$root/desktop/assets/AvalonEdit-LICENSE.txt,AvalonEditLicense",
    "/out:$staged", "/win32manifest:$manifest", "/win32icon:$icon",
    "/resource:$layout,InstallerLayout", "/resource:$catalog,FirmwareCatalog",
    "/resource:$sshLayout,SshPanelLayout", "/resource:$sshAskpass,SshAskpass",
    "/resource:$sshWorkspace,SshWorkspaceLayout", "/resource:$sshFiles,SshFilesLayout", "/resource:$sshFavorites,SshFavoritesLayout",
    "/resource:$root/desktop/assets/offline-openwrt.sh,OfflineOpenWrt",
    "/resource:$root/desktop/assets/plugin-remove.sh,OfflinePluginRemove",
    "/resource:$root/desktop/assets/nailink-offline.sh,NaiLinkOffline",
    "/resource:$root/desktop/assets/luci-plugin-offline.sh,LuciPluginOffline",
    "/resource:$root/desktop/assets/luci-plugin-packages.tsv,LuciPluginPackages",
    "/resource:$root/desktop/assets/passwall2-packages.tsv,PassWall2Packages",
    "/resource:$overlay,FirstBootOverlay", "/resource:$presets,FirstBootProfiles", "/resource:$logo,InstallerLogo",
    "/resource:$fontResources,RouterFirmwareInstaller.g.resources", "/resource:$fontDirectory/OFL.txt,UiFontLicense",
    "/resource:$fontDirectory/DejaVu-LICENSE.txt,MonoFontLicense",
    "/resource:$root/desktop/assets/Markdown-LICENSE.txt,MarkdownLicense") + $markdownArgs + $sources
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "Windows build failed with exit code $LASTEXITCODE." }
Copy-Item -LiteralPath $staged -Destination $output -Force
$receipt = Get-FileHash -LiteralPath $output -Algorithm SHA256
Set-Content -LiteralPath (Join-Path $dist 'SHA256SUMS.txt') -Encoding ascii -Value ($receipt.Hash.ToLowerInvariant() + '  RouterFirmwareInstaller.exe')
$receipt | Format-List
