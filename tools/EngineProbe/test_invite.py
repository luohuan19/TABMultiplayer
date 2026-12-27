"""Guest admission on the public room's TLS port. All sockets stay on loopback."""

import asyncio
import base64
from contextlib import suppress
import hashlib
from pathlib import Path
import shutil
import socket
import ssl
import struct
import subprocess
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import AsyncMock, Mock, patch
import zipfile

import public_room as room
from test_public_room import PUBLIC, packages


PASSWORD = '房间 #7 🐻'.encode()


class InvitationTests(unittest.TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.seats = Path(tmp.name)
        self.log = self.seats / 'room.log'
        self.log.write_bytes(b'SEAT  1 x\n')
        self.desk = room.Invitations(self.seats, 3, PASSWORD, 0)

    def allocate(self, owner, now, operation=room.CLAIM, password=PASSWORD, address='local'):
        return self.desk.allocate(address, operation, self.desk.code, bytes([owner]) * 16, password, now)

    def test_managed_and_password_required(self):
        with self.assertRaisesRegex(ValueError, 'managed'):
            asyncio.run(room.serve(room.LOOPBACK, PUBLIC, 0, 1234, self.seats, None,
                                   invite_identity=self.seats, password=PASSWORD))
        for invalid in (b'', b'a' * 257, b'\xff', b'\x00', b'line\n', b'\xef\xbb\xbf'):
            with self.assertRaises(ValueError):
                room.Invitations(self.seats, 2, invalid, 0)
        room.Invitations(self.seats, 2, b'a' * 256, 0)

    def test_map_packaging_does_not_extend_invitation_window(self):
        self.log.write_bytes(b'LOBBY  100\nSEAT  1 x\n')
        self.desk = room.Invitations(self.seats, 2, PASSWORD, 160)
        self.assertEqual(self.allocate(1, 669), (room.OK, 2))
        self.assertEqual(self.allocate(1, 670), (room.CLOSED, 0))
        with self.assertRaises(ValueError):
            room.Invitations(self.seats, 2, PASSWORD, 670)

    def test_active_download_has_its_own_deadline_and_never_extends_lobby(self):
        class Guest:
            def write(self, data):
                pass

            async def drain(self):
                pass

        async def exercise():
            loop = asyncio.get_running_loop()
            self.desk = room.Invitations(self.seats, 2, PASSWORD, loop.time())
            self.desk.publish()
            original = room._bounded
            limits = []

            async def observe(operation, seconds):
                limits.append(seconds)
                return await original(operation, seconds)

            with patch.object(room, '_bounded', observe):
                for left in (560, 35):
                    self.desk.deadline = loop.time() + left
                    incoming = asyncio.StreamReader()
                    incoming.feed_data(room.REQUEST.pack(room.CLAIM, self.desk.code, b'a' * 16, len(PASSWORD)) + PASSWORD)
                    limits.clear()
                    await self.desk.respond(incoming, Guest(), 'local')
                    self.assertEqual(limits[:2], [5, 5])
                    self.assertLessEqual(limits[2], min(left, 420))
                    self.assertGreater(limits[2], min(left, 420) - 2)
                    self.assertTrue(limits[3:] and all(n == 15 for n in limits[3:]))
                    self.assertFalse(self.desk.sending)
                    self.assertAlmostEqual(self.desk.reserved[2][1] - loop.time(), 180, delta=2)
            self.desk.close()

        packages(self.seats, 1234)
        asyncio.run(exercise())

    def test_failed_attempt_limits(self):
        for _ in range(6):
            self.assertEqual(self.allocate(1, 0, password=b'wrong'), (room.DENIED, 0))
        self.assertEqual(self.allocate(1, 1), (room.THROTTLED, 0))
        self.assertEqual(self.allocate(1, 2, room.CHECK, address='other')[0], room.OK)
        for i in range(58):
            self.assertEqual(self.allocate(1, 2, password=b'wrong', address=str(i))[0], room.DENIED)
        self.assertEqual(self.allocate(1, 3, address='other'), (room.THROTTLED, 0))
        self.assertEqual(self.allocate(1, 32), (room.OK, 2))

    def test_retry_expiry_and_confirmed_seats(self):
        self.assertEqual(self.allocate(1, 0, room.CHECK)[0], room.OK)
        self.assertEqual(self.allocate(2, 0), (room.OK, 2))
        self.assertEqual(self.allocate(2, 1), (room.OK, 2))
        self.assertEqual(self.allocate(1, 1), (room.OK, 3))
        self.assertEqual(self.allocate(3, 2, room.RELEASE)[0], room.OK)
        self.assertEqual(self.allocate(3, 2), (room.FULL, 0))
        self.log.write_bytes(b'TAKEN  3\n')
        self.assertEqual(self.allocate(1, 3, room.RELEASE), (room.CLOSED, 0))
        self.desk.sending.add(2)
        self.assertEqual(self.allocate(2, 182), (room.RETRY, 0))
        self.assertEqual(self.allocate(3, 182), (room.FULL, 0))
        self.desk.sending.clear()
        self.assertEqual(self.allocate(1, 183), (room.CLOSED, 0))
        self.assertEqual(self.allocate(3, 183), (room.OK, 2))
        self.assertEqual(self.allocate(3, 184, room.RELEASE)[0], room.OK)
        self.assertEqual(self.allocate(2, 185), (room.OK, 2))
        self.assertEqual(self.allocate(3, 570), (room.CLOSED, 0))

    def test_unavailable_admission_state(self):
        self.log.unlink()
        self.assertEqual(self.allocate(1, 0), (room.RETRY, 0))
        for invalid in (b'TAKEN  2', b'TAKEN  ?\n', b'x' * 65536 + b'\n'):
            self.log.write_bytes(invalid)
            self.assertEqual(self.allocate(1, 0), (room.RETRY, 0))

    def test_interrupted_download(self):
        class Disconnected:
            def write(self, data):
                pass

            async def drain(self):
                raise BrokenPipeError

        async def exercise():
            now = asyncio.get_running_loop().time()
            self.desk = room.Invitations(self.seats, 2, PASSWORD, now)
            self.desk.publish()
            incoming = asyncio.StreamReader()
            incoming.feed_data(struct.pack('<B8s16sH', 2, self.desk.code, b'\1' * 16, len(PASSWORD)) + PASSWORD)
            with self.assertRaises(BrokenPipeError):
                await self.desk.respond(incoming, Disconnected(), 'local')
            self.assertEqual(self.allocate(2, now + 1), (room.FULL, 0))
            self.assertEqual(self.allocate(1, now + 2), (room.OK, 2))
            self.assertEqual(self.allocate(1, now + 3, room.RELEASE)[0], room.OK)
            self.assertEqual(self.allocate(2, now + 4), (room.OK, 2))
            self.desk.close()

        packages(self.seats, 1234)
        asyncio.run(exercise())

    def test_only_complete_claim_extends_tls_shutdown(self):
        async def exercise():
            loop = asyncio.get_running_loop()
            desk = room.Invitations(self.seats, 2, PASSWORD, loop.time())
            desk.publish()
            limits = []

            async def closing(writer, timeout=1):
                limits.append(timeout)

            async def read(fn, *args):
                return fn(*args)

            async def request(op, password=PASSWORD, broken=False, truncated=False):
                incoming = asyncio.StreamReader()
                header = room.REQUEST.pack(op, desk.code, b'a' * 16, len(password))
                incoming.feed_data(room.INVITE + header + password)
                outgoing = Mock()
                outgoing.drain = AsyncMock(side_effect=BrokenPipeError if broken else None)
                api = SimpleNamespace(**vars(asyncio))
                api.get_running_loop = lambda: SimpleNamespace(
                    time=loop.time, connect_accepted_socket=AsyncMock(return_value=(None, None)))
                api.StreamReader = lambda: incoming
                api.StreamWriter = lambda *_: outgoing
                api.to_thread = AsyncMock(return_value=b'') if truncated else read
                with patch.object(room, 'asyncio', api), patch.object(room, 'close_stream', closing):
                    await room.session(None, None, None, None, desk, origin='127.0.0.1')

            await request(room.CHECK)
            await request(room.CLAIM, password=b'wrong')
            await request(room.CLAIM, broken=True)
            await request(room.CLAIM, truncated=True)
            await request(room.CLAIM)
            await request(room.RELEASE)
            self.assertEqual(limits, [1, 1, 1, 1, 15, 1])
            desk.close()

        packages(self.seats, 1234)
        asyncio.run(asyncio.wait_for(exercise(), 3))

    @unittest.skipUnless(shutil.which('openssl'), 'OpenSSL CLI unavailable')
    def test_public_guest_and_game_tls(self):
        try:
            with socket.socket() as check:
                check.bind((room.LOOPBACK, 0))
        except PermissionError:
            self.skipTest('Local TCP sockets unavailable in this sandbox')
        key, cert = self.seats / 'key.pem', self.seats / 'cert.pem'
        subprocess.run([
            'openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-nodes',
            '-days', '1', '-subj', '/CN=tabmp-room', '-addext', 'subjectAltName=DNS:tabmp-room',
            '-keyout', str(key), '-out', str(cert),
        ], check=True, timeout=15, stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        key.chmod(0o644)
        with self.assertRaisesRegex(ValueError, 'private'):
            room.identity(PUBLIC, directory=self.seats)
        key.chmod(0o600)
        asyncio.run(asyncio.wait_for(self.exercise(cert), 15))

    async def exercise(self, cert):
        connections = asyncio.Queue()
        backend = await asyncio.start_server(
            lambda r, w: connections.put_nowait((r, w)), room.LOOPBACK, 0)
        target = backend.sockets[0].getsockname()[1]
        packages(self.seats, target, count=6)
        with zipfile.ZipFile(self.seats / 'seat-2.zip', 'a') as archive:
            archive.writestr('large', bytes(200000))  # More than one chunk.
        ready = asyncio.get_running_loop().create_future()
        server = asyncio.create_task(room.serve(
            room.LOOPBACK, PUBLIC, 0, target, self.seats, ready.set_result,
            managed=True, unlimited=True, invite_identity=self.seats, password=PASSWORD))
        guests = self.seats / 'invited'
        try:
            done, _ = await asyncio.wait([ready, server], return_when=asyncio.FIRST_COMPLETED)
            if server in done:
                await server
                self.fail('Exited before accepting connections')
            code = (self.seats / 'code').read_bytes()
            self.assertRegex(code, rb'^[1-9][0-9]{7}\Z')
            self.assertEqual([p.name for p in self.seats.glob('seat-*.zip')], ['seat-1.zip'])
            with zipfile.ZipFile(self.seats / 'seat-1.zip') as archive:
                spec = archive.read('public.txt').decode('ascii').splitlines()
            der = ssl.PEM_cert_to_DER_cert(cert.read_text(encoding='ascii'))
            self.assertEqual(hashlib.sha256(der).hexdigest().upper(), spec[3])
            context = ssl.create_default_context(cafile=str(cert))

            async def connect():
                return await asyncio.open_connection(
                    room.LOOPBACK, ready.result(), ssl=context, server_hostname='tabmp-room')

            async def request(owner, op=2, number=code, password=PASSWORD):
                reader, writer = await connect()
                try:
                    writer.write(b'TABMP-INVITE-1'.ljust(32, b'\0'))
                    writer.write(struct.pack('<B8s16sH', op, number, bytes([owner]) * 16, len(password)) + password)
                    status, slot, length = struct.unpack('<BBI', await reader.readexactly(6))
                    if status or op != 2:
                        self.assertEqual((slot, length), (0, 0))
                    else:
                        self.assertIn(slot, range(2, 7))
                        data = await reader.readexactly(length)
                        self.assertEqual(data, (guests / f'seat-{slot}.zip').read_bytes())
                    self.assertEqual(await reader.read(1), b'')
                    return status, slot
                finally:
                    await room.close_stream(writer)

            self.assertEqual(await request(1, 1, password=b'wrong'), (1, 0))
            self.assertEqual(await request(1, number=b'00000000'), (1, 0))
            self.assertEqual(await request(1, password=b''), (1, 0))
            self.assertEqual(await request(1, 1), (0, 0))
            results = await asyncio.gather(*(request(i) for i in range(1, 7)))
            self.assertCountEqual(results, [(0, i) for i in range(2, 7)] + [(2, 0)])
            first, waiting = results.index((0, 2)) + 1, results.index((2, 0)) + 1
            self.assertEqual(await request(first), (0, 2))
            self.assertEqual(await request(first, 3), (0, 0))
            self.assertEqual(await request(waiting), (0, 2))
            self.log.write_bytes(b'TAKEN  2\n')
            self.assertEqual(await request(waiting), (3, 0))
            self.log.write_bytes(b'COMPLETE  6/6 players\n')
            self.assertEqual(await request(first), (3, 0))
            self.assertTrue(connections.empty())
            # Closing guest admission must leave ordinary game reconnects running.
            reader, writer = await connect()
            writer.write(base64.b64decode(spec[4]) + b'hello')
            inner, reply = await connections.get()
            self.assertEqual(await inner.readexactly(5), b'hello')
            reply.write(b'ok')
            self.assertEqual(await reader.readexactly(2), b'ok')
            await room.close_stream(reply)
            await room.close_stream(writer)
        finally:
            server.cancel()
            with suppress(asyncio.CancelledError):
                await server
            backend.close()
            await backend.wait_closed()
        self.assertFalse(guests.exists())
        self.assertFalse((self.seats / 'code').exists())
        self.assertTrue(cert.exists())
