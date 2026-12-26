"""Exercise the host SSH transfer with synthetic save pairs and no game files."""

from io import BytesIO
import os
from pathlib import Path
import stat
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch
import warnings
import zipfile

import cloud_archive as cloud


FILES = {'session.zxsav': b'world', 'session.zxcheck': b'check', 'slot.txt': '上海 5 人'.encode()}
GAME = ('name=上海 co-op 1\ntheme=1\nseed=\nduration=0\npopulation=0\nscale=4\n'
        'spread=0\ntypes=0\nextras=0\nquick=0\n').encode()


def package(files=None, method=zipfile.ZIP_DEFLATED):
    data = BytesIO()
    with zipfile.ZipFile(data, 'w', method) as archive:
        for name, content in (FILES.items() if files is None else files):
            archive.writestr(name, content)
    return data.getvalue()


class CloudArchiveTest(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.dest = self.root / 'private'

    def reject(self, data):
        with self.assertRaises((ValueError, zipfile.BadZipFile)):
            cloud.upload(self.dest, BytesIO(data))
        self.assertFalse(self.dest.exists())

    def cli(self, action):
        return subprocess.run([sys.executable, '-B', cloud.__file__, action, self.dest],
                              input=package(), capture_output=True, timeout=10)

    def test_new_settings_exact_encoding_order_and_size(self):
        parsed = cloud.validate_settings(GAME)
        self.assertEqual(parsed['name'], '上海 co-op 1')
        self.assertEqual(parsed['seed'], '')
        for bad in (b'', b'\xef\xbb\xbf' + GAME, b'\xff' + GAME, GAME[:-1], GAME + b'\n',
                    GAME.replace(b'\n', b'\r\n'), GAME.replace(b'\n', b'\0', 1), GAME + b'other=1\n',
                    GAME.replace(b'seed=\n', b''), GAME.replace(b'seed=', b'seed'), GAME.replace(b'seed=', b'theme='),
                    GAME.replace(b'theme=1\nseed=\n', b'seed=\ntheme=1\n'), GAME.replace(b'name=', b'Name=')):
            with self.subTest(data=bad), self.assertRaises(ValueError):
                cloud.new_room(self.dest, BytesIO(bad))
        self.assertFalse(self.dest.exists())
        huge = BytesIO(GAME * 100)
        with self.assertRaises(ValueError):
            cloud.new_room(self.dest, huge)
        self.assertEqual(huge.tell(), 2049)
        cloud.new_room(self.dest, BytesIO(GAME))
        self.assertEqual(self.dest.stat().st_mode & 0o777, 0o700)
        settings = self.dest / 'settings.txt'
        self.assertEqual(list(self.dest.iterdir()), [settings])
        self.assertEqual(settings.stat().st_mode & 0o777, 0o600)
        self.assertEqual(settings.read_bytes(), GAME)
        with self.assertRaises(FileExistsError):
            cloud.new_room(self.dest, BytesIO(GAME))
        self.assertEqual(settings.read_bytes(), GAME)

    def test_new_settings_name_seed_and_game_options(self):
        def change(key, value):
            current = cloud.validate_settings(GAME)[key]
            return GAME.replace(f'{key}={current}\n'.encode(), f'{key}={value}\n'.encode())

        valid = {
            'name': ('上海', 'A', 'TABMP co-op', 'A' * 16),
            'seed': ('', '1', '0', '-1', '-2147483648', '2147483647'),
            'theme': '123456', 'duration': '0123', 'population': '012345', 'scale': '45678',
            'spread': '012', 'types': '01', 'extras': '01', 'quick': '012',
        }
        for key, values in valid.items():
            for value in values:
                self.assertEqual(cloud.validate_settings(change(key, value))[key], value)
        invalid = {
            'name': ('', 'A' * 17, ' A', 'A ', 'a/b', 'a\\b', 'a$b', 'a_b', 'a=b', 'a\tb', '🧟'),
            'seed': ('-2147483649', '2147483648', '1.5', ' 1', '+1', '１', '1;true'),
            'theme': ('0', '7'), 'duration': '4', 'population': '6', 'scale': ('0', '3', '9'),
            'spread': '3', 'types': '2', 'extras': '2', 'quick': '3',
        }
        for key, values in invalid.items():
            for value in [*values, *(() if key in ('name', 'seed') else ('', '01', '-1', '０'))]:
                with self.subTest(key=key, value=value), self.assertRaises(ValueError):
                    cloud.validate_settings(change(key, value))

    def test_ssh_pipe_roundtrip_preserves_names_permissions_and_private_files(self):
        upload = self.cli('upload')
        self.assertEqual((upload.returncode, upload.stdout, upload.stderr), (0, b'', b''))
        self.assertEqual(self.dest.stat().st_mode & 0o777, 0o700)
        self.assertCountEqual([p.name for p in self.dest.iterdir()], FILES)
        for name, data in FILES.items():
            self.assertEqual((self.dest / name).read_bytes(), data)
            self.assertEqual((self.dest / name).stat().st_mode & 0o777, 0o600)
        (self.dest / 'private.log').write_bytes(b'private')
        send = self.cli('send')
        self.assertEqual((send.returncode, send.stderr), (0, b''))
        with zipfile.ZipFile(BytesIO(send.stdout)) as archive:
            self.assertEqual(archive.namelist(), ['TABMP_Rec.zxsav', 'TABMP_Rec.zxcheck'])
            self.assertEqual(archive.read('TABMP_Rec.zxsav'), b'world')
            self.assertEqual(archive.read('TABMP_Rec.zxcheck'), b'check')
        for action in ('upload', 'invalid'):
            result = self.cli(action)
            self.assertNotEqual(result.returncode, 0)
            self.assertTrue(result.stderr)
            self.assertNotIn(str(self.dest).encode(), result.stderr)
            self.assertEqual(result.stdout, b'')
        self.assertEqual((self.dest / 'private.log').read_bytes(), b'private')

    def test_slot_keeps_exact_name_and_rejects_unsafe_windows_names(self):
        for name in ('广州 II 1.2', '上海\u3000二', '🎮 1', 'Com10', 'A' * cloud.MAX_STEM):
            self.assertEqual(cloud.validate_slot(name.encode()), name)
        for name in ('', '.', '..', 'a.', ' a', 'a ', 'a\n', 'a\r', 'a\0b', 'a\t', '\ufeffname',
                     'a\u202eb', 'a\u2028b', 'x' * (cloud.MAX_STEM + 1), '你' * 83, 'con',
                     'PRN.bar', 'Nul .data', 'aux', 'cOnOut$', 'COM1', 'lpt².a', 'CLOCK$',
                     *(f'x{char}y' for char in '<>:"/\\|?*')):
            with self.subTest(name=name), self.assertRaises(ValueError):
                cloud.validate_slot(name.encode())
        for bad in (b'\xff', b'../secret', b'CON', b'bad\n', b'a:b'):
            self.reject(package({**FILES, 'slot.txt': bad}.items()))

    def test_reject_missing_duplicate_extra_or_misnamed_entries_and_links(self):
        items = list(FILES.items())
        self.reject(package(items[1:]))
        self.reject(package(items + [('extra', b'x')]))
        with warnings.catch_warnings():
            warnings.simplefilter('ignore', UserWarning)
            self.reject(package(items[:2] + [items[0]]))
        for name in ('../out', 'C:/out', '/out', 'session.zxsav:out', 'dir\\session.zxsav',
                     'SESSION.ZXSAV', 'session.zxsav/', 'session.zxsav.'):
            self.reject(package([(name, b'x'), *items[1:]]))
        for attrs in (stat.S_IFLNK << 16, stat.S_IFIFO << 16, stat.S_IFDIR << 16, 0x400, 0x10):
            entry = zipfile.ZipInfo('session.zxsav')
            entry.external_attr = attrs
            self.reject(package([(entry, b'x'), *items[1:]]))
        self.assertFalse(list(self.root.iterdir()))

    def test_bounded_zip_and_entries_crc_and_cleanup(self):
        data = package(method=zipfile.ZIP_STORED)
        self.reject(data[:-1])
        self.reject(data.replace(b'checkPK', b'wrongPK', 1))
        self.reject(data.replace(b'session.zxsav', b'session\0zxsav'))
        self.reject(package({**FILES, 'session.zxcheck': b''}.items()))
        huge_directory = bytearray(data)
        struct.pack_into('<I', huge_directory, len(data) - 10, 1 << 30)
        self.reject(huge_directory)
        raw = sum(map(len, FILES.values()))
        for limit, size in [('MAX_FILE', 4), ('MAX_RAW', raw - 1), ('MAX_ZIP', len(data) - 1)]:
            with patch.object(cloud, limit, size):
                self.reject(data)
        with patch.multiple(cloud, MAX_FILE=5, MAX_RAW=raw, MAX_ZIP=len(data)):
            cloud.upload(self.dest, BytesIO(data))
        self.assertEqual((self.dest / 'session.zxsav').read_bytes(), b'world')
        for limit, size in [('MAX_FILE', 4), ('MAX_RAW', 9), ('MAX_ZIP', 1)]:
            output = BytesIO()
            with patch.object(cloud, limit, size), self.assertRaises(ValueError):
                cloud.send(self.dest, output)
            self.assertFalse(output.getvalue())

    def test_no_traversal_existing_directories_or_linked_inputs(self):
        real = self.root / 'real'
        real.mkdir()
        self.dest.symlink_to(real, target_is_directory=True)
        for path in (real, self.dest, self.dest / 'new', real / '..' / 'new'):
            with self.assertRaises((OSError, ValueError)):
                cloud.upload(path, BytesIO(package()))
        self.assertFalse(list(real.iterdir()))
        for name in cloud.PAIR:
            (real / name).write_bytes(b'data')
        with self.assertRaises(ValueError):
            cloud.send(self.dest, BytesIO())
        verify = real / 'session.zxcheck'
        verify.unlink()
        for kind in ('missing', 'symlink', 'hardlink', 'empty', 'fifo'):
            if kind == 'symlink':
                verify.symlink_to(real / 'session.zxsav')
            elif kind == 'hardlink':
                os.link(real / 'session.zxsav', verify)
            elif kind == 'empty':
                verify.touch()
            elif kind == 'fifo':
                os.mkfifo(verify)
            output = BytesIO()
            with self.subTest(kind=kind), self.assertRaises((OSError, ValueError)):
                cloud.send(real, output)
            self.assertEqual(output.getvalue(), b'')
            verify.unlink(missing_ok=True)
