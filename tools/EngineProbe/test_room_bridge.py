"""Exercise the bridge with the real child relay on local sockets, without Docker."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
from io import BytesIO
import json
import socket
import subprocess
import sys
from tempfile import TemporaryFile
import threading
from unittest import TestCase
from unittest.mock import Mock, patch

import room_bridge as bridge


CONTAINER = 'a' * 64


class RoomBridgeTest(TestCase):
    def test_unlimited_requires_managed_room(self):
        with self.assertRaisesRegex(ValueError, 'managed'):
            bridge.serve(CONTAINER, 1234, unlimited=True)

    def test_managed_listener_lifetime_and_relay_alarm(self):
        for managed, unlimited, horizon in ((False, False, 1), (True, False, 4), (True, True, 6)):
            second = 0

            def wait(*args):
                nonlocal second
                second += 1
                self.assertLessEqual(second, 6)
                return [], [], []

            # Mock only the passage of time, Docker and socket setup. A
            # finite managed room keeps accepting after the lobby, whereas
            # the unlimited listener stops only when the engine is gone.
            with (self.subTest(managed=managed, unlimited=unlimited),
                  patch.object(bridge, 'validate'), patch.object(bridge, 'open_listener'),
                  patch.object(bridge, 'listening', side_effect=lambda c, p: second < 6),
                  patch.object(bridge, 'ListenerCheck', return_value=Mock(side_effect=lambda: second < 6)),
                  patch.object(bridge, 'time') as clock, patch.object(bridge, 'print'),
                  patch.object(bridge.select, 'select', side_effect=wait),
                  patch.object(bridge, 'ADMISSION_SECONDS', 1), patch.object(bridge, 'MAX_SECONDS', 4),
                  patch.object(bridge, 'command', wraps=bridge.command) as command):
                clock.monotonic.side_effect = lambda: second
                bridge.serve(CONTAINER, 1234, managed=managed, unlimited=unlimited)
                self.assertEqual(second, horizon)
                command.assert_called_once_with(CONTAINER, 1234, unlimited=unlimited)
                code = bridge.command(CONTAINER, 1234, unlimited=unlimited)[-2]
                self.assertIn('signal.alarm(0)' if unlimited else 'signal.alarm(4)', code)

    def test_managed_check_reads_the_exact_listener_until_it_closes(self):
        monitor = bridge.ListenerCheck(CONTAINER, 0x1234)
        args = monitor.args
        self.assertEqual(args[:6], ['docker', 'exec', '-i', '-u', '1000:1000', CONTAINER])
        # Run the same child code with a deterministic copy of /proc/net/tcp.
        active = '0: 0100007F:1234 00000000:0000 0A\n'
        inactive = ('0: 0100007F:1235 00000000:0000 0A\n'
                    '1: 00000000:1234 00000000:0000 0A\n'
                    '2: 0100007F:1234 00000000:0000 01\n')
        fake = f"""import io
rows = iter({[active, active, inactive]!r})
def open(path, *, encoding):
    assert path == '/proc/net/tcp'
    return io.StringIO(next(rows))
"""
        for polls, replies in ((b'????', b'110'), (b'?', b'1'), (b'x?', b'')):
            with self.subTest(polls=polls):
                child = [sys.executable, *args[7:-2], fake + args[-2], args[-1]]
                self.assertEqual(subprocess.check_output(child, input=polls, timeout=10), replies)

    def test_managed_check_reuses_a_reader_and_restarts_it_after_error(self):
        monitor = bridge.ListenerCheck(CONTAINER, 1234)
        with patch.object(bridge.subprocess, 'Popen') as factory, patch.object(bridge.select, 'select') as wait:
            first, second, last = Mock(), Mock(), Mock()
            for p in first, second, last:
                p.stdin.write.return_value = 1
            first.stdout.read.side_effect = [b'1', b'1', b'']
            last.stdout.read.return_value = b'0'
            factory.side_effect = [first, second, last]
            wait.side_effect = [([True], [], [])] * 3 + [([], [], []), ([True], [], [])]
            self.assertTrue(monitor())
            self.assertTrue(monitor())
            self.assertEqual(factory.call_count, 1)
            for process in first, second:
                with self.assertRaises(subprocess.SubprocessError):
                    monitor()
                process.stdin.close.assert_called_once()
                process.stdout.close.assert_called_once()
                process.wait.assert_called_once()
            self.assertFalse(monitor())
            self.assertEqual(factory.call_count, 3)
            monitor.close()
            monitor.close()
            last.stdin.close.assert_called_once()
            last.stdout.close.assert_called_once()
            last.wait.assert_called_once()

    def test_managed_listener_recovers_after_one_docker_timeout_then_exits_on_close(self):
        listening = '0: 0100007F:1234 00000000:0000 0A\n'
        accepted_after = []

        def wait(*args):
            accepted_after.append(check.return_value.call_count)
            self.assertLessEqual(len(accepted_after), 2)
            clock.monotonic.return_value += 2
            return [], [], []

        with (patch.object(bridge, 'validate'), patch.object(bridge, 'open_listener'),
              patch.object(bridge, 'time') as clock, patch.object(bridge, 'print'),
              patch.object(bridge.select, 'select', side_effect=wait),
              patch.object(bridge.subprocess, 'check_output', return_value=listening),
              patch.object(bridge, 'ListenerCheck') as check):
            clock.monotonic.return_value = 0
            check.return_value.side_effect = [subprocess.TimeoutExpired('docker', 5), True, False]
            bridge.serve(CONTAINER, 0x1234, managed=True, unlimited=True)
            # Only poll for new clients after a successful listener check.
            self.assertEqual(accepted_after, [0, 2])
            self.assertEqual(check.return_value.call_count, 3)
            check.return_value.close.assert_called_once()

    @patch('room_bridge.subprocess.check_output')
    def test_netbird_requires_explicit_wt0_address_and_exact_sources(self, query):
        address = '100.84.1.90'
        players = ['100.84.1.91', '100.84.1.92']
        self.assertIsNone(bridge.netbird_sources(None, []))
        for local, allow in [(None, players), (address, []), ('0.0.0.0', players),
                             ('192.0.2.20', players), ('100.128.0.1', players),
                             (address, ['100.84.1.0/24']), (address, ['100.63.255.255']),
                             (address, [*players, '127.0.0.1']), (address, ['localhost']),
                             (address, ['::1'])]:
            with self.subTest(local=local, allow=allow), self.assertRaises(ValueError):
                bridge.netbird_sources(local, allow)
        query.assert_not_called()
        for interface, local in [('eth0', address), ('wt0', '100.84.1.93'), ('wt0', address)]:
            query.return_value = json.dumps([{'ifname': interface,
                                              'addr_info': [{'family': 'inet', 'local': local}]}])
            if interface != 'wt0' or local != address:
                with self.assertRaises(ValueError):
                    bridge.netbird_sources(address, players)
            else:
                self.assertEqual(bridge.netbird_sources(address, players), set(players))
        self.assertEqual(query.call_args.args[0], ['ip', '-j', '-4', 'addr', 'show', 'dev', 'wt0'])

    def test_loopback_and_netbird_have_separate_listener_and_peer_checks(self):
        with patch.object(bridge.socket, 'socket') as factory, ExitStack() as stack:
            private = bridge.open_listener(stack, '100.84.1.90', 12345)
            private.setsockopt.assert_called_once_with(socket.SOL_SOCKET, socket.SO_BINDTODEVICE, b'wt0\0')
            private.bind.assert_called_once_with(('100.84.1.90', 12345))
            factory.reset_mock()
            loopback = bridge.open_listener(stack, '127.0.0.1', 12345)
            loopback.bind.assert_called_once_with(('127.0.0.1', 12345))
            loopback.setsockopt.assert_not_called()
        for peer, sources, allowed in [('100.84.1.91', {'100.84.1.91'}, True),
                                      ('100.84.1.910', {'100.84.1.91'}, False),
                                      ('100.84.1.92', {'100.84.1.91'}, False),
                                      ('127.0.0.1', {'100.84.1.91'}, False),
                                      ('127.0.0.1', None, True)]:
            listener, client = Mock(), Mock()
            listener.accept.return_value = client, (peer, 12345)
            self.assertIs(bridge.accept_client(listener, sources), client if allowed else None)
            self.assertEqual(client.close.called, not allowed)

    @patch('room_bridge.subprocess.check_output')
    def test_only_a_full_id_and_an_isolated_managed_room(self, inspect):
        for invalid, port in [('short', 1234), ('x' * 64, 1234), (CONTAINER, 0), (CONTAINER, 65536)]:
            with self.assertRaises(ValueError):
                bridge.validate(invalid, port)
        inspect.assert_not_called()
        valid = {
            'Id': CONTAINER, 'Config': {'Labels': {'tabmp.check': 'managed'}}, 'Mounts': [],
            'State': {'Running': True}, 'HostConfig': {'NetworkMode': 'none'},
            'NetworkSettings': {'Networks': {'none': {}}},
        }
        inspect.return_value = json.dumps([valid])
        bridge.validate(CONTAINER, 1234)
        for mode in ('none', 'bridge', 'default', 'host', 'container:other'):
            inspect.return_value = json.dumps([{**valid, 'HostConfig': {'NetworkMode': mode},
                                                'NetworkSettings': {'Networks': {}}}])
            if mode in ('host', 'container:other'):
                with self.assertRaises(ValueError):
                    bridge.validate(CONTAINER, 1234)
            else:
                bridge.validate(CONTAINER, 1234)
        for key, value in [('Id', 'b' * 64), ('State', {'Running': False}), ('Config', {'Labels': None}),
                           ('Mounts', [{}]), ('HostConfig', {'NetworkMode': 'host'}),
                           ('NetworkSettings', {'Networks': {'bridge': {}}})]:
            inspect.return_value = json.dumps([{**valid, key: value}])
            with self.subTest(key=key), self.assertRaises(ValueError):
                bridge.validate(CONTAINER, 1234)

    @patch('room_bridge.subprocess.check_output')
    def test_lobby_detection_requires_exact_ipv4_loopback_listener(self, output):
        output.return_value = ('0: 00000000:1234 00000000:0000 0A\n'
                               '1: 0100007F:1234 00000000:0000 01\n'
                               '2: 0100007F:1235 00000000:0000 0A\n')
        self.assertFalse(bridge.listening(CONTAINER, 0x1234))
        self.assertTrue(bridge.listening(CONTAINER, 0x1235))
        self.assertEqual(output.call_args.args[0],
                         ['docker', 'exec', '-u', '1000:1000', CONTAINER, 'cat', '/proc/net/tcp'])
        with patch.object(bridge, 'validate'), patch.object(bridge.socket, 'socket') as sock:
            with self.assertRaisesRegex(ValueError, 'not listening'):
                bridge.serve(CONTAINER, 0x1234)
            sock.assert_not_called()

    def test_short_pipe_reads_do_not_split_headers_or_truncate_packets(self):
        class Fragmented(BytesIO):
            def read(self, size):
                return super().read(1)

        for data in (b'\0\x05hello\0\0', b'\0\x05hello\0\x03xy'):
            connection = Mock()
            connection.recv.side_effect = [b'ACK', b'']
            with TemporaryFile() as outgoing:
                bridge.relay(connection, Fragmented(data), outgoing)
                connection.settimeout.assert_called_once_with(630)
                connection.sendall.assert_called_once_with(b'hello')
                outgoing.seek(0)
                self.assertEqual(outgoing.read(), b'\0\x03ACK\0\0')

    def test_six_seats_half_close_in_both_directions_and_automatic_exit(self):
        try:
            listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        except PermissionError:
            self.skipTest('Local TCP sockets unavailable in this sandbox')
        ready = threading.Event()
        finished_lobby = threading.Event()

        def listening(container, port):
            if listener.fileno() >= 0:
                return True
            finished_lobby.set()
            return False

        # Use a distinct port as a stand-in for the container's network namespace.
        with listener:
            listener.bind(('127.0.0.1', 0))
            listener.listen(12)
            listener.settimeout(5)
            inner_port = listener.getsockname()[1]
            with socket.socket() as free:
                free.bind(('127.0.0.1', 0))
                outer_port = free.getsockname()[1]
            args = bridge.command(CONTAINER, outer_port)
            self.assertEqual(args[:9], ['docker', 'exec', '-i', '-u', '1000:1000', CONTAINER,
                                        'python3', '-u', '-c'])
            code = 'import sys\nsys.stderr.write("diagnostic, not game data")\n' + args[-2]
            local = [sys.executable, '-u', '-c', code, str(inner_port)]
            with (patch.object(bridge, 'validate'), patch.object(bridge, 'listening', listening),
                  patch.object(bridge, 'command', return_value=local),
                  patch.object(bridge, 'print', side_effect=lambda *a, **k: ready.set()),
                  patch.object(bridge, 'MAX_SECONDS', 20),
                  ThreadPoolExecutor(max_workers=1) as pool, ExitStack() as sockets):
                sockets.callback(listener.close)
                worker = pool.submit(bridge.serve, CONTAINER, outer_port)
                self.assertTrue(ready.wait(3))
                # Keep all six preflights open until the real players have joined.
                probes = []
                for _ in range(6):
                    probe = sockets.enter_context(socket.create_connection(('127.0.0.1', outer_port), 5))
                    answer = sockets.enter_context(listener.accept()[0])
                    answer.settimeout(5)
                    probe.sendall(b'?')
                    self.assertEqual(answer.recv(1), b'?')
                    answer.sendall(b'!')
                    self.assertEqual(probe.recv(1), b'!')
                    probes.append((probe, answer))
                pairs = []
                for _ in range(6):
                    player = sockets.enter_context(socket.create_connection(('127.0.0.1', outer_port), 5))
                    server = sockets.enter_context(listener.accept()[0])
                    server.settimeout(5)
                    pairs.append((player, server))
                for probe, answer in probes:
                    probe.close()
                    answer.close()
                listener.close()
                self.assertTrue(finished_lobby.wait(5))
                self.assertFalse(worker.done(), 'Closing the lobby must not stop active players')
                for slot, (player, server) in enumerate(pairs):
                    first, second = (player, server) if slot % 2 else (server, player)
                    payload = bytes([slot]) + bytes(range(256)) * 512
                    first.sendall(payload)
                    first.shutdown(socket.SHUT_WR)
                    with second.makefile('rb') as stream:
                        self.assertEqual(stream.read(), payload)
                    second.sendall(b'final ACK')
                    second.shutdown(socket.SHUT_WR)
                    with first.makefile('rb') as stream:
                        self.assertEqual(stream.read(), b'final ACK')
                worker.result(timeout=5)
