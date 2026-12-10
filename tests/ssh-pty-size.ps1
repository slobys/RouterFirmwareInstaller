# Optional Windows integration check requiring a WSL distribution with Python 3 and stty.
param(
    [string]$Binary = (Join-Path $PSScriptRoot '../dist/RouterFirmwareInstaller.exe'),
    [string]$Distribution
)

$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $Binary).Path)
$session = $assembly.GetType('RouterFirmwareInstaller.SshSession', $true)
$setup = $session.GetField('TerminalSizeSetup', [Reflection.BindingFlags]'NonPublic, Static').GetRawConstantValue()
$encoded = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($setup))
$wslOptions = @()
if ($Distribution) { $wslOptions += @('--distribution', $Distribution) }

@'
import base64
import fcntl
import os
import pty
import struct
import subprocess
import sys
import termios

setup = base64.b64decode(sys.argv[1]).decode()
empty_size = 'stty() { if [ "$1" = size ]; then return 1; fi; command stty "$@"; }; '
for rows, columns, prefix, expected in (
    (0, 0, '', '24 80'),
    (24, 0, '', '24 80'),
    (0, 80, '', '24 80'),
    (0, 0, empty_size, '24 80'),
    (31, 108, '', '31 108'),
):
    master, slave = pty.openpty()
    try:
        fcntl.ioctl(slave, termios.TIOCSWINSZ, struct.pack('HHHH', rows, columns, 0, 0))
        tty_size = subprocess.check_output(['sh', '-c', prefix + setup + 'command stty size'], stdin=slave, text=True)
        assert tty_size.strip() == expected, (rows, columns, tty_size)
    finally:
        os.close(slave)
        os.close(master)

result = subprocess.run(['sh', '-c', setup + 'printf ok'], stdin=subprocess.DEVNULL,
                        capture_output=True, text=True, check=True)
assert result.stdout == 'ok' and result.stderr == '', result
print('Zero PTY dimensions recovered, valid dimensions kept, and non-PTY input remained quiet.')
'@ | & wsl.exe @wslOptions --exec python3 - $encoded
if ($LASTEXITCODE -ne 0) { throw 'SSH PTY size checks failed.' }
