"""Open the firmware panel on the local machine."""

import argparse
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
import webbrowser


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--port', type=int, default=8765)
    parser.add_argument('--no-browser', action='store_true')
    args = parser.parse_args()
    public = Path(__file__).resolve().parent / 'web'
    handler = partial(SimpleHTTPRequestHandler, directory=str(public))
    try:
        server = ThreadingHTTPServer(('127.0.0.1', args.port), handler)
    except (OSError, OverflowError) as error:
        parser.exit(1, f'无法打开本地面板：{error}\n可通过 --port 8766 指定另一个端口。\n')
    with server:
        url = f'http://127.0.0.1:{server.server_port}/'
        print(f'固件面板：{url}  (Ctrl+C 退出)', flush=True)
        if not args.no_browser:
            webbrowser.open(url)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            pass


if __name__ == '__main__':
    main()
