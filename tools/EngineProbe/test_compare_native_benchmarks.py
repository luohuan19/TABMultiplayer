"""ABBA comparison with tiny complete native benchmark fixtures."""

from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
from pathlib import Path
import struct
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch

import benchmark
from compare_native_benchmarks import compare, main
from roundtrip import ENTITY, HEADER
from test_benchmark import FIELDS, SMOOTH, WARM, order


class CompareNative(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        src = self.src = root / 'recording'
        src.mkdir()
        for name in benchmark.START:
            (src / name).write_bytes(name.encode())
        (src / 'commands.bin').write_bytes(order())
        (src / 'hashes.bin').write_bytes(b''.join(benchmark.ROW.pack(i, *range(65)) for i in range(32)))
        (src / 'globals.bin').write_bytes(b''.join(struct.pack('<qiq', i, 1, i) for i in range(32)))
        (src / 'probe-replayed.bin').write_bytes(
            HEADER.pack(-1, 7, 1) + struct.pack('<qi', 17, 1) + ENTITY.pack(3, 12, 0, 0))
        self.runs = []
        for n, gaps in enumerate([(40, 50), (10, 20), (30, 40), (60, 80)]):
            work = root / f'benchmark-{n}'
            self.runs.append(work)
            replay = work / 'replay-test'
            replay.mkdir(parents=True)
            benchmark.prepare(src, work, native=True)
            for name in ('hashes.bin', 'globals.bin', 'probe-replayed.bin'):
                (replay / name).write_bytes((src / name).read_bytes())
            (replay / 'snaps.bin').touch()
            (replay / 'commands.csv').write_text(FIELDS + '1,1,2,1,100,50,20,0,0,80,0,0\n')
            elapsed = 0
            timing = ['tick,work_us,elapsed_us']
            for tick, gap in enumerate([100 + n] * 30 + list(gaps)):
                elapsed += gap
                timing.append(f'{tick},1000,{elapsed * 1000}')
            (replay / 'benchmark.csv').write_text('\n'.join(timing))
            (replay / 'probe-replay.log').write_text(f"""HEADLESS platform selected
Recorded start state applied: 3 values corrected on 1 entities (0 missing here, 0 only here, 0 different)
World grid vs the recording: identical: grid 1
HEADLESS images=10 drawRequests=200 bitmaps=1
CLOCK PROBE took over at 0, thread=1
{WARM}
BENCH START workers=4 baseline=0 paced=1
BENCH ROOM TIMING periodicSnapshots=0
PROBE HUD tick=1 player=1 kind=2 seq=1
BENCH END tileWorkers=4 sorted=32 skipped=0
{SMOOTH}
NATIVE BENCH PUBLISH ticks=32 p95Us=800 maxUs=1000
NATIVE FANOUT seats=5 rttMs=40 ticks=32 bytes=180000 acks=160 p95Us=41000 maxUs=56000 maxPending=2,2,2,2,2
HEADLESS images=10 drawRequests=200 bitmaps=1
CLOCK PROBE tick=32 advanced=32 elapsedMs={elapsed}
Replay finished: MATCH: all 32 compared ticks (0..31)
""")

    def test_each_clock_is_trimmed_before_pooling(self):
        with patch('sys.argv', ['compare', str(self.src), *map(str, self.runs)]), redirect_stdout(StringIO()) as out:
            main()
        lines = out.getvalue().splitlines()
        self.assertEqual(lines, compare(self.src, self.runs))
        self.assertIn('A1 ticks=2 elapsed_us=90000 actual_tps=22.222', lines[1])
        self.assertEqual(lines[-2], 'A ticks=4 elapsed_us=230000 actual_tps=17.391 median_ms=55.0000 '
                         'p50_ms=50.000 p95_ms=80.000 p99_ms=80.000 max_ms=80.000 over_50ms=2')
        self.assertIn('B ticks=4 elapsed_us=100000 actual_tps=40.000', lines[-1])

    def test_requires_same_inputs_outputs_and_mode(self):
        work = self.runs[-1]
        for name in (*benchmark.START, 'commands.bin', 'hashes.bin', 'replay-test/globals.bin',
                     'replay-test/hashes.bin', 'replay-test/probe-replayed.bin', 'replay-test/benchmark.csv'):
            file = work / name
            original = file.read_bytes()
            file.write_bytes(original + b'x')
            with self.subTest(file=name), self.assertRaises(ValueError):
                compare(self.src, self.runs)
            file.write_bytes(original)
        log = work / 'replay-test/probe-replay.log'
        original = log.read_text()
        for key in ('rttMs=40', 'seats=5', 'workers=4', 'PACE SMOOTH', 'acks=160', 'periodicSnapshots=0'):
            log.write_text(original.replace(key, 'wrong'))
            with self.subTest(mode=key), self.assertRaises(ValueError):
                compare(self.src, self.runs)

    def test_reused_directory_exits_without_partial_results(self):
        args = [str(self.src), *map(str, self.runs[:3]), str(self.runs[2] / '..' / 'benchmark-0')]
        with patch('sys.argv', ['compare', *args]), redirect_stderr(StringIO()), \
                redirect_stdout(StringIO()) as out, self.assertRaises(SystemExit) as stopped:
            main()
        self.assertEqual(stopped.exception.code, 1)
        self.assertEqual(out.getvalue(), '')
