"""Offline acceptance tests for the complete server and desktop evidence."""
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import unittest

import verify_native


D = '1234567890ABCDEF'


def state(tag, ticks, returned=False):
    n = ticks - 289 if returned else ticks
    return (f'NATIVE {tag} ticks={ticks} rows=7025 hash={D} colony={D} grid={D} updates={n} '
            f'created=0 removed=0 poses=100 bytes={n * 500} maxBytes=300 workMs=1.5 positionsMs=0.5')


def host(seats=2):
    return [f'AUTH START verified={seats} tick=0 hash={D}',
            state('PUBLISH', 1), state('PUBLISH', 300), state('SOURCE', 360),
            *(f'AUTH FINAL slot={slot} ack=359 duplicates=0 failure=none' for slot in range(1, seats + 1)),
            'AUTH COMPLETE ticks=360 slot=0']


def client(slot=1, returned=False):
    return [f'SEAT READY slot={slot} players=2 start={D}',
            *([f'NATIVE RETURN slot={slot} tick=289 localTicks=0 retained=True'] if returned else
              [f'NATIVE READY authorityTick=0 authorityHash={D} localTicks=0', state('MIRROR', 1)]),
            state('MIRROR', 300, returned),
            state(f'COMPLETE slot={slot} localTicks=0', 360, returned),
            'NATIVE RENDER players=2 through=359 frames=800 intervals=790 focusedMs=9650.0 '
            'fps=81.87 p95FrameMs=18.3 p99FrameMs=25.0 over50ms=2 maxFrameMs=85.0']


class ReceiptTests(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def save(self, name, messages):
        path = self.root / name
        path.write_text(''.join('21:00:00.123 [INF] [T1] ' + line + '\r\n' for line in messages),
                        encoding='utf-8-sig')
        return path

    def compare(self, authority=None, a=None, b=None, **settings):
        return verify_native.compare(self.save('server', authority or host()),
                                     [self.save('a', a or client()), self.save('b', b or client(2))], **settings)

    def test_round_trip(self):
        data = self.compare(b=client(2, returned=True), min_ticks=360, require_fps=80)
        self.assertEqual(data[0], 'MATCH players=2 ticks=360 rows=7025 bytes=180000')
        self.assertIn('slot=2 start=290 samples=1 localTicks=0', data[-1])
        self.assertIn('p95_ms=18.3', data[-1])
        self.assertNotIn(D, ' '.join(data))
        self.assertTrue(self.compare(a=client()[:-1]))

    @unittest.skipUnless(shutil.which('sh') and shutil.which('bash') and shutil.which('grep'),
                         'needs the Linux host shell')
    def test_managed_room_keeps_full_numeric_receipts_from_one_file(self):
        script = Path(__file__).with_name('try-room.sh').read_text(encoding='utf-8')
        function = script[script.index('room_receipts() {'):script.index('cleanup() {')]
        export, = [s for s in script.splitlines() if s.strip().startswith('room_receipts ')]
        def extract():
            subprocess.run(['bash', '-ec', 'probe() { "$@"; }\n' + function +
                            'd=$1; room=$1\n' + export, 'test', str(self.root)], check=True)
            return self.root / 'native-authority.log'

        self.assertEqual(extract().read_bytes(), b'')
        filename = 'TABMP_replay_woven_room.log'
        scratch = self.root / 'tmp123/0/bin/logs' / filename
        scratch.parent.mkdir(parents=True)
        self.save(scratch, host())
        self.assertEqual(list(verify_native.messages(extract())), host())
        moved = self.root / 'world-0/logs' / filename
        moved.parent.mkdir(parents=True)
        numeric = [line.replace('positionsMs=0.5', 'positionsMs=0,5 modelsMs=10,5 worldMs=1,0 '
                                'packMs=2,3 mergeMs=5,1 captureMs=0,0 emitMs=4,1 rowBytes=11 '
                                'colonyBytes=2 modelBytes=12 gridBytes=3') for line in host()]
        self.save(moved, numeric[:2] + ['unrelated event'] * 150 +
                  ['AUTH FINAL slot=2 ack=0 duplicates=0 failure=private',
                   numeric[2] + ' private', numeric[2] + ' note=private',
                   'unrelated ' + numeric[2], 'SEAT READY slot=1 private'] + numeric[2:])
        result = extract()
        self.assertEqual(list(verify_native.messages(result)), numeric)
        self.assertNotIn(b'private', result.read_bytes())
        peers = [self.save('one', client()), self.save('two', client(2, returned=True))]
        self.assertTrue(verify_native.compare(result, peers, min_ticks=360, require_fps=80))
        self.save(moved, numeric[1:])
        with self.assertRaisesRegex(ValueError, 'Incomplete authority'):
            verify_native.compare(extract(), peers)

    def test_no_fabricated_receipts(self):
        for values in [dict(a=client(2)), dict(authority=host(1)), dict(authority=host()[1:]),
                       dict(b=client(2)[1:]), dict(b=client(2)[0:2] + client(2)[3:]),
                       dict(a=client() + client()), dict(min_ticks=361), dict(a=client()[:-1], require_fps=1),
                       dict(require_fps=83)]:
            with self.subTest(values=values), self.assertRaises(ValueError):
                self.compare(**values)

    def test_frame_time_per_seat(self):
        fast = [s.replace('p95FrameMs=18.3', 'p95FrameMs=16,7') for s in client()]
        # Both averages pass. The other player sees long frames.
        with self.assertRaisesRegex(ValueError, 'Seat 2 missed P95'):
            self.compare(a=fast, require_fps=80, max_p95_ms=16.7)
        self.assertTrue(self.compare(a=fast, require_fps=80, max_p95_ms=18.3))
        for changed in [client()[:-1],
                        [s.replace('through=359', 'through=329') for s in client()],
                        [s.replace('intervals=790', 'intervals=299') for s in client()]]:
            with self.assertRaisesRegex(ValueError, 'insufficient focused renders'):
                self.compare(a=changed, max_p95_ms=20)
        for limit in (0, -1, float('nan'), float('inf')):
            with self.assertRaisesRegex(ValueError, 'positive'):
                self.compare(max_p95_ms=limit)

    def test_differences(self):
        for old, new in [('localTicks=0', 'localTicks=1'), ('MIRROR', 'BAD'),
                         ('grid=' + D, 'grid=' + '0' * 16), ('created=0', 'created=1'),
                         ('NATIVE COMPLETE', 'error NATIVE COMPLETE'), ('updates=300', 'updates=301'),
                         ('bytes=180000', 'bytes=1'), ('authorityHash=' + D, 'authorityHash=' + 'F' * 16)]:
            with self.subTest(field=old), self.assertRaises(ValueError):
                self.compare(a=[line.replace(old, new) for line in client()])
        for old, new in [('ack=359', 'ack=350'), ('failure=none', 'failure=failed'),
                         ('verified=2', 'verified=1'), ('ticks=360', 'ticks=3600000000000')]:
            with self.subTest(field=old), self.assertRaises(ValueError):
                self.compare(authority=[line.replace(old, new) for line in host()])
