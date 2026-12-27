"""Exercise both import passes and the real shell wrappers with a stand-in Wine."""

import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

from authority import PROGRAM, START
from cloud_archive import PAIR
import room


SETTINGS = ('name=新地图 co-op\ntheme=1\nseed=-2147483648\nduration=3\npopulation=5\n'
            'scale=6\nspread=2\ntypes=1\nextras=1\nquick=2\n').encode('utf-8')

CLR = r'''01b4:err:eventlog:ReportEventW L"Application: They Are Billions Unofficial Multiplayer Mod.exe\n"
01b4:err:eventlog:ReportEventW L"Framework Version: v4.0.30319\n"
01b4:err:eventlog:ReportEventW L"Description: The process was terminated due to an internal error in the .NET Runtime at IP 00006FFFFC89C60C (00006FFFFC890000) with exit code 80131506.\n"
'''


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
prefix = Path(os.environ['WINEPREFIX'])
assert not (prefix / 'dirty').exists()
assert not Path('dirty').exists()
with open(os.environ['TRACE'] + '-prefixes', 'a') as trace:
    trace.write(str(prefix) + '\n')
if phase in os.environ['CRASH'].split() and (failure == 'twice' or
        Path(os.environ['TRACE']).read_text().splitlines().count(phase) == 1):
    (prefix / 'dirty').touch()
    Path('dirty').touch()
    root = Path(os.environ['SETTINGS']).parent.parent
    if failure == 'cancel': (root / 'cancel.request').touch()
    if failure == 'published': (root / 'prepared').mkdir()
    if failure == 'advance': (folder / 'hashes.bin').write_bytes(b'1')
    if failure == 'checkpoint': (folder / 'checkpoint').mkdir()
    if failure == 'signal':
        import signal
        os.kill(int(os.environ['SUPERVISOR']), signal.SIGTERM)
    if phase == 'new':
        (folder / 'settings.txt').write_bytes(b'dirty copy')
    else:
        (folder / 'session.zxsav').write_bytes(b'dirty copy')
    Path('logs').mkdir(exist_ok=True)
    log = Path('logs') / ('TABMP_record_woven_' + args[args.index('--instance') + 1] + '.log')
    log.write_text('CLOUD IMPORT phase=new ticks=0' if failure == 'completed' else 'crash diagnostic\n')
    print(os.environ['CLR'], end='', file=sys.stderr)
    sys.exit(2)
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
                        SETTINGS=str(self.source / 'settings.txt'), CRASH='', CLR=CLR)

    def invoke(self):
        return subprocess.run(['bash', '-c', 'export SUPERVISOR=$$; exec bash "$@"', 'test',
                               Path(__file__).with_name('cloud-prepare.sh'), self.game, self.cloud],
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

    def test_only_the_exact_wine_framework_crash_matches(self):
        console = self.cloud / 'output.log'
        for suffix in (CLR, CLR.replace('\n', '\r\n'), CLR.rstrip()):
            console.write_text('x' * 8192 + '\n' + suffix)
            self.assertTrue(room.import_clr_crash(2, console))
        for code in (0, 1, 3, 20, 21, 124, 137, -15):
            self.assertFalse(room.import_clr_crash(code, console))
        for text in ('80131506', CLR.splitlines()[-1], CLR + 'later error\n', CLR.replace('80131506', '80131507'),
                     CLR.replace('01b4:', '01b5:', 1), CLR.replace('Mod.exe', 'Other.exe'),
                     CLR.replace(r'\n"', '"'), CLR.replace('v4.0.30319', 'v2.0.50727')):
            console.write_text(text)
            self.assertFalse(room.import_clr_crash(2, console))

    def test_new_map_cold_retry_keeps_evidence_and_clean_input(self):
        self.settings_only()
        self.env['CRASH'] = 'new'
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.trace.read_text().splitlines(), ['new', 'new'])
        self.assertIn('CLR 80131506', result.stdout)
        prefixes = Path(str(self.trace) + '-prefixes').read_text().splitlines()
        self.assertEqual(len(set(prefixes)), 2)
        self.assertFalse(any(Path(p).exists() for p in prefixes))
        self.assertEqual((self.source / 'settings.txt').read_bytes(), SETTINGS)
        self.assertEqual((self.output / 'session.zxsav').read_bytes(), b'generated')
        logs, = self.cloud.glob('prepare-logs-*')
        self.assertEqual((logs / 'first/new.log').read_text(), CLR)
        saved, = (logs / 'first/engine').glob('*.log')
        self.assertEqual(saved.read_text(), 'crash diagnostic\n')
        self.assertTrue((logs / 'new.log').exists())

    def test_failed_prepare_reuses_only_completed_conversion(self):
        self.slot.write_text('原始地图 (1)')
        self.env['CRASH'] = 'prepare'
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.trace.read_text().splitlines(), ['convert', 'prepare', 'prepare'])
        self.assertEqual((self.output / 'session.zxsav').read_bytes(), b'resaved')
        self.assertEqual((self.source / 'session.zxsav').read_bytes(), b'original')

    def test_only_one_retry_per_import_even_with_two_phases(self):
        self.slot.write_text('原始地图 (1)')
        self.env['CRASH'] = 'convert prepare'
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.trace.read_text().splitlines(), ['convert', 'convert', 'prepare'])
        self.assertFalse(self.output.exists())
        self.assertEqual(result.stdout.count('CLR 80131506'), 2)
        self.assertEqual((self.source / 'session.zxsav').read_bytes(), b'original')

    def test_repeat_crash_does_not_loop_or_discard_notes(self):
        self.env.update(CRASH='prepare', FAIL='twice')
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.trace.read_text().splitlines(), ['prepare', 'prepare'])
        self.assertFalse(self.output.exists())
        logs, = self.cloud.glob('prepare-logs-*')
        for folder in (logs, logs / 'first'):
            self.assertEqual((folder / 'prepare.log').read_text(), CLR)

    def test_crash_after_journal_checkpoint_or_receipt_is_not_retried(self):
        for failure in ('advance', 'checkpoint', 'completed'):
            with self.subTest(failure=failure):
                self.env.update(CRASH='prepare', FAIL=failure)
                result = self.invoke()
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual(self.trace.read_text().splitlines(), ['prepare'])
                self.assertFalse(self.output.exists())
                self.trace.unlink()
                logs, = self.cloud.glob('prepare-logs-*')
                logs.rename(self.cloud.parent / failure)

    def test_concurrent_publication_prevents_a_second_launch(self):
        self.env.update(CRASH='prepare', FAIL='published')
        self.assertNotEqual(self.invoke().returncode, 0)
        self.assertEqual(self.trace.read_text().splitlines(), ['prepare'])
        self.assertFalse(any(self.output.iterdir()))

    def test_cancellation_prevents_retry(self):
        self.env.update(CRASH='prepare', FAIL='cancel')
        self.assertEqual(self.invoke().returncode, 130)
        self.assertEqual(self.trace.read_text().splitlines(), ['prepare'])
        self.assertFalse(self.output.exists())

    def test_signal_during_crash_still_reaps_wine_without_retry(self):
        self.env.update(CRASH='prepare', FAIL='signal')
        (self.game.parent / 'wineserver').write_text('#!/bin/sh\necho "$1" >> "$TRACE-stopped"\n')
        self.assertEqual(self.invoke().returncode, 130)
        self.assertEqual(Path(str(self.trace) + '-stopped').read_text(), '-w\n')
        self.assertEqual(self.trace.read_text().splitlines(), ['prepare'])
        self.assertFalse(self.output.exists())

    def test_failed_shutdown_must_not_spawn_a_second_wine(self):
        self.env.update(CRASH='prepare')
        (self.game.parent / 'wineserver').write_text('#!/bin/sh\nexit 1\n')
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn('CLR 80131506', result.stdout)
        self.assertIn('wineserver', result.stderr)
        self.assertEqual(self.trace.read_text().splitlines(), ['prepare'])
        self.assertFalse(self.output.exists())
        saved, = self.cloud.glob('prepare-logs-*/first/engine/*.log')
        self.assertEqual(saved.read_text(), 'crash diagnostic\n')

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
