"""Isolated password and host-key fixture for flash-ssh-handoff.ps1 (requires Paramiko)."""

import re
import socket
import sys
import threading
import time
from pathlib import Path

import paramiko

root = Path(sys.argv[1])
root.mkdir(parents=True, exist_ok=True)
keys = [paramiko.RSAKey.generate(2048), paramiko.RSAKey.generate(2048)]


class Server(paramiko.ServerInterface):
    def __init__(self, generation):
        self.generation = generation
        self.exec = threading.Event()
        self.command = b''

    def get_allowed_auths(self, username):
        return 'password'

    def check_auth_password(self, username, password):
        result = username == 'root' and password == 'Local-fixture-SSH!42'
        with (root / 'auth.log').open('a') as log:
            log.write(f'{self.generation} {result}\n')
        return paramiko.AUTH_SUCCESSFUL if result else paramiko.AUTH_FAILED

    def check_channel_request(self, kind, chanid):
        return paramiko.OPEN_SUCCEEDED if kind == 'session' else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def check_channel_pty_request(self, *args):
        return True

    def check_channel_exec_request(self, channel, command):
        self.command = command
        self.exec.set()
        return True

    def check_global_request(self, kind, message):
        if kind == 'keepalive@openssh.com' and (root / 'delay-keepalive').exists():
            (root / 'keepalive-start').touch()
            time.sleep(17)
            (root / 'keepalive-end').touch()
        return False


def serve(client):
    try:
        (root / 'drop-next-connection').unlink()
    except FileNotFoundError:
        pass
    else:
        client.close()
        return
    generation = 1 if (root / 'rotate').exists() else 0
    with paramiko.Transport(client) as transport:
        transport.add_server_key(keys[generation])
        server = Server(generation)
        try:
            transport.start_server(server=server)
            channel = transport.accept(8)
            if channel is None or not server.exec.wait(5):
                return
            ready = re.search(rb'ROUTER_SSH_READY_[0-9a-f]{32}', server.command)
            if ready:
                channel.sendall(b'\r\n' + ready[0] + b'\r\nroot@fixture:~# ')
                while data := channel.recv(4096):
                    with (root / 'terminal-input.log').open('ab') as log:
                        log.write(data)
                    channel.sendall(data)
            else:
                frame = re.search(rb'RFI_FILE_[0-9a-f]{32}', server.command)
                if frame:
                    while channel.recv(4096):
                        pass
                    if b'/proc/uptime' in server.command:
                        if (root / 'fail-monitor').exists():
                            channel.sendall_stderr(b'Fixture sample unavailable\n')
                            channel.send_exit_status(1)
                            channel.close()
                            return
                        try:
                            (root / 'slow-monitor').unlink()
                        except FileNotFoundError:
                            pass
                        else:
                            time.sleep(9.5)
                        payload = b'/fixture\x00uptime 120.0 90.0\nload 0.1 0.2 0.3\n'
                    elif b'for f in .[!.]*' in server.command:
                        payload = b'/fixture\x00example.txt\x00f\x0012\t123\t-rw-r--r--\t0\t0\troot\troot\x00'
                    else:
                        payload = b'FILE_OK\n'
                    channel.sendall(frame[0] + b'\n' + payload)
            channel.send_exit_status(0)
            channel.close()
        except (EOFError, OSError, paramiko.SSHException):
            pass


with socket.socket() as listener:
    listener.bind(('127.0.0.1', 0))
    listener.listen()
    (root / 'port').write_text(str(listener.getsockname()[1]))
    while True:
        client, _ = listener.accept()
        threading.Thread(target=serve, args=(client,), daemon=True).start()
