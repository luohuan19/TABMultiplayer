"""Private room audit, including failures hidden by a healthy server summary."""

from pathlib import Path
import struct
from tempfile import TemporaryDirectory
import unittest

from check_replay import ROW
from roundtrip import BATCH, COMMAND, ENTITY, HEADER
from test_verify_native import D, client, host
from verify_native_run import audit


def write_log(path, lines):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(''.join('13:00:00.000 [INF] [T1] ' + line + '\r\n' for line in lines),
                    encoding='utf-8-sig')


def loaded(digest=D, value=62, entity=2):
    return (HEADER.pack(-1, int(digest, 16), 2) + struct.pack('<qqi', 3, value, 1) +
            ENTITY.pack(entity, 1, 0, 0))


class RoomRunTest(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        run = self.root / 'room-test/world-0/replay-test'
        self.run = run
        self.binding = f'NATIVE BEGIN source=True count=1 rows={D}'
        write_log(run / 'probe-replay.log', [
            'HEADLESS platform selected', 'CLOCK PROBE took over at 0,',
            'HEADLESS images=0 drawRequests=0 bitmaps=0',
            'Recorded start state applied: 0 values corrected on 1 entities (0 missing here, 0 only here, ok)',
            'World grid vs the recording: identical: grid 1',
            f'AUTH READY slot=0 players=5 start={D}', self.binding,
            'CLOCK PROBE tick=360 advanced=360 elapsedMs=13000',
            'HEADLESS images=0 drawRequests=0 bitmaps=0', *host(5)])
        (run / 'hashes.bin').write_bytes(b''.join(ROW.pack(i, int(D, 16), *([0] * 64)) for i in range(360)))
        (run / 'probe-loaded.bin').write_bytes(loaded())
        (run / 'probe-replayed.bin').write_bytes(loaded())
        (run / 'commands.bin').write_bytes(b'')
        self.rows = [f'{i},{1200+i*33}' + f',{i-1}' * 5 + '\n' for i in range(360)]
        (run / 'progress.csv').write_text(''.join(self.rows))
        self.seats = []
        for i in range(1, 6):
            base = self.root / f'p{i}/drive_c/users/ubuntu/AppData/Local/TABMP/probe/test'
            self.seats.append(base)
            (base / 'start/replay-test').mkdir(parents=True)
            (base / 'start/verified.txt').write_text('360')
            self.seat(i)

    def seat(self, number, digest=D, value=62, entity=2):
        base = self.seats[number - 1]
        lines = [s.replace('players=2', 'players=5').replace('start=' + D, 'start=' + digest)
                 for s in client(number)]
        write_log(base / 'mod/logs/TABMP_replay_2.log', [self.binding.replace('True', 'False'), *lines])
        (base / 'start/replay-test/probe-loaded.bin').write_bytes(loaded(digest, value, entity))

    def managed_fixture(self):
        run = self.run
        original = run / 'probe-replay.log'
        contents = original.read_text(encoding='utf-8-sig').splitlines()
        lines = [line.split('[T1] ', 1)[1] for line in contents]
        first = lines.index(host(5)[0]) + 1
        lines[first:first] = [
            'ORDER PREP enabled=1 methods=5 elapsedUs=21',
            'AUTH ENGINE slot=0 optimized=True workers=4',
            'CLOUD SAVE complete next=76 final=False',
            'CLOUD PAUSE next=136',
            'CLOUD RESUME next=136',
            'CLOUD SAVE complete next=360 final=True',
            'PACE SMOOTH advanced=50 maxLeadUs=4311',
        ]
        for file in ('commands.bin', 'hashes.bin', 'probe-replayed.bin', 'probe-replay.log'):
            (run / file).unlink()
        log = run.parent / 'logs/TABMP_replay_woven_live.log'
        write_log(log, lines)
        return log, lines

    def test_native_burst_must_fit_replay_even_when_dispatch_log_matches(self):
        path = self.run / 'probe-replay.log'
        original = path.read_text(encoding='utf-8-sig')

        def record(slots):
            data = bytearray(BATCH.pack(1, 0, len(slots)))
            accepted, dispatched = [], []
            for seq, slot in enumerate(slots, 1):
                data.extend(COMMAND.pack(slot, 6, seq, seq, 0))
                request = slots[:seq].count(slot)
                accepted.append(f'AUTH ACCEPT tick=1 slot={slot} request={request} seq={seq} kind=6')
                dispatched.append(f'PROBE HUD tick=1 player={slot} kind=6 seq={seq}')
            (self.run / 'commands.bin').write_bytes(data)
            path.write_text(original + '\n'.join(accepted + dispatched) + '\n')

        slots = [5, 2, 2, 3] * 4
        record(slots)
        self.assertIn('orders=16', audit(self.root, 360, min_orders=16)[0])
        record(slots + [1])
        with self.assertRaisesRegex(ValueError, 'Native command batch'):
            audit(self.root, 360)
        record([6])
        with self.assertRaisesRegex(ValueError, 'outside the room'):
            audit(self.root, 360)

    def test_timed_live_room_requires_explicit_mode_and_all_evidence(self):
        log, lines = self.managed_fixture()
        report = audit(self.root, 360, managed=True)
        self.assertIn('players=5 ticks=360 orders=unavailable', report[0])
        self.assertIn('loadChecksumsIncludingAuthority=1', report[0])
        self.assertIn('MANAGED timer=360 wireTicks=0 journal=absent savedNext=76 pauseResumeNext=136 finalNext=360',
                      report)
        self.assertIn('slot=5 start=1 samples=2 localTicks=0', report[-1])
        with self.assertRaises(OSError):
            audit(self.root, 360)
        with self.assertRaisesRegex(ValueError, 'minimum orders'):
            audit(self.root, 360, managed=True, min_orders=1)
        with self.assertRaisesRegex(ValueError, 'full timer'):
            audit(self.root, 361, managed=True)
        with self.assertRaisesRegex(ValueError, 'duration'):
            audit(self.root, 359, managed=True)
        where = lines.index('CLOUD SAVE complete next=360 final=True')
        write_log(log, lines[:where] + ['CLOUD TIMER decision tick=359'] + lines[where:])
        self.assertIn('ticks=360', audit(self.root, 359, managed=True)[0])
        write_log(log, lines)
        self.seat(5, 'E' * 16, 63)
        with self.assertRaisesRegex(ValueError, 'pre-tick authority'):
            audit(self.root, 360, managed=True)
        self.seat(5)
        (self.seats[4] / 'start/verified.txt').unlink()
        with self.assertRaises(OSError):
            audit(self.root, 360, managed=True)

    def test_timed_control_sequence_and_engine_summary(self):
        log, lines = self.managed_fixture()
        for old, replacement in (
            ('ORDER PREP enabled=1 methods=5 elapsedUs=21', ''),
            ('CLOUD SAVE complete next=76 final=False', ''),
            ('CLOUD SAVE complete next=76 final=False', 'CLOUD SAVE complete next=201 final=False'),
            ('CLOUD PAUSE next=136', 'other CLOUD PAUSE next=136'),
            ('CLOUD RESUME next=136', 'CLOUD RESUME next=137'),
            ('CLOUD RESUME next=136', ''),
            ('CLOUD SAVE complete next=360 final=True', ''),
            ('CLOUD SAVE complete next=360 final=True', 'CLOUD SAVE complete next=359 final=True'),
            ('AUTH FINAL slot=5 ack=359 duplicates=0 failure=none', 'AUTH FINAL slot=5 ack=359 duplicates=0 failure=lost'),
        ):
            with self.subTest(event=old, replacement=replacement):
                self.assertIn(old, lines)
                write_log(log, [replacement if line == old else line for line in lines])
                with self.assertRaises(ValueError):
                    audit(self.root, 360, managed=True)
        final = 'CLOUD SAVE complete next=360 final=True'
        write_log(log, [line for line in lines if line != final] + [final])
        with self.assertRaisesRegex(ValueError, 'control'):
            audit(self.root, 360, managed=True)
        write_log(log, lines + ['NATIVE REJOIN tick=89 count=1'])
        with self.assertRaisesRegex(ValueError, 'rejoined'):
            audit(self.root, 360, managed=True)
        write_log(log, lines)
        (self.run / 'commands.bin').write_bytes(b'')
        with self.assertRaisesRegex(ValueError, 'journal'):
            audit(self.root, 360, managed=True)
        log.rename(self.run / 'probe-replay.log')
        with self.assertRaisesRegex(ValueError, 'managed authority log'):
            audit(self.root, 360, managed=True)

    def test_five_seats_and_publication_boundaries(self):
        report = audit(self.root, 360)
        self.assertIn('players=5 ticks=360 orders=0', report[0])
        self.assertIn('tps=30.303 p95IntervalMs=33', report[1])
        self.assertIn('maxPending=1,1,1,1,1', report[1])
        self.assertIn('slot=5 start=1 samples=2 localTicks=0', report[-1])
        with self.assertRaisesRegex(ValueError, 'Insufficient orders'):
            audit(self.root, 360, min_orders=1)
        with self.assertRaises(ValueError):
            audit(self.root, 600)

    def test_all_seats_agree_but_authority_does_not(self):
        for i in range(1, 6):
            self.seat(i, 'E' * 16, 63)
        with self.assertRaisesRegex(ValueError, 'pre-tick authority'):
            audit(self.root, 360)
        report = audit(self.root, 360, published=True)
        self.assertIn('loadChecksumsIncludingAuthority=2', report[0])
        self.assertIn('LOAD slot=5 hashMatch=0 changedGlobals=1', report)
        self.seat(5, 'E' * 16, 63, 4)
        with self.assertRaisesRegex(ValueError, 'initial entities'):
            audit(self.root, 360, published=True)

    def test_matching_hashes_do_not_hide_different_cached_totals(self):
        self.seat(4, D, 61)
        for managed in (False, True):
            if managed:
                self.managed_fixture()
            with self.assertRaisesRegex(ValueError, 'global values'):
                audit(self.root, 360, managed=managed)
            report = audit(self.root, 360, managed=managed, published=True)
            self.assertIn('LOAD slot=4 hashMatch=1 changedGlobals=1', report)

    def test_trace_must_match_room(self):
        for change in ('', '3,1300,2,2,-1,2,2\n', '3,1300,2,2,4,2,2\n', '3,1,2,2,2,2,2\n'):
            rows = self.rows.copy()
            rows[3] = change
            (self.run / 'progress.csv').write_text(''.join(rows))
            with self.assertRaisesRegex(ValueError, 'progress'):
                audit(self.root, 360)

    def test_cannot_mix_receipt_and_snapshot(self):
        seat = self.seats[-1]
        (seat / 'start/replay-test/probe-loaded.bin').write_bytes(loaded('B' * 16))
        with self.assertRaisesRegex(ValueError, 'snapshot differs'):
            audit(self.root, 360, published=True)
        (seat / 'start/verified.txt').write_text('35')
        with self.assertRaisesRegex(ValueError, 'receipt'):
            audit(self.root, 360, published=True)
