# Verify the packaged preset's WAN activation with an isolated shell fixture.
param([string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'), [string]$Distro = 'Ubuntu')

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Binary).Path)
$flags = [Reflection.BindingFlags]'NonPublic, Static, Instance'
$type = $assembly.GetType('RouterFirmwareInstaller.FirstBootSettings', $true)
$scriptMethod = $type.GetMethod('Script', $flags)
$settings = $type.GetMethod('Parse', $flags).Invoke($null, @('192.168.250.248/28', 'fixture-password', 'fixture-password'))
$withoutPppoe = [Text.Encoding]::UTF8.GetString([byte[]]$scriptMethod.Invoke($settings, $null))
if ($withoutPppoe.Contains('ubus')) { throw 'A LAN-only preset must leave WAN activation alone.' }

$maxQuoted = [string]::new([char]39, 128)
$type.GetMethod('SetPppoe', $flags).Invoke($settings, @($maxQuoted, $maxQuoted))
$generated = [byte[]]$scriptMethod.Invoke($settings, $null)
if ($generated.Length -ge 4096) { throw 'A valid maximum-length preset exceeds the image slot.' }
$preset = [Text.Encoding]::UTF8.GetString($generated)
$start = $preset.IndexOf("`n(`n    ubus")
$end = $preset.LastIndexOf("`nexit 0`n#")
if ($start -lt 0 -or $end -le $start) { throw 'The preset is missing its WAN activation block.' }

$shell = @'
set -eu
log=$(mktemp)
trap 'rm -f "$log"' EXIT
uci() { printf '%s\n' "$configured"; }
jsonfilter() { cat; }
logger() { :; }
ubus() {
    case "$*" in
        *' wait_for network') [ "$state" != offline ] ;;
        *' call network.interface.wan status')
            case "$state" in
                up) printf 'pppoe\ntrue\n' ;;
                dhcp) printf 'dhcp\ntrue\n' ;;
                *) return 1 ;;
            esac
            ;;
        *' call network reload') echo reload >> "$log" ;;
        *' call network.interface.wan up') echo up >> "$log" ;;
        *) return 1 ;;
    esac
}

activate() {
'@
$checks = @'
    wait
}

for state in missing dhcp up offline changed; do
    configured=pppoe
    if [ "$state" = changed ]; then configured=dhcp; fi
    : > "$log"
    activate
    expected=''
    case "$state" in missing|dhcp) expected=$(printf 'reload\nup');; esac
    [ "$(cat "$log")" = "$expected" ] || { echo "Unexpected WAN activation for $state" >&2; exit 1; }
done
echo 'PPPoE activation, late netifd configuration, and maximum preset length passed.'
'@

$file = [IO.Path]::GetTempFileName()
try {
    $program = $shell + $preset.Substring($start, $end - $start) + "`n" + $checks + "`n"
    [IO.File]::WriteAllText($file, $program.Replace("`r`n", "`n"), [Text.UTF8Encoding]::new($false))
    $path = (& wsl.exe -d $Distro -e wslpath -a $file).Trim()
    if ($LASTEXITCODE -ne 0 -or !$path) { throw 'Could not resolve the test script in WSL.' }
    & wsl.exe -d $Distro -e sh $path
    if ($LASTEXITCODE -ne 0) { throw 'PPPoE activation regression test failed.' }
}
finally { Remove-Item -LiteralPath $file }
