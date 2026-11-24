"""Build the empty iStoreOS overlay seed with e2fsprogs on Linux."""

import gzip
from pathlib import Path
import subprocess
import tempfile


ASSETS = Path(__file__).resolve().parent
SCRIPT = 'upper/etc/uci-defaults/zz-router-installer'
SLOT = b'ROUTER_FIRMWARE_PRESET_V1\n'
BLOCK = 4096


def main():
    with tempfile.TemporaryDirectory(prefix='router-overlay-') as temporary:
        staging = Path(temporary)
        tree = staging / 'tree'
        script = tree / SCRIPT
        script.parent.mkdir(parents=True)
        (tree / 'work').mkdir()
        script.write_bytes(SLOT.ljust(BLOCK, b'P'))
        script.chmod(0o600)
        image = staging / 'overlay.img'
        subprocess.run(['mke2fs', '-q', '-F', '-t', 'ext4', '-L', 'etc', '-b', str(BLOCK),
                        '-O', '^orphan_file', '-E', 'root_owner=0:0,lazy_itable_init=0,lazy_journal_init=0',
                        '-d', str(tree), str(image), '16M'], check=True)
        inodes = ['upper', 'upper/etc', 'upper/etc/uci-defaults', SCRIPT, 'work']
        batch = staging / 'debugfs.txt'
        batch.write_text(''.join(f'set_inode_field /{name} {field} 0\n'
                                 for name in inodes for field in ('uid', 'gid')), encoding='ascii')
        subprocess.run(['debugfs', '-w', '-f', str(batch), str(image)], check=True)
        subprocess.run(['e2fsck', '-fn', str(image)], check=True)

        raw = image.read_bytes()
        offset = raw.index(SLOT)
        if offset % BLOCK or raw.count(SLOT) != 1 or raw[offset:offset + BLOCK] != SLOT.ljust(BLOCK, b'P'):
            raise ValueError('The first-boot script must occupy exactly one unique allocated filesystem block.')
        (ASSETS / 'istore-overlay.img.gz').write_bytes(gzip.compress(raw, compresslevel=9, mtime=0))
        print(f'Overlay template: {len(raw)} bytes, script at byte {offset}.')


if __name__ == '__main__':
    main()
