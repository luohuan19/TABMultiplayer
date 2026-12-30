"""Regression tests for the checks applied to real loopback engine runs."""

import os
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch

from authority import (PROGRAM, START, check_smoothing, clone, prepare_seat, progress,
                       seat_settings, verify_engine, verify_orders, verify_start)


class AuthorityTest(TestCase):
    def test_server_gc_only_in_opted_in_authority_clone(self):
        with TemporaryDirectory() as where:
            root = Path(where)
            prefix = root / 'wine'
            (prefix / 'dosdevices').mkdir(parents=True)
            (prefix / 'drive_c').mkdir()
            (prefix / 'dosdevices/c:').symlink_to('../drive_c')
            for name in PROGRAM:
                (root / name).touch()
            config = PROGRAM[0] + '.config'
            (root / config).write_bytes(b'original')
            for slot, flag in [(0, None), (0, '0'), (0, 'true'), (0, '1'), (1, '1')]:
                with patch.dict(os.environ):
                    if flag is None:
                        os.environ.pop('TABMP_PROBE_SERVER_GC', None)
                    else:
                        os.environ['TABMP_PROBE_SERVER_GC'] = flag
                    env = clone(prefix, root, root / str(flag), slot)
                target = Path(env['TABMP_PROBE_BIN']) / config
                if slot == 0 and flag == '1':
                    self.assertEqual(target.read_bytes(),
                                     b'<configuration><runtime><gcServer enabled="true" /></runtime></configuration>')
                else:
                    self.assertFalse(target.exists())
            self.assertEqual((root / config).read_bytes(), b'original')

    def test_require_correct_engine_for_each_slot(self):
        warm = 'ORDER PREP enabled=1 methods=31 elapsedUs=15900\n'
        cold = 'ORDER PREP enabled=0 methods=0 elapsedUs=0\n'
        server = warm + '[INF] AUTH ENGINE slot=0 optimized=True workers=3\n'
        client = cold + '[INF] AUTH ENGINE slot=1 optimized=False workers=0\n'
        verify_engine(server, 0, 3)
        verify_engine(client, 1, 3)
        with self.assertRaises(ValueError):
            verify_engine(client.replace(cold, warm), 1, 3)
        for log in ('', client, server + server, server.replace(warm, cold), server.replace('True', 'False'),
                    server.replace('workers=3', 'workers=2')):
            with self.assertRaises(ValueError):
                verify_engine(log, 0, 3)

    def test_only_server_uses_tuned_path_and_worker_override(self):
        for smooth in (False, True):
            self.assertEqual(seat_settings(0, 3, smooth), {
                'TABMP_PROBE_WORKERS': '3', 'TABMP_PROBE_BASELINE': '0', 'TABMP_PROBE_SMOOTH': str(int(smooth))})
            for slot in range(1, 7):
                self.assertEqual(seat_settings(slot, 3, smooth), {
                    'TABMP_PROBE_WORKERS': '0', 'TABMP_PROBE_BASELINE': '1', 'TABMP_PROBE_SMOOTH': '0'})
        self.assertEqual(seat_settings(0, 3)['TABMP_PROBE_SMOOTH'], '0')

    def test_only_enabled_server_can_report_bounded_pacing_once(self):
        line = 'PACE SMOOTH advanced=599 maxLeadUs=8000'
        empty = 'PACE SMOOTH advanced=0 maxLeadUs=0'
        self.assertEqual(check_smoothing('[INF] ' + line + '\r\n', 600, True), line)
        self.assertEqual(check_smoothing(empty, 600, True), empty)
        self.assertIsNone(check_smoothing('AUTH COMPLETE ticks=600 slot=0', 600, False))
        for log in ('', line + '\n' + line, line + ' invalid', line.replace('599', '600'),
                    line.replace('599', '-1'), line.replace('8000', '8001'), line.replace('8000', '-1')):
            with self.subTest(log=log), self.assertRaises(ValueError):
                check_smoothing(log, 600, True)
        for log in (empty, line, 'PACE SMOOTH'):
            with self.assertRaises(ValueError):
                check_smoothing(log, 600, False)

    def test_first_tick_requires_every_seat_and_the_recorded_hash_before_orders(self):
        start = '[INF] AUTH START verified=2 tick=0 hash=000000000000002A\r\n'
        verify_start(start, [(1, 1, 2, 1)], 2, 42)
        for log in ('', start + start, start.replace('verified=2', 'verified=1'),
                    start.replace('tick=0', 'tick=1'), start.replace('2A', '2B')):
            with self.assertRaises(ValueError):
                verify_start(log, [], 2, 42)
        with self.assertRaises(ValueError):
            verify_start(start, [(0, 1, 2, 1)], 2, 42)

    def test_only_starting_state_is_available(self):
        with TemporaryDirectory() as directory:
            room = Path(directory)
            source = room / 'reference'
            source.mkdir()
            for name in (*START, 'commands.bin', 'hashes.bin', 'camera.bin', 'globals.bin'):
                (source / name).write_bytes(name.encode())
            for slot in range(3):
                seat = prepare_seat(source, room, slot)
                self.assertEqual(set(START), {f.name for f in seat.iterdir()})
                for name in START:
                    self.assertFalse((source / name).samefile(seat / name))
            with self.assertRaises(FileExistsError):
                prepare_seat(source, room, 1)

    def test_stall_needs_another_client_and_recovery(self):
        rows = [[t, t*33, t-1, 100 if 101 <= t <= 115 else t-1] for t in range(300)]
        a, b, healthy, caught = progress(rows, 300, 2)
        self.assertEqual((a[0], b[0], healthy, caught[0]), (101, 115, 14, 116))
        for broken in (rows[:-1], rows[:20]+rows[21:]+[rows[-1]],
                       [[t, ms, y, y] for t, ms, x, y in rows],
                       [[t, ms, x, x] for t, ms, x, y in rows],
                       [[t, ms, x, min(100, y)] for t, ms, x, y in rows],
                       [[t, ms, x, 300 if t == 120 else y] for t, ms, x, y in rows],
                       [[t, ms, x, 100 if t == 120 else y] for t, ms, x, y in rows]):
            with self.assertRaises(ValueError):
                progress(broken, 300, 2)

    def test_orders_must_have_an_origin_and_exactly_one_dispatch_per_engine(self):
        events = [(11, 1, 2, 1), (21, 2, 2, 2)]
        dispatch = ''.join(f'PROBE HUD tick={t} player={s} kind={k} seq={seq}\n'
                           for t, s, k, seq in events)
        server = dispatch + ''.join(
            f'AUTH ACCEPT tick={t} slot={s} request=1 seq={seq} kind={k}\n'
            f'AUTH FINAL slot={s} ack=299 duplicates=1 failure=none\n'
            for t, s, k, seq in events)
        clients = [dispatch + f'AUTH REQUEST slot={s} request=1 seen={t-1} kind={k}\n'
                   + f'AUTH RESPONSE seq={seq} elapsedMs=10\n'
                   for t, s, k, seq in events]
        verify_orders([server, *clients], events, 300)
        for key, wrong in (('ack=299', 'ack=298'), ('duplicates=1', 'duplicates=0'),
                           ('failure=none', 'failure=timeout'), ('request=1', 'request=2'),
                           ('seq=1', 'seq=2')):
            with self.assertRaises(ValueError):
                verify_orders([server.replace(key, wrong), *clients], events, 300)
        for bad in (clients[1], clients[0] + dispatch, dispatch, clients[0].replace('seen=10', 'seen=11'),
                    clients[0].replace('RESPONSE seq=1', 'RESPONSE seq=2')):
            with self.assertRaises(ValueError):
                verify_orders([server, bad, clients[1]], events, 300)
