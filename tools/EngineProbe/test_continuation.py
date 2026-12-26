"""Checks for process restart and split command replay without a game install."""

from io import BytesIO, StringIO
from contextlib import redirect_stdout
from pathlib import Path
import struct
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch

from check_replay import ROW, check_clock, compare
from continuation import RejectedCheckpoint, check_join, check_rejection, exercise, split_commands
from roundtrip import BATCH, COMMAND, HEADER, ENTITY, PAIR


def command(tick, phase=0, kind=1):
    return BATCH.pack(tick, phase, 1) + COMMAND.pack(0, kind, 90, tick, 2) + b'ab'


class ContinuationChecks(TestCase):
    def test_mayor_choice_at_cut_stays_in_the_tail(self):
        body = b'\x00\x01A\x01B\x01A' + struct.pack('<i', 2)
        mayor = BATCH.pack(4, 0, 1) + COMMAND.pack(1, 3, 4, 4, len(body)) + body
        prefix, tail = split_commands(command(3) + mayor, 9, 4)
        self.assertEqual(prefix, (command(3), [(3, 0, 1, 3)]))
        self.assertEqual(tail, (mayor, [(4, 1, 3, 4)]))
        with self.assertRaises(ValueError):
            split_commands(mayor + BATCH.pack(5, 0, 1) + mayor[BATCH.size:], 9, 5)

    def test_split_preserves_whole_batches_including_first_tick_after_cut(self):
        prefix, tail = command(3), command(4) + command(8)
        a, b = split_commands(prefix + tail, 9, 4)
        self.assertEqual(a, (prefix, [(3, 0, 1, 3)]))
        self.assertEqual(b, (tail, [(4, 0, 1, 4), (8, 0, 1, 8)]))
        for data in (prefix, tail, tail + prefix, prefix + tail[:-1], prefix + tail + b'x',
                     prefix + command(4, kind=4) + tail, prefix + command(4, 1) + tail):
            with self.assertRaises(ValueError):
                split_commands(data, 9, 4)

    def test_only_absolute_ticks_and_complete_suffix_are_accepted(self):
        a, b, c = (ROW.pack(i, *range(65)) for i in range(3))
        compare(BytesIO(a+b+c), BytesIO(b+c), 3, start=1)
        for bad in (a+b, b, b+c+a, b+c[:-1], b+c[:-1]+b'\x01'):
            with self.assertRaises(ValueError):
                compare(BytesIO(a+b+c), BytesIO(bad), 3, start=1)
        log = '\n'.join(['HEADLESS platform selected', 'HEADLESS images=1 drawRequests=0 bitmaps=0',
                         'CLOCK PROBE took over at 1, thread=1', 'HEADLESS images=1 drawRequests=0 bitmaps=0',
                         'CLOCK PROBE tick=3 advanced=2 elapsedMs=34 TPS=58.8',
                         'Replay finished: MATCH: all 2 compared ticks (0..2)'])
        self.assertEqual(check_clock(log, 3, start=1), (34, 0))
        for bad in (log.replace('at 1,', 'at 0,'), log.replace('advanced=2', 'advanced=3'),
                    log.replace('all 2', 'all 3')):
            with self.assertRaises(ValueError):
                check_clock(bad, 3, start=1)

    def test_no_future_order_before_verification(self):
        gate = 'PROBE BOUNDARY next=4 verifyThrough=11\nPROBE JOIN verified next=12 prefix=12 orders=1\n'
        order = 'PROBE HUD tick=12 player=0 kind=1 seq=4\n'
        tail = [(12, 0, 1, 4)]
        check_join(gate + order, 4, 4, tail)
        for log in (gate, order, order + gate, order + gate + order, gate * 2 + order,
                    gate.replace('prefix=12', 'prefix=0') + order, gate.replace('Through=11', 'Through=8') + order):
            with self.assertRaises(ValueError):
                check_join(log, 4, 4, tail)

    def test_rejection_needs_all_eight_rows_and_real_divergence(self):
        log = ('PROBE BOUNDARY next=1 verifyThrough=8\nPROBE HUD tick=2 player=0 kind=2 seq=1\n'
               'PROBE REJECT mismatch=2 next=9\n')
        events = [(2, 0, 2, 1), (9, 0, 2, 2)]
        rows = [ROW.pack(i, *range(65)) for i in range(10)]
        correct = b''.join(rows)
        rows[2] = rows[2][:-1] + b'\x01'
        actual = b''.join(rows[1:9])
        self.assertEqual(check_rejection(log, 1, events, BytesIO(correct), BytesIO(actual)), 2)
        for text, data in ((log, actual[:-1]), (log, actual + rows[9]), (log, correct[ROW.size:-ROW.size]),
                           (log + 'PROBE JOIN', actual), (log.replace('mismatch=2', 'mismatch=4'), actual),
                           (log + 'PROBE HUD tick=9 player=0 kind=2 seq=2', actual)):
            with self.assertRaises(ValueError):
                check_rejection(text, 1, events, BytesIO(correct), BytesIO(data))

    def run_trial(self, root, native_error, fallback_error):
        with redirect_stdout(StringIO()):
            original = HEADER.pack(-1, 7, 1) + struct.pack('<qi', 17, 1) + ENTITY.pack(3, 12, 0, 0)
            (root / 'probe-saving.bin').write_bytes(original)
            (root / 'commands.bin').write_bytes(command(0) + command(1) + command(9))
            (root / 'hashes.bin').write_bytes(b''.join(ROW.pack(i, *range(65)) for i in range(10)))
            for name in (*PAIR, 'grid.bin', 'start.bin', 'header.txt'):
                (root / name).write_bytes(b'original')

            def execute(game, directory, mode, *args, **kwargs):
                if mode == 'capture':
                    checkpoint = directory / 'checkpoint'
                    checkpoint.mkdir()
                    for name in (*PAIR, 'grid.bin', 'start.bin', 'clock.bin', 'level.bin'):
                        (checkpoint / name).write_bytes(b'checkpoint')
                elif mode == 'resume' and native_error:
                    raise native_error
                elif mode == 'recover' and fallback_error:
                    raise fallback_error
                return original

            with patch('continuation.execute', side_effect=execute) as run:
                status = exercise(root, root, root, 1)
                self.assertEqual([c.args[2] for c in run.call_args_list], ['capture', 'resume', 'recover'])
            self.assertEqual((root / 'resume' / PAIR[0]).read_bytes(), b'checkpoint')
            self.assertEqual((root / 'resume' / 'commands.bin').read_bytes(), b'')
            self.assertEqual((root / 'recover' / PAIR[0]).read_bytes(), b'original')
            self.assertEqual((root / 'recover' / 'commands.bin').read_bytes(), command(0))
            self.assertEqual((root / 'recover' / 'proof' / 'commands.bin').read_bytes(), command(1))
            self.assertEqual((root / 'recover' / 'tail' / 'commands.bin').read_bytes(), command(9))
            return status

    def test_recovery_is_independent_and_cannot_hide_a_failed_restore(self):
        for native, fallback, expected in ((None, None, 0), (OSError, None, 1), (RejectedCheckpoint, None, 2),
                                           (RejectedCheckpoint, ValueError, 1), (None, ValueError, 1)):
            with self.subTest(native=native, fallback=fallback), TemporaryDirectory() as tmp:
                self.assertEqual(self.run_trial(Path(tmp), native, fallback), expected)
