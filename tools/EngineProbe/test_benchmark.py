"""Validate benchmark inputs, timing accounting and replay checks without Wine."""

from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
from pathlib import Path
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch

from authority import START
from benchmark import (check_journal, check_native_seats, intervals, live_readers, main, prepare, read_commands, read_live,
                       read_timings, read_view, rolling_tps, summary, timed_orders, verify)
from check_replay import ROW
from roundtrip import BATCH, COMMAND, ENTITY, HEADER

FIELDS = 'tick,player,kind,seq,dispatch_us,deferred_us,lookup_us,overlap_us,diagnose_us,hud_us,site_us,refund_us\n'
WARM = 'ORDER PREP enabled=1 methods=37 elapsedUs=12345'
COLD = 'ORDER PREP enabled=0 methods=0 elapsedUs=0'
SMOOTH = 'PACE SMOOTH advanced=1 maxLeadUs=7000'
VIEW_FIELDS = 'tick,rows,bytes,encode_us,decode_us\n'
VIEW_HASH = 3554543661169652019  # One all-zero entity.
VIEW_KEY = struct.pack('<i4sqqQQi20x', 60, b'TMV1', 0, -1, 0, VIEW_HASH, 1)
LIVE_HEADER = 'seat,frames,keys,skipped,final,count,hash,bytes,max_queue,connections,nacks\n'
PUBLISH = 'VIEW PUBLISH ticks=2 p95Us=81 maxUs=81'
LIVE_HASH = '0123456789ABCDEF'


def copy_frame(tick):
    return struct.pack('<i4sqqQQiBi', 45, b'TMV1', tick, tick-1, VIEW_HASH, VIEW_HASH, 1, 0, 1)


def order(tick=1, player=1, kind=2, seq=1, payload=bytes(69)):
    return BATCH.pack(tick, 0, 1) + COMMAND.pack(player, kind, seq, seq, len(payload)) + payload


def batch(*commands):
    return BATCH.pack(1, 0, len(commands)) + b''.join(command[BATCH.size:] for command in commands)


class BenchmarkTest(TestCase):
    def test_native_fanout_requires_exact_receipts(self):
        line = ('NATIVE FANOUT seats=5 rttMs=40 ticks=360 bytes=18350000 acks=1800 '
                'p95Us=42000 maxUs=70000 maxPending=3,3,2,3,3')
        self.assertIsNone(check_native_seats('', 360, 0, 40))
        self.assertEqual(check_native_seats('[INF] ' + line + '\r\n', 360, 5, 40), line)
        for bad in ('', line + '\n' + line, line.replace('acks=1800', 'acks=1799'),
                    line.replace('ticks=360', 'ticks=359'), line.replace('bytes=18350000', 'bytes=42'),
                    line.replace('seats=5', 'seats=4'), line.replace('rttMs=40', 'rttMs=0'),
                    line.replace('maxUs=70000', 'maxUs=10'), line[:-2], line[:-1] + '0', line[:-1] + '361'):
            with self.subTest(summary=bad), self.assertRaises(ValueError):
                check_native_seats(bad, 360, 5, 40)
        with self.assertRaises(ValueError):
            check_native_seats(line, 360, 0, 0)

    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.world = self.root / 'world-0'
        self.journal = self.world / 'replay-reference'
        self.journal.mkdir(parents=True)
        for name in START:
            (self.world / name).write_bytes(name.encode())
        self.final = HEADER.pack(-1, 7, 1) + struct.pack('<qi', 17, 1) + ENTITY.pack(3, 12, 0, 0)
        self.hashes = b''.join(ROW.pack(i, *range(65)) for i in range(2))
        (self.journal / 'commands.bin').write_bytes(order())
        (self.journal / 'hashes.bin').write_bytes(self.hashes)
        (self.journal / 'probe-replayed.bin').write_bytes(self.final)

    def result(self, work, mode, prep=COLD):
        replay = work / 'replay-new'
        replay.mkdir()
        lines = [
            'HEADLESS platform selected',
            'Recorded start state applied: 3 values corrected on 1 entities (0 missing here, 0 only here, 1 with a different component layout)',
            'World grid vs the recording: identical: grid 1 (512x512): 0 cells differ; terrain resource map identical',
            'HEADLESS images=10 drawRequests=200 bitmaps=1',
            'CLOCK PROBE took over at 0, thread=1',
            f'03:01:20.999 [INF] [T1] {prep}',
            f'03:01:21.000 [INF] [T1] BENCH START {mode}',
            'PROBE HUD tick=1 player=1 kind=2 seq=1',
            'BENCH END tileWorkers=2 sorted=2 skipped=0',
            'HEADLESS images=10 drawRequests=200 bitmaps=1',
            'CLOCK PROBE tick=2 advanced=2 elapsedMs=80',
            'Replay finished: MATCH: all 2 compared ticks (0..1)',
        ]
        (replay / 'probe-replay.log').write_text('\n'.join(lines))
        (replay / 'benchmark.csv').write_text('tick,work_us,elapsed_us\n0,30000,30000\n1,20000,80000\n',
                                               encoding='utf-8-sig')
        (replay / 'commands.csv').write_text(FIELDS + '1,1,2,1,100,50,20,0,0,80,0,0\n', encoding='utf-8-sig')
        (replay / 'probe-replayed.bin').write_bytes(self.final)
        (replay / 'hashes.bin').write_bytes(self.hashes)
        return replay

    def test_runner_uses_fresh_private_copies_and_checks_requested_mode(self):
        cases = [([], ('0', '0', '0'), '0', WARM),
                 (['--workers', '2', '--baseline', '--paced'], ('2', '1', '1'), '0', COLD),
                 (['--workers', '2', '--cold'], ('2', '0', '0'), '1', COLD),
                 (['--paced', '--smooth'], ('0', '0', '1'), '0', WARM),
                 (['--paced', '--smooth', '--view-stream'], ('0', '0', '1'), '0', WARM)]
        for extra, expected, cold, prep in cases:
            def run(args, **kwargs):
                work = args[3]
                self.assertEqual(args[-2:], ['2', '--benchmark'])
                self.assertEqual({p.name for p in work.iterdir()},
                                 {*START, 'commands.bin', 'hashes.bin', 'console.log'})
                self.assertFalse((work / 'commands.bin').samefile(self.journal / 'commands.bin'))
                settings = ['workers', 'baseline', 'paced']
                values = [kwargs['env']['TABMP_PROBE_' + name.upper()] for name in settings]
                self.assertEqual(tuple(values), expected)
                self.assertEqual(kwargs['env']['TABMP_PROBE_COLD'], cold)
                smooth = '--smooth' in extra
                self.assertEqual(kwargs['env']['TABMP_PROBE_SMOOTH'], str(int(smooth)))
                view = '--view-stream' in extra
                self.assertEqual(kwargs['env']['TABMP_PROBE_VIEW'], str(int(view)))
                self.assertEqual(kwargs['env']['TABMP_PROBE_LIVE'], '0')
                self.assertEqual(kwargs['env']['TABMP_PROBE_SPECTATOR'], '0')
                self.assertEqual(kwargs['env']['TABMP_PROBE_ROOM_TIMING'], '0')
                mode = ' '.join(f'{k}={v}' for k, v in zip(settings, values))
                replay = self.result(work, mode, prep + ('\n' + SMOOTH if smooth else ''))
                if view:
                    (replay / 'view.bin').write_bytes(VIEW_KEY + copy_frame(1))
                    (replay / 'view.csv').write_text(VIEW_FIELDS + '0,1,60,30,1\n1,1,45,5,10\n')

            argv = ['benchmark', str(self.root), str(self.world), str(self.root), *extra]
            with patch('sys.argv', argv), patch('benchmark.subprocess.run', run), redirect_stdout(StringIO()) as out, \
                    patch.dict('os.environ', TABMP_PROBE_VIEW='1', TABMP_PROBE_LIVE='6', TABMP_PROBE_SPECTATOR='1'):
                main()
                self.assertIn(prep, out.getvalue())
                self.assertEqual(SMOOTH in out.getvalue(), '--smooth' in extra)
                self.assertEqual('VIEW ticks=2 keyBytes=60 deltaAvgBytes=45.00 steadyFiveAt30Mbps=0.0588 '
                                 'encodeP95Us=30 decodeP95Us=10' in out.getvalue(), '--view-stream' in extra)
                self.assertIn('FIRST tick=1 player=1 kind=2 seq=1 dispatch_us=100', out.getvalue())
                self.assertIn('MATCH ticks=2 orders=1', out.getvalue())
                self.assertIn('work_tps=40.000 actual_tps=25.000', out.getvalue())
                self.assertNotIn('AFTER30', out.getvalue())
                self.assertNotIn('INTERVAL', out.getvalue())
                self.assertNotIn('ROLLING', out.getvalue())
        self.assertEqual(len(list(self.root.glob('benchmark-*'))), len(cases))
        self.assertEqual((self.journal / 'hashes.bin').read_bytes(), self.hashes)

    def test_room_timing_omits_only_periodic_snapshots(self):
        command = ['benchmark', str(self.root), str(self.world), str(self.root), '--room-timing']
        with patch('sys.argv', command), redirect_stderr(StringIO()), self.assertRaises(SystemExit):
            main()
        for failure in ('log', 'snapshot', 'hashes', 'final', None):
            def engine(args, **kwargs):
                self.assertEqual(kwargs['env']['TABMP_PROBE_ROOM_TIMING'], '1')
                replay = self.result(args[3], 'workers=0 baseline=0 paced=1', WARM)
                if failure != 'log':
                    with (replay / 'probe-replay.log').open('a') as log:
                        log.write('\nBENCH ROOM TIMING periodicSnapshots=0\n')
                (replay / 'snaps.bin').write_bytes(b'x' if failure == 'snapshot' else b'')
                if failure == 'hashes':
                    (replay / 'hashes.bin').write_bytes(self.hashes[:-1] + b'x')
                if failure == 'final':
                    (replay / 'probe-replayed.bin').write_bytes(b'different')

            with self.subTest(failure=failure), patch('sys.argv', command + ['--paced']), \
                    patch('benchmark.subprocess.run', engine), redirect_stdout(StringIO()) as out, \
                    redirect_stderr(StringIO()):
                if failure:
                    with self.assertRaises(SystemExit):
                        main()
                else:
                    main()
            self.assertEqual('MATCH ticks=2' in out.getvalue(), failure is None)
            self.assertEqual(out.getvalue().count('windows=0 status=insufficient'), 0 if failure else 3)

    def test_rolling_output_only_for_verified_paced_room(self):
        self.hashes = b''.join(ROW.pack(i, *range(65)) for i in range(50))
        (self.journal / 'hashes.bin').write_bytes(self.hashes)
        work = self.root / 'work'
        work.mkdir()
        inputs = prepare(self.world, work)
        replay = self.result(work, 'workers=2 baseline=0 paced=1', WARM)
        log = replay / 'probe-replay.log'
        text = (log.read_text().replace('sorted=2', 'sorted=50')
                .replace('tick=2 advanced=2 elapsedMs=80', 'tick=50 advanced=50 elapsedMs=2000')
                .replace('all 2 compared ticks (0..1)', 'all 50 compared ticks (0..49)'))
        (replay / 'benchmark.csv').write_text('tick,work_us,elapsed_us\n' +
                                              ''.join(f'{i},10000,{40000*(i+1)}\n' for i in range(50)))
        (replay / 'snaps.bin').write_bytes(b'')
        for room in (False, True):
            log.write_text(text + ('\nBENCH ROOM TIMING periodicSnapshots=0\n' if room else ''))
            with redirect_stdout(StringIO()) as out:
                verify(work, *inputs, 2, False, True, room_timing=room)
            self.assertIn('AFTER30 ticks=20', out.getvalue())
            self.assertIn('INTERVAL after=30', out.getvalue())
            self.assertIn('work_tps=100.000 actual_tps=25.000', out.getvalue())
            self.assertEqual(out.getvalue().count('ROLLING '), 3 if room else 0)
            if room:
                self.assertIn('ROLLING after=30 ticks=20 mode=overlapping step_ticks=1 windows=1 '
                              'below_20_tps=0 below_20_pct=0.0000 slowest_actual_tps=25.000000 '
                              'start_tick=30 end_tick=49 elapsed_us=800000', out.getvalue())

    def test_spectator_uses_only_verified_paced_world(self):
        from test_spectator import sample, line
        command = ['benchmark', str(self.root), str(self.world), str(self.root), '--spectator']
        for extra in [[], ['--paced', '--cold'], ['--paced', '--baseline'],
                      ['--paced', '--live-view', 'client.dll'], ['--paced', '--view-stream']]:
            with patch('sys.argv', command + extra), redirect_stderr(StringIO()), self.assertRaises(SystemExit):
                main()
        for bad in [True, False]:
            def engine(args, **kwargs):
                work = args[3]
                self.assertEqual(kwargs['env']['TABMP_PROBE_SPECTATOR'], '1')
                replay = self.result(work, 'workers=0 baseline=0 paced=1', WARM)
                with (replay / 'probe-replay.log').open('a', encoding='utf-8') as log:
                    log.write('\n' + PUBLISH.replace('VIEW', 'SPECTATOR') + '\n')
                (replay / 'spectator.jsonl').write_bytes(line(sample(0)) + line(sample(1)))
                if bad:
                    (replay / 'probe-replayed.bin').write_bytes(b'inconsistent')
                self.assertFalse((work / 'spectator.verified').exists())

            with patch('sys.argv', command + ['--paced']), patch('benchmark.subprocess.run', engine), \
                    redirect_stdout(StringIO()) as out, redirect_stderr(StringIO()):
                if bad:
                    with self.assertRaises(SystemExit):
                        main()
                else:
                    main()
            self.assertEqual(len(list(self.root.glob('benchmark-*/spectator.verified'))), int(not bad))
            self.assertEqual('SPECTATOR ticks=2 peakUnits=1' in out.getvalue(), not bad)
            self.assertEqual('SPECTATOR PUBLISH ticks=2 p95Us=81' in out.getvalue(), not bad)
            self.assertEqual('MATCH ticks=2' in out.getvalue(), not bad)

    def test_live_options_and_short_fault_journal(self):
        dll = self.root / 'ViewReplay.dll'
        dll.touch()
        base = ['benchmark', str(self.root), str(self.world), str(self.root)]
        live = ['--live-view', str(dll)]
        for extra in (live, ['--view-seats', 'clean'], ['--paced', '--live-view', 'missing.dll'],
                      ['--view-ack-ms', '0'], ['--paced', *live, '--view-ack-ms', '50'],
                      ['--paced', *live, '--view-seats', 'clean,drop', '--view-ack-ms', '160'],
                      *(['--paced', *live, '--view-seats', 'clean', '--view-ack-ms', delay]
                        for delay in ('-1', '161', '1.5')),
                      *(['--paced', *live, flag] for flag in ('--cold', '--baseline', '--view-stream')),
                      *(['--paced', *live, '--view-seats', modes] for modes in
                        ('', 'unknown', 'clean,', 'clean,clean,clean,clean,clean,clean,clean'))):
            with self.subTest(extra=extra), patch('sys.argv', base + extra), redirect_stderr(StringIO()), \
                    self.assertRaises(SystemExit) as failure:
                main()
            self.assertEqual(failure.exception.code, 2)
        with patch('sys.argv', base + live + ['--paced']), patch('benchmark.subprocess.Popen') as start, \
                redirect_stdout(StringIO()), redirect_stderr(StringIO()) as error, self.assertRaises(SystemExit):
            main()
        self.assertIn('at least 240 ticks', error.getvalue())
        start.assert_not_called()

    def test_live_ack_delay_must_match_every_clean_reader(self):
        dll = self.root / 'ViewReplay.dll'
        dll.touch()
        for delay in (0, 1, 160):
            argv = ['benchmark', str(self.root), str(self.world), str(self.root), '--paced',
                    '--live-view', str(dll), '--view-seats', 'clean,clean', '--view-ack-ms', str(delay)]
            suffix = f' ackMs={delay}' if delay else ''

            def engine(args, **kwargs):
                work = args[3]
                replay = self.result(work, 'workers=0 baseline=0 paced=1', WARM + '\n' + PUBLISH)
                (replay / 'view-live.csv').write_text(
                    LIVE_HEADER + ''.join(f'{n},2,1,0,1,1,{LIVE_HASH},113,1,1,0\n' for n in (1, 2)))
                for n in (1, 2):
                    (work / f'view-seat-{n}.log').write_text(
                        f'LIVE seat={n} mode=clean frames=2 keys=1 skipped=0 fault=-1 recovered=-1 '
                        f'final=1 count=1 hash={LIVE_HASH}{suffix}\n')

            with self.subTest(delay=delay), patch('sys.argv', argv), patch('benchmark.subprocess.Popen') as start, \
                    patch('benchmark.subprocess.run', engine), redirect_stdout(StringIO()) as output:
                start.return_value.__enter__.return_value.wait.return_value = 0
                main()
            self.assertEqual(start.call_count, 2)
            for call in start.call_args_list:
                self.assertEqual(call.args[0][6:], ['clean', str(delay)] if delay else ['clean'])
            self.assertEqual(output.getvalue().count(' ackMs='), 2 if delay else 0)
            work = start.call_args.args[0][3]
            log = work / 'view-seat-2.log'
            log.write_text(log.read_text().split(' ackMs=')[0].strip() + ' ackMs=99\n')
            with self.assertRaisesRegex(ValueError, 'Live reader 2'):
                read_live(work / 'replay-new', 2, ['clean', 'clean'], delay)
            if delay:
                log.write_text(log.read_text().split(' ackMs=')[0])
                with self.assertRaisesRegex(ValueError, 'Live reader 2'):
                    read_live(work / 'replay-new', 2, ['clean', 'clean'], delay)

    def test_live_children_started_before_engine_and_verified_before_match(self):
        dll = self.root / 'ViewReplay.dll'
        dll.touch()
        seats = ['clean'] * 6
        argv = ['benchmark', str(self.root), str(self.world), str(self.root), '--paced',
                '--live-view', str(dll), '--view-seats', ','.join(seats)]
        launch = subprocess.Popen
        processes = []

        def reader(args, **kwargs):
            seat = len(processes) + 1
            self.assertEqual(args[:3], ['dotnet', dll, '--live'])
            self.assertEqual(args[4:], [str(seat), '2', 'clean'])
            self.assertEqual(Path(kwargs['stdout'].name), args[3] / f'view-seat-{seat}.log')
            self.assertEqual(Path(kwargs['stdout'].name).stat().st_mode & 0o777, 0o600)
            line = (f'LIVE seat={seat} mode=clean frames=2 keys=1 skipped=0 fault=-1 recovered=-1 '
                    f'final=1 count=1 hash={LIVE_HASH}')
            child = launch([sys.executable, '-c', f'print({line!r})'], **kwargs)
            processes.append(child)
            return child

        def engine(args, **kwargs):
            self.assertEqual(len(processes), 6)
            self.assertEqual(kwargs['env']['TABMP_PROBE_LIVE'], '6')
            replay = self.result(args[3], 'workers=0 baseline=0 paced=1', WARM + '\n' + PUBLISH)
            (replay / 'view-live.csv').write_text(
                LIVE_HEADER + ''.join(f'{n},2,1,0,1,1,{LIVE_HASH},113,1,1,0\n' for n in range(1, 7)),
                encoding='utf-8-sig')

        with patch('sys.argv', argv), patch('benchmark.subprocess.Popen', reader), \
                patch('benchmark.subprocess.run', engine), redirect_stdout(StringIO()) as output:
            main()
        self.assertTrue(all(p.returncode == 0 for p in processes))
        self.assertLess(output.getvalue().index('LIVE TOTAL seats=6 bytes=678 maxQueue=1'),
                        output.getvalue().index('MATCH ticks=2'))
        self.assertIn(PUBLISH, output.getvalue())
        work, = self.root.glob('benchmark-*')
        ready = work / 'replay-new' / 'view-4.ready'
        ready.touch()
        with self.assertRaisesRegex(ValueError, 'endpoint'):
            verify(work, 2, [(1, 1, 2, 1)], self.final, 0, False, True, live_seats=seats)
        ready.unlink()
        log = work / 'replay-new' / 'probe-replay.log'
        data = log.read_text()
        log.write_text(data.replace('maxUs=81', 'maxUs=3'))
        with self.assertRaisesRegex(ValueError, 'publish timings'):
            verify(work, 2, [(1, 1, 2, 1)], self.final, 0, False, True, live_seats=seats)
        log.write_text(data)
        (work / 'view-seat-4.log').write_text('unexpected')
        with redirect_stdout(StringIO()) as output, self.assertRaisesRegex(ValueError, 'Live reader 4'):
            verify(work, 2, [(1, 1, 2, 1)], self.final, 0, False, True, live_seats=seats)
        self.assertNotIn('MATCH', output.getvalue())

    def test_live_fault_recovery_and_per_seat_counters(self):
        replay = self.root / 'replay-live'
        replay.mkdir()
        modes = ['clean', 'stall', 'drop', 'corrupt', 'disconnect']
        rows = [LIVE_HEADER]
        for n, mode in enumerate(modes, 1):
            skipped = [0, 43, 1, 1, 2][n-1]
            keys = 2 if skipped else 1
            recovered = [-1, 104, 61, 61, 62][n-1]
            rows.append(f'{n},{480-skipped},{keys},{skipped},479,9419,{LIVE_HASH},6000000,2,'
                        f'{2 if n == 5 else 1},{int(n in (3, 4))}\n')
            (self.root / f'view-seat-{n}.log').write_text(
                f'LIVE seat={n} mode={mode} frames={480-skipped} keys={keys} skipped={skipped} '
                f'fault={60 if skipped else -1} recovered={recovered} final=479 count=9419 hash={LIVE_HASH}\n')
        output = replay / 'view-live.csv'
        table = ''.join(rows)
        output.write_text(table)
        self.assertEqual(read_live(replay, 480, modes)[-1], 'LIVE TOTAL seats=5 bytes=30000000 maxQueue=2')
        for bad in (table.replace('seat,', 'id,'), table + rows[1], ''.join(rows[:-1]),
                    table.replace('480,1,0', '479,1,0'), table.replace('479,9419', '480,9419'),
                    table.replace('6000000,2', '6000000,3'), table.replace('6000000,2', '0,2'),
                    table.replace(',2,2,0', ',2,1,0'), table.replace(',2,1,1', ',2,1,0'),
                    table.replace(LIVE_HASH, LIVE_HASH.lower()), table.replace(LIVE_HASH, 'F'*16, 1)):
            output.write_text(bad)
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                read_live(replay, 480, modes)
        output.write_text(table)
        report = self.root / 'view-seat-2.log'
        line = report.read_text()
        for bad in (line + line, line.replace('fault=60', 'fault=61'), line.replace('stall', 'clean'),
                    line.replace('104', '60'), line.replace('104', '105'), line.replace('keys=2', 'keys=1')):
            report.write_text(bad)
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                read_live(replay, 480, modes)

    def test_live_process_cleanup_on_engine_error_and_drain_timeout(self):
        for reason in ('engine', 'timeout', 'reader'):
            with self.subTest(reason=reason), patch('benchmark.subprocess.Popen') as start:
                reader = start.return_value.__enter__.return_value
                reader.wait.return_value = 1
                if reason == 'timeout':
                    reader.wait.side_effect = subprocess.TimeoutExpired('dotnet', 0)
                work = self.root / reason
                work.mkdir()
                with self.assertRaises((ValueError, subprocess.TimeoutExpired)):
                    with live_readers(work, 'test.dll', ['clean', 'clean'], 480):
                        if reason == 'engine':
                            raise ValueError('engine failed')
                self.assertEqual(reader.kill.call_count, 2)
                self.assertEqual(start.return_value.__exit__.call_count, 2)

    def test_view_requires_optimized_benchmark(self):
        for option in ('--cold', '--baseline'):
            argv = ['benchmark', str(self.root), str(self.world), str(self.root), '--view-stream', option]
            with patch('sys.argv', argv), redirect_stderr(StringIO()), self.assertRaises(SystemExit) as failure:
                main()
            self.assertEqual(failure.exception.code, 2)
        self.assertEqual(list(self.root.glob('benchmark-*')), [])

    def test_view_key_only_and_nearest_rank_p95(self):
        for ticks in (1, 20):
            packets = VIEW_KEY + b''.join(copy_frame(i) for i in range(1, ticks))
            trace = VIEW_FIELDS + ''.join(f'{i},1,{45 if i else 60},{i},{(19-i)*10}\n' for i in range(ticks))
            (self.root / 'view.bin').write_bytes(packets)
            (self.root / 'view.csv').write_text(trace, encoding='utf-8-sig')
            output = read_view(self.root, ticks)
            if ticks == 1:
                self.assertIn('deltaAvgBytes=0.00 steadyFiveAt30Mbps=0.0000 encodeP95Us=0 decodeP95Us=190', output)
            else:
                self.assertIn('deltaAvgBytes=45.00 steadyFiveAt30Mbps=0.0588 encodeP95Us=18 decodeP95Us=180', output)

    def test_view_rejects_inconsistent_files_before_reporting_match(self):
        work = self.root / 'work'
        work.mkdir()
        inputs = prepare(self.world, work)
        replay = self.result(work, 'workers=2 baseline=0 paced=0', WARM)
        packets = replay / 'view.bin'
        timings = replay / 'view.csv'
        trace = VIEW_FIELDS + '0,1,60,30,1\n1,1,45,5,10\n'
        data = VIEW_KEY + copy_frame(1)
        packets.write_bytes(data)
        for bad in [trace.replace('bytes', 'length'), trace.replace('1,1,45', '0,1,45'),
                    trace.replace('1,1,45', '1,2,45'), trace.replace('45', '44'), trace.replace('10', '-1'),
                    trace.replace('10', '0.1'), trace.split('1,1,45')[0], trace + '2,1,45,1,2\n']:
            timings.write_text(bad)
            with self.subTest(trace=bad), redirect_stdout(StringIO()) as out, self.assertRaises(ValueError):
                verify(work, *inputs, 2, False, False, view_stream=True)
            self.assertNotIn('MATCH', out.getvalue())
        timings.write_text(trace)
        # Prefix, magic, tick, predecessor, both links of the hash chain, count.
        for offset in [0, 4, 8, 16, 24, 32, 40, 64, 68, 72, 80, 88, 104]:
            bad = bytearray(data)
            bad[offset] ^= 1
            packets.write_bytes(bad)
            with self.subTest(offset=offset), self.assertRaises(ValueError):
                read_view(replay, 2)
        for bad in [data[:2], data[:-1], data + b'x', data + copy_frame(2)]:
            packets.write_bytes(bad)
            with self.subTest(length=len(bad)), self.assertRaises(ValueError):
                read_view(replay, 2)
        with packets.open('wb') as stream:
            stream.truncate(256*1024*1024 + 1)
        with self.assertRaisesRegex(ValueError, 'size limits'):
            read_view(replay, 2)

    def test_smoothing_requires_paced_optimized_engine_and_matching_log(self):
        for extra in ([], ['--paced', '--baseline']):
            argv = ['benchmark', str(self.root), str(self.world), str(self.root), '--smooth', *extra]
            with patch('sys.argv', argv), redirect_stderr(StringIO()), self.assertRaises(SystemExit) as failure:
                main()
            self.assertEqual(failure.exception.code, 2)
        self.assertEqual(list(self.root.glob('benchmark-*')), [])
        work = self.root / 'work'
        work.mkdir()
        inputs = prepare(self.world, work)
        replay = self.result(work, 'workers=2 baseline=0 paced=1', WARM)
        log = replay / 'probe-replay.log'
        original = log.read_text()
        for enabled, suffix in [(True, ''), (False, SMOOTH), (True, SMOOTH.replace('advanced=1', 'advanced=2'))]:
            log.write_text(original + '\n' + suffix)
            with redirect_stdout(StringIO()) as out, self.assertRaisesRegex(ValueError, 'pacing'):
                verify(work, *inputs, 2, False, True, smooth=enabled)
            self.assertNotIn('MATCH', out.getvalue())

    def test_intervals_start_at_tick_30_and_include_waits(self):
        rows = [(100, (i+1)*100000) for i in range(30)]
        for gap in (40000, 50001, 40001, 50000):
            rows.append((100, rows[-1][1]+gap))
        self.assertEqual(intervals(rows), 'after=30 p50_ms=40.001 p95_ms=50.001 p99_ms=50.001 '
                         'max_ms=50.001 over_40ms=3 over_50ms=1')
        self.assertIn('max_ms=40.000 over_40ms=0 over_50ms=0', intervals(rows[:31]))

    @staticmethod
    def rolling_trace(gaps):
        # Slow warm-up followed by tiny constant work. Only waits vary.
        rows = [(100, (i+1)*900000) for i in range(30)]
        for gap in gaps:
            rows.append((100, rows[-1][1] + gap))
        return [dict(item.split('=') for item in line.split()) for line in rolling_tps(rows)]

    def test_rolling_spike_counts_each_overlapping_window_and_earliest_tie(self):
        gaps = [50000] * 400
        gaps[150] += 1000000  # Tick 180 includes a one-second pause.
        small, medium, large = self.rolling_trace(gaps)
        for result, total, below, first, duration in (
                (small, 381, 20, 161, 2000000),
                (medium, 301, 100, 81, 6000000),
                (large, 101, 101, 30, 16000000)):
            width = int(result['ticks'])
            self.assertEqual(int(result['windows']), total)
            self.assertEqual(int(result['below_20_tps']), below)
            self.assertAlmostEqual(float(result['below_20_pct']), 100*below/total, places=4)
            self.assertEqual(int(result['start_tick']), first)
            self.assertEqual(int(result['end_tick']), first + width - 1)
            self.assertEqual(int(result['elapsed_us']), duration)
            self.assertAlmostEqual(float(result['slowest_actual_tps']), width*1000000/duration, places=6)

    def test_rolling_thresholds_and_full_windows_only(self):
        for i, width in enumerate((20, 100, 300)):
            with self.subTest(width=width):
                short = self.rolling_trace([50000] * (width-1))[i]
                self.assertEqual(short['windows'], '0')
                self.assertEqual(short['status'], 'insufficient')
                self.assertNotIn('slowest_actual_tps', short)
                self.assertNotIn('below_20_pct', short)
                for offset in (-1, 0, 1):
                    exact = self.rolling_trace([50000 + offset] + [50000] * (width-1))[i]
                    self.assertEqual(exact['windows'], '1')
                    self.assertEqual(exact['below_20_tps'], '1' if offset > 0 else '0')
                    self.assertEqual(int(exact['elapsed_us']), width*50000 + offset)
                    self.assertEqual(int(exact['start_tick']), 30)
                tail = self.rolling_trace([50000] * width + [50001])[i]
                self.assertEqual(tail['windows'], '2')
                self.assertEqual(tail['below_20_tps'], '1')
                self.assertEqual(tail['below_20_pct'], '50.0000')
                self.assertLess(float(tail['slowest_actual_tps']), 20)
                self.assertEqual(int(tail['end_tick']), 30 + width)
                self.assertEqual(int(tail['start_tick']), 31)

    def test_preparation_must_match_mode_once_before_reporting(self):
        work = self.root / 'work'
        work.mkdir()
        inputs = prepare(self.world, work)
        replay = self.result(work, 'workers=2 baseline=0 paced=0', WARM)
        path = replay / 'probe-replay.log'
        log = path.read_text()
        for prep, cold in [('', False), (WARM + '\n' + WARM, False), (WARM, True), (COLD, False),
                           (WARM.replace('37', '0'), False), (WARM.replace('12345', '0'), False),
                           (COLD.replace('methods=0', 'methods=1'), True)]:
            with self.subTest(prep=prep, cold=cold), redirect_stdout(StringIO()) as out:
                path.write_text(log.replace(WARM, prep))
                with self.assertRaisesRegex(ValueError, 'preparation'):
                    verify(work, *inputs, 2, False, False, cold)
                self.assertNotIn('MATCH', out.getvalue())
        path.write_text(log)
        (replay / 'commands.csv').write_text(FIELDS)
        with redirect_stdout(StringIO()) as out, self.assertRaisesRegex(ValueError, 'incomplete'):
            verify(work, *inputs, 2, False, False)
        self.assertNotIn('MATCH', out.getvalue())

    def test_commands_match_journal_and_nested_frame_budget(self):
        path = self.root / 'commands.csv'
        rows = [(40, 40), (20, 60), (10, 70)]
        events = [(1, 1, 2, 1), (1, 2, 1, 2), (2, 1, 2, 3)]
        # Two orders share the first frame's 2 us allowance. The inner site and refund may overlap.
        a = '1,1,2,1,7,3,2,0,0,5,0,0\n'
        b = '1,2,1,2,10,2,1,2,1,6,5,6\n'
        c = '2,1,2,3,9,1,0,0,0,9,0,0\n'
        path.write_text(FIELDS + a + b + c)
        first = read_commands(path, events, rows)
        self.assertEqual([row[:4] for row in first], events[:2])
        for invalid in [FIELDS.replace('hud_us', 'unknown') + a + b + c, FIELDS + b + a + c, FIELDS + a + b,
                        FIELDS + a + b + c + c, FIELDS + a + b.replace('10,2,', '10,3,') + c,
                        FIELDS + a + b.replace('5,6', '7,6') + c, FIELDS + a + b.replace('5,6', '5,7') + c,
                        FIELDS + a + b.replace('1,2,1,6', '1,3,1,6') + c, FIELDS + a + b + c.replace('9,1', '9,-1'),
                        FIELDS + a + b + c.replace('9,1', '9,1.0'), FIELDS + a + b + c.replace('2,3,9', '2,4,9')]:
            with self.subTest(trace=invalid), self.assertRaises(ValueError):
                path.write_text(invalid)
                read_commands(path, events, rows)

    def test_flat_fixture_and_invalid_references(self):
        work = self.root / 'work'
        work.mkdir()
        second = self.world / 'replay-ambiguous'
        second.mkdir()
        with self.assertRaises(ValueError):
            prepare(self.world, work)
        for item in self.journal.iterdir():
            item.rename(self.world / item.name)
        self.assertEqual(prepare(self.world, work), (2, [(1, 1, 2, 1)], self.final))
        for invalid in [b'', self.hashes[:-1], self.hashes[ROW.size:]*2, self.hashes[:ROW.size]*2]:
            (self.world / 'hashes.bin').write_bytes(invalid)
            with self.assertRaises(ValueError):
                prepare(self.world, work)
        (self.world / 'hashes.bin').write_bytes(self.hashes)
        (self.world / 'probe-replayed.bin').unlink()
        with self.assertRaises(FileNotFoundError):
            prepare(self.world, work)

    def test_native_fire_clock_follows_commands_and_is_optional(self):
        work = self.root / 'work'
        work.mkdir()
        name = 'fire-clock.bin'
        (self.world / name).write_bytes(b'not beside commands')
        prepare(self.world, work, native=True)
        self.assertFalse((work / name).exists())
        source = self.journal / name
        source.write_bytes(b'\x00\xff\r\n')
        prepare(self.world, work)
        self.assertFalse((work / name).exists())
        prepare(self.world, work, native=True)
        self.assertEqual((work / name).read_bytes(), source.read_bytes())
        self.assertFalse((work / name).samefile(source))

    def test_flat_native_fire_clock_size_bounds(self):
        work = self.root / 'work'
        work.mkdir()
        for item in self.journal.iterdir():
            item.rename(self.world / item.name)
        source = self.world / 'fire-clock.bin'
        target = work / source.name
        for length in (0, 8 * 1024 * 1024):
            with source.open('wb') as stream:
                stream.truncate(length)
            prepare(self.world, work, native=True)
            self.assertEqual(target.read_bytes(), source.read_bytes())
            target.unlink()
        with source.open('ab') as stream:
            stream.write(b'x')
        with self.assertRaisesRegex(ValueError, 'fire-clock.bin'):
            prepare(self.world, work, native=True)
        prepare(self.world, work)
        self.assertFalse(target.exists())

    def test_native_fire_clock_rejects_links_and_directories(self):
        work = self.root / 'work'
        work.mkdir()
        clock = self.journal / 'fire-clock.bin'
        for kind in ('symlink', 'dangling', 'hardlink', 'directory'):
            with self.subTest(kind=kind):
                if kind == 'directory':
                    clock.mkdir()
                elif kind == 'hardlink':
                    clock.hardlink_to(self.journal / 'commands.bin')
                else:
                    clock.symlink_to('commands.bin' if kind == 'symlink' else 'missing')
                with self.assertRaisesRegex(ValueError, 'fire-clock.bin'):
                    prepare(self.world, work, native=True)
                self.assertFalse((work / clock.name).exists())
                if kind != 'directory':
                    clock.unlink()

    def test_native_room_orders_remain_in_the_verified_journal(self):
        identity = '游侠'.encode()
        cancel = struct.pack('<QiB', 41, 0, len(identity)) + identity
        repair = order(player=1, kind=6, payload=b'')
        second = order(player=2, kind=8, seq=2, payload=cancel)
        both = BATCH.pack(1, 0, 2) + repair[BATCH.size:] + second[BATCH.size:]
        expected = [(1, 1, 6, 1), (1, 2, 8, 2)]
        self.assertEqual(check_journal(both, 2, native=True), expected)
        self.assertEqual(check_journal(batch(repair, order(seq=2)), 2, native=True),
                         [(1, 1, 6, 1), (1, 1, 2, 2)])
        (self.journal / 'commands.bin').write_bytes(both)
        work = self.root / 'work'
        work.mkdir()
        self.assertEqual(prepare(self.world, work, native=True), (2, expected, self.final))
        self.assertEqual((work / 'commands.bin').read_bytes(), both)
        for legacy in (repair, order(kind=8, payload=cancel), both):
            with self.assertRaises(ValueError):
                check_journal(legacy, 2)
        for bad in (b'', both[:-1], order(kind=6, payload=b'x'), order(kind=8, payload=cancel[:-1]),
                    order(kind=8, payload=bytes(13)), order(kind=6, payload=b'', player=0),
                    order(kind=7), order(kind=6, payload=b'', seq=2), order() + second,
                    BATCH.pack(1, 1, 1) + repair[BATCH.size:]):
            with self.subTest(data=bad), self.assertRaises(ValueError):
                check_journal(bad, 2, native=True)

    def test_native_bursts_replay_in_acceptance_order_across_ticks(self):
        players = (6, 2, 6, 6, 3, 1, 2, 2, 5, 4, 1, 1, 5, 4, 3, 3)
        orders = [order(player=p, seq=i) for i, p in enumerate(players, 1)]
        data = batch(*orders) + order(tick=2, player=1, seq=17)
        events = [(1, p, 2, i) for i, p in enumerate(players, 1)] + [(2, 1, 2, 17)]
        self.assertEqual(check_journal(data, 3, native=True), events)
        log = [f'PROBE HUD tick={t} player={p} kind={k} seq={s}' for t, p, k, s in events]
        self.assertEqual(timed_orders(events, '\n'.join(log)), events)
        with self.assertRaises(ValueError):
            timed_orders(events, '\n'.join([log[1], log[0], *log[2:]]))
        trace = self.root / 'burst.csv'
        trace.write_text(FIELDS + ''.join(f'{t},{p},{k},{s},1,0,0,0,0,0,0,0\n' for t, p, k, s in events))
        first, = read_commands(trace, events, [(1, 1), (16, 17), (1, 18)])
        self.assertEqual(first[:4], events[0])

        for bad in (batch(*orders, order(seq=17)), batch(order(), order(seq=2, player=0)),
                    batch(order(), order(seq=2, player=7)), batch(order(), order()),
                    batch(order(), order(seq=3)), batch(*orders) + order(tick=2, seq=1),
                    BATCH.pack(1, 0, 1) + COMMAND.pack(1, 2, 2, 1, 69) + bytes(69),
                    BATCH.pack(1, 0, 1) + COMMAND.pack(1, 2, 1, 2, 69) + bytes(69)):
            with self.subTest(size=len(bad)), self.assertRaises(ValueError):
                check_journal(bad, 3, native=True)
        for players in ((3, 2), (2, 2)):
            data = batch(order(player=players[0]), order(player=players[1], seq=2))
            self.assertEqual(len(check_journal(data, 2, native=True)), 2)
            with self.assertRaises(ValueError):
                check_journal(data, 2)
        self.assertEqual(len(check_journal(batch(order(), order(player=6, seq=2)), 2)), 2)

    def test_native_burst_budget_includes_each_dispatch_receipt(self):
        def bound(seq, count=4096):
            payload = struct.pack('<i', count) + bytes(8 * count + 61) + struct.pack('<4sQI', b'BNS1', 2, 0)
            return order(player=1, kind=1, seq=seq, payload=payload)

        def cancel(size):
            identity = struct.pack('<QiB', 5, 1, size) + b'a' * size
            return order(player=2, kind=8, seq=7, payload=identity)

        full = [bound(i) for i in range(1, 7)]
        self.assertEqual(len(check_journal(batch(*full), 2, native=True)), 6)
        # Remove five entity IDs (40 bytes). A seventh order with a 20-byte
        # payload fits exactly, even though the journal omits all receipts.
        partial = [*full[:5], bound(6, 4091)]
        exact = batch(*partial, cancel(7))
        self.assertEqual(len(exact) - BATCH.size + 7, 6 * (20 + 69 + 4096 * 8 + 12))
        self.assertEqual(len(check_journal(exact, 2, native=True)), 7)
        for bad in (batch(*partial, cancel(8)), batch(*full, order(kind=6, seq=7, payload=b''))):
            with self.assertRaisesRegex(ValueError, 'byte limit'):
                check_journal(bad, 2, native=True)

    def test_native_journal_selection_uses_v4_limits_and_still_checks_coordinates(self):
        def selection(count):
            return struct.pack('<i', count) + bytes(count * 8 + 65)

        for size in (129, 4096):
            batch = order(payload=selection(size))
            self.assertEqual(check_journal(batch, 2, native=True), [(1, 1, 2, 1)])
            with self.assertRaises(ValueError):
                check_journal(batch, 2)
        invalid = bytearray(selection(4096))
        struct.pack_into('<f', invalid, len(invalid)-57, float('nan'))
        for data in (selection(4097), selection(4096)[:-8], invalid):
            with self.assertRaises(ValueError):
                check_journal(order(payload=data), 2, native=True)

    def test_unbound_slot_compatibility_is_explicit_and_native_only(self):
        command = ['benchmark', str(self.root), str(self.world), str(self.root)]
        flag = '--legacy-unbound-slots'
        with patch('sys.argv', command + [flag]), redirect_stderr(StringIO()), self.assertRaises(SystemExit):
            main()
        for options, expected in (([], '0'), (['--native'], '0'), (['--native', flag], '1')):
            with self.subTest(options=options), patch('sys.argv', command + options), \
                    patch.dict('os.environ', TABMP_PROBE_LEGACY_SLOTS='1'), \
                    patch('benchmark.subprocess.run') as run, patch('benchmark.verify'), redirect_stdout(StringIO()):
                main()
                self.assertEqual(run.call_args.kwargs['env']['TABMP_PROBE_LEGACY_SLOTS'], expected)

    def test_native_journal_slot_identity_precedes_feedback(self):
        def snapshot(count=1, tag=b'BNS1', identity=0xffffffffffffffff, flag=1, keys=0x107):
            slot = struct.pack('<4sQ', tag, identity) if tag else b''
            return (struct.pack('<i', count) + bytes(8 * count + 60) +
                    bytes([flag]) + slot + struct.pack('<I', keys))

        plain = order(kind=1, payload=snapshot(tag=None))
        expected = [(1, 1, 1, 1)]
        self.assertEqual(check_journal(plain, 2), expected)
        self.assertEqual(check_journal(plain, 2, native=True), expected)
        for payload in (snapshot(0), snapshot(4096), snapshot(tag=b'GAR1'), snapshot(tag=b'MRC1')):
            batch = order(kind=1, payload=payload)
            self.assertEqual(check_journal(batch, 2, native=True), expected)
            with self.assertRaises(ValueError):
                check_journal(batch, 2)
            with self.assertRaises(ValueError):
                check_journal(order(kind=2, payload=payload), 2, native=True)
        invalid = bytearray(snapshot())
        struct.pack_into('<f', invalid, 20, float('nan'))
        for index, payload in enumerate((
                snapshot(4097), snapshot(0, b'GAR1'), snapshot(2, b'GAR1'), snapshot(tag=b'BNS2'),
                snapshot(0, b'MRC1'), snapshot(2, b'MRC1'), snapshot(tag=b'MRC1', identity=0),
                snapshot(identity=0), snapshot(flag=2), snapshot(keys=0x108), invalid,
                snapshot()[:-1], snapshot() + b'\0', snapshot() + bytes(12))):
            with self.subTest(case=index), self.assertRaises(ValueError):
                check_journal(order(kind=1, payload=payload), 2, native=True)

    def test_journal_validation(self):
        self.assertEqual(len(check_journal(order() + order(tick=2, player=2, seq=2), 3)), 2)
        for bad in [b'', order()[:-1], order(kind=7), order(tick=0), order(seq=2),
                    order(player=7), order() + order(seq=2), order(payload=bytes(68)),
                    order(payload=bytes(77)), order(payload=bytes(68) + b'\xff'),
                    order(payload=bytes(12) + struct.pack('<f', float('nan')) + bytes(53))]:
            with self.assertRaises(ValueError):
                check_journal(bad, 3)

    def test_mayor_dispatches_require_separate_reward_receipts_instead_of_hud_timings(self):
        events = [(1, 1, 3, 1), (2, 2, 6, 2), (3, 1, 3, 3)]
        dispatches = ''.join('PROBE HUD tick=%d player=%d kind=%d seq=%d\n' % e for e in events)
        one = '[INF] [T1] ROOM MAYOR applied before=1 count=2\r\n'
        two = '[INF] [T1] ROOM MAYOR applied before=3 count=3\n'
        self.assertEqual(timed_orders(events, dispatches + one + two), events[1:2])
        self.assertEqual(timed_orders(events[:1], dispatches.splitlines()[0] + '\n' + one), [])
        for bad in (dispatches, dispatches + one, dispatches + two + one, dispatches + one + two + two,
                    dispatches + one + two.replace('count=3', 'count=2'),
                    dispatches + one + two.replace('before=3', 'before=2'),
                    dispatches + one + two.replace('count=3', 'count=3abc'), one + two,
                    dispatches.replace('seq=3', 'seq=4') + one + two):
            with self.subTest(log=bad), self.assertRaises(ValueError):
                timed_orders(events, bad)

    def test_mayor_choices_use_distinct_rounds_and_normal_authority_sequence(self):
        def choice(index=1, first=b'A', second=b'B', chosen=b'B', number=1):
            return (bytes([index]) + b''.join(bytes([len(s)]) + s for s in (first, second, chosen))
                    + struct.pack('<i', number))

        name = '乙'.encode() * 40
        one = order(kind=3, payload=choice(second=name, chosen=name))
        two = order(tick=2, kind=3, seq=2, payload=choice(0, chosen=b'A', number=2))
        self.assertEqual(check_journal(one + two, 3, native=True), [(1, 1, 3, 1), (2, 1, 3, 2)])
        with self.assertRaises(ValueError):
            check_journal(BATCH.pack(1, 0, 2) + one[BATCH.size:] +
                          order(player=2, seq=2)[BATCH.size:], 2, native=True)
        self.assertEqual(check_journal(one + two + order(tick=3, seq=3), 4),
                         [(1, 1, 3, 1), (2, 1, 3, 2), (3, 1, 2, 3)])
        for bad in (b'', choice(2), choice(first=b''), choice(second=b''), choice(chosen=b''),
                    choice(0), choice(chosen=b'C'), choice(first=b'B'), choice(first=b'\xff'),
                    choice(first=b'A\n'), choice(first=b'\xc2\x80'), choice(first=b'A' * 121),
                    choice(number=0), choice(number=-1), choice() + b'x', choice()[:-1],
                    b'\x01\x81\x00' + choice()[2:]):
            with self.subTest(payload=bad), self.assertRaises(ValueError):
                check_journal(order(kind=3, payload=bad), 4)
        for bad in (order(kind=3, payload=choice(number=2)) + two,
                    order(kind=3, payload=choice(number=3)) + two,
                    order(kind=3, payload=choice(), player=7),
                    one + order(seq=3, tick=2),
                    BATCH.pack(1, 0, 2) + one[BATCH.size:] +
                    order(seq=2, player=2, kind=3, payload=choice(number=2))[BATCH.size:]):
            with self.subTest(journal=bad), self.assertRaises(ValueError):
                check_journal(bad, 4)

    def test_reject_changed_mode_order_bucket_or_final_state(self):
        work = self.root / 'work'
        work.mkdir()
        inputs = prepare(self.world, work)
        replay = self.result(work, 'workers=2 baseline=1 paced=0')
        log = (replay / 'probe-replay.log').read_bytes()
        for name, invalid in [('probe-replay.log', log.replace(b'workers=2', b'workers=1')),
                              ('probe-replay.log', log.replace(b'0 only here', b'1 only here')),
                              ('probe-replay.log', log + b'\nApplying the recorded start state failed'),
                              ('probe-replay.log', log.replace(b'0 missing here', b'10 missing here')),
                              ('probe-replay.log', log.replace(b'0 cells differ', b'missing or different size here')),
                              ('probe-replay.log', log.replace(b'map identical', b'map: missing or a different size here')),
                              ('probe-replay.log', log.replace(b'map identical', b'map: 2 cells differed (not fixed)')),
                              ('probe-replay.log', log + b'\nBENCH START'),
                              ('probe-replay.log', log.replace(b'BENCH END', b'MISSING')),
                              ('probe-replay.log', log.replace(b'tileWorkers=2', b'tileWorkers=3')),
                              ('probe-replay.log', log.replace(b'sorted=2 skipped=0', b'sorted=1 skipped=1')),
                              ('probe-replay.log', log.replace(b'sorted=2', b'sorted=1')),
                              ('probe-replay.log', log.replace(b'elapsedMs=80', b'elapsedMs=180')),
                              ('probe-replay.log', log.replace(b'seq=1', b'seq=2')),
                              ('hashes.bin', self.hashes[:-1] + b'\xff'),
                              ('probe-replayed.bin', self.final[:-1] + b'\xff')]:
            path = replay / name
            good = path.read_bytes()
            path.write_bytes(invalid)
            with self.assertRaises(ValueError):
                verify(work, *inputs, 2, True, False)
            path.write_bytes(good)

    def test_frame_order_and_monotonic_timing(self):
        path = self.root / 'benchmark.csv'
        for tail in ['', '1,0,3', '1,1,2', '1,-1,3', '1,5,3', '1,1,3,4', '0,1,3', '1,1,3\n2,1,5']:
            path.write_text('tick,work_us,elapsed_us\n0,2,2\n' + tail)
            with self.assertRaises(ValueError):
                read_timings(path, 2)

    def test_skip_warmup_and_count_strict_thresholds(self):
        rows = [(100, (i+1)*100) for i in range(30)]
        rows.extend((t, 3000+i*100000) for i, t in enumerate((33333, 33334, 50000, 50001), 1))
        self.assertIn('ticks=34 p50_ms=0.100', summary(rows))
        steady = summary(rows, 30)
        self.assertIn('p50_ms=33.334 p95_ms=50.001 p99_ms=50.001', steady)
        self.assertIn('over_budget=3 over_50ms=1', steady)
        self.assertIn('actual_tps=10.000', steady)
