"""Engine upload sharing and admission under load, without external sockets."""

import asyncio
import random
import socket
import unittest
from unittest.mock import Mock, call, patch

import edge_link as edge
from test_edge_link import TARGET, Writer, until


CONFIG = 'TABMP_EDGE_UPLINK_KBPS'


class Clock:
    def __init__(self):
        self.now = 100.
        self.waits = []

    def get_running_loop(self):
        return self

    def time(self):
        return self.now

    async def sleep(self, delay):
        self.waits.append(delay)
        self.now += delay


def reader(data):
    stream = asyncio.StreamReader()
    stream.feed_data(data)
    stream.feed_eof()
    return stream


class PriorityTests(unittest.IsolatedAsyncioTestCase):
    def link(self, value='5000', target=TARGET, writer=None):
        with patch.dict(edge.os.environ, {CONFIG: value}), patch.object(edge, 'note'):
            return edge.Link(None, writer or Writer(), target=target)

    def test_opt_in_engine_only_and_kernel_fallback(self):
        with patch.object(edge.sys, 'platform', 'linux'), patch.object(
                edge.socket, 'SO_MAX_PACING_RATE', 47, create=True):
            for bad in ('', '0', '3', '999', '1000001', '5000 Kbps', '5' * 4000, '５０００'):
                writer = Mock()
                self.assertIsNone(self.link(bad, writer=writer).uplink)
                writer.get_extra_info.return_value.setsockopt.assert_called_once_with(
                    socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            self.assertIsNone(self.link(target=None).uplink)
            writer = Mock()
            sock = writer.get_extra_info.return_value
            sock.setsockopt.side_effect = [PermissionError(), None]
            budget = self.link(writer=writer).uplink
            self.assertEqual(sock.setsockopt.call_args_list, [
                call(socket.SOL_SOCKET, 47, 585000),
                call(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)])
            self.assertEqual((budget.rate, budget.entry_rate), (550000, 125000))

    async def test_lobby_can_borrow_and_live_downloads_share_one_cap(self):
        pace = edge._Uplink(5000)
        clock = Clock()
        size = pace.entry_chunk + edge.HEADER.size
        with patch.object(edge, 'asyncio', clock):
            await pace.download(size)
            await pace.download(size)
            self.assertAlmostEqual(clock.waits[-1], size / pace.rate)
            # An ordinary frame can follow the download without waiting.
            before = clock.time()
            await pace.game()
            pace.sent(4800, True)
            self.assertLess(clock.time() - before, .0001)
            await pace.download(size)
            self.assertAlmostEqual(clock.time() - before, size / pace.entry_rate)
            start = clock.time()
            for _ in range(10):
                await pace.download(size)
            self.assertAlmostEqual(clock.time() - start, 10 * size / pace.entry_rate)
            clock.now += .6
            resumed = clock.time()
            await pace.download(size)
            self.assertEqual(clock.time(), resumed)
            await pace.download(size)
            self.assertAlmostEqual(clock.waits[-1], size / pace.rate)

    async def test_five_streams_charged_after_sharing_and_decoded_exactly(self):
        engine = self.link()
        rng = random.Random(18)
        common = rng.randbytes(85000)
        sources = {i: rng.randbytes(1024) + common for i in range(1, 6)}
        charges = []
        sent = engine.uplink.sent

        def meter(size, live):
            charges.append(size)
            sent(size, live)

        with patch.object(engine.uplink, 'sent', meter):
            await asyncio.wait_for(asyncio.gather(*(
                engine.forward(i, reader(data)) for i, data in sources.items())), 4)
        self.assertEqual(sum(charges), engine.encoded)
        self.assertEqual(engine.encoded, sum(map(len, engine.writer.writes)))
        self.assertLess(engine.encoded, engine.raw * .25)
        decoded = {i: bytearray() for i in sources}
        decoder = edge.Decoder()
        for kind, key, data in engine.writer.records():
            self.assertIn(kind, (edge.SHARED, edge.RAW))
            decoded[key].extend(decoder.decode(data) if kind == edge.SHARED else data)
        self.assertEqual(decoded, sources)

    async def test_download_wait_does_not_hold_up_game_or_receive_path(self):
        engine = self.link()
        pace = engine.uplink
        channel = edge.Channel('127.0.0.1')
        pace.sent(1000, True)
        pace._next_entry = asyncio.get_running_loop().time() + 1
        waiting = asyncio.create_task(engine.forward_entry(1, channel, reader(b'private')))
        try:
            await until(pace._downloads.locked)
            await asyncio.wait_for(engine.forward(2, reader(b'game')), .3)
            self.assertEqual(list(engine.writer.records()), [(edge.RAW, 2, b'game')])
        finally:
            waiting.cancel()
            await asyncio.gather(waiting, return_exceptions=True)
        self.assertFalse(pace._downloads.locked() or pace._lane.locked())
        # A new transfer works after cancellation, even before any
        # DELIVERED message on the retired channel.
        channel = edge.Channel('127.0.0.1')
        data = bytes(2 * pace.entry_chunk + 19)
        await asyncio.wait_for(engine.forward_entry(3, channel, reader(data)), 2)
        blocks = [b for kind, key, b in engine.writer.records() if key == 3 and kind == edge.RAW]
        self.assertEqual([len(b) for b in blocks], [pace.entry_chunk] * 2 + [19])
        self.assertEqual(b''.join(blocks), data)

    async def test_cancel_game_before_admission_never_advances_shared_history(self):
        engine = self.link()
        engine.uplink._ready = asyncio.get_running_loop().time() + 5
        job = asyncio.create_task(engine.forward(1, reader(bytes(10000))))
        await until(engine.uplink._lane.locked)
        job.cancel()
        with self.assertRaises(asyncio.CancelledError):
            await job
        self.assertFalse(engine.uplink._lane.locked())
        self.assertEqual((engine.encoded, engine.codec._sequence), (0, 0))
        engine.uplink._ready = 0
        await engine.forward(2, reader(bytes(6000)))
        (a, b) = list(engine.writer.records())
        self.assertEqual(a, (edge.RAW, 2, bytes(1024)))
        self.assertEqual(b[:2], (edge.SHARED, 2))
        self.assertEqual(edge.Decoder().decode(b[2]), bytes(4976))

    async def test_idle_credit_does_not_allow_an_unbounded_burst(self):
        pace = edge._Uplink(5000)
        clock = Clock()
        with patch.object(edge, 'asyncio', clock):
            for _ in range(2):
                clock.now += 3600
                start = clock.time()
                for _ in range(100):
                    await pace.game()
                    pace.sent(5500, True)
                self.assertAlmostEqual(clock.time() - start, .99 - pace.entry_chunk / pace.rate)
