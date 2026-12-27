"""Public room-code admission over the paired link. All peers use loopback."""

import asyncio
import base64
import os
from pathlib import Path
import shutil
import socket
import ssl
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import zipfile

import edge_link as edge
import public_room as public
from test_edge_gateway import LOCAL, PRIVATE, PUBLIC_FIXTURE, identity, trust, until
from test_public_room import packages


ENTRY = b'TABMP-ENTRY-1\n'
PASSWORD = '测试房 #7'.encode()
PLAYER = '127.0.0.5'
OTHER = '127.0.0.6'


class PlayerQueueTests(unittest.IsolatedAsyncioTestCase):
    """Exercise the decoded game queue without a socket or a wall-clock stall."""

    class Sink:
        def __init__(self):
            self.blocks = []

        def write(self, data):
            self.blocks.append(data)  # Retain the actual buffer as TLS can do.

        async def drain(self):
            pass

    def game(self):
        channel = edge.Channel()
        channel.downstream = SimpleNamespace(hop='edge-to-player path=public channel=5')
        channel.task = asyncio.get_running_loop().create_future()
        return channel

    async def test_fragmented_backlog_keeps_every_byte_and_ready_marker(self):
        channel = self.game()
        channel.offer(edge.ACCEPT)
        frames = [bytes([i]) * 10240 for i in range(181)]
        for frame in frames:
            for pos in range(0, len(frame), 4096):
                channel.offer(frame[pos:pos + 4096])
        self.assertFalse(channel.closed)
        self.assertEqual(channel.queued, 1 + 181 * 10240)
        self.assertGreater(channel.merged, 0)
        self.assertEqual(channel.queue.get_nowait(), edge.ACCEPT)
        channel.queued -= 1
        channel.offer(b'')
        channel.offer(b'after close')
        sink = self.Sink()
        await asyncio.wait_for(channel.flush(sink), 2)
        self.assertTrue(all(len(block) <= edge.MAX_RAW for block in sink.blocks))
        self.assertTrue(b''.join(sink.blocks) == b''.join(frames))
        self.assertEqual(channel.queued, 0)

    async def test_new_bytes_cannot_extend_an_inflight_tls_write(self):
        channel = self.game()
        held, release = asyncio.Event(), asyncio.Event()

        class Paused(self.Sink):
            async def drain(self):
                if not channel.queued and not held.is_set():
                    held.set()
                    await release.wait()

        sink = Paused()
        for i in range(48):
            channel.offer(bytes([i]))
        task = asyncio.create_task(channel.flush(sink))
        try:
            await asyncio.wait_for(held.wait(), 2)
            for i in range(48, 96):
                channel.offer(bytes([i]))
            self.assertEqual(b''.join(sink.blocks), bytes(range(48)))
        finally:
            release.set()
            channel.offer(b'')
            await asyncio.wait_for(task, 2)
        self.assertEqual(b''.join(sink.blocks), bytes(range(96)))
        self.assertEqual(channel.queued, 0)

    async def test_coalesced_byte_limit_cancels_only_the_slow_seat(self):
        slow, fast = self.game(), self.game()
        with patch.object(edge, 'MAX_QUEUE', 2048), patch.object(edge, 'note') as report:
            for _ in range(32):
                slow.offer(bytes(64))
            report.assert_not_called()
            slow.offer(b'private')
            slow.offer(b'ignored')
            fast.offer(b'new frame')
            self.assertTrue(slow.task.cancelled() and slow.closed)
            self.assertFalse(fast.task.cancelled() or fast.closed)
            self.assertEqual(fast.queue.get_nowait(), b'new frame')
            report.assert_called_once()
            line = report.call_args.args[0]
            self.assertIn('queue-drop=bytes queued=2048', line)
            self.assertIn('next=7 byteLimit=2048', line)
            self.assertNotIn('private', line)

    async def test_invitation_receipts_and_upstream_blocks_remain_individual(self):
        for channel in (edge.Channel(PLAYER), edge.Channel()):
            for i in range(48):
                channel.offer(bytes([i]))
            self.assertEqual(channel.merged, 0)
            self.assertEqual([channel.queue.get_nowait() for _ in range(48)],
                             [bytes([i]) for i in range(48)])


@unittest.skipUnless(os.name == 'posix' and shutil.which('openssl') and shutil.which('bash') and
                     hasattr(asyncio.StreamWriter, 'start_tls'), 'Requires Linux tools and Python 3.11+')
class EdgeEntryTests(unittest.IsolatedAsyncioTestCase):
    @classmethod
    def setUpClass(cls):
        try:
            with socket.socket() as probe:
                probe.bind((PLAYER, 0))
        except PermissionError:
            raise unittest.SkipTest('Local TCP sockets unavailable in this sandbox')
        tmp = TemporaryDirectory()
        cls.addClassCleanup(tmp.cleanup)
        root = Path(tmp.name)
        cls.gateway_id = identity(root, 'gateway', (25565, 25566))
        cls.engine_id = identity(root, 'engine', (25565, 25566))
        cls.original = identity(root, 'gateway', (25565, 25566), 'original')
        trust(cls.gateway_id, cls.engine_id)
        trust(cls.engine_id, cls.gateway_id)
        # The room-code client must validate the original installation, even
        # though its first TCP peer is the public distribution address.
        cls.invite_tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        cls.invite_tls.load_verify_locations(cafile=str(cls.original / 'cert.pem'))
        cls.invite_tls.maximum_version = ssl.TLSVersion.TLSv1_2
        cls.game_tls = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
        cls.game_tls.load_verify_locations(cafile=str(cls.gateway_id / 'cert.pem'))

    async def start(self, *, enabled=True, large=False):
        root = Path(self.enterContext(TemporaryDirectory()))
        engine_id = shutil.copytree(self.engine_id, root / 'engine')
        if enabled:
            flag = engine_id / 'entry-enabled'
            flag.write_bytes(b'1\n')
            flag.chmod(0o600)
        self.seats = root / 'room'
        self.seats.mkdir()
        self.writers = []
        self.arrivals = asyncio.Queue()

        def bridge(reader, writer):
            self.writers.append(writer)
            self.arrivals.put_nowait((reader, writer))

        backend = await asyncio.start_server(bridge, LOCAL, 0)
        self.addAsyncCleanup(backend.wait_closed)
        self.addCleanup(backend.close)
        target = backend.sockets[0].getsockname()[1]
        packages(self.seats, target, 6)
        (self.seats / 'room.log').write_bytes(b'SEAT  1 x\n')
        if large:
            with zipfile.ZipFile(self.seats / 'seat-2.zip', 'a') as z:
                z.writestr('large.bin', os.urandom(3 * 1024 * 1024 + 17))

        # Exercise an actual callback on the same port using two distinct
        # loopback addresses in place of the nodes' fixed public addresses.
        with socket.socket() as a, socket.socket() as b:
            a.bind((LOCAL, 0))
            b.bind((LOCAL, 0))
            self.port = a.getsockname()[1]
            profile = edge.Profile(LOCAL, PRIVATE, LOCAL, self.port, b.getsockname()[1])
        self.enterContext(patch.object(edge.Profile, 'read', return_value=profile))
        self.enterContext(patch.object(edge, '_public_engine', return_value=PUBLIC_FIXTURE))
        self.enterContext(patch.object(public, 'check_address'))
        self.gateway = edge.Gateway(edge.Identity(self.gateway_id, True), LOCAL)
        self.service = asyncio.create_task(self.gateway.serve())
        self.addAsyncCleanup(self.cleanup)
        await asyncio.sleep(0)
        ready = asyncio.get_running_loop().create_future()
        self.room = asyncio.create_task(public.serve(
            PUBLIC_FIXTURE, PUBLIC_FIXTURE, self.port, target, self.seats, ready.set_result,
            managed=True, unlimited=True, invite_identity=self.original, password=PASSWORD,
            edge_identity=engine_id))
        done, _ = await asyncio.wait([ready, self.service, self.room], return_when=asyncio.FIRST_COMPLETED)
        for job in (self.room, self.service):
            if job in done:
                job.result()
                self.fail('Service exited before publishing the room')
        self.assertEqual(ready.result(), self.port)
        self.assertIsNotNone(self.gateway.current)
        self.assertEqual(self.gateway.current.writer.get_extra_info('peername'), (PUBLIC_FIXTURE, self.port))
        self.code = (self.seats / 'code').read_bytes()
        with zipfile.ZipFile(self.seats / 'seat-1.zip') as archive:
            spec = archive.read('public.txt').splitlines()
        self.assertEqual(spec[0], b'TABMP-PUBLIC-2')
        self.direct_key = base64.b64decode(spec[4], validate=True)
        self.game_key = base64.b64decode(spec[9], validate=True)

    async def cleanup(self):
        if hasattr(self, 'room'):
            await edge._cancel([self.room])
        await edge._cancel([self.service])
        await asyncio.gather(*(edge._close(w) for w in self.writers), return_exceptions=True)

    async def dial(self, address=LOCAL, source=PLAYER, tls=None):
        reader, writer = await asyncio.open_connection(
            address, self.port, local_addr=(source, 0), ssl=tls, server_hostname='tabmp-room' if tls else None)
        self.writers.append(writer)
        return reader, writer

    async def entry(self, source=PLAYER, fragmented=False):
        reader, writer = await self.dial(source=source)
        if fragmented:
            writer.write(ENTRY[:1])
            await writer.drain()
            await asyncio.sleep(.02)
            writer.write(ENTRY[1:])
        else:
            writer.write(ENTRY)
        await writer.drain()
        self.assertEqual(await reader.readexactly(1), b'\xa5')
        await writer.start_tls(self.invite_tls, server_hostname='tabmp-room', ssl_handshake_timeout=5)
        return reader, writer

    async def request(self, operation=public.CHECK, owner=1, *, source=PLAYER, direct=False,
                      password=PASSWORD, expect=public.OK, hold=None):
        if direct:
            reader, writer = await self.dial(PUBLIC_FIXTURE, source, self.invite_tls)
        else:
            reader, writer = await self.entry(source)
        header = public.REQUEST.pack(operation, self.code, bytes([owner]) * 16, len(password))
        writer.write(public.INVITE + header + password)
        status, slot, size = public.REPLY.unpack(await reader.readexactly(public.REPLY.size))
        self.assertEqual(status, expect)
        if status == public.OK and operation == public.CLAIM:
            self.assertIn(slot, range(2, 7))
            package = self.seats / 'invited' / f'seat-{slot}.zip'
            self.assertEqual(size, package.stat().st_size)
            if hold is not None and slot == 2:
                started, resume = hold
                started.set()
                await resume.wait()
            self.assertTrue(await reader.readexactly(size) == package.read_bytes(), 'Changed guest download')
        else:
            self.assertEqual((slot, size), (0, 0))
        self.assertEqual(await reader.read(1), b'')
        await edge._close(writer)
        return slot

    async def game(self):
        reader, writer = await self.dial(tls=self.game_tls)
        writer.write(self.game_key + b'hello')
        self.assertEqual(await reader.readexactly(1), b'\xa5')
        upstream, sender = await self.arrivals.get()
        self.assertEqual(await upstream.readexactly(5), b'hello')
        return reader, sender

    async def test_parallel_claims_share_lobby_and_bypass_game_history(self):
        async with asyncio.timeout(25):
            await self.start(large=True)
            reader, sender = await self.game()
            owners = range(2, 7)
            # The ordinary game hello went upstream. No invitation, reply
            # or ZIP, including the one larger than MAX_QUEUE, is game data.
            with patch.object(edge.Encoder, 'encode', autospec=True, side_effect=edge.Encoder.encode) as encode:
                started, resume = asyncio.Event(), asyncio.Event()
                async with asyncio.TaskGroup() as jobs:
                    claims = [jobs.create_task(self.request(public.CLAIM, i, hold=(started, resume)))
                              for i in owners]
                    await started.wait()
                    # Pause one downloader while the first few game bytes
                    # (outside the dictionary) pass on the same paired link.
                    sender.write(b'frame')
                    self.assertEqual(await reader.readexactly(5), b'frame')
                    resume.set()
                self.assertEqual(sorted(job.result() for job in claims), list(owners))
                await self.request(direct=True, expect=public.FULL)
                await asyncio.gather(*(self.request(public.RELEASE, i) for i in owners))
                await self.request(direct=True)
                encode.assert_not_called()
            self.assertTrue(self.arrivals.empty())
            payload = os.urandom(18000)
            sender.write(payload)
            self.assertEqual(await reader.readexactly(len(payload)), payload)

    async def test_public_invite_survives_private_backhaul_reconnect(self):
        async with asyncio.timeout(20):
            await self.start()
            slot = await self.request(public.CLAIM)
            old = self.gateway.current
            old.writer.transport.abort()
            await until(lambda: self.gateway.current is not None and self.gateway.current is not old)
            self.assertEqual(self.gateway.current.writer.get_extra_info('peername')[0], LOCAL)
            # Same public address, same reservation, now over the private link.
            self.assertEqual(await self.request(public.CLAIM), slot)
            await self.request(public.RELEASE)
            self.assertTrue(self.arrivals.empty())

    async def test_slow_guest_returns_credit_only_after_tcp_buffer_drains(self):
        async with asyncio.timeout(20):
            await self.start(large=True)
            game, sender = await self.game()
            flush = edge.Channel.flush
            pending = []
            transport = None

            async def observe(channel, writer, delivered=None):
                nonlocal transport
                if delivered is None:
                    return await flush(channel, writer)
                writer.get_extra_info('socket').setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 8192)
                transport = writer.transport

                def receipt():
                    pending.append(transport.get_write_buffer_size())
                    delivered()

                await flush(channel, writer, receipt)

            with patch.object(edge.Channel, 'flush', observe):
                reader, writer = await self.entry()
                writer.get_extra_info('socket').setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 32768)
                header = public.REQUEST.pack(public.CLAIM, self.code, bytes([1]) * 16, len(PASSWORD))
                writer.write(public.INVITE + header + PASSWORD)
                status, slot, size = public.REPLY.unpack(await reader.readexactly(public.REPLY.size))
                self.assertEqual((status, slot), (public.OK, 2))
                # Leave this guest's response unread until the gateway has a
                # pending write. The independent game channel must still run.
                await until(lambda: transport.get_write_buffer_size() > 0)
                sender.write(b'frame')
                self.assertEqual(await game.readexactly(5), b'frame')
                package = (self.seats / 'invited' / 'seat-2.zip').read_bytes()
                self.assertTrue(await reader.readexactly(size) == package)
                await edge._close(writer)
            self.assertTrue(pending and max(pending) == 0)

    async def test_forwarded_client_address_counts_against_same_lobby(self):
        async with asyncio.timeout(20):
            await self.start()
            for _ in range(6):
                await self.request(password=b'wrong', expect=public.DENIED)
            await self.request(expect=public.THROTTLED)
            await self.request(direct=True, expect=public.THROTTLED)
            await self.request(source=OTHER)
            self.assertTrue(self.arrivals.empty())

    async def test_stalled_player_close_releases_both_listeners_before_repair(self):
        async with asyncio.timeout(20):
            await self.start()
            old = self.gateway.current
            closing = asyncio.Event()
            server_stream = edge._server_stream

            async def stall_close():
                closing.set()
                await asyncio.Future()  # No reply to the TLS shutdown.

            async def slow_player(*args):
                reader, writer = await server_stream(*args)
                writer.wait_closed = stall_close
                return reader, writer

            with patch.object(edge, '_server_stream', slow_player):
                await self.game()
            await self.game()
            players = [ch.task for ch in old.channels.values()]
            self.assertEqual(len(players), 2)
            old.writer.transport.abort()
            await closing.wait()
            # A fresh dial must get a refusal, not a handshake from the
            # retiring room followed by EOF while waiting for ACCEPT.
            for ip in (LOCAL, PRIVATE):
                with self.assertRaises(ConnectionRefusedError):
                    await self.dial(ip)
            async with asyncio.timeout(.5):
                await until(lambda: self.gateway.current is not old)
            self.assertFalse(old.channels)
            self.assertTrue(all(task.done() for task in players))
            await until(lambda: self.gateway.current is not None)
            await self.game()

    async def rejected(self, reader):
        try:
            self.assertEqual(await asyncio.wait_for(reader.read(1), 6), b'')
        except ConnectionError:
            pass  # The listener may reset a non-TLS preamble.

    async def test_fragmented_public_entry_is_invitation_only(self):
        async with asyncio.timeout(20):
            await self.start()
            reader, writer = await self.dial()
            writer.write(ENTRY[:-2] + b'2\n')
            await self.rejected(reader)
            reader, writer = await self.dial(PRIVATE)
            writer.write(ENTRY)
            await self.rejected(reader)
            reader, writer = await self.entry(fragmented=True)
            writer.write(self.direct_key + b'hello')
            await self.rejected(reader)
            self.assertTrue(self.arrivals.empty())
            await self.request()

    async def test_missing_flag_preserves_game_and_original_invites(self):
        async with asyncio.timeout(20):
            await self.start(enabled=False)
            reader, writer = await self.dial()
            writer.write(ENTRY)
            await self.rejected(reader)
            await self.request(direct=True)
            game, sender = await self.game()
            sender.write(b'original')
            self.assertEqual(await game.readexactly(8), b'original')

    async def test_cancel_during_invitation_releases_both_ingresses(self):
        async with asyncio.timeout(20):
            await self.start()
            pending, client = await self.entry()
            client.write(public.INVITE + b'\x01')
            await client.drain()
            game, _ = await self.game()
            self.room.cancel()
            with self.assertRaises(asyncio.CancelledError):
                await self.room
            await until(lambda: self.gateway.current is None)
            await self.rejected(pending)
            await self.rejected(game)
            self.assertFalse((self.seats / 'code').exists())
            self.assertFalse((self.seats / 'invited').exists())
            for ip in (LOCAL, PRIVATE, PUBLIC_FIXTURE):
                with self.assertRaises(OSError):
                    await self.dial(ip)
            self.assertFalse(self.service.done())


if __name__ == '__main__':
    unittest.main()
