"""Offline acceptance tests for the complete server and desktop evidence."""
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import unittest

import room_timing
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

    def test_restored_opening_must_match_the_authority(self):
        loaded = f'AUTH READY slot=0 players=2 start={D}'
        restored = f'SEAT OPENING local={"0" * 16} restored={D}'
        first = [restored] + client()
        second = [restored.replace("0" * 16, "F" * 16)] + client(2, returned=True)
        server = [loaded] + host()
        self.assertTrue(self.compare(server, first, second))
        for authority, a, b in [
            (host(), first, second),
            ([loaded.replace(D, 'F'*16)] + host(), first, second),
            ([loaded.replace('players=2', 'players=1')] + host(), first, second),
            ([loaded] + server, first, second),
            (server, [restored.replace(D, 'F'*16)] + client(), second),
            (server, [restored] + first, second),
            (server, client() + [restored], second),
            (server, first, client(2)),
            (server, first, [restored + ' invalid'] + client(2))
        ]:
            with self.assertRaises(ValueError):
                self.compare(authority, a, b)

    def test_authority_load_without_seat_opening_records(self):
        loaded = f'AUTH READY slot=0 players=2 start={D}'
        self.assertTrue(self.compare([loaded] + host()))
        # Unanimous client hashes cannot override the authority's evidence.
        mismatch = loaded.replace(D, 'F' * 16)
        for line in (mismatch, loaded.replace('players=2', 'players=1')):
            with self.assertRaisesRegex(ValueError, 'before tick zero'):
                self.compare([line] + host())
        binding = f'NATIVE BEGIN source=True count=7025 rows={D}'
        joined = binding.replace('True', 'False')
        self.assertTrue(self.compare([mismatch, binding] + host(), [joined] + client(),
                                     [joined] + client(2), published=True))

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
        loaded = f'AUTH READY slot=0 players=2 start={D}'
        self.save(scratch, [loaded + ' private', loaded.replace('slot=0', 'slot=1'), loaded] + host())
        self.assertEqual(list(verify_native.messages(extract())), [loaded] + host())
        moved = self.root / 'world-0/logs' / filename
        moved.parent.mkdir(parents=True)
        numeric = [line.replace('positionsMs=0.5', 'positionsMs=0,5 modelsMs=10,5 worldMs=1,0 '
                                'packMs=2,3 mergeMs=5,1 captureMs=0,0 emitMs=4,1 rowBytes=11 '
                                'colonyBytes=2 modelBytes=12 gridBytes=3 captureOwnerFrames=299 '
                                'captureOwnerMs=217,3') for line in host()]
        publication = next(line for line in numeric if 'captureOwnerFrames=' in line)
        events = ('NATIVE EVENTS tick=299 messages=1 alerts=0 effects=7 unavailable=0 '
                  'droppedSounds=0 droppedNotices=0 positional=7 emptyGroups=0 '
                  'mixerCalls=0 mixerAccepted=0 soundMissing=0 soundErrors=0')
        numeric.insert(2, events)
        timing = ('AUTH TIMING ticks=300 logicUs=53102 physicsOrdersUs=13420 deferredUs=3210 '
                  'publishUs=5210 otherUs=220 totalUs=75162 maxUs=140040')
        numeric.insert(3, timing)
        phases = ('physicsUs=234 colonyUs=1000 ordersUs=0 beginUs=0 localUs=35 tilesUs=50 sharedUs=42000 '
                  'spritesUs=300 systemsUs=0 pathsUs=2000 interpUs=0 checksumUs=239')
        average = 'AUTH PHASES ticks=300 ' + phases
        peak = 'AUTH SLOW ticks=300 tick=127 totalUs=140040 logicUs=90000 deferredUs=100 publishUs=5000 ' + phases
        pace = ('AUTH PACE ticks=300 end20=187 us20=1169000 low20=12 count20=251 '
                'end100=201 us100=5217000 low100=3 count100=171 end300=0 us300=0 low300=0 count300=0')
        physics = 'AUTH PHYSICS ticks=300 steps=120 preUs=130 solveUs=300 postUs=150'
        numeric[4:4] = [average, physics, peak, pace]
        # Serve flushes the last 60 completed samples after the final ACKs.
        numeric[-1:-1] = [line.replace('ticks=300', 'ticks=360').replace('tick=127', 'tick=359')
                          for line in (timing, average, peak)]
        numeric.insert(-1, 'AUTH PACE ticks=360 end20=187 us20=1169000 low20=12 count20=311 '
                       'end100=201 us100=5217000 low100=3 count100=231 '
                       'end300=329 us300=13977000 low300=0 count300=31')
        binding = f'NATIVE BEGIN source=True count=7025 rows={D}'
        numeric.insert(0, binding)
        self.save(moved, numeric[:2] + ['unrelated event'] * 150 +
                  [publication + ' private', publication.replace('captureOwnerMs=217,3', 'captureOwnerMs=private'),
                   publication.replace('captureOwnerFrames=299', 'captureOwnerFrames=private'),
                   events + ' private', events.replace('effects=7', 'effects=private'),
                   timing + ' private', timing.replace('logicUs=53102', 'logicUs=private'),
                   physics + ' private', physics.replace('steps=120', 'steps=0'),
                   average + ' private', peak.replace('tick=127', 'tick=private'),
                   pace + ' private', pace.replace('end100=201', 'end100=private'),
                   pace.replace(' count300=0', ''), pace.replace('low20=12', 'low20=-1'),
                   average.replace('sharedUs=42000', 'sharedUs=private'), peak + ' name=private',
                   binding + ' private', binding.replace('True', 'False'),
                   'AUTH FINAL slot=2 ack=0 duplicates=0 failure=private',
                   numeric[2] + ' private', numeric[2] + ' note=private',
                   'unrelated ' + numeric[2], 'SEAT READY slot=1 private'] + numeric[2:])
        result = extract()
        self.assertEqual(list(verify_native.messages(result)), numeric)
        report = room_timing.summary(result.read_text(encoding='utf-8-sig').splitlines())
        self.assertIn('低于 20 TPS 的窗口 12/311 个', report)
        self.assertIn('低于 20 TPS 的窗口 0/31 个', report)
        self.assertIn('120 次同步物理步，每步平均准备 0.13 ms、求解 0.30 ms、位置回写 0.15 ms', report)
        self.assertNotIn(b'private', result.read_bytes())
        peers = [self.save('one', client()), self.save('two', client(2, returned=True))]
        self.assertTrue(verify_native.compare(result, peers, min_ticks=360, require_fps=80))
        self.save(moved, numeric[2:])
        with self.assertRaisesRegex(ValueError, 'Incomplete authority'):
            verify_native.compare(extract(), peers)

    def test_published_states_are_distinct_from_load_checksums(self):
        start = f'NATIVE BEGIN source=True count=7025 rows={D}'
        joined = start.replace('True', 'False')
        authority, one = [start] + host(), [joined] + client()
        two = [joined] + [s.replace('start=' + D, 'start=' + 'F' * 16) for s in client(2)]
        with self.assertRaisesRegex(ValueError, 'pre-tick'):
            self.compare(authority, one, two)
        self.assertIn('PUBLISHED MATCH loadChecksums=2', self.compare(authority, one, two, published=True)[0])
        for bad in [two[1:], [joined] + two, [start] + two[1:], [joined] + client(2, returned=True),
                    [joined.replace('7025', '7026')] + two[1:],
                    [joined.replace(D, 'F' * 16)] + two[1:],
                    [s.replace('authorityHash=' + D, 'authorityHash=' + 'F' * 16) for s in two],
                    [s.replace('bytes=500 ', 'bytes=501 ') for s in two]]:
            with self.assertRaises(ValueError):
                self.compare(authority, one, bad, published=True)
        with self.assertRaises(ValueError):
            self.compare(host(), one, two, published=True)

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
