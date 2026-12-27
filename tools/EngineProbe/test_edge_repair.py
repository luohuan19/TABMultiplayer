"""Exercise the two authenticated player streams after TLS, entirely in memory."""

import asyncio
import random
import struct
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import edge_link as edge
from test_edge_link import TOKEN, Writer, record, until


MAIN = b'TABMP-REPAIR-MAIN-1'.ljust(32, b'\0')
COPY = b'TABMP-REPAIR-COPY-1'.ljust(32, b'\0')
PREFIX = bytes([237]) * 1024


async def message(client):
    end, size = struct.unpack('<QI', await client.writer.take(12))
    return end, await client.writer.take(size) if size else b''


def acknowledge(client, cursor):
    client.reader.feed_data(struct.pack('<Q', cursor))


class WindowTests(unittest.TestCase):
    def test_private_prefix_split_boundaries_chunk_and_byte_limit(self):
        cache = edge.RepairWindow()
        cache.publish(PREFIX[:1013])
        self.assertFalse(cache.history)
        rng = random.Random(8113)
        source = PREFIX
        for i in range(80):
            block = rng.randbytes(rng.randrange(16000, edge.MAX_RAW + 1))
            cache.publish((PREFIX[1013:] if not i else b'') + block)
            source += block
            start = cache.history[0][0]
            self.assertGreaterEqual(start, len(PREFIX))
            self.assertLessEqual(cache.end - start, cache.LIMIT)
            self.assertEqual(cache.end, len(source))
            self.assertEqual(cache.suffix(start - 1), b'')
            for at in (start, start + 3, cache.end - 1, cache.end, cache.end + 1):
                self.assertEqual(cache.suffix(at), source[at:at + 96 * 1024])
        self.assertGreater(start, len(PREFIX))
        cache.close()
        self.assertFalse(cache.suffix(start))
        self.assertIsNone(cache.grant)

    def test_record_limit_for_tiny_blocks(self):
        cache = edge.RepairWindow()
        cache.publish(PREFIX)
        self.assertFalse(cache.history)
        for _ in range(2000):
            cache.publish(b'x')
        self.assertEqual(len(cache.history), cache.RECORDS)
        self.assertEqual(cache.suffix(cache.end - cache.RECORDS), b'x' * cache.RECORDS)
        self.assertFalse(cache.suffix(cache.end - cache.RECORDS - 1))


class GatewayTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        log = patch.object(edge, 'note')
        self.log = log.start()
        self.addCleanup(log.stop)
        self.server = asyncio.StreamReader()
        self.link = edge.Link(self.server, Writer())
        self.jobs = [asyncio.create_task(self.link.receive())]
        self.addAsyncCleanup(self.finish)

    async def finish(self):
        self.link.stopping = True
        await asyncio.wait_for(edge._cancel(self.jobs), 2)
        self.assertFalse(self.link.channels)

    def connect(self, data, token=TOKEN, broken=False):
        reader, writer = asyncio.StreamReader(), Writer()
        reader.feed_data(data)
        writer.broken = broken
        task = asyncio.create_task(self.link.accept_player(reader, writer, token))
        self.jobs.append(task)
        return SimpleNamespace(reader=reader, writer=writer, task=task)

    async def main(self, legacy=False, token=TOKEN):
        key = self.link.highest + 1
        client = self.connect(token if legacy else MAIN + token, token)
        await until(lambda: record(edge.OPEN, key) in self.link.writer.writes)
        self.assertFalse(client.writer.writes)
        self.server.feed_data(record(edge.READY, key))
        self.assertEqual(await client.writer.take(1), edge.ACCEPT)
        client.key = key
        client.grant = None if legacy else await client.writer.take(32)
        return client

    async def companion(self, client):
        copy = self.connect(COPY + TOKEN + client.grant)
        self.assertEqual(await copy.writer.take(1), edge.ACCEPT)
        return copy

    async def denied(self, data):
        client = self.connect(data)
        await asyncio.wait_for(client.task, 1)
        self.assertFalse(client.writer.writes)

    def publish(self, client, data):
        self.server.feed_data(record(edge.RAW, client.key, data))

    async def test_pair_once_token_and_grant_required_no_second_engine_seat(self):
        client = await self.main()
        await self.denied(COPY + bytes(32) + client.grant)
        await self.denied(COPY + TOKEN + bytes(32))
        await self.denied(MAIN + bytes(32))
        extra = await self.companion(client)
        await self.denied(COPY + TOKEN + client.grant)
        self.assertEqual(self.link.highest, 1)
        self.assertEqual(self.link.connections, 1)
        self.assertEqual(self.link.writer.writes, [record(edge.OPEN, 1)])
        self.assertFalse(extra.task.done() or client.task.done())

    async def test_continue_copies_only_until_primary_catches_up(self):
        owner = await self.main()
        spare = await self.companion(owner)
        self.publish(owner, PREFIX + b'one')
        self.assertEqual(await message(spare), (1027, b''))
        acknowledge(spare, 1024)
        self.assertEqual(await message(spare), (1027, b'one'))
        acknowledge(spare, (1 << 63) | 1027)
        self.publish(owner, b'two')
        self.assertEqual(await message(spare), (1030, b'two'))
        acknowledge(spare, 1030)
        self.publish(owner, b'three')
        self.assertEqual(await message(spare), (1035, b''))
        acknowledge(spare, 1035)

    async def test_isolate_seats_repair_only_the_missing_suffix(self):
        a, b = await self.main(), await self.main()
        self.assertNotEqual(a.grant, b.grant)
        ca, cb = await self.companion(a), await self.companion(b)
        for player, text in ((a, b'alpha'), (b, b'bravo')):
            self.publish(player, PREFIX + text)
            self.assertEqual(await player.writer.take(1029), PREFIX + text)
        self.assertEqual(await message(ca), (1029, b''))
        self.assertEqual(await message(cb), (1029, b''))
        acknowledge(ca, 1026)
        acknowledge(cb, 1024)
        self.assertEqual(await message(ca), (1029, b'pha'))
        self.assertEqual(await message(cb), (1029, b'bravo'))
        for backup in (ca, cb):
            acknowledge(backup, 1029)
        a.reader.feed_data(b'order')
        await until(lambda: len(self.link.writer.writes) == 3)
        self.assertEqual(list(self.link.writer.records()), [
            (edge.OPEN, 1, b''), (edge.OPEN, 2, b''), (edge.INPUT, 1, b'order')])
        self.publish(a, b'ordinary')
        self.assertEqual(await message(ca), (1037, b''))
        acknowledge(ca, 1037)
        self.assertEqual(len(cb.writer.writes), 3)

    async def test_legacy_bytes_and_token_equal_to_either_marker(self):
        for token in (TOKEN, MAIN, COPY):
            player = await self.main(legacy=True, token=token)
            self.assertIsNone(self.link.channels[player.key].repair)
            self.publish(player, b'old')
            self.assertEqual(await player.writer.take(3), b'old')

    async def test_short_hellos_never_open_a_seat_or_claim_a_grant(self):
        player = await self.main()
        for body in (MAIN[:31], MAIN + TOKEN[:30], COPY + TOKEN + player.grant[:-1]):
            conn = self.connect(body)
            conn.reader.feed_eof()
            with self.assertRaises(asyncio.IncompleteReadError):
                await asyncio.wait_for(conn.task, 1)
        await self.companion(player)
        self.assertEqual(self.link.highest, 1)

    async def test_behind_private_prefix_waits_then_resumes(self):
        main = await self.main()
        other = await self.companion(main)
        self.publish(main, PREFIX + b'abc')
        self.assertEqual(await message(other), (1027, b''))
        acknowledge(other, 1016)
        self.publish(main, b'def')
        self.assertEqual(await message(other), (1030, b''))
        acknowledge(other, 1024)
        self.assertEqual(await message(other), (1030, b'abcdef'))
        self.assertEqual(await main.writer.take(1030), PREFIX + b'abcdef')

    async def test_slow_primary_repairs_across_merged_queue_and_chunk_boundaries(self):
        player = await self.main()
        channel = self.link.channels[player.key]
        self.assertEqual(channel.repair.end, 0)  # READY and grant do not shift game offsets.
        player.writer.writable.clear()
        self.publish(player, PREFIX)
        self.assertEqual(await player.writer.take(len(PREFIX)), PREFIX)
        # The ordinary TLS pump is blocked in drain(). Use many small
        # records to exercise mutable tail coalescing as well as repair.
        blocks = [bytes([i]) * 1031 for i in range(160)]
        expected = b''.join(blocks)
        end = len(PREFIX) + len(expected)
        for block in blocks:
            self.publish(player, block)
        await until(lambda: channel.repair.end == end)
        self.assertGreater(channel.merged, 0)
        self.assertEqual(channel.queued, len(expected))
        copy = await self.companion(player)
        cursor = len(PREFIX)
        while cursor < end:
            self.assertEqual(await message(copy), (end, b''))
            acknowledge(copy, cursor)
            tail, chunk = await message(copy)
            start = cursor - len(PREFIX)
            self.assertEqual(chunk, expected[start:start + 96 * 1024])
            self.assertEqual(tail, cursor + len(chunk))
            acknowledge(copy, tail)
            cursor = tail
        self.assertEqual((channel.repair.copies, channel.repair.bytes_sent), (2, len(expected)))
        self.assertEqual(channel.queued, len(expected))
        self.assertEqual(self.link.writer.writes, [record(edge.OPEN, player.key)])
        player.writer.writable.set()
        self.assertEqual(await player.writer.take(len(expected)), expected)
        self.assertEqual(channel.repair.end, end)
        self.assertEqual(channel.queued, 0)

    async def test_short_and_invalid_receipts_disable_only_the_copy(self):
        for mode in ('truncated', 'overrun', 'backwards', 'partial'):
            with self.subTest(mode=mode):
                main = await self.main()
                other = await self.companion(main)
                self.publish(main, PREFIX + b'abc')
                self.assertEqual(await message(other), (1027, b''))
                if mode == 'truncated':
                    other.reader.feed_data(b'hi')
                    other.reader.feed_eof()
                elif mode == 'overrun':
                    acknowledge(other, 1028)
                elif mode == 'backwards':
                    acknowledge(other, 1027)
                    self.publish(main, b'a')
                    self.assertEqual(await message(other), (1028, b''))
                    acknowledge(other, 1026)
                else:
                    acknowledge(other, 1024)
                    self.assertEqual(await message(other), (1027, b'abc'))
                    acknowledge(other, 1025)
                with self.assertRaises(asyncio.IncompleteReadError if mode == 'truncated' else ValueError):
                    await asyncio.wait_for(other.task, 1)
                await self.denied(COPY + TOKEN + main.grant)
                self.assertFalse(main.task.done())
                cache = self.link.channels[main.key].repair
                self.assertIsNone(cache.worker)
                main.reader.feed_data(b'live')
                await until(lambda: record(edge.INPUT, main.key, b'live') in self.link.writer.writes)

    async def test_primary_close_cancels_idle_or_blocked_companion_and_clears_history(self):
        for busy in (True, False):
            player = await self.main()
            other = await self.companion(player)
            cache = self.link.channels[player.key].repair
            if busy:
                other.writer.writable.clear()
                self.publish(player, PREFIX + b'first')
                self.assertEqual(await message(other), (1029, b''))
                self.publish(player, b'next')
                self.assertEqual(await player.writer.take(1033), PREFIX + b'firstnext')
            player.reader.feed_eof()
            await asyncio.wait_for(player.task, 1)
            await until(other.task.done)
            self.assertTrue(other.task.cancelled())
            self.assertIsNone(cache.worker)
            self.assertFalse(cache.history)
            await self.denied(COPY + TOKEN + player.grant)

    async def test_side_write_failure_keeps_primary_usable(self):
        for first in (True, False):
            player = await self.main()
            other = self.connect(COPY + TOKEN + player.grant, broken=first)
            if not first:
                self.assertEqual(await other.writer.take(1), edge.ACCEPT)
                other.writer.broken = True
                self.publish(player, PREFIX + b'abc')
            with self.assertRaises(BrokenPipeError):
                await asyncio.wait_for(other.task, 1)
            self.assertIsNone(self.link.channels[player.key].repair.worker)
            player.reader.feed_data(b'next')
            await until(lambda: record(edge.INPUT, player.key, b'next') in self.link.writer.writes)
