"""Offline diagnosis of authority replays that stop at the first mismatch."""

from contextlib import redirect_stdout
from io import StringIO
from pathlib import Path
import struct
from tempfile import TemporaryDirectory
from unittest import TestCase

from check_replay import ROW
from compare_replay import capture, compare, compare_loaded, main
from roundtrip import BATCH, COMMAND, ENTITY, HEADER


def row(tick, state=1, bucket=None):
    return ROW.pack(tick, state, *(int(i == bucket) for i in range(64)))


def snapshot(tick, state, next_id, *entities):
    return (HEADER.pack(tick, state, 2) + struct.pack('<qqi', next_id, 0, len(entities))
            + b''.join(ENTITY.pack(*item) for item in entities))


def order(tick, payload):
    return BATCH.pack(tick, 0, 1) + COMMAND.pack(1, 2, 1, 1, len(payload)) + payload


class ReplayDiagnosis(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.a, self.b = Path(tmp.name) / 'recording', Path(tmp.name) / 'replay'
        self.a.mkdir()
        self.b.mkdir()

    def report(self, reference, replay, expected=1):
        (self.a / 'hashes.bin').write_bytes(reference)
        (self.b / 'hashes.bin').write_bytes(replay)
        out = StringIO()
        with redirect_stdout(out):
            result = main([str(self.a), str(self.b / 'hashes.bin')])
        self.assertEqual(result, expected, out.getvalue())
        return out.getvalue()

    def test_first_mismatch_wins_over_shorter_replay(self):
        reference = b''.join(row(i) for i in range(450))
        replay = reference[:156 * ROW.size] + row(156, 2, 54)
        (self.a / 'commands.bin').write_bytes(order(140, b'a') + order(160, b'b'))
        (self.a / 'probe-tick-156.bin').write_bytes(snapshot(156, 1, 200, (54, -1, 0, 1), (118, 1, 0, 1)))
        (self.b / 'probe-tick-156.bin').write_bytes(snapshot(156, 2, 201, (54, 0, 1 << 31, 1), (182, 1, 0, 1)))
        output = self.report(reference, replay)
        for expected in ['reference=450 replay=157', 'tick 156', 'entity ID % 64)=[54]', 'NextId=200->201',
                         'id=54 bucket=54 Type=0xFFFFFFFF->0x00000000 X=0x00000000->0x80000000',
                         'id=118 bucket=54 only in reference typeHash=00000001', 'id=182 bucket=54 only in replay',
                         '(140, 1, 2, 1)', 'No paired commands.bin']:
            self.assertIn(expected, output)
        self.assertNotIn('(160,', output)

    def test_state_only_bucket_only_and_unequal_length(self):
        self.assertIn('check globals', self.report(row(0), row(0, 9)))
        self.assertIn('=[4]', self.report(row(0), row(0, bucket=4)))
        self.assertIn('first missing tick=1', self.report(row(0), row(0) + row(1)))
        self.assertIn('MATCH all hash rows', self.report(row(0), row(0), 0))

    def test_position_and_optional_type_map(self):
        name = self.a / 'types.txt'
        name.write_text('FFFFFFFF\tWorker_B\nnot a map\n', encoding='utf-8-sig')
        for folder, state, x in [(self.a, 1, 0x3F800000), (self.b, 2, 0x40000000)]:
            (folder / 'probe-tick-0.bin').write_bytes(snapshot(0, state, 20, (63, -1, x, 0)))
        output = self.report(row(0), row(0, 2, 63))
        self.assertIn('typeHash=FFFFFFFF type=Worker_B position=(1,0)->(2,0)', output)

    def test_commands_include_payload_and_missing_batches(self):
        hashes = row(0) + row(1)
        (self.a / 'commands.bin').write_bytes(order(1, b'a'))
        journal = self.b / 'commands.bin'
        journal.write_bytes(order(1, b'b'))
        self.assertIn('payload differs', self.report(hashes, hashes))
        journal.write_bytes(b'')
        self.assertIn('command batch mismatch', self.report(hashes, hashes))
        journal.write_bytes(order(1, b'a'))
        self.assertIn('Matching command batches=1', self.report(hashes, hashes, 0))

    def test_load_snapshot_reports_globals_separately_from_entities(self):
        a, b = [folder / 'probe-loaded.bin' for folder in (self.a, self.b)]
        entity = (54, -1, 0, 1)
        a.write_bytes(snapshot(-1, 12, 30, entity))
        b.write_bytes(a.read_bytes())
        with redirect_stdout(StringIO()):
            self.assertEqual(main(['--loaded', str(self.a), str(b)]), 0)
        # A diagnostic global can change without affecting the published hash.
        altered = bytearray(a.read_bytes())
        struct.pack_into('<q', altered, HEADER.size + 8, -12)
        b.write_bytes(altered)
        output = StringIO()
        with redirect_stdout(output):
            self.assertEqual(main(['--loaded', str(a), str(self.b)]), 1)
        self.assertIn('globals[1]=0->-12', output.getvalue())
        self.assertIn('changedEntities=0 changedGlobals=1', output.getvalue())
        log = self.a / 'probe-replay.log'
        log.write_text('Checksum globals (2): NextId,LayerActivity (noise, hash)\n')
        output = StringIO()
        with redirect_stdout(output):
            self.assertEqual(main(['--loaded', str(a), str(b), '--globals-log', str(log)]), 1)
        self.assertIn('globals[1] LayerActivity (noise, hash)=0->-12', output.getvalue())
        log.write_text('Checksum globals (3): NextId,WoodProduction,Other\n')
        with self.assertRaises(ValueError), redirect_stdout(StringIO()):
            compare_loaded(a, b, log)
        b.write_bytes(snapshot(0, 12, 30, entity))
        with self.assertRaises(ValueError):
            compare_loaded(a, b)
        with self.assertRaises(ValueError):
            compare_loaded(a, self.a)

    def test_reject_unrelated_or_damaged_snapshots(self):
        path = self.b / 'probe-tick-156.bin'
        entity = (54, -1, 0, 0)
        valid = snapshot(156, 2, 1, entity)
        for data in [valid[:12], valid[:-1], valid + b'x', snapshot(155, 2, 1, entity),
                     snapshot(156, 3, 1, entity), snapshot(156, 2, 1, entity, entity)]:
            path.write_bytes(data)
            with self.assertRaises(ValueError):
                capture(path, 156, 2)

    def test_reject_broken_or_aliased_inputs(self):
        (self.a / 'hashes.bin').write_bytes(row(0))
        with self.assertRaises(ValueError):
            compare(self.a, self.a / 'hashes.bin')
        for data in (row(0)[:-1], row(1)):
            (self.b / 'hashes.bin').write_bytes(data)
            with redirect_stdout(StringIO()), self.assertRaises(ValueError):
                compare(self.a, self.b)
        (self.b / 'hashes.bin').write_bytes(row(0))
        (self.a / 'commands.bin').write_bytes(order(0, b'a')[:-1])
        with redirect_stdout(StringIO()), self.assertRaises(ValueError):
            compare(self.a, self.b)
