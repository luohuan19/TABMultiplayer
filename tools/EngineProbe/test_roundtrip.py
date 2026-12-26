"""Exercise the recorder and recovery checks without launching a game."""

from contextlib import redirect_stdout
from io import StringIO
import os
from pathlib import Path
import struct
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless
from unittest.mock import patch

from roundtrip import BATCH, COMMAND, ENTITY, HEADER, check_dispatch, difference, main, read_hud, snapshot


class RoundTripChecks(TestCase):
    def test_room_repair_and_cancel_preserve_legacy_recording_filter(self):
        # BinaryWriter prefixes the UTF-8 byte count, including an empty identity.
        target = struct.pack('<Qi', 2**64 - 1, -1)

        def order(kind, payload, phase=0):
            return BATCH.pack(1, phase, 1) + COMMAND.pack(1, kind, 1, 1, len(payload)) + payload

        repair = order(6, b'')
        self.assertEqual(read_hud(repair, 2, room=True), [(1, 1, 6, 1)])
        for identity in (b'\0', b'\x7f' + b'x'*127, b'\x80\x01' + '界'.encode()*42 + b'xy',
                         b'\x80\x04' + b'x'*512):
            cancel = order(8, target + identity)
            self.assertEqual(read_hud(cancel, 2, room=True), [(1, 1, 8, 1)])
            with self.assertRaisesRegex(ValueError, 'No phase-zero'):
                read_hud(repair + cancel, 2)
        # A valid order before a malformed one must not hide an ignored tail.
        for invalid in (order(6, b'!'), order(6, b'', phase=1), order(8, target + b'\0', phase=2),
                        order(9, b''), order(8, struct.pack('<QiB', 0, 1, 0)),
                        order(8, struct.pack('<QiB', 1, -2, 0))):
            with self.assertRaises(ValueError):
                read_hud(repair + invalid, 2, room=True)
        for identity in (b'', b'\x80', b'\x80\x00', b'\x80\x81\x00' + b'x'*128,
                         b'\x81\x04' + b'x'*513, b'\x00x', b'\x02x', b'\x01\x80',
                         b'\x01\n', b'\x02\xc2\x80'):
            with self.assertRaises(ValueError):
                read_hud(repair + order(8, target + identity), 2, room=True)

    def test_phase_zero_choice_and_legacy_between_tick_mayors(self):
        body = b'\x00\x01A\x01B\x01A'
        data = (BATCH.pack(1, 1, 1) + COMMAND.pack(0, 3, 0, 1, 1) + b'\x01'
                + BATCH.pack(2, 2, 1) + COMMAND.pack(0, 3, 0, 2, len(body)) + body
                + BATCH.pack(4, 0, 1) + COMMAND.pack(1, 3, 3, 3, len(body) + 4)
                + body + struct.pack('<i', 3))
        events = read_hud(data, 5)
        self.assertEqual(events, [(4, 1, 3, 3)])
        line = 'PROBE HUD tick=4 player=1 kind=3 seq=3'
        check_dispatch(events, line)
        for log in ('', line + '\nChooseMayor apply failed', line + '\nChooseMayor: no mayor window open'):
            with self.assertRaises(ValueError):
                check_dispatch(events, log)

    def test_orders_are_dispatched_in_order(self):
        move = COMMAND.pack(0, 2, 114, 0, 2) + b'ab'
        build = COMMAND.pack(0, 1, 115, 1, 1) + b'c'
        data = BATCH.pack(17, 0, 2) + move + build
        events = read_hud(data, 90)
        self.assertEqual(events, [(17, 0, 2, 0), (17, 0, 1, 1)])
        lines = [f'PROBE HUD tick={t} player={p} kind={k} seq={s}' for t, p, k, s in events]
        check_dispatch(events, '\n'.join(lines))
        for invalid in (lines[:1], lines * 2, lines[::-1], lines + ['Command execution failed']):
            with self.assertRaises(ValueError):
                check_dispatch(events, '\n'.join(invalid))
        for invalid in (b'', data[:-1], data + b'x', data + data[:BATCH.size],
                        BATCH.pack(90, 0, 1) + move, BATCH.pack(0, 1, 1) + build,
                        BATCH.pack(10, 0, 1) + COMMAND.pack(0, 1, 10, 0, -1)):
            with self.assertRaises(ValueError):
                read_hud(invalid, 90)

    def test_native_drift_is_not_treated_as_an_exact_restore(self):
        def data(next_id, x):
            return (HEADER.pack(-1, 7, 2) + struct.pack('<qqi', next_id, 99, 1)
                    + ENTITY.pack(3, 12, x, 0))

        before, after = data(17, 0x3f800000), data(18, 0x3f800001)
        self.assertIn('changed positions=0', difference(before, before))
        self.assertIn('changed positions=1', difference(before, after))
        self.assertIn('NextId=17->18', difference(before, after))
        for invalid in (before[:-1], before[1:], before + b'x', HEADER.pack(-1, 7, -1)):
            with self.assertRaises(ValueError):
                snapshot(invalid)

    def test_native_restore_has_its_own_verdict_after_two_good_replays(self):
        first = HEADER.pack(-1, 7, 1) + struct.pack('<qi', 17, 1) + ENTITY.pack(3, 12, 0, 0)
        with TemporaryDirectory() as tmp, patch('sys.argv', ['roundtrip', tmp, tmp, tmp]):
            for loaded, code in [(first, 0), (first[:-1] + b'\x01', 2)]:
                def exercise(game, source, directory, ticks):
                    directory.mkdir()
                    (directory / 'probe-loaded.bin').write_bytes(loaded)
                    return first

                with patch('roundtrip.exercise', side_effect=exercise) as run, redirect_stdout(StringIO()):
                    self.assertEqual(main(), code)
                    self.assertEqual(run.call_count, 2)
                    initial = run.call_args_list[0].args[2]
                    self.assertEqual(run.call_args_list[1].args[1], initial / 'checkpoint')

    @skipUnless(os.name == 'posix', 'requires a POSIX shell')
    def test_recorder_refuses_an_existing_run_before_starting_wine(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / 'hashes.bin').write_bytes(b'previous')
            result = subprocess.run(['bash', Path(__file__).with_name('run-headless.sh'),
                                     root, root, '300', '--record'],
                                    env={'WINEPREFIX': tmp}, capture_output=True, text=True)
            self.assertEqual(result.returncode, 2)
            self.assertIn('fresh copy', result.stderr)
            self.assertEqual((root / 'hashes.bin').read_bytes(), b'previous')
