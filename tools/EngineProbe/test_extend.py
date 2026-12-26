"""Exercise all three authority runs and the publication checks without Wine."""

from contextlib import redirect_stdout
from io import StringIO
from pathlib import Path
import struct
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch

from authority import START
from benchmark import COMMAND_FIELDS
from check_replay import ROW
from extend import INPUTS, extend, main
from roundtrip import BATCH, COMMAND, ENTITY, HEADER


def hashes(n):
    return b''.join(ROW.pack(tick, *range(65)) for tick in range(n))


def boundary(n):
    return HEADER.pack(-1, n, 1) + struct.pack('<qi', 17, 1) + ENTITY.pack(3, 12, 0, n)


class ExtensionTest(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.source = self.root / 'source'
        self.source.mkdir()
        self.orders = BATCH.pack(1, 0, 1) + COMMAND.pack(1, 2, 1, 1, 69) + bytes(69)
        self.files = {name: name.encode() for name in INPUTS}
        self.files.update({'hashes.bin': hashes(2), 'commands.bin': self.orders,
                           'probe-replayed.bin': boundary(2)})
        for name, data in self.files.items():
            (self.source / name).write_bytes(data)
        self.start = self.root / 'start'
        self.start.mkdir()
        for name in START:
            (self.start / name).write_bytes(self.files[name])
        self.calls = []

    def simulate(self, args, **kwargs):
        work, ticks, option = args[-3:]
        n = int(ticks)
        env = kwargs['env']
        self.assertEqual((env['TABMP_PROBE_VIEW'], env['TABMP_PROBE_LIVE']), ('0', '0'))
        self.assertEqual(env['TABMP_PROBE_SPECTATOR'], '0')
        settings = ' '.join(f'{k}={env["TABMP_PROBE_" + k.upper()]}' for k in ('workers', 'baseline', 'paced'))
        self.calls.append((work.name, n, option, settings))
        inputs = START if option == '--sample' else INPUTS
        self.assertEqual({p.name for p in work.iterdir()}, {*inputs, 'console.log'})
        for name in inputs:
            self.assertFalse((work / name).samefile(self.source / name))
        sampled = option == '--sample' or (work.name == 'verify' and self.calls[-2][2] == '--sample')
        tick = 11 if sampled else 1
        replay = work / 'replay-test'
        replay.mkdir()
        (replay / 'hashes.bin').write_bytes(hashes(n))
        (replay / 'probe-replayed.bin').write_bytes(boundary(n))
        lines = ['HEADLESS platform selected', 'HEADLESS images=1 drawRequests=1 bitmaps=1',
                 'Recorded start state applied: 0 values corrected on 1 entities (0 missing here, 0 only here, 0 with a different component layout)',
                 "World grid vs the recording: 2 cells differed - replaced with the recording's: grid 1 (512x512): 2 cells differ",
                 'CLOCK PROBE took over at 0, thread=1', f'PROBE HUD tick={tick} player=1 kind=2 seq=1',
                 'HEADLESS images=1 drawRequests=1 bitmaps=1',
                 f'CLOCK PROBE tick={n} advanced={n} elapsedMs={40*n}']
        if option in ('--extend', '--sample'):
            (replay / 'commands.bin').write_bytes(BATCH.pack(tick, 0, 1) + self.orders[BATCH.size:])
            label = 'SAMPLE GENERATED seed=451 orders=1' if sampled else 'EXTEND GENERATED prefix=2'
            lines += ['ORDER PREP enabled=0 methods=0 elapsedUs=0',
                      f'{label} ticks={n} workers=3', f'AUTH COMPLETE ticks={n} slot=0']
        else:
            lines += ['ORDER PREP enabled=0 methods=0 elapsedUs=0' if work.name == 'prefix'
                      else 'ORDER PREP enabled=1 methods=12 elapsedUs=120',
                      f'BENCH START {settings}', f'BENCH END tileWorkers=3 sorted={n} skipped=0',
                      f'Replay finished: MATCH: all {n} compared ticks (0..{n-1})']
            rows = ''.join(f'{i},30000,{40000*(i+1)}\n' for i in range(n))
            (replay / 'benchmark.csv').write_text('tick,work_us,elapsed_us\n' + rows)
            (replay / 'commands.csv').write_text(','.join(COMMAND_FIELDS) + f'\n{tick},1,2,1,100,20,5,0,0,3,0,0\n')
        (replay / 'probe-replay.log').write_text('\n'.join(lines))
        return replay

    def test_only_publish_after_independent_proof(self):
        with patch('extend.subprocess.run', self.simulate), redirect_stdout(StringIO()) as out:
            result = extend(self.root, self.source, self.root, 5, workers=3, paced=True)
        self.assertEqual(self.calls, [('prefix', 2, '--benchmark', 'workers=3 baseline=1 paced=0'),
                                      ('generate', 5, '--extend', 'workers=3 baseline=1 paced=0'),
                                      ('verify', 5, '--benchmark', 'workers=3 baseline=0 paced=1')])
        self.assertEqual(result.name, 'verified')
        self.assertIn('EXTENSION verified 5 ticks, 3 without new input', out.getvalue())
        self.assertEqual({p.name: p.read_bytes() for p in self.source.iterdir()}, self.files)
        self.assertEqual({p.name: p.read_bytes() for p in result.iterdir()},
                         {**self.files, 'hashes.bin': hashes(5), 'probe-replayed.bin': boundary(5)})

    def test_no_extension_on_invalid_length(self):
        with patch('extend.subprocess.run') as run, redirect_stdout(StringIO()):
            for n in (1, 2, 100001):
                with self.assertRaises(ValueError):
                    extend(self.root, self.source, self.root, n)
            run.assert_not_called()

    def test_sample_only_from_start_and_verify_independently(self):
        argv = ['extend', str(self.root), str(self.start), str(self.root), '--from-start',
                '--ticks', '240', '--workers', '3', '--paced']
        with patch('sys.argv', argv), patch('extend.subprocess.run', self.simulate), redirect_stdout(StringIO()) as out:
            main()
        self.assertEqual(self.calls, [('generate', 240, '--sample', 'workers=3 baseline=1 paced=0'),
                                      ('verify', 240, '--benchmark', 'workers=3 baseline=0 paced=1')])
        self.assertIn('SAMPLE verified 240 ticks, 1 bot orders', out.getvalue())
        result, = self.root.glob('extension-*/verified')
        self.assertEqual({p.name for p in self.start.iterdir()}, set(START))
        self.assertEqual((result / 'commands.bin').read_bytes(), BATCH.pack(11, 0, 1) + self.orders[BATCH.size:])
        self.assertEqual((result / 'hashes.bin').read_bytes(), hashes(240))
        self.assertEqual((result / 'probe-replayed.bin').read_bytes(), boundary(240))

    def test_sample_rejects_mixed_inputs_and_invalid_length(self):
        with patch('extend.subprocess.run') as run, redirect_stdout(StringIO()):
            for directory, n in [(self.source, 240), (self.start, 239), (self.start, 100001)]:
                with self.assertRaises(ValueError):
                    extend(self.root, directory, self.root, n, from_start=True)
            (self.start / 'replay-existing').mkdir()
            with self.assertRaises(ValueError):
                extend(self.root, self.start, self.root, 240, from_start=True)
            run.assert_not_called()

    def test_sample_rejects_invalid_journal_and_unverified_result(self):
        for stage, name, bad in [
            ('generate', 'commands.bin', b''),
            ('generate', 'commands.bin', self.orders),
            ('generate', 'commands.bin', BATCH.pack(11, 0, 1) + COMMAND.pack(2, 2, 1, 1, 69) + bytes(69)),
            ('generate', 'commands.bin', BATCH.pack(11, 0, 1) + COMMAND.pack(1, 1, 1, 1, 69) + bytes(69)),
            ('generate', 'probe-replay.log', b'seed=451'),
            ('generate', 'probe-replay.log', b'ORDER PREP enabled=0'),
            ('generate', 'probe-replay.log', b'PROBE HUD'),
            ('verify', 'hashes.bin', hashes(240)[:-1] + b'\xff'),
            ('verify', 'probe-replayed.bin', boundary(239)),
        ]:
            def damage(args, **kwargs):
                replay = self.simulate(args, **kwargs)
                if replay.parent.name == stage:
                    path = replay / name
                    path.write_bytes(path.read_bytes().replace(bad, b'MISSING') if name.endswith('.log') else bad)

            self.calls.clear()
            with self.subTest(stage=stage, name=name), patch('extend.subprocess.run', damage), \
                    redirect_stdout(StringIO()) as out:
                with self.assertRaises(ValueError):
                    extend(self.root, self.start, self.root, 240, workers=3, from_start=True)
                self.assertEqual(self.calls[-1][0], stage)
                self.assertNotIn('SAMPLE verified', out.getvalue())
                self.assertNotIn('MATCH ticks=240', out.getvalue())
                self.assertEqual(list(self.root.glob('extension-*/verified')), [])

    def test_reject_partial_and_divergent_results(self):
        for stage, name, invalid in [
            ('prefix', 'probe-replayed.bin', boundary(1)),
            ('generate', '../header.txt', b'changed'),
            ('generate', 'commands.bin', self.orders[:-1] + b'\x01'),
            ('generate', 'hashes.bin', hashes(5)[:-1]),
            ('generate', 'hashes.bin', hashes(2)[:-1] + b'\xff' + hashes(5)[2*ROW.size:]),
            ('generate', 'probe-replay.log', b''),
            ('generate', 'probe-replay.log', b'Applying the recorded start state failed'),
            ('verify', 'hashes.bin', hashes(5)[:-1] + b'\xff'),
            ('verify', '../hashes.bin', hashes(5)[:-1]),
            ('verify', 'probe-replayed.bin', boundary(4)),
            ('verify', 'commands.csv', b''),
        ]:
            def damaged(args, **kwargs):
                replay = self.simulate(args, **kwargs)
                if replay.parent.name == stage:
                    (replay / name).write_bytes(invalid)

            self.calls.clear()
            with self.subTest(stage=stage, name=name), patch('extend.subprocess.run', damaged), \
                    redirect_stdout(StringIO()) as out:
                with self.assertRaises(ValueError):
                    extend(self.root, self.source, self.root, 5, workers=3)
                self.assertEqual(self.calls[-1][0], stage)
                self.assertNotIn('EXTENSION verified', out.getvalue())
                self.assertNotIn('MATCH ticks=5', out.getvalue())
                self.assertEqual(list(self.root.glob('extension-*/verified')), [])
