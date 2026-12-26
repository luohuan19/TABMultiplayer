"""Exercise both import passes and the real shell wrappers with a stand-in Wine."""

import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

from authority import PROGRAM, START
from cloud_archive import PAIR


SETTINGS = ('name=新地图 co-op\ntheme=1\nseed=-2147483648\nduration=3\npopulation=5\n'
            'scale=6\nspread=2\ntypes=1\nextras=1\nquick=2\n').encode('utf-8')


WINE = r'''#!/usr/bin/env python3
import os
from pathlib import Path
import sys
args = sys.argv
assert '--record' in args and args[args.index('--max-ticks') + 1] == '1'
assert '--multicore' in args
assert os.environ['TABMP_ENGINE_PROBE'] == 'headless-record'
assert Path(os.environ['WINEPREFIX']) != Path(os.environ['ORIGINAL_PREFIX'])
phase = os.environ['TABMP_CLOUD_IMPORT']
folder = Path(args[args.index('--continue') + 1][2:].replace(chr(92), '/'))
with open(os.environ['TRACE'], 'a') as trace:
    trace.write(phase + '\n')
failure = os.environ.get('FAIL')
if phase == 'new':
    assert sorted(p.name for p in folder.iterdir()) == ['settings.txt']
    assert (folder / 'settings.txt').read_bytes() == Path(os.environ['SETTINGS']).read_bytes()
    assert not (folder.parent / 'slot.txt').exists()
    assert all('新地图' not in arg for arg in args)
    if failure == 'locked': sys.exit(3)
    for ext in ['zxsav', 'zxcheck']:
        (folder / ('session.' + ext)).write_bytes(b'generated')
else:
    assert sorted(p.name for p in folder.iterdir()) == ['session.zxcheck', 'session.zxsav']
if phase == 'convert':
    assert (folder.parent / 'slot.txt').read_text() == '原始地图 (1)'
    checkpoint = folder / 'checkpoint'
    checkpoint.mkdir()
    for ext in ['zxsav', 'zxcheck']:
        (checkpoint / ('session.' + ext)).write_bytes(b'resaved')
else:
    assert phase in ('prepare', 'new')
    for name in ['header.txt', 'grid.bin', 'start.bin']:
        (folder / name).write_bytes((folder / 'session.zxsav').read_bytes())
    if failure != 'sequential':
        (folder / 'header.txt').write_bytes(b'updateorder=tiles\r\n')
    if failure == 'missing': (folder / 'grid.bin').unlink()
    if failure == 'advanced': (folder / 'hashes.bin').write_bytes(b'advanced')
    if failure == 'crash': sys.exit(3)
logs = Path('logs')
logs.mkdir(exist_ok=True)
instance = args[args.index('--instance') + 1]
marker = '' if failure == 'unverified' else 'CLOUD IMPORT phase=' + phase + ' ticks=0'
(logs / ('TABMP_record_woven_' + instance + '.log')).write_text(marker + '\n')
'''


@skipUnless(os.name == 'posix', 'requires Bash and a simulated Wine prefix')
class CloudPrepareTest(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name)
        self.cloud = root / '云存档'
        self.source = self.cloud / 'input'
        self.source.mkdir(parents=True)
        self.slot = self.source / 'slot.txt'
        self.slot.write_bytes(b'TABMP_Rec')
        self.output = self.cloud / 'prepared'
        for name in PAIR:
            (self.source / name).write_bytes(b'original')
        self.game = root / 'game directory'
        self.game.mkdir()
        (self.game / 'TheyAreBillions.exe').write_bytes(b'game')
        for name in PROGRAM:
            (root / name).write_bytes(b'program')
        for name, text in [('wine', WINE), ('wineserver', '#!/bin/sh\nexit 0\n')]:
            (root / name).write_text(text)
            (root / name).chmod(0o755)
        prefix = root / 'prefix'
        (prefix / 'drive_c/users/wine/Documents').mkdir(parents=True)
        (prefix / 'dosdevices').mkdir()
        (prefix / 'dosdevices/c:').symlink_to('../drive_c')
        (prefix / 'system.reg').touch()
        self.trace = root / 'trace'
        self.env = dict(os.environ, PATH=str(root) + ':' + os.environ['PATH'],
                        TABMP_PROBE_BIN=str(root), WINEPREFIX=str(prefix),
                        TRACE=str(self.trace), ORIGINAL_PREFIX=str(prefix), FAIL='',
                        SETTINGS=str(self.source / 'settings.txt'))

    def invoke(self):
        return subprocess.run(['bash', Path(__file__).with_name('cloud-prepare.sh'), self.game, self.cloud],
                              env=self.env, text=True, capture_output=True, timeout=10)

    def test_original_pair_is_resaved_then_reloaded_without_ticks(self):
        self.slot.write_text('原始地图 (1)', encoding='utf-8')
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.trace.read_text().splitlines(), ['convert', 'prepare'])
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()},
                         {name: b'updateorder=tiles\r\n' if name == 'header.txt' else b'resaved' for name in START})
        self.assertEqual((self.source / 'session.zxsav').read_bytes(), b'original')
        self.assertNotEqual(self.invoke().returncode, 0)
        self.assertEqual((self.output / 'session.zxsav').read_bytes(), b'resaved')

    def test_recording_slot_is_loaded_once(self):
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.trace.read_text().splitlines(), ['prepare'])
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()},
                         {name: b'updateorder=tiles\r\n' if name == 'header.txt' else b'original' for name in START})

    def settings_only(self):
        for file in self.source.iterdir():
            file.unlink()
        (self.source / 'settings.txt').write_bytes(SETTINGS)

    def test_new_map_uses_only_settings_and_publishes_only_five_start_files(self):
        self.settings_only()
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.trace.read_text().splitlines(), ['new'])
        self.assertEqual({p.name: p.read_bytes() for p in self.output.iterdir()},
                         {name: b'updateorder=tiles\r\n' if name == 'header.txt' else b'generated' for name in START})
        self.assertEqual((self.source / 'settings.txt').read_bytes(), SETTINGS)

    def test_mixed_or_invalid_map_options_are_rejected_before_wine(self):
        (self.source / 'settings.txt').write_bytes(SETTINGS)
        self.assertNotEqual(self.invoke().returncode, 0)
        self.settings_only()
        (self.source / 'settings.txt').write_bytes(SETTINGS.replace(b'quick=2', b'quick=3'))
        self.assertNotEqual(self.invoke().returncode, 0)
        self.assertFalse(self.trace.exists())
        self.assertFalse(self.output.exists())

    def test_locked_theme_cannot_fall_back_to_another_map(self):
        self.settings_only()
        self.env['FAIL'] = 'locked'
        self.assertNotEqual(self.invoke().returncode, 0)
        self.assertEqual(self.trace.read_text().splitlines(), ['new'])
        self.assertFalse(self.output.exists())

    def test_rejected_slot_does_not_reach_wine(self):
        self.slot.write_bytes(b'../wrong')
        self.assertNotEqual(self.invoke().returncode, 0)
        self.assertFalse(self.trace.exists())
        self.assertFalse(self.output.exists())

    def test_failed_or_advanced_recording_is_never_published(self):
        for failure in ('missing', 'advanced', 'unverified', 'crash', 'sequential'):
            with self.subTest(failure=failure):
                self.env['FAIL'] = failure
                self.assertNotEqual(self.invoke().returncode, 0)
                self.assertFalse(self.output.exists())
                self.assertEqual((self.source / 'session.zxsav').read_bytes(), b'original')
