"""Guest admission on the public room's TLS port. All sockets stay on loopback."""

import asyncio
import base64
from contextlib import suppress
import hashlib
import io
import os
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
from uuid import uuid4
import zipfile

import public_room as room
from test_public_room import PUBLIC, packages


PASSWORD = '房间 #7 🐻'.encode()


class ResumeTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        seats = Path(tmp.name)
        packages(seats, 1234, count=3)
        with zipfile.ZipFile(seats / 'seat-2.zip', 'a') as archive:
            archive.writestr('data', bytes(range(251)) * 1200)
        self.log = seats / 'room.log'
        self.log.write_bytes(b'SEAT  1 x\n')
        self.desk = room.Invitations(seats, 3, PASSWORD, asyncio.get_running_loop().time())
        self.desk.publish()
        self.addCleanup(self.desk.close)
        self.path = self.desk.directory / 'seat-2.zip'
        self.payload = self.path.read_bytes()
        self.size = len(self.payload)
        self.header = room.REPLY.pack(room.OK, 2, self.size)
        self.digest = hashlib.sha256(self.payload).digest()

    async def request(self, op=4, slot=2, size=None, offset=17, owner=1, password=PASSWORD, drain=None):
        incoming = asyncio.StreamReader()
        data = room.REQUEST.pack(op, self.desk.code, bytes([owner]) * 16, len(password)) + password
        if op == 4:
            data += struct.pack('<BII', slot, self.size if size is None else size, offset)
        incoming.feed_data(data)
        incoming.feed_eof()
        output = bytearray()
        writer = SimpleNamespace(write=output.extend, drain=AsyncMock(side_effect=drain))
        complete = await self.desk.respond(incoming, writer, 'local')
        self.assertEqual(bool(complete), len(output) > room.REPLY.size)
        return bytes(output)

    async def test_interrupted_claim_and_resumes_use_one_seat_and_one_deadline(self):
        with self.assertRaises(BrokenPipeError):
            await self.request(room.CLAIM, drain=BrokenPipeError)
        original = self.desk.downloads[2]
        deadline = original.deadline
        self.assertIsNone(original.digest)  # No extra read for an uninterrupted claim.
        with self.assertRaises(BrokenPipeError):
            await self.request(offset=0, drain=BrokenPipeError)
        for offset in (0, 71743, self.size - 1):
            with self.subTest(offset=offset):
                reply = await self.request(offset=offset)
                self.assertEqual(reply, self.header + self.digest + self.payload[offset:])
                self.assertEqual(self.desk.downloads[2].deadline, deadline)
                self.assertEqual(set(self.desk.reserved), {2})
                self.assertFalse(self.desk.sending)
        self.assertEqual(await self.request(room.RELEASE), bytes(6))
        self.assertFalse(self.desk.downloads)
        self.assertEqual(await self.request(), bytes([room.CLOSED]) + bytes(5))

    async def test_invalid_ranges_never_create_release_or_extend_a_claim(self):
        closed = room.REPLY.pack(room.CLOSED, 0, 0)
        self.assertEqual(await self.request(), closed)
        self.assertFalse(self.desk.reserved)
        self.assertEqual(await self.request(room.CLAIM), self.header + self.payload)
        before = self.desk.reserved.copy()
        self.assertEqual(await self.request(password=b'incorrect'), room.REPLY.pack(room.DENIED, 0, 0))
        for args in (dict(slot=1), dict(slot=3), dict(owner=2), dict(size=0),
                     dict(size=self.size - 1), dict(offset=self.size), dict(offset=2**32 - 1)):
            with self.subTest(args=args):
                self.assertEqual(await self.request(**args), closed)
                self.assertEqual(self.desk.reserved, before)
        self.desk.downloads[2].deadline = 0
        self.assertEqual(await self.request(), closed)
        self.assertEqual(self.desk.reserved, before)
        self.desk.reserved[2] = before[2][0], 0
        self.assertEqual(await self.request(), closed)
        self.assertFalse(self.desk.reserved)
        self.assertFalse(self.desk.downloads)

    async def test_concurrent_resume_cannot_replace_or_release_the_sender(self):
        await self.request(room.CLAIM)
        entered, resume = asyncio.Event(), asyncio.Event()

        async def pending():
            entered.set()
            await resume.wait()

        sending = asyncio.create_task(self.request(drain=pending))
        try:
            await asyncio.wait_for(entered.wait(), 3)
            for op in (room.RESUME, room.RELEASE, room.CLAIM):
                self.assertEqual(await self.request(op), room.REPLY.pack(room.RETRY, 0, 0))
            other = (self.desk.directory / 'seat-3.zip').read_bytes()
            self.assertEqual(await self.request(room.CLAIM, owner=2),
                             room.REPLY.pack(room.OK, 3, len(other)) + other)
        finally:
            resume.set()
            self.assertEqual(await sending, self.header + self.digest + self.payload[17:])
        self.log.write_bytes(b'TAKEN  2\n')
        self.assertEqual(await self.request(), room.REPLY.pack(room.CLOSED, 0, 0))

    async def test_missing_or_replaced_zip_does_not_get_spliced_into_partial_file(self):
        await self.request(room.CLAIM)
        await self.request()  # Even when the digest is already cached.
        before = self.desk.reserved.copy()
        self.path.rename(self.path.with_suffix('.old'))
        self.assertEqual(await self.request(), room.REPLY.pack(room.CLOSED, 0, 0))
        self.path.write_bytes(b'X' * self.size)
        self.assertEqual(await self.request(), room.REPLY.pack(room.CLOSED, 0, 0))
        self.assertEqual(self.desk.reserved, before)

    async def test_midgame_vacancy_keeps_first_claim_and_rotates_only_after_release(self):
        first, last, replacement = uuid4(), uuid4(), uuid4()
        host = (self.desk.seats / 'seat-1.zip').read_bytes()
        for slot, ticket in ((2, first), (3, last)):
            room._rotate_guest(self.desk.directory / f'seat-{slot}.zip', slot, ticket)
        with self.assertRaises(ValueError):
            room._rotate_guest(self.desk.seats / 'seat-1.zip', 1, uuid4())
        readfd, writefd = os.pipe()
        with os.fdopen(readfd, 'rb', buffering=0) as feed, os.fdopen(writefd, 'wb', buffering=0) as updates:
            async def wait(predicate):
                for _ in range(100):
                    if predicate():
                        return
                    await asyncio.sleep(.01)
                self.fail('missing guest snapshot')

            task = asyncio.create_task(self.desk.follow(feed))
            try:
                updates.write(b'L' + bytes(32))
                await wait(lambda: len(self.desk.packaged) == 2)
                original = await self.request(room.CLAIM)
                self.assertIn(2, self.desk.reserved)
                self.desk.deadline = 0
                self.assertEqual(await self.request(room.CLAIM, owner=2), room.REPLY.pack(room.CLOSED, 0, 0))
                updates.write(b'R' + first.bytes + bytes(16))
                await wait(lambda: self.desk.live)
                self.assertEqual(await self.request(room.CLAIM), original)
                self.assertEqual(await self.request(room.CLAIM, owner=2), room.REPLY.pack(room.FULL, 0, 0))
                updates.write(b'R' + bytes(32))
                await wait(lambda: self.desk.taken == {2, 3})
                self.assertEqual(await self.request(room.RELEASE), room.REPLY.pack(room.CLOSED, 0, 0))
                self.assertEqual(await self.request(room.CLAIM, owner=2), room.REPLY.pack(room.FULL, 0, 0))
                self.log.write_bytes(b'TAKEN  2\nTAKEN  3\n')
                updates.write(b'R' + replacement.bytes + bytes(16))
                await wait(lambda: self.desk.available.get(2) == replacement)
                self.assertEqual(await self.request(room.RESUME), room.REPLY.pack(room.CLOSED, 0, 0))
                fresh = await self.request(room.CLAIM, owner=2)
                self.assertEqual(room.REPLY.unpack(fresh[:6]), (room.OK, 2, len(fresh) - 6))
                with zipfile.ZipFile(io.BytesIO(fresh[6:])) as archive:
                    self.assertIsNone(archive.testzip())
                    self.assertEqual(archive.read('seat.txt').splitlines()[-1], str(replacement).encode())
                    self.assertEqual(archive.read('data'), bytes(range(251)) * 1200)
                self.assertEqual((self.desk.seats / 'seat-1.zip').read_bytes(), host)
                self.assertEqual(self.path.stat().st_mode & 0o777, 0o600)
                self.assertEqual(await self.request(room.RESUME, size=len(fresh)-6, owner=2),
                                 fresh[:6] + hashlib.sha256(fresh[6:]).digest() + fresh[6+17:])
                updates.write(b'F' + bytes(32))
                await wait(lambda: self.desk.stopped)
                self.assertEqual(await self.request(room.CHECK), room.REPLY.pack(room.CLOSED, 0, 0))
                updates.write(b'R' + replacement.bytes + bytes(16))
                await wait(lambda: not self.desk.stopped)
                updates.close()
                await asyncio.wait_for(task, 2)
                self.assertEqual(await self.request(room.CHECK), room.REPLY.pack(room.CLOSED, 0, 0))
            finally:
                task.cancel()
                await asyncio.gather(task, return_exceptions=True)

    async def test_guest_rotation_cannot_splice_or_renew_a_retired_download(self):
        first, second = uuid4(), uuid4()
        self.desk.packaged = {2: first, 3: uuid4()}
        self.desk.snapshot(b'R' + first.bytes + bytes(16))
        async def changed():
            self.desk.snapshot(b'R' + second.bytes + bytes(16))
        await self.request(room.CLAIM, drain=changed)
        self.assertNotIn(2, self.desk.reserved)
        self.assertNotIn(2, self.desk.downloads)
        self.assertEqual(await self.request(room.RESUME), room.REPLY.pack(room.CLOSED, 0, 0))
        with self.assertRaises(ValueError):
            self.desk.snapshot(b'R' + second.bytes + second.bytes)
        with self.assertRaises(ValueError):
            self.desk.snapshot(b'L' + bytes(32))

    async def test_live_downloads_share_a_fraction_of_the_configured_uplink(self):
        with patch.dict(os.environ, {'TABMP_EDGE_UPLINK_KBPS': '15000'}):
            desk = room.Invitations(self.desk.seats, 3, PASSWORD, 0)
        desktop = SimpleNamespace(write=Mock(), drain=AsyncMock())
        with patch.object(room.asyncio, 'sleep', new=AsyncMock()) as delay:
            self.assertTrue(await desk.download(io.BytesIO(bytes(16384)), desktop, 16384))
            self.assertFalse(delay.called)
            desk.live = True
            desk.sending = {2, 3}
            self.assertTrue(await desk.download(io.BytesIO(bytes(16384)), desktop, 16384))
            self.assertEqual(delay.await_count, 2)
            self.assertAlmostEqual(delay.await_args.args[0], 8192 * 2 / 375000)

    async def test_zip_truncated_during_checksum_never_confirms_or_renews(self):
        await self.request(room.CLAIM)
        before = self.desk.reserved.copy()
        original = asyncio.to_thread

        async def truncate(read, size):
            block = await original(read, size)
            if block:
                self.path.write_bytes(b'')
            return block

        with patch.object(room.asyncio, 'to_thread', truncate):
            self.assertEqual(await self.request(), room.REPLY.pack(room.CLOSED, 0, 0))
        self.assertFalse(self.desk.sending)
        self.assertIsNone(self.desk.downloads[2].digest)
        self.assertEqual(self.desk.reserved, before)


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
        (self.seats / 'seat-1.zip').unlink()
        self.log.write_bytes(b'SEAT  1 x\n')
        asyncio.run(asyncio.wait_for(self.exercise(cert, dropin=True), 15))

    async def exercise(self, cert, dropin=False):
        connections = asyncio.Queue()
        backend = await asyncio.start_server(
            lambda r, w: connections.put_nowait((r, w)), room.LOOPBACK, 0)
        target = backend.sockets[0].getsockname()[1]
        packages(self.seats, target, count=6)
        feed = updates = None
        if dropin:
            for index in range(2, 7):
                room._rotate_guest(self.seats / f'seat-{index}.zip', index, uuid4())
            readfd, writefd = os.pipe()
            feed = os.fdopen(readfd, 'rb', buffering=0)
            updates = os.fdopen(writefd, 'wb', buffering=0)
            updates.write(b'L' + bytes(80))
        with zipfile.ZipFile(self.seats / 'seat-2.zip', 'a') as archive:
            archive.writestr('large', bytes(200000))  # More than one chunk.
        ready = asyncio.get_running_loop().create_future()
        server = asyncio.create_task(room.serve(
            room.LOOPBACK, PUBLIC, 0, target, self.seats, ready.set_result,
            managed=True, unlimited=True, invite_identity=self.seats, password=PASSWORD, guest_feed=feed))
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

            async def request(owner, op=2, number=code, password=PASSWORD, resume=None):
                reader, writer = await connect()
                try:
                    writer.write(b'TABMP-INVITE-1'.ljust(32, b'\0'))
                    writer.write(struct.pack('<B8s16sH', op, number, bytes([owner]) * 16, len(password)) + password)
                    if resume:
                        writer.write(struct.pack('<BII', *resume))
                    status, slot, length = struct.unpack('<BBI', await reader.readexactly(6))
                    if status or op not in (2, 4):
                        self.assertEqual((slot, length), (0, 0))
                    else:
                        self.assertIn(slot, range(2, 7))
                        expected = (guests / f'seat-{slot}.zip').read_bytes()
                        self.assertEqual(length, len(expected))
                        if resume:
                            self.assertEqual(await reader.readexactly(32), hashlib.sha256(expected).digest())
                            expected = expected[resume[2]:]
                        self.assertEqual(await reader.readexactly(len(expected)), expected)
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
            part = 2, (guests / 'seat-2.zip').stat().st_size, 80001
            self.assertEqual(await request(first, 4, resume=part), (0, 2))
            self.assertEqual(await request(waiting, 4, resume=part), (3, 0))
            self.assertEqual(await request(first), (0, 2))
            self.assertEqual(await request(first, 3), (0, 0))
            self.assertEqual(await request(waiting), (0, 2))
            self.log.write_bytes(b'TAKEN  2\n')
            self.assertEqual(await request(waiting), (3, 0))
            if dropin:
                # Nobody can claim an offline slot. A fresh ticket can
                # replace just that guest without changing room or TLS.
                updates.write(b'R' + bytes(80))
                self.assertEqual(await request(first), (2, 0))
                token = uuid4()
                updates.write(b'R' + token.bytes + bytes(64))
                self.assertEqual(await request(first), (0, 2))
                with zipfile.ZipFile(guests / 'seat-2.zip') as archive:
                    self.assertEqual(archive.read('seat.txt').splitlines()[-1], str(token).encode())
                    self.assertEqual(archive.read('public.txt').decode('ascii').splitlines(), spec)
                updates.write(b'F' + bytes(80))
                self.assertEqual(await request(first), (3, 0))
            else:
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
            if feed is not None:
                feed.close()
                updates.close()
            backend.close()
            await backend.wait_closed()
        self.assertFalse(guests.exists())
        self.assertFalse((self.seats / 'code').exists())
        self.assertTrue(cert.exists())
