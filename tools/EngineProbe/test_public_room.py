"""Exercise the optional TLS entrance entirely on loopback."""

import asyncio
import base64
from contextlib import suppress
import hashlib
from pathlib import Path
import shutil
import socket
import ssl
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch
import zipfile

import public_room as room


PUBLIC = '8.8.8.8'  # Metadata only. No sockets leave loopback.


def packages(directory, port, count=2):
    for slot in range(1, count + 1):
        with zipfile.ZipFile(directory / f'seat-{slot}.zip', 'x') as archive:
            archive.writestr('seat.txt', f'TABMP-SEAT-1\n{slot}\n{count}\n900\n{port}\nplaceholder\n')
            archive.writestr('start.bin', bytes(range(256)))


class PublicShutdownTests(unittest.IsolatedAsyncioTestCase):
    def modes(self):
        # A standalone direct room must work with Python 3.9 and newer,
        # including when neither distribution script is installed.
        yield 'native', asyncio
        if hasattr(asyncio, 'timeout'):
            legacy = SimpleNamespace(**vars(asyncio))
            del legacy.timeout
            yield 'legacy', legacy

    async def stopped(self, owner):
        # wait_for would cancel a stuck task twice, hiding the lost stop.
        _, pending = await asyncio.wait([owner], timeout=1)
        if pending:
            owner.cancel()
            await asyncio.gather(owner, return_exceptions=True)
        self.assertFalse(pending, 'Room still waiting for traffic after shutdown')
        self.assertTrue(owner.cancelled())

    async def test_cancel_as_last_write_drains(self):
        class Destination:
            def write(self, data):
                self.last = data

            async def drain(self):
                owner.cancel()

        for name, api in self.modes():
            with self.subTest(mode=name), patch.object(room, 'asyncio', api):
                source = asyncio.StreamReader()
                source.feed_data(b'last frame')
                target = Destination()
                owner = asyncio.create_task(room.copy_stream(source, target))
                await self.stopped(owner)
                self.assertEqual(target.last, b'last frame')

    async def test_cancel_as_last_read_completes(self):
        class Source:
            async def read(self, size):
                owner.cancel()
                return b'last packet'

        class Destination:
            def write(self, data):
                pass

            async def drain(self):
                await asyncio.Event().wait()

        for name, api in self.modes():
            with self.subTest(mode=name), patch.object(room, 'asyncio', api):
                owner = asyncio.create_task(room.copy_stream(Source(), Destination()))
                await self.stopped(owner)

    async def test_cancel_as_bridge_opens(self):
        class Endpoint:
            closed = False

            def get_extra_info(self, name):
                return self

            def setsockopt(self, *args):
                pass

            def close(self):
                self.closed = True

            async def wait_closed(self):
                pass

        async def accepted(*args, **kwargs):
            return object(), object()

        async def opened(*args, **kwargs):
            owner.cancel()
            return asyncio.StreamReader(), bridge

        for name, api in self.modes():
            with self.subTest(mode=name):
                client, bridge = Endpoint(), Endpoint()
                incoming = asyncio.StreamReader()
                incoming.feed_data(b'x' * room.TOKEN_BYTES)
                local = SimpleNamespace(**vars(api))
                local.get_running_loop = lambda: SimpleNamespace(connect_accepted_socket=accepted)
                local.open_connection = opened
                local.StreamReader = lambda: incoming
                local.StreamWriter = lambda *args: client
                with patch.object(room, 'asyncio', local):
                    owner = asyncio.create_task(room.session(client, None, b'x' * room.TOKEN_BYTES, 1234))
                    await self.stopped(owner)
                    self.assertTrue(client.closed and bridge.closed)

    async def test_timeout_cancels_and_joins_pending_operation(self):
        async def pending():
            try:
                await asyncio.Event().wait()
            finally:
                await asyncio.sleep(0)
                retired.set()

        for name, api in self.modes():
            with self.subTest(mode=name), patch.object(room, 'asyncio', api):
                retired = asyncio.Event()
                with self.assertRaises(asyncio.TimeoutError):
                    await room._bounded(pending(), 0.02)
                self.assertTrue(retired.is_set())

    async def test_cancel_during_tls_shutdown_aborts_transport(self):
        async def waiting():
            started.set()
            await asyncio.Future()

        for name, api in self.modes():
            for timeout in (1, 15):
                with self.subTest(mode=name, timeout=timeout), patch.object(room, 'asyncio', api):
                    started = asyncio.Event()
                    writer = Mock(wait_closed=waiting)
                    owner = asyncio.create_task(room.close_stream(writer, timeout=timeout))
                    await asyncio.wait_for(started.wait(), 1)
                    owner.cancel()
                    await self.stopped(owner)
                    writer.close.assert_called_once_with()
                    writer.transport.abort.assert_called_once_with()


class PublicRoomTests(unittest.TestCase):
    def test_unlimited_requires_managed_room(self):
        with self.assertRaisesRegex(ValueError, 'managed'):
            asyncio.run(room.serve(room.LOOPBACK, PUBLIC, 0, 8212, Path('.'), None, unlimited=True))

    def test_address_and_package_checks(self):
        for host in ('0.0.0.0', 'localhost', '::1', '224.0.0.1', '255.255.255.255'):
            with self.assertRaises(ValueError):
                room.check_address(host)
        for host in ('127.0.0.1', '10.0.0.1', '100.64.0.1'):
            with self.assertRaises(ValueError):
                room.check_address(host, public=True)
        with TemporaryDirectory() as directory:
            seats = Path(directory)
            args = (seats, 34567, PUBLIC, 8212, 'A' * 64, b'b' * 32)
            packages(seats, 34567)
            with self.assertRaises(ValueError):
                room.publish(seats, 23456, *args[2:])
            with zipfile.ZipFile(seats / 'seat-2.zip', 'a') as archive:
                archive.writestr('Public.txt', b'old')
            with self.assertRaises(ValueError):
                room.publish(*args)
            with zipfile.ZipFile(seats / 'seat-1.zip') as archive:
                self.assertNotIn('public.txt', archive.namelist())

    @unittest.skipUnless(shutil.which('openssl'), 'OpenSSL CLI unavailable')
    def test_tls_reconnect_and_shutdown(self):
        try:
            with socket.socket() as check:
                check.bind((room.LOOPBACK, 0))
        except PermissionError:
            self.skipTest('Local TCP sockets unavailable in this sandbox')
        for managed, unlimited in ((False, False), (True, False), (True, True)):
            with (self.subTest(managed=managed, unlimited=unlimited), TemporaryDirectory() as directory,
                  patch.object(room, 'ADMISSION_SECONDS', 0 if managed else room.ADMISSION_SECONDS),
                  patch.object(room, 'LIFETIME_SECONDS', 0 if unlimited else room.LIFETIME_SECONDS)):
                asyncio.run(asyncio.wait_for(self.exercise(Path(directory), managed, unlimited), 15))

    async def exercise(self, seats, managed, unlimited):
        connections = asyncio.Queue()
        backend = await asyncio.start_server(
            lambda r, w: connections.put_nowait((r, w)), room.LOOPBACK, 0)
        target = backend.sockets[0].getsockname()[1]
        packages(seats, target)
        ready = asyncio.get_running_loop().create_future()
        clients = []
        server = asyncio.create_task(room.serve(
            room.LOOPBACK, PUBLIC, 0, target, seats, ready.set_result, managed=managed, unlimited=unlimited))
        try:
            done, _ = await asyncio.wait([ready, server], return_when=asyncio.FIRST_COMPLETED)
            if server in done:
                await server
                self.fail('Exited before accepting connections')
            port = ready.result()
            copies = []
            for slot in (1, 2):
                path = seats / f'seat-{slot}.zip'
                self.assertEqual(path.stat().st_mode & 0o777, 0o600)
                with zipfile.ZipFile(path) as archive:
                    self.assertEqual(archive.namelist(), ['seat.txt', 'start.bin', 'public.txt'])
                    self.assertEqual(archive.read('start.bin'), bytes(range(256)))
                    self.assertEqual(archive.read('seat.txt').splitlines()[1], str(slot).encode())
                    copies.append(archive.read('public.txt'))
            self.assertEqual(*copies)
            spec = copies[0].decode('ascii').split('\n')
            self.assertEqual(spec[:3], ['TABMP-PUBLIC-1', PUBLIC, str(port)])
            self.assertEqual(spec[5:], [''])
            self.assertRegex(spec[3], '^[A-F0-9]{64}$')
            self.assertEqual(len(spec[4]), 44)
            token = base64.b64decode(spec[4], validate=True)
            self.assertEqual(len(token), 32)

            async def connect():
                context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
                context.maximum_version = ssl.TLSVersion.TLSv1_2
                context.check_hostname = False
                context.verify_mode = ssl.CERT_NONE
                r, w = await asyncio.open_connection(
                    room.LOOPBACK, port, ssl=context, server_hostname='tabmp-room')
                clients.append(w)
                der = w.get_extra_info('ssl_object').getpeercert(binary_form=True)
                self.assertEqual(hashlib.sha256(der).hexdigest().upper(), spec[3])
                return r, w

            r, w = await connect()
            w.write(bytes([token[0] ^ 1]) + token[1:] + b'hello')
            self.assertEqual(await r.read(1), b'')
            self.assertTrue(connections.empty())
            await room.close_stream(w)

            # A partial token must not consume an engine handshake slot.
            with patch.object(room, 'HANDSHAKE_SECONDS', 0.3):
                r, w = await connect()
                w.write(token[:25])
                self.assertEqual(await r.read(1), b'')
                self.assertTrue(connections.empty())
                await room.close_stream(w)

            payloads = [b'preflight', b'join' + bytes(range(256)) * 512]
            if managed:
                payloads.append(b'resume')
            for payload in payloads:
                r, w = await connect()
                w.write(token[:1])
                await w.drain()
                w.write(token[1:] + payload)
                inner, reply = await connections.get()
                clients.append(reply)
                self.assertEqual(await inner.readexactly(len(payload)), payload)
                reply.write(b'answer')
                self.assertEqual(await r.readexactly(6), b'answer')
                if payload != payloads[-1]:
                    reply.close()
                    self.assertEqual(await r.read(1), b'')
                    await room.close_stream(w)
            # Stop during an active session and release the listening port.
            server.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await server
            self.assertEqual(await inner.read(1), b'')
            self.assertEqual(await r.read(1), b'')
            with self.assertRaises(OSError):
                await asyncio.open_connection(room.LOOPBACK, port)
        finally:
            server.cancel()
            with suppress(asyncio.CancelledError):
                await server
            backend.close()
            await backend.wait_closed()
            await asyncio.gather(*(room.close_stream(w) for w in clients), return_exceptions=True)
