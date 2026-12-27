"""Exercise both ends of a distribution link with in-memory game sockets."""

import asyncio
from pathlib import Path
import random
import socket
import struct
from tempfile import TemporaryDirectory
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, call, patch

import edge_link as edge


TOKEN = bytes(range(32))
TARGET = 31979


class SenderTests(unittest.TestCase):
    def test_smaller_history_without_explicit_alpn(self):
        writer = Mock()
        tls = writer.get_extra_info.return_value
        for target in (TARGET, None):
            for protocol in (None, 'other', edge.HISTORY_ALPN):
                tls.selected_alpn_protocol.return_value = protocol
                with patch.object(edge.ssl, 'HAS_ALPN', False):
                    link = edge.Link(None, writer, target=target)
                self.assertEqual(link.codec._cache_bytes, 1024 * 1024)
                if protocol != edge.HISTORY_ALPN:
                    link = edge.Link(None, writer, target=target)
                    self.assertEqual(link.codec._cache_bytes, 1024 * 1024)

    def test_optional_local_preference(self):
        with TemporaryDirectory() as tmp, patch.object(edge, 'note') as report:
            d = Path(tmp)
            self.assertFalse(edge._prefer_bbr(d))
            mode = d / 'tcp-congestion'
            mode.write_bytes(b'system\n')
            mode.chmod(0o600)
            self.assertFalse(edge._prefer_bbr(d))
            mode.write_bytes(b'bbr\n')
            self.assertTrue(edge._prefer_bbr(d))
            report.assert_not_called()
            mode.write_bytes(b'bbr\nextra')
            self.assertFalse(edge._prefer_bbr(d))
            mode.write_bytes(b'bbr')
            mode.chmod(0o644)
            self.assertFalse(edge._prefer_bbr(d))
            self.assertEqual(report.call_count, 2)

    def test_optional_socket_setting_and_fallback(self):
        writer = Mock()
        sock = writer.get_extra_info.return_value
        with patch.object(socket, 'TCP_CONGESTION', 13, create=True), patch.object(edge, 'note') as report:
            edge.Downstream(writer, 'first', False)
            sock.setsockopt.assert_not_called()
            edge.Downstream(writer, 'first', True)
            sock.setsockopt.assert_called_once_with(socket.IPPROTO_TCP, 13, b'bbr')
            sock.setsockopt.side_effect = PermissionError('internal details')
            edge.Downstream(writer, 'last', True)
            self.assertEqual(report.call_args_list, [
                call('first BBR enabled'), call('last BBR unavailable, keeping system default')])
            sock.close.assert_not_called()

    def test_counter_deltas_and_queue_recovery(self):
        def sample(total, queued):
            payload = bytearray(148)
            struct.pack_into('=I', payload, 100, total)
            struct.pack_into('=I', payload, 144, queued)
            return bytes(payload)
        writer = Mock()
        writer.get_extra_info.return_value.getsockopt.side_effect = [
            sample(0, 12), sample(3, 65536), sample(3, 1), sample(3, 0),
            sample(4, 12)[:104], bytes(82), OSError('closed')]
        monitor = edge.Downstream(writer, 'sender', False)
        with patch.object(edge.sys, 'platform', 'linux'), patch.object(
                socket, 'TCP_INFO', 11, create=True), patch.object(edge, 'note') as report:
            for _ in range(7):
                monitor.sample()
            self.assertEqual([c.args[0].split(' peakUnsent=')[0] for c in report.call_args_list], [
                'sender retrans=3 total=3 unsent=65536',
                'sender retrans=0 total=3 unsent=1',
                'sender retrans=1 total=4 unsent=0'])
            self.assertIn('sentBytes=-1 kbps=-1', report.call_args.args[0])

    def test_short_spikes_are_aggregated_until_pulse_and_timer_is_cancelled(self):
        writer = Mock()
        info = bytearray(208)
        sock = writer.get_extra_info.return_value
        sock.getsockopt.return_value = info
        tick = 0
        clock = SimpleNamespace(monotonic_ns=lambda: tick * 1_000_000, time_ns=lambda: 999_000_000)
        loop = Mock()
        struct.pack_into('=Q', info, 200, 9000)
        with patch.object(edge.sys, 'platform', 'linux'), patch.object(socket, 'TCP_INFO', 11, create=True), \
                patch.object(edge, 'time', clock), patch.object(edge, 'note') as report, \
                patch.object(asyncio, 'get_running_loop', return_value=loop):
            monitor = edge.Downstream(writer, 'sender', False)
            monitor.start()
            for tick in range(200, 4000, 200):
                struct.pack_into('=I', info, 100, 0 if tick < 600 else 2)
                struct.pack_into('=I', info, 144, 23000 if tick == 600 else 0)
                struct.pack_into('=I', info, 68, 187000 if tick == 1000 else 24000)
                seconds, callback = loop.call_later.call_args.args
                self.assertEqual(seconds, .2)
                callback()
            report.assert_not_called()
            tick = 4000
            struct.pack_into('=Q', info, 200, 509000)
            monitor.sample()
            report.assert_called_once_with('sender retrans=2 total=2 unsent=0 peakUnsent=23000 '
                'peakSrttUs=187000 sentBytes=500000 kbps=1000 intervalMs=4000 maxSampleGapMs=200 utcMs=999')
            tick = 4200
            monitor.sample()
            self.assertEqual(report.call_count, 2)
            self.assertIn('retrans=0 total=2 unsent=0 peakUnsent=0 peakSrttUs=24000 sentBytes=0',
                          report.call_args.args[0])
            # Losing the socket at shutdown cannot erase the last peak.
            tick = 4400
            struct.pack_into('=I', info, 144, 16384)
            callback()
            sock.getsockopt.side_effect = OSError('socket gone')
            monitor.close()
            self.assertEqual(report.call_count, 3)
            self.assertIn('peakUnsent=16384', report.call_args.args[0])
            loop.call_later.return_value.cancel.assert_called_once_with()
            self.assertIsNone(monitor.timer)

    def test_baseline_and_event_loop_gaps(self):
        tick = 0
        clock = SimpleNamespace(monotonic_ns=lambda: tick * 1_000_000, time_ns=lambda: 0)
        writer = Mock()
        info = bytearray(208)
        writer.get_extra_info.return_value.getsockopt.return_value = info
        with patch.object(edge.sys, 'platform', 'linux'), patch.object(socket, 'TCP_INFO', 11, create=True), \
                patch.object(edge, 'time', clock), patch.object(edge, 'note') as report:
            monitor = edge.Downstream(writer, 'sender', False)
            for tick in range(0, 120001, 200):
                struct.pack_into('=Q', info, 200, min(tick, 60000) * 100)
                if tick and tick % 4000 == 0:
                    monitor.sample()
                else:
                    monitor._capture()
            self.assertEqual(report.call_count, 1)
            self.assertIn('sentBytes=400000 kbps=800 intervalMs=4000', report.call_args.args[0])
            tick += 650
            monitor.sample()
            self.assertIn('maxSampleGapMs=650', report.call_args.args[0])
            tick += 200
            monitor.sample()
            tick += 200
            monitor.sample()
            self.assertEqual(report.call_count, 3)


def record(kind, key=0, payload=b''):
    return edge.HEADER.pack(kind, key, len(payload)) + payload


async def until(predicate):
    async def check():
        while not predicate():
            await asyncio.sleep(0)

    await asyncio.wait_for(check(), 2)


class Writer:
    """An ordered stream with independent write failure and backpressure."""

    def __init__(self):
        self.receiver = asyncio.StreamReader()
        self.writes = []
        self.writable = asyncio.Event()
        self.writable.set()
        self.closed = self.abort_called = self.broken = False
        self.transport = self
        self.nodelay = False

    def get_extra_info(self, name):
        if name == 'socket':
            return self

    def setsockopt(self, level, key, value):
        self.nodelay = (level, key, value) == (socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)

    def write(self, data):
        if self.broken or self.closed:
            raise BrokenPipeError
        self.writes.append(data)
        self.receiver.feed_data(data)

    async def drain(self):
        await self.writable.wait()

    def close(self):
        self.closed = True
        self.receiver.feed_eof()

    async def wait_closed(self):
        pass

    def abort(self):
        self.abort_called = True
        self.close()

    async def take(self, size):
        return await asyncio.wait_for(self.receiver.readexactly(size), 2)

    def records(self):
        for block in self.writes:
            kind, key, size = edge.HEADER.unpack_from(block)
            payload = block[edge.HEADER.size:]
            if len(payload) != size:
                raise AssertionError('Incorrect record length')
            yield kind, key, payload


class LinkTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.jobs = []
        self.backends = asyncio.Queue()
        self.connecting = asyncio.Event()
        self.allow_connect = asyncio.Event()
        self.allow_connect.set()
        self.refuse = False
        self.rng = random.Random(354)

    async def pair(self):
        # No bind, TLS, Docker or external network is involved in these tests.
        opener = patch.object(edge.asyncio, 'open_connection', self.open_bridge)
        opener.start()
        self.addCleanup(opener.stop)
        notes = patch.object(edge, 'note')
        notes.start()
        self.addCleanup(notes.stop)
        up, down = Writer(), Writer()
        self.engine = edge.Link(up.receiver, down, target=TARGET)
        self.gateway = edge.Link(down.receiver, up)
        self.assertTrue(up.nodelay and down.nodelay)
        self.engine_task = self.start(self.engine.run())
        self.gateway_task = self.start(self.gateway.run())
        self.addAsyncCleanup(self.retire)

    async def open_bridge(self, address, port, family):
        self.assertEqual((address, port, family), ('127.0.0.1', TARGET, socket.AF_INET))
        self.connecting.set()
        await self.allow_connect.wait()
        if self.refuse:
            raise ConnectionRefusedError
        endpoint = (asyncio.StreamReader(), Writer())
        self.backends.put_nowait(endpoint)
        return endpoint

    def start(self, coro):
        job = asyncio.create_task(coro)
        self.jobs.append(job)
        return job

    async def retire(self):
        self.engine.stopping = self.gateway.stopping = True
        await asyncio.wait_for(edge._cancel(self.jobs), 3)
        self.assertFalse(self.engine.channels or self.gateway.channels)

    def client(self, preface=TOKEN):
        reader, writer = asyncio.StreamReader(), Writer()
        reader.feed_data(preface)
        job = self.start(self.gateway.accept_player(reader, writer, TOKEN))
        return SimpleNamespace(reader=reader, writer=writer, task=job)

    async def admitted(self, player):
        previous = self.gateway.connections
        self.assertEqual(await player.writer.take(1), edge.ACCEPT)
        await until(lambda: self.gateway.connections > previous)
        player.key = self.gateway.highest
        player.source, player.sink = self.backends.get_nowait()
        self.assertTrue(player.sink.nodelay)
        return player

    async def exchange(self, player):
        order = self.rng.randbytes(327)
        frame = self.rng.randbytes(13370)
        player.reader.feed_data(order)
        self.assertEqual(await player.sink.take(len(order)), order)
        player.source.feed_data(frame)
        self.assertEqual(await player.writer.take(len(frame)), frame)
        self.assertFalse(self.gateway_task.done() or self.engine_task.done())

    async def test_preface_coalesced_with_input_waits_for_bridge_ready(self):
        await self.pair()
        bad = self.client(bytes(32))
        await asyncio.wait_for(bad.task, 2)
        self.assertEqual(self.gateway.highest, 0)
        self.assertFalse(self.gateway.writer.writes or bad.writer.writes)
        self.allow_connect.clear()
        player = self.client(TOKEN + b'first input')
        await asyncio.wait_for(self.connecting.wait(), 2)
        self.assertEqual(self.gateway.writer.writes, [record(edge.OPEN, 1)])
        self.assertFalse(self.engine.writer.writes or player.writer.writes)
        self.allow_connect.set()
        await self.admitted(player)
        self.assertEqual(await player.sink.take(11), b'first input')
        self.assertEqual(self.engine.writer.writes, [record(edge.READY, 1)])
        self.assertEqual(self.gateway.writer.writes[-1], record(edge.INPUT, 1, b'first input'))
        self.assertEqual(self.engine.raw, 0)

    async def test_six_seats_split_prefix_shared_game_and_private_input(self):
        await self.pair()
        players = [await self.admitted(self.client()) for _ in range(6)]
        frame = self.rng.randbytes(12000)
        inputs = self.rng.randbytes(1400)

        async def exchange_segments(player):
            first = self.rng.randbytes(200 + player.key)
            player.source.feed_data(first)
            self.assertEqual(await player.writer.take(len(first)), first)
            # Even inside a shared record, preserve each seat's unique bytes.
            rest = self.rng.randbytes(1024 - len(first)) + bytes([player.key]) + frame
            player.source.feed_data(rest)
            self.assertEqual(await player.writer.take(len(rest)), rest)
            small = self.rng.randbytes(127)
            player.source.feed_data(small)
            self.assertEqual(await player.writer.take(len(small)), small)
            player.reader.feed_data(inputs)
            self.assertEqual(await player.sink.take(len(inputs)), inputs)

        await asyncio.gather(*(exchange_segments(player) for player in players))
        down = list(self.engine.writer.records())
        for player in players:
            received = [(kind, len(data)) for kind, key, data in down if key == player.key]
            self.assertEqual(received[:3], [(edge.READY, 0), (edge.RAW, 200 + player.key),
                                           (edge.RAW, 824 - player.key)])
            self.assertEqual(received[3][0], edge.SHARED)
            self.assertEqual(received[4:], [(edge.RAW, 127)])
        self.assertEqual(sum(k == edge.INPUT and data == inputs
                             for k, _, data in self.gateway.writer.records()), 6)
        self.assertEqual(self.engine.raw, 6 * (1024 + 1 + len(frame) + 127))
        self.assertEqual(self.engine.encoded, sum(edge.HEADER.size + len(data)
                         for k, _, data in down if k in (edge.RAW, edge.SHARED)))
        self.assertLess(self.engine.encoded * 3, self.engine.raw)
        self.assertEqual(self.gateway.raw, 0)

    async def test_both_eofs_drain_prior_bytes_only_for_their_seat(self):
        await self.pair()
        a, b, survivor = [await self.admitted(self.client()) for _ in range(3)]
        payload = self.rng.randbytes(edge.MAX_RAW * 2 + 123)
        a.source.feed_data(payload)
        a.source.feed_eof()
        b.reader.feed_data(payload)
        b.reader.feed_eof()
        self.assertEqual(await a.writer.take(len(payload)), payload)
        self.assertEqual(await b.sink.take(len(payload)), payload)
        await until(lambda: a.sink.closed and b.sink.closed and a.task.done() and b.task.done())
        self.assertEqual(set(self.gateway.channels), {survivor.key})
        self.assertEqual(set(self.engine.channels), {survivor.key})
        await self.exchange(survivor)
        replacement = await self.admitted(self.client())
        self.assertEqual(replacement.key, 4)
        await self.exchange(replacement)

    async def test_refused_bridge_and_failed_seat_writer_are_isolated(self):
        await self.pair()
        healthy = await self.admitted(self.client())
        self.refuse = True
        denied = self.client()
        await asyncio.wait_for(denied.task, 2)
        self.assertFalse(denied.writer.writes)
        self.refuse = False
        await self.exchange(healthy)
        broken = await self.admitted(self.client())
        broken.writer.broken = True
        broken.source.feed_data(self.rng.randbytes(8192))
        await until(lambda: broken.task.done() and broken.sink.closed)
        self.assertEqual(set(self.engine.channels), {healthy.key})
        await self.exchange(healthy)

    async def test_slow_seat_queue_full_does_not_block_link_or_lose_history(self):
        await self.pair()
        slow, fast = [await self.admitted(self.client()) for _ in range(2)]
        # Allow the ready marker but indefinitely delay subsequent TLS drains.
        slow.writer.writable.clear()
        slow.source.feed_data(bytes(1024))
        fast.source.feed_data(bytes(1024))
        for seat in (slow, fast):
            self.assertEqual(await seat.writer.take(1024), bytes(1024))
        with patch.object(edge, 'MAX_QUEUE', 4096):
            frame = self.rng.randbytes(4096)
            slow.source.feed_data(frame)
            await until(lambda: self.gateway.channels[slow.key].queued == 4096)
            fast.source.feed_data(frame)
            self.assertEqual(await fast.writer.take(len(frame)), frame)
            slow.source.feed_data(b'x')
            await until(lambda: slow.task.done() and slow.sink.closed)
        self.assertTrue(slow.task.cancelled())
        self.assertEqual(set(self.gateway.channels), {fast.key})
        await self.exchange(fast)

    async def test_one_read_of_replay_references_can_exceed_player_queue(self):
        await self.pair()
        player = await self.admitted(self.client())
        # A single TLS read may contain more than 2 MiB of *decoded*
        # history. An immediately writable player must not be evicted.
        frame = self.rng.randbytes(edge.MAX_RAW)
        code = self.engine.codec
        self.gateway.reader.feed_data(record(edge.SHARED, player.key, code.encode(frame)))
        self.assertEqual(await player.writer.take(len(frame)), frame)
        count = edge.MAX_QUEUE // len(frame) + 2
        batch = b''.join(record(edge.SHARED, player.key, code.encode(frame)) for _ in range(count))
        self.assertLess(len(batch), 4096)
        self.gateway.reader.feed_data(batch)
        self.assertEqual(await player.writer.take(len(frame) * count), frame * count)
        await self.exchange(player)

    async def test_one_read_of_receipts_can_exceed_engine_record_limit(self):
        await self.pair()
        player = await self.admitted(self.client())
        # A single TLS read can contain more than 384 short ACK records.
        # The loopback writer is writable throughout, including the last ACK.
        receipts = [struct.pack('<BQQ', 2, i, i + 1) for i in range(512)]
        batch = b''.join(record(edge.INPUT, player.key, data) for data in receipts)
        self.assertLess(len(batch), 16384)
        self.engine.reader.feed_data(batch + record(edge.CLOSE, player.key))
        await until(lambda: player.sink.closed)
        self.assertEqual(player.sink.writes, receipts)

    async def test_raw_replies_yield_to_a_writable_player(self):
        await self.pair()
        player = await self.admitted(self.client())
        blocks = [bytes([i]) * 100 for i in range(120)]
        batch = b''.join(record(edge.RAW, player.key, data) for data in blocks)
        with patch.object(edge, 'MAX_QUEUE', 8192):
            self.gateway.reader.feed_data(batch)
            self.assertEqual(await player.writer.take(12000), b''.join(blocks))
        await self.exchange(player)

    async def test_blocked_engine_writer_logs_only_counts_and_retires_one_seat(self):
        await self.pair()
        slow, healthy = [await self.admitted(self.client()) for _ in range(2)]
        slow.sink.writable.clear()
        self.engine.reader.feed_data(record(edge.INPUT, slow.key, b'first'))
        await until(lambda: slow.sink.writes)
        with patch.object(edge, 'MAX_QUEUE', 32), patch.object(edge, 'note') as report:
            self.engine.reader.feed_data(record(edge.INPUT, slow.key, b'private' * 3) * 2)
            await until(lambda: slow.sink.closed)
            report.assert_called_once_with(
                f'edge-to-engine channel={slow.key} queue-drop=bytes queued=21 blocks=1 '
                'next=21 byteLimit=32 blockLimit=384 merged=0')
        await self.exchange(healthy)

    async def test_inflight_records_after_close_still_seed_other_seats(self):
        await self.pair()
        left, kept = [await self.admitted(self.client()) for _ in range(2)]
        left.reader.feed_eof()
        await until(lambda: left.sink.closed and left.task.done())
        # Simulate data already in transit for a channel which has disappeared.
        frame = self.rng.randbytes(10000)
        original = self.engine.codec.encode(frame)
        reference = self.engine.codec.encode(frame)
        self.assertLess(len(reference), 64)
        wire = (record(edge.PULSE) + record(edge.SHARED, left.key, original) +
                record(edge.CLOSE, left.key) + record(edge.SHARED, kept.key, reference))
        # Split a header and a body, then coalesce the tail with more records.
        for chunk in (wire[:2], wire[2:4093], wire[4093:]):
            self.gateway.reader.feed_data(chunk)
            await asyncio.sleep(0)
        self.assertEqual(await kept.writer.take(len(frame)), frame)
        self.assertEqual(left.writer.writes, [edge.ACCEPT])
        await self.exchange(kept)

    async def test_capacity_refuses_new_channel_and_does_not_reuse_number(self):
        await self.pair()
        with patch.object(edge, 'MAX_STREAMS', 1):
            first = await self.admitted(self.client())
            extra = self.client()
            await asyncio.wait_for(extra.task, 2)
            self.assertFalse(extra.writer.writes)
            self.assertEqual(self.gateway.highest, 1)
            await self.exchange(first)
            first.reader.feed_eof()
            await until(lambda: first.sink.closed and first.task.done())
            second = await self.admitted(self.client())
            self.assertEqual(second.key, 2)
        self.gateway.highest = 0xffffffff
        final = self.client()
        await asyncio.wait_for(final.task, 2)
        self.assertFalse(final.writer.writes)
        await self.exchange(second)

    async def test_coalesced_check_closes_and_claim_opens(self):
        # Two checks retired. The other three CLOSEs arrive in the same
        # read as five claims, before their channel tasks can unwind.
        reader = asyncio.StreamReader()
        link = edge.Link(reader, Writer(), target=TARGET, entry=Mock())
        link.highest = 5
        for key in range(3, 6):
            link.channels[key] = edge.Channel('127.0.0.1')
            link.channels[key].opened = True
        closes = b''.join(record(edge.CLOSE, key) for key in range(3, 6))
        # One extra request still fits, but the seventh must be refused.
        opens = b''.join(record(edge.OPEN, key, socket.inet_aton('127.0.0.1')) for key in range(6, 13))
        reader.feed_data(closes + opens)
        reader.feed_eof()
        with patch.object(link, 'run_channel', return_value=None) as start:
            with self.assertRaises(asyncio.IncompleteReadError):
                await link.receive()
            await asyncio.gather(*(ch.task for ch in link.channels.values() if ch.task))
        self.assertEqual([c.args[0] for c in start.call_args_list], list(range(6, 12)))
        self.assertEqual(link.writer.writes, [record(edge.CLOSE, 12)])

    async def test_gateway_reuses_closed_checks_without_raising_entry_limit(self):
        link = edge.Link(asyncio.StreamReader(), Writer())
        player = Mock()
        player.get_extra_info.return_value = ('127.0.0.1', 1234)
        with patch.object(link, 'run_channel', return_value=None):
            for _ in range(5):
                await link.accept_entry(None, player)
            for ch in link.channels.values():
                ch.offer(b'')  # Final data can still be draining.
            for _ in range(7):
                await link.accept_entry(None, player)
        self.assertEqual(link.highest, 11)

    async def test_only_entry_downloads_drain_the_tail_before_returning_credit(self):
        for download in (False, True):
            with self.subTest(download=download):
                channel = edge.Channel('127.0.0.1')
                channel.offer(b'tail')
                channel.offer(b'')  # Backhaul CLOSE in the same read.
                writer = Writer()
                writer.set_write_buffer_limits = Mock()
                writer.writable.clear()
                credit = Mock()
                with patch.object(edge, '_bounded', wraps=edge._bounded) as wait:
                    task = asyncio.create_task(channel.flush(writer, credit if download else None))
                    try:
                        await until(lambda: writer.writes)
                        credit.assert_not_called()
                        self.assertFalse(task.done())
                        self.assertEqual(wait.await_args.args[1], 15 if download else 8)
                        if download:
                            writer.set_write_buffer_limits.assert_called_once_with(high=0, low=0)
                        else:
                            writer.set_write_buffer_limits.assert_not_called()
                    finally:
                        writer.writable.set()
                        await asyncio.wait_for(task, 1)
                self.assertEqual(credit.call_count, int(download))

    async def test_cancel_stalled_entry_does_not_grant_credit(self):
        for legacy in (False, True):
            api = SimpleNamespace(**vars(asyncio))
            if legacy and hasattr(api, 'timeout'):
                del api.timeout
            with self.subTest(legacy=legacy), patch.object(edge, 'asyncio', api):
                channel = edge.Channel('127.0.0.1')
                channel.offer(b'pending')
                writer = Writer()
                writer.set_write_buffer_limits = Mock()
                writer.writable.clear()
                credit = Mock()
                task = asyncio.create_task(channel.flush(writer, credit))
                await until(lambda: writer.writes)
                task.cancel()
                await self.assert_prompt_stop(task)
                credit.assert_not_called()

    async def test_downlink_failure_aborts_before_another_reference(self):
        writer = Writer()
        engine = edge.Link(asyncio.StreamReader(), writer, target=TARGET)
        reader = asyncio.StreamReader()
        reader.feed_data(bytes(1024 + 10000))
        reader.feed_eof()
        write = writer.write

        def broken_on_shared(data):
            if data[0] == edge.SHARED:
                raise BrokenPipeError
            write(data)

        writer.write = broken_on_shared
        with self.assertRaises(BrokenPipeError):
            await engine.forward(1, reader)
        self.assertTrue(writer.abort_called)
        self.assertEqual(writer.writes, [record(edge.RAW, 1, bytes(1024))])

    async def test_link_failure_cleans_all_channels_and_stops_writes(self):
        await self.pair()
        a, b = [await self.admitted(self.client()) for _ in range(2)]
        # A malformed shared reference invalidates this link's whole dictionary.
        self.gateway.reader.feed_data(record(edge.SHARED, a.key, b'bad'))
        with self.assertRaises(ValueError):
            await asyncio.wait_for(self.gateway_task, 2)
        self.assertTrue(self.gateway.stopping)
        self.assertEqual(self.gateway.channels, {})
        self.assertTrue(a.task.done() and b.task.done())
        with self.assertRaises(ConnectionError):
            self.gateway.send(edge.PULSE)
        self.engine.reader.feed_eof()
        with self.assertRaises(asyncio.IncompleteReadError):
            await asyncio.wait_for(self.engine_task, 2)
        self.assertEqual(self.engine.channels, {})
        self.assertTrue(a.sink.closed and b.sink.closed)

    async def assert_prompt_stop(self, task):
        # Do not use wait_for here. Its timeout would cancel the task a
        # second time and hide a lost cancellation on Python 3.9–3.11.
        _, pending = await asyncio.wait([task], timeout=2)
        if pending:
            task.cancel()
        await asyncio.gather(task, return_exceptions=True)
        self.assertFalse(pending, 'Shutdown is waiting for another network event')
        self.assertTrue(task.cancelled())

    async def test_link_cancel_as_last_pulse_arrives(self):
        class LastPulse:
            sent = False

            async def readexactly(self, size):
                if not self.sent:
                    self.sent = True
                    running.cancel()
                    return record(edge.PULSE)
                await asyncio.Event().wait()

        link = edge.Link(LastPulse(), Writer())
        running = asyncio.create_task(link.run())
        await self.assert_prompt_stop(running)
        self.assertTrue(link.stopping)

    async def test_second_cancellation_aborts_a_closing_player(self):
        active, closing = asyncio.Event(), asyncio.Event()
        writer = Writer()

        async def play(*_):
            active.set()
            await asyncio.Future()

        async def slow_close():
            closing.set()
            await asyncio.Future()

        writer.wait_closed = slow_close
        listener = SimpleNamespace(entry=None, context=None, peer=None, handler=play)
        with patch.object(edge, '_server_stream', return_value=(asyncio.StreamReader(), writer)):
            player = asyncio.create_task(edge.Listener.serve(listener, None))
            await until(active.is_set)
            player.cancel()  # The room lost its backhaul.
            await until(closing.is_set)
            player.cancel()  # The service also stopped during TLS shutdown.
            await self.assert_prompt_stop(player)
        self.assertTrue(writer.closed and writer.abort_called)

    async def test_seat_cancel_as_last_write_drains(self):
        class LastWrite(Writer):
            async def drain(self):
                if self.writes[-1] == b'world':
                    channel.task.cancel()

        link = edge.Link(asyncio.StreamReader(), Writer())
        channel = link.channels[1] = edge.Channel()
        channel.offer(edge.ACCEPT)
        channel.offer(b'world')
        writer = LastWrite()
        channel.task = asyncio.create_task(
            link.run_channel(1, channel, asyncio.StreamReader(), writer))
        await self.assert_prompt_stop(channel.task)
        self.assertEqual(writer.writes, [edge.ACCEPT, b'world'])
        self.assertEqual(link.channels, {})
        self.assertEqual(link.writer.writes, [record(edge.OPEN, 1), record(edge.CLOSE, 1)])

    async def test_reverse_listener_ignores_unrelated_peers(self):
        profile = edge.Profile('127.0.0.2', '127.0.0.3', '127.0.0.4', TARGET, TARGET + 1)
        node = edge.Engine(SimpleNamespace(profile=profile, context=None), TARGET)
        bad, paired = Mock(), Mock()
        loop = asyncio.get_running_loop()
        accepted = [(bad, ('127.0.0.5', 3)), (paired, ('127.0.0.2', 4))]
        with patch.object(loop, 'sock_accept', side_effect=accepted), patch.object(
                asyncio, 'open_connection', side_effect=ConnectionResetError()) as connect:
            with self.assertRaises(ConnectionResetError):
                await node._accept(object())
        bad.close.assert_called_once()
        paired.close.assert_called_once()
        self.assertEqual(connect.call_count, 1)
        self.assertIs(connect.call_args.kwargs['sock'], paired)

    async def test_cancel_while_accepting_paired_callback(self):
        profile = edge.Profile('127.0.0.2', '127.0.0.3', '127.0.0.4', TARGET, TARGET + 1)
        node = edge.Engine(SimpleNamespace(profile=profile, context=None), TARGET)
        accepted = asyncio.Event()
        client = Mock()

        async def stalled(**_):
            accepted.set()
            await asyncio.Future()

        with patch.object(asyncio.get_running_loop(), 'sock_accept',
                          return_value=(client, (profile.public, 443))), patch.object(
                asyncio, 'open_connection', side_effect=stalled):
            task = asyncio.create_task(node._accept(object()))
            await asyncio.wait_for(accepted.wait(), 2)
            task.cancel()
            await self.assert_prompt_stop(task)
        client.close.assert_called_once()

    async def test_cancel_exactly_as_either_connection_opens(self):
        async def just_connected(*args, **kwargs):
            owner.cancel()
            return asyncio.StreamReader(), writer

        # Exercise the separate-task fallback even when running on 3.11+.
        # Keep the replacement local to this module and never open a socket.
        profile = edge.Profile('127.0.0.1', '127.0.0.1', '127.0.0.1', TARGET, TARGET + 1)
        identity = SimpleNamespace(profile=profile, context=None, check=lambda *_: None)
        modes = ('native', 'fallback') if hasattr(asyncio, 'timeout') else ('fallback',)
        for mode in modes:
            api = SimpleNamespace(**vars(asyncio))
            if mode == 'fallback' and hasattr(api, 'timeout'):
                del api.timeout
            api.open_connection = just_connected
            for endpoint in ('bridge', 'gateway'):
                with self.subTest(mode=mode, endpoint=endpoint), patch.object(edge, 'asyncio', api):
                    writer = Writer()
                    if endpoint == 'bridge':
                        link = edge.Link(asyncio.StreamReader(), Writer(), target=TARGET)
                        channel = link.channels[1] = edge.Channel()
                        owner = channel.task = asyncio.create_task(link.run_channel(1, channel))
                    else:
                        owner = asyncio.create_task(edge.Engine(identity, TARGET).connect())
                    await self.assert_prompt_stop(owner)
                    self.assertTrue(writer.closed)

    async def test_reject_out_of_sequence_wrong_direction_and_invalid_size(self):
        for engine, data in [
            (True, record(edge.OPEN, 2)),
            (True, record(edge.RAW, 1, b'x')),
            (False, record(edge.INPUT, 1, b'x')),
            (False, record(edge.PULSE, 1)),
            (False, record(edge.PULSE, 0, b'x')),
            (False, record(edge.READY, 2)),
            (False, record(edge.READY, 1) * 2),
            (False, record(edge.RAW, 1, b'data before ready')),
            (False, record(edge.CLOSE, 1, b'x')),
            (False, record(edge.RAW, 1, bytes(edge.MAX_RAW + 1))),
            (False, record(edge.SHARED, 1, bytes(edge.MAX_ENCODED + 1))),
        ]:
            with self.subTest(engine=engine, header=data[:edge.HEADER.size]):
                reader = asyncio.StreamReader()
                mux = edge.Link(reader, Writer(), target=TARGET if engine else None)
                if not (engine and data[0] == edge.OPEN):
                    mux.highest = 1
                    mux.channels[1] = edge.Channel()
                reader.feed_data(data)
                reader.feed_eof()
                with self.assertRaises(ValueError):
                    await mux.receive()

    async def test_channel_record_bound_and_terminal_sentinel(self):
        channel = edge.Channel()
        channel.offer(b'payload')
        channel.offer(b'')
        channel.offer(b'not delivered')
        writer = Writer()
        await asyncio.wait_for(channel.flush(writer), 2)
        self.assertEqual(writer.writes, [b'payload'])
        self.assertTrue(channel.closed and channel.queue.empty())
        self.assertEqual(channel.queued, 0)
        full = edge.Channel()
        full.task = asyncio.create_task(asyncio.Event().wait())
        for i in range(full.queue.maxsize):
            full.offer(b'a')
        self.assertFalse(full.closed)
        full.offer(b'x')
        with self.assertRaises(asyncio.CancelledError):
            await full.task
        self.assertTrue(full.closed)
        self.assertEqual(full.queued, full.queue.maxsize)
