"""Validate benchmark inputs, timing accounting and replay checks without Wine."""

from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
from pathlib import Path
import struct
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch

from authority import START
from benchmark import check_journal, intervals, main, prepare, read_commands, read_timings, read_view, summary, verify
from check_replay import ROW
from roundtrip import BATCH, COMMAND, ENTITY, HEADER

FIELDS = 'tick,player,kind,seq,dispatch_us,deferred_us,lookup_us,overlap_us,diagnose_us,hud_us,site_us,refund_us\n'
WARM = 'ORDER PREP enabled=1 methods=37 elapsedUs=12345'
COLD = 'ORDER PREP enabled=0 methods=0 elapsedUs=0'
SMOOTH = 'PACE SMOOTH advanced=1 maxLeadUs=7000'
VIEW_FIELDS = 'tick,rows,bytes,encode_us,decode_us\n'
VIEW_HASH = 3554543661169652019  # One all-zero entity.
VIEW_KEY = struct.pack('<i4sqqQQi20x', 60, b'TMV1', 0, -1, 0, VIEW_HASH, 1)


def copy_frame(tick):
    return struct.pack('<i4sqqQQiBi', 45, b'TMV1', tick, tick-1, VIEW_HASH, VIEW_HASH, 1, 0, 1)


def order(tick=1, player=1, kind=2, seq=1, payload=bytes(69)):
    return BATCH.pack(tick, 0, 1) + COMMAND.pack(player, kind, seq, seq, len(payload)) + payload


class BenchmarkTest(TestCase):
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
                mode = ' '.join(f'{k}={v}' for k, v in zip(settings, values))
                replay = self.result(work, mode, prep + ('\n' + SMOOTH if smooth else ''))
                if view:
                    (replay / 'view.bin').write_bytes(VIEW_KEY + copy_frame(1))
                    (replay / 'view.csv').write_text(VIEW_FIELDS + '0,1,60,30,1\n1,1,45,5,10\n')

            argv = ['benchmark', str(self.root), str(self.world), str(self.root), *extra]
            with patch('sys.argv', argv), patch('benchmark.subprocess.run', run), redirect_stdout(StringIO()) as out, \
                    patch.dict('os.environ', TABMP_PROBE_VIEW='1'):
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
        self.assertEqual(len(list(self.root.glob('benchmark-*'))), len(cases))
        self.assertEqual((self.journal / 'hashes.bin').read_bytes(), self.hashes)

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

    def test_journal_validation(self):
        self.assertEqual(len(check_journal(order() + order(tick=2, player=2, seq=2), 3)), 2)
        for bad in [b'', order()[:-1], order(kind=7), order(tick=0), order(seq=2),
                    order(player=7), order() + order(seq=2), order(payload=bytes(68)),
                    order(payload=bytes(77)), order(payload=bytes(68) + b'\xff'),
                    order(payload=bytes(12) + struct.pack('<f', float('nan')) + bytes(53))]:
            with self.assertRaises(ValueError):
                check_journal(bad, 3)

    def test_mayor_choices_use_distinct_rounds_and_normal_authority_sequence(self):
        def choice(index=1, first=b'A', second=b'B', chosen=b'B', number=1):
            return (bytes([index]) + b''.join(bytes([len(s)]) + s for s in (first, second, chosen))
                    + struct.pack('<i', number))

        name = '乙'.encode() * 40
        one = order(kind=3, payload=choice(second=name, chosen=name))
        two = order(tick=2, kind=3, seq=2, payload=choice(0, chosen=b'A', number=2))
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
