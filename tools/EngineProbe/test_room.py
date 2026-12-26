"""Exercise the human room handoff and diagnostics without Wine or game files."""

from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
import os
from pathlib import Path
import struct
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import Mock, patch
from uuid import UUID
from zipfile import ZipFile

import authority
from check_replay import ROW
import room
from roundtrip import BATCH, COMMAND, ENTITY, HEADER


class RoomTest(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.world = self.root / 'world-0'
        self.source = self.root / 'source'
        self.source.mkdir()
        for name in (*authority.START, 'commands.bin', 'hashes.bin', 'camera.bin'):
            (self.source / name).write_bytes(name.encode())

    def test_only_retired_tickets_announce_admission_once(self):
        self.ticket(1)
        self.ticket(2)
        output = StringIO()
        pending = {1, 2}
        with redirect_stdout(output):
            room.report_admissions(self.root, pending)
            (self.root / 'seat-2.txt').unlink()
            room.report_admissions(self.root, pending)
            room.report_admissions(self.root, pending)
            self.assertEqual(pending, {1})
            (self.root / 'seat-1.txt').unlink()
            room.report_admissions(self.root, pending)
        self.assertEqual(output.getvalue(), 'TAKEN  2\nTAKEN  1\n')
        self.assertFalse(pending)

    def test_host_can_return_while_waiting_for_another_seat(self):
        self.ticket(2)
        output = StringIO()
        pending = {1, 2}
        vacant = self.root / 'host.vacant'
        with redirect_stdout(output):
            room.report_admissions(self.root, pending)
            vacant.write_bytes(b'1')
            room.report_admissions(self.root, pending)
            room.report_admissions(self.root, pending)
            self.assertEqual(pending, {1, 2})
            vacant.unlink()
            room.report_admissions(self.root, pending)
        self.assertEqual(output.getvalue(), 'TAKEN  1\nVACANT  1\nTAKEN  1\n')
        self.assertEqual(pending, {2})

    def test_cancellation_requires_an_explicit_engine_ack_before_start(self):
        marker = self.root / 'cancelled'
        self.assertFalse(room.lobby_cancelled(self.root))
        marker.write_bytes(b'1\n')
        self.assertFalse(room.lobby_cancelled(self.root))
        marker.write_bytes(b'1')
        self.assertTrue(room.lobby_cancelled(self.root))
        (self.root / 'started').write_bytes(b'1')
        self.assertFalse(room.lobby_cancelled(self.root))

    def test_cancelled_lobby_has_no_replay_and_releases_tickets(self):
        prefix = self.source / 'prefix'
        prefix.mkdir()
        (prefix / 'system.reg').touch()
        self.ticket(1)
        engine = Mock()
        engine.poll.side_effect = [None, 20]
        engine.wait.return_value = 20
        output = StringIO()
        with (patch.dict(os.environ, WINEPREFIX=str(prefix), TABMP_CLOUD_STORAGE='managed'),
              patch.object(authority, 'clone', side_effect=self.clone),
              patch('subprocess.Popen', return_value=engine), patch('subprocess.run'),
              patch.object(room, 'lobby_cancelled', return_value=True), redirect_stdout(output)):
            self.assertFalse(room.run(self.root, self.source, self.root, 300, 1))
        self.assertIn('CANCELLED', output.getvalue().splitlines())
        self.assertFalse((self.root / 'seats').exists())
        self.assertFalse((self.root / 'seat-1.txt').exists())

    def ticket(self, slot, port=34567, token=None):
        token = token or str(UUID(int=slot))
        path = self.root / f'seat-{slot}.txt'
        path.write_bytes(f'{port}\r\n{token}\r\n'.encode())
        return token

    @staticmethod
    def clone(prefix, program, scratch, slot):
        copy = scratch / str(slot) / 'prefix'
        copy.mkdir(parents=True)
        binary = copy.parent / 'bin'
        (binary / 'logs').mkdir(parents=True)
        (binary / 'logs/engine.log').write_text('saved diagnostics')
        return dict(TABMP_PROBE_SLOT=str(slot), TABMP_PROBE_BIN=str(binary), WINEPREFIX=str(copy))

    def test_wait_for_whole_set_then_publish_one_private_package_per_slot(self):
        engine = Mock()
        engine.poll.return_value = None
        tokens = [self.ticket(slot) for slot in range(1, 6)]
        with self.assertRaises(TimeoutError):
            room.await_seats(engine, self.root, 6, timeout=0)
        tokens.append(self.ticket(6))
        room.await_seats(engine, self.root, 6)
        port, seats = room.publish_seats(self.root, self.source, 6, 300)
        self.assertEqual(port, 34567)
        self.assertEqual(seats.stat().st_mode & 0o777, 0o700)
        for slot, token in enumerate(tokens, 1):
            path = seats / f'seat-{slot}.zip'
            self.assertEqual(path.stat().st_mode & 0o777, 0o600)
            with ZipFile(path) as archive:
                self.assertCountEqual(archive.namelist(), [*authority.START, 'seat.txt'])
                for name in authority.START:
                    self.assertEqual(archive.read(name), name.encode())
                expected = f'TABMP-SEAT-1\n{slot}\n6\n300\n34567\n{token}\n'
                self.assertEqual(archive.read('seat.txt'), expected.encode('ascii'))
        room.clear_seats(self.root, 6)
        self.assertEqual(list(self.root.iterdir()), [self.source])

    def test_bad_tickets_and_incomplete_inputs_leave_no_package(self):
        token = self.ticket(1)
        for port, other in [(65536, None), (34567, token), (23456, None), (34567, 'bad-token')]:
            with self.subTest(port=port, other=other), self.assertRaises(ValueError) as error:
                self.ticket(2, port, other)
                room.publish_seats(self.root, self.source, 2, 300)
            self.assertNotIn(token, str(error.exception))
        self.ticket(2)
        with (self.source / 'header.txt').open('wb') as header:
            header.truncate(1024 * 1024 + 1)
        with self.assertRaisesRegex(ValueError, 'header.txt'):
            room.publish_seats(self.root, self.source, 2, 300)
        (self.source / 'header.txt').write_bytes(b'header')
        (self.source / 'grid.bin').unlink()
        with self.assertRaises(FileNotFoundError):
            room.publish_seats(self.root, self.source, 2, 300)
        self.assertFalse((self.root / 'seats').exists())
        self.assertFalse(list(self.root.glob('.seats-*')))

    def test_failed_second_archive_leaves_no_partial_publication(self):
        self.ticket(1)
        self.ticket(2)
        write = ZipFile.writestr

        def fail_second(archive, name, data):
            self.assertFalse((self.root / 'seats').exists())
            if data.startswith(b'TABMP-SEAT-1\n2\n'):
                raise OSError('short write')
            write(archive, name, data)

        with patch.object(ZipFile, 'writestr', fail_second), self.assertRaisesRegex(OSError, 'short write'):
            room.publish_seats(self.root, self.source, 2, 300)
        self.assertFalse((self.root / 'seats').exists())
        self.assertFalse(list(self.root.glob('.seats-*')))

    def test_single_server_only_seat_cleanup_on_success_and_interruption(self):
        prefix = self.source / 'prefix'
        prefix.mkdir()
        (prefix / 'system.reg').touch()
        for interrupted in (False, True):
            output = self.root / str(interrupted)
            output.mkdir()
            (output / 'seat-1.txt').write_bytes(f'34567\n{UUID(int=1)}\n'.encode())
            engine = Mock()
            engine.poll.side_effect = [None, None if interrupted else 0]
            engine.wait.side_effect = [KeyboardInterrupt, 0] if interrupted else [0]
            stdout = StringIO()
            with (patch.dict(os.environ, WINEPREFIX=str(prefix)),
                  patch.object(authority, 'clone', side_effect=self.clone) as clone,
                  patch('subprocess.Popen', return_value=engine) as launch,
                  patch('subprocess.run') as wine, redirect_stdout(stdout)):
                if interrupted:
                    with self.assertRaises(KeyboardInterrupt):
                        room.run(self.root, self.source, output, 300, 1)
                else:
                    room.run(self.root, self.source, output, 300, 1)
                self.assertEqual(clone.call_count, 1)
                self.assertEqual(clone.call_args.args[-1], 0)
                self.assertEqual(launch.call_count, 1)
                self.assertEqual(launch.call_args.args[0][-2:], ['300', '--authority'])
                self.assertTrue(launch.call_args.kwargs['start_new_session'])
                env = launch.call_args.kwargs['env']
                self.assertEqual(env['TABMP_AUTHORITY_ROOM'], '1')
                self.assertEqual(env['TABMP_PROBE_PLAYERS'], '1')
                self.assertNotEqual(Path(env['WINEPREFIX']), prefix)
                self.assertTrue(all(call.kwargs['env'] is env for call in wine.call_args_list))
                calls = [call.args[0] for call in wine.call_args_list]
                self.assertEqual(calls, [['wineserver', '-k'], ['wineserver', '-w']] if interrupted
                                 else [['wineserver', '-w']])
            self.assertIn('PORT  34567', stdout.getvalue())
            self.assertIn(str(output / 'seats/seat-1.zip'), stdout.getvalue())
            self.assertNotIn(str(UUID(int=1)), stdout.getvalue())
            self.assertEqual(list(output.iterdir()), [output / 'world-0'])
            self.assertEqual((output / 'world-0/logs/engine.log').read_text(), 'saved diagnostics')

    def test_failure_survives_cleanup_timeout_and_logs_are_saved(self):
        prefix = self.source / 'prefix'
        prefix.mkdir()
        (prefix / 'system.reg').touch()
        timeout = subprocess.TimeoutExpired(['wineserver', '-w'], 8)
        for code, recovered in ((1, False), (0, True), (0, False)):
            with self.subTest(code=code, recovered=recovered):
                output = self.root / f'{code}-{recovered}'
                output.mkdir()
                (output / 'seat-1.txt').write_bytes(f'34567\n{UUID(int=1)}\n'.encode())
                engine = Mock()
                engine.poll.side_effect = [None, code]
                engine.wait.return_value = code
                with (patch.dict(os.environ, WINEPREFIX=str(prefix)),
                      patch.object(authority, 'clone', side_effect=self.clone),
                      patch('subprocess.Popen', return_value=engine),
                      patch('subprocess.run', side_effect=[timeout, None, timeout, None,
                                                           None if recovered else timeout]) as wine,
                      redirect_stdout(StringIO()), redirect_stderr(StringIO()) as stderr):
                    if code:
                        with self.assertRaisesRegex(ValueError, 'Server exited with 1'):
                            room.run(self.root, self.source, output, 300, 1)
                    elif recovered:
                        room.run(self.root, self.source, output, 300, 1)
                    else:
                        with self.assertRaises(subprocess.TimeoutExpired):
                            room.run(self.root, self.source, output, 300, 1)
                    self.assertEqual([c.args[0][1] for c in wine.call_args_list],
                                     ['-w', '-k', '-w', '-k9', '-w'])
                    for call in wine.call_args_list:
                        self.assertTrue(Path(call.kwargs['env']['WINEPREFIX']).is_relative_to(output))
                    self.assertIn('retrying shutdown', stderr.getvalue())
                self.assertEqual(list(output.iterdir()), [output / 'world-0'])
                self.assertEqual((output / 'world-0/logs/engine.log').read_text(), 'saved diagnostics')

    def test_idle_stop_reaps_unresponsive_launcher_and_preserves_original_prefix(self):
        prefix = self.source / 'prefix'
        prefix.mkdir()
        (prefix / 'system.reg').touch()
        engine = Mock()
        engine.poll.return_value = None
        engine.wait.side_effect = [subprocess.TimeoutExpired('bash', 10), 137]
        stopping = Mock(side_effect=[False, True])
        with (patch.dict(os.environ, WINEPREFIX=str(prefix)),
              patch.object(authority, 'clone', side_effect=self.clone),
              patch('subprocess.Popen', return_value=engine), patch('subprocess.run') as wine):
            with self.assertRaises(KeyboardInterrupt):
                room.run(self.root, self.source, self.root, 300, 1, stopping=stopping)
            engine.kill.assert_called_once_with()
            self.assertEqual([c.args[0][1] for c in wine.call_args_list], ['-k', '-k9', '-w'])
        self.assertTrue((prefix / 'system.reg').exists())
        self.assertEqual((self.world / 'logs/engine.log').read_text(), 'saved diagnostics')
        self.assertCountEqual(list(self.root.iterdir()), [self.world, self.source])

    def test_wrong_prefix_never_started_or_terminated(self):
        (self.source / 'system.reg').touch()
        with (patch.dict(os.environ, WINEPREFIX=str(self.source)),
              patch.object(authority, 'clone', return_value={'WINEPREFIX': str(self.source)}),
              patch('subprocess.Popen') as launch, patch('subprocess.run') as wine):
            with self.assertRaisesRegex(ValueError, 'outside the private room clone'):
                room.run(self.root, self.source, self.root, 300, 1)
            launch.assert_not_called()
            wine.assert_not_called()
        self.assertTrue((self.source / 'system.reg').exists())

    def test_server_exit_before_lobby(self):
        engine = Mock()
        engine.poll.return_value = 0
        with self.assertRaisesRegex(ValueError, 'before publishing'):
            room.await_seats(engine, self.root, 1)

    def test_unlimited_room_uses_zero_for_launch_and_ticket_only_in_managed_mode(self):
        with patch.dict(os.environ, TABMP_CLOUD_STORAGE=''):
            with self.assertRaisesRegex(ValueError, 'host controls'):
                room.run(self.root, self.source, self.root, 0, 1)
        prefix = self.source / 'prefix'
        prefix.mkdir()
        (prefix / 'system.reg').touch()
        self.ticket(1)
        engine = Mock()
        engine.poll.side_effect = [None, 0]

        def wait(*, timeout):
            self.assertEqual(timeout, 1)
            with ZipFile(self.root / 'seats/seat-1.zip') as package:
                self.assertEqual(package.read('seat.txt').splitlines()[3], b'0')
            return 0

        engine.wait.side_effect = wait
        with (patch.dict(os.environ, WINEPREFIX=str(prefix), TABMP_CLOUD_STORAGE='managed'),
              patch.object(authority, 'clone', side_effect=self.clone),
              patch('subprocess.Popen', return_value=engine) as launch, patch('subprocess.run'),
              redirect_stdout(StringIO())):
            room.run(self.root, self.source, self.root, 0, 1)
            self.assertEqual(launch.call_args.args[0][-2:], ['0', '--authority'])
        self.assertFalse((self.root / 'seats').exists())

    def test_supervisor_heartbeat_can_request_a_final_save_on_low_disk(self):
        cloud = self.root / 'cloud'
        cloud.mkdir()
        request = cloud / 'finish.request'
        low, healthy = Mock(free=1), Mock(free=3 * 1024**3)
        with patch.object(room.shutil, 'disk_usage', side_effect=[healthy, low, low]):
            room.runner_heartbeat(cloud)
            self.assertTrue((cloud / 'runner.alive').exists())
            self.assertFalse(request.exists())
            (cloud / 'started').touch()
            room.runner_heartbeat(cloud)
            self.assertFalse(request.exists())
            with redirect_stdout(StringIO()):
                room.runner_heartbeat(cloud)
            self.assertEqual(request.read_bytes(), b'1')
            request.write_bytes(b'pending')
            room.runner_heartbeat(cloud)
            self.assertEqual(request.read_bytes(), b'pending')

    def test_headless_script_limits_only_offline_and_non_managed_tests(self):
        tools = self.root / 'bin'
        tools.mkdir()
        (tools / 'They Are Billions Unofficial Multiplayer Mod.exe').write_bytes(b'exe')
        (tools / 'TABMP.Multiplayer.dll').write_bytes(b'mod')
        (tools / 'TheyAreBillions.exe').write_bytes(b'game')
        (tools / 'timeout').write_text('#!/bin/sh\nexit 77\n')
        (tools / 'wine').write_text('''#!/usr/bin/env bash
            set -e
            [[ $TABMP_ENGINE_PROBE == headless-authority && $TABMP_AUTHORITY_ROOM == 1 ]]
            while (( $# )); do
                if [[ $1 == --instance ]]; then instance=$2; fi
                if [[ $1 == --max-ticks ]]; then echo "$2" > ran; fi
                shift
            done
            mkdir logs
            echo "live log" > "logs/TABMP_replay_woven_$instance.log"
        ''')
        for name in ('wine', 'timeout'):
            (tools / name).chmod(0o700)
        env = dict(os.environ, PATH=str(tools) + ':' + os.environ['PATH'], TABMP_PROBE_BIN=str(tools),
                   TABMP_PROBE_SLOT='0', TABMP_PROBE_PLAYERS='1', WINEPREFIX=str(tools),
                   TABMP_AUTHORITY_ROOM='1', TABMP_CLOUD_STORAGE='managed')
        cmd = ['bash', Path(room.__file__).with_name('run-headless.sh'), tools, self.source, '0']
        for mode in ('--authority', '--benchmark', '--record'):
            settings = dict(env, TABMP_CLOUD_STORAGE='') if mode == '--authority' else env
            result = subprocess.run([*cmd, mode], env=settings, capture_output=True, timeout=3)
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse((tools / 'ran').exists())
        result = subprocess.run([*cmd, '--authority'], env=env, capture_output=True, timeout=3)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual((tools / 'ran').read_text(), '0\n')

    def test_unlimited_finish_requires_matching_saved_tick_and_ack_without_journal(self):
        logs = self.world / 'logs'
        logs.mkdir(parents=True)
        output = logs / 'TABMP_replay_woven_live.log'
        log = """HEADLESS platform selected
CLOCK PROBE took over at 0,
HEADLESS images=0 drawRequests=0 bitmaps=0
Recorded start state applied: 0 values corrected on 1 entities (0 missing here, 0 only here, ok)
World grid vs the recording: identical: grid 1
ORDER PREP enabled=1 methods=1 elapsedUs=2
AUTH ENGINE slot=0 optimized=True workers=0
AUTH START verified=2 tick=0 hash=000000000000002A
CLOUD SAVE complete next=123 final=False
CLOCK PROBE tick=100001 advanced=100001 elapsedMs=3345000
AUTH FINAL slot=1 ack=1 duplicates=0 failure=lost
AUTH FINAL slot=2 ack=100000 duplicates=0 failure=none
CLOUD SAVE complete next=100001 final=True
HEADLESS images=0 drawRequests=0 bitmaps=0
AUTH COMPLETE ticks=100001 slot=0
"""
        output.write_text(log)
        with redirect_stdout(StringIO()) as stdout:
            room.verify(self.root, 0, 2, managed=True)
        self.assertIn('1/2 players, 100001 ticks', stdout.getvalue())
        for bad in (log.replace('ack=100000', 'ack=99999'), log.replace('final=True', 'final=False'),
                    log.replace('next=100001', 'next=100000'), log.replace('verified=2', 'verified=1'),
                    log.replace('advanced=100001', 'advanced=0'), log.replace('failure=none', 'failure=lost'),
                    log + 'DIVERGED at tick 1200\n', log.replace('AUTH COMPLETE', 'DISCONNECTED')):
            output.write_text(bad)
            with self.assertRaises(ValueError):
                room.verify(self.root, 0, 2, managed=True)

    def test_idle_room_one_disconnect_and_order_dispatch(self):
        result = self.world / 'replay-test'
        result.mkdir(parents=True)
        log = """HEADLESS platform selected
CLOCK PROBE took over at 0,
HEADLESS images=0 drawRequests=0 bitmaps=0
Recorded start state applied: 0 values corrected on 1 entities (0 missing here, 0 only here, ok)
World grid vs the recording: identical: grid 1
ORDER PREP enabled=1 methods=1 elapsedUs=2
AUTH ENGINE slot=0 optimized=True workers=0
AUTH START verified=2 tick=0 hash=000000000000002A
CLOCK PROBE tick=3 advanced=3 elapsedMs=125
AUTH FINAL slot=1 ack=1 duplicates=0 failure=lost
AUTH FINAL slot=2 ack=2 duplicates=0 failure=none
HEADLESS images=0 drawRequests=0 bitmaps=0
AUTH COMPLETE ticks=3 slot=0
"""
        hashes = b''.join(ROW.pack(t, 42, *([0] * 64)) for t in range(3))
        (result / 'hashes.bin').write_bytes(hashes)
        (result / 'probe-replayed.bin').write_bytes(
            HEADER.pack(-1, 42, 1) + struct.pack('<qi', 3, 1) + ENTITY.pack(2, 1, 0, 0))
        journal = result / 'commands.bin'
        journal.write_bytes(b'')
        output = result / 'probe-replay.log'
        output.write_text(log)
        with redirect_stdout(StringIO()) as stdout:
            room.verify(self.root, 3, 2)
            self.assertIn('1/2 players, 3 ticks, 0 orders', stdout.getvalue())
        with self.assertRaises(ValueError):
            room.verify(self.root, 300, 2, managed=True)
        output.write_text(log + 'CLOUD SAVE complete next=3 final=True\n')
        with redirect_stdout(StringIO()) as stdout:
            room.verify(self.root, 300, 2, managed=True)
            self.assertIn('1/2 players, 3 ticks', stdout.getvalue())
        with self.assertRaises(ValueError):
            room.verify(self.root, 300, 2)
        for broken in (log.replace('ack=2', 'ack=1'), log.replace('failure=none', 'failure=lost'),
                       log.replace('verified=2', 'verified=1'), log.replace('AUTH COMPLETE', '')):
            output.write_text(broken)
            with self.assertRaises(ValueError):
                room.verify(self.root, 3, 2)
        output.write_text(log)
        journal.write_bytes(BATCH.pack(1, 0, 1) + COMMAND.pack(2, 1, 1, 1, 1) + b'x')
        with self.assertRaisesRegex(ValueError, 'server commands'):
            room.verify(self.root, 3, 2)
        output.write_text(log + 'AUTH ACCEPT tick=1 slot=2 request=1 seq=1 kind=1\n'
                          'PROBE HUD tick=1 player=2 kind=1 seq=1\n')
        with redirect_stdout(StringIO()):
            room.verify(self.root, 3, 2)
        # A losing mayor click can leave a gap in the request IDs. Accepted
        # orders must still have contiguous global sequence numbers.
        choice = b'\x01\x01A\x01B\x01B' + struct.pack('<i', 1)
        journal.write_bytes(BATCH.pack(1, 0, 1) + COMMAND.pack(1, 3, 1, 1, len(choice)) + choice
                            + BATCH.pack(2, 0, 1) + COMMAND.pack(2, 2, 2, 2, 69) + bytes(69))
        output.write_text(log + 'AUTH ACCEPT tick=1 slot=1 request=1 seq=1 kind=3\n'
                          'PROBE HUD tick=1 player=1 kind=3 seq=1\n'
                          'AUTH ACCEPT tick=2 slot=2 request=2 seq=2 kind=2\n'
                          'PROBE HUD tick=2 player=2 kind=2 seq=2\n')
        with redirect_stdout(StringIO()) as stdout:
            room.verify(self.root, 3, 2)
            self.assertIn('3 ticks, 2 orders', stdout.getvalue())
        # Native repair and queue cancellation share the normal phase-zero
        # order sequence, including when a timed room is ended early.
        cancel = struct.pack('<QiB', 17, 0, 6) + b'TrainA'
        journal.write_bytes(BATCH.pack(1, 0, 2) + COMMAND.pack(1, 6, 1, 1, 0)
                            + COMMAND.pack(2, 8, 2, 2, len(cancel)) + cancel)
        controls = (log + 'CLOUD SAVE complete next=3 final=True\n'
                    'AUTH ACCEPT tick=1 slot=1 request=1 seq=1 kind=6\n'
                    'AUTH ACCEPT tick=1 slot=2 request=1 seq=2 kind=8\n'
                    'PROBE HUD tick=1 player=1 kind=6 seq=1\n'
                    'PROBE HUD tick=1 player=2 kind=8 seq=2\n')
        for error in ('Replay of RepairAll failed', 'CancelOrder failed'):
            output.write_text(controls + error)
            with self.assertRaisesRegex(ValueError, 'execution error'):
                room.verify(self.root, 300, 2, managed=True)
        output.write_text(controls)
        with redirect_stdout(StringIO()) as stdout:
            room.verify(self.root, 300, 2, managed=True)
            self.assertIn('3 ticks, 2 orders', stdout.getvalue())
        (result / 'hashes.bin').write_bytes(hashes[:ROW.size] * 3)
        with self.assertRaisesRegex(ValueError, 'checksum at tick 1'):
            room.verify(self.root, 3, 2)
