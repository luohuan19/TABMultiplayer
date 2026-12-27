"""Game payload sharing across independently segmented, ordered seat streams."""

import random
import struct
import unittest
import zlib

import edge_codec as codec


class EdgeCodecTests(unittest.TestCase):
    def setUp(self):
        self.rng = random.Random(451)
        self.encoder = codec.Encoder()
        self.decoder = codec.Decoder()

    def send(self, data):
        encoded = self.encoder.encode(data)
        self.assertIs(type(encoded), bytes)
        self.assertLessEqual(len(encoded), min(65536, len(data) + 16))
        actual = self.decoder.decode(encoded)
        self.assertIs(type(actual), bytes)
        self.assertEqual(actual, data)
        return encoded

    def test_bounds_and_exact_copies(self):
        self.assertEqual(codec.MAX_RAW, 32768)
        self.assertLessEqual(codec.MAX_ENCODED, 65536)
        for bad in [None, b'', 'x', bytearray(64), bytes(codec.MAX_RAW + 1)]:
            with self.assertRaises(ValueError):
                self.encoder.encode(bad)
        for bad in [None, b'', 'x', bytearray(64), bytes(codec.MAX_ENCODED + 1)]:
            with self.assertRaises(ValueError):
                self.decoder.decode(bad)
        for size in [1, 2, 15, 31, 32, 33, 127, 4095, 32767, 32768]:
            data = self.rng.randbytes(size)
            self.send(data)
            for _ in range(5):
                copy = self.send(data)
                if size >= 32:
                    self.assertEqual(len(copy), 22)

    def test_matches_extend_both_ways_and_preserve_private_control_bytes(self):
        a, b = self.rng.randbytes(5000), self.rng.randbytes(4000)
        self.send(a)
        self.send(b)
        for shift in range(31):
            prefix = self.rng.randbytes(shift)
            mixed = prefix + a[11:-15] + b'vote' + b[167:-37] + b'end'
            self.assertLess(len(self.send(mixed)), 128)
        # Different state at the very same byte indices still travels literally.
        edited = bytearray(a)
        for i in (0, 501, 788, 3998, 4999):
            edited[i] ^= 0xff
        self.send(bytes(edited))

    def test_each_seat_receives_its_own_ordered_bytes(self):
        # Six independent socket reads. A seat falls behind, leaves and returns
        # partway through a packet. All other streams remain undisturbed.
        segments = [32768, 1460, 4095, 7919, 16384, 3072]
        worlds = [self.rng.randbytes(140000 if i in (0, 75) else self.rng.randint(8300, 12500))
                  for i in range(151)]
        wanted = [bytearray() for _ in segments]
        got = [bytearray() for _ in segments]
        total = 0
        for tick in range(len(worlds)):
            pending = []
            for slot, step in enumerate(segments):
                index = tick - (12 if slot == 5 else 0)
                if index < 0 or (slot == 3 and 20 <= tick < 40):
                    continue
                data = worlds[index]
                if slot == 3 and tick == 40:
                    data = data[137:]
                if (tick + slot) % 5 == 0:
                    data = self.rng.randbytes(11) + data
                wanted[slot].extend(data)
                # Preserve each stream's order while interleaving the six.
                for pos in range(0, len(data), step):
                    pending.append((pos + self.rng.random() * step, slot, data[pos:pos + step]))
            for _, slot, chunk in sorted(pending):
                packet = self.encoder.encode(chunk)
                total += len(packet) + 12
                got[slot].extend(self.decoder.decode(packet))
        self.assertEqual(got, wanted)
        # Include a synthetic outer record header on each individual read.
        self.assertLess(total * 4, sum(map(len, wanted)))

    def test_eviction_is_bounded_and_cannot_break_a_prefix_reference(self):
        for limit, size in [(codec._CACHE_BLOCKS, 640), (codec._CACHE_BYTES // 32768, 32768)]:
            self.encoder = codec.Encoder()
            self.decoder = codec.Decoder()
            first = self.rng.randbytes(size)
            self.send(first)
            for _ in range(limit - 1):
                self.send(self.rng.randbytes(size))
            self.assertEqual(len(self.encoder._blocks), limit)
            # Adding the literal prefix alone before resolving this reference
            # would evict the oldest block. Publish after the complete read.
            encoded = self.send(self.rng.randbytes(64) + first[64:])
            self.assertLess(len(encoded), 128)
            self.assertNotIn(first, self.encoder._whole)
            self.assertNotIn(1, self.decoder._blocks)
            self.assertEqual(self.encoder._blocks, self.decoder._blocks)
            self.assertLessEqual(self.encoder._size, codec._CACHE_BYTES)
            self.assertEqual(self.encoder._size, self.decoder._size)
            self.assertTrue(all(k in self.encoder._blocks for k, _ in self.encoder._anchors.values()))
            # The new record still owns the old suffix, never the old prefix.
            self.assertGreater(len(self.send(first)), 64)

    def test_rejoin_after_165_ticks_uses_the_negotiated_history(self):
        frames = [self.rng.randbytes(7800) for _ in range(165)]
        old = codec.Decoder()
        self.encoder = codec.Encoder(extended_history=True)
        self.decoder = codec.Decoder(extended_history=True)
        for frame in frames:
            self.assertEqual(old.decode(self.send(frame)), frame)
        # More than 1 MiB old. Even a mismatched receiver must fail
        # explicitly instead of interpreting this as a different frame.
        reference = self.send(frames[0])
        self.assertEqual(len(reference), 22)
        with self.assertRaisesRegex(ValueError, 'Missing edge reference'):
            old.decode(reference)
        # A rejoining seat can start mid-frame, with different read sizes.
        replay = b''.join(frames)[173:]
        size = sum(len(self.send(replay[i:i + codec.MAX_RAW])) for i in range(0, len(replay), codec.MAX_RAW))
        self.assertLess(size, len(replay) // 100)

    def test_extended_history_remains_bounded_and_accepts_legacy_stream(self):
        for size, count in [(640, 2048), (codec.MAX_RAW, 128)]:
            self.encoder = codec.Encoder(extended_history=True)
            self.decoder = codec.Decoder(extended_history=True)
            legacy = codec.Encoder()
            compatible = codec.Decoder(extended_history=True)
            for _ in range(count + 1):
                frame = self.rng.randbytes(size)
                self.send(frame)
                self.assertEqual(compatible.decode(legacy.encode(frame)), frame)
            for history in (self.encoder, self.decoder, compatible):
                self.assertNotIn(1, history._blocks)
                self.assertEqual(len(history._blocks), count)
                self.assertLessEqual(history._size, 4 * 1024 * 1024)
            self.assertEqual(compatible.decode(legacy.encode(frame)), frame)

    def test_repeated_runs_and_many_fragments(self):
        self.send(bytes(32))
        for i in range(5):
            self.send(bytes(32768))
            self.send(bytes(1400 + i) + self.rng.randbytes(37) + bytes(1718))
        for i in range(1024):
            head = i.to_bytes(4, 'big')
            self.send(head + self.rng.randbytes(64) + head)
        self.assertEqual(len(self.encoder._blocks), codec._CACHE_BLOCKS)
        self.assertEqual(len(self.encoder._whole), codec._CACHE_BLOCKS)
        self.assertEqual(self.encoder._blocks, self.decoder._blocks)

    def test_link_reset_skipped_records_and_replay(self):
        plain = self.rng.randbytes(1500)
        first = self.encoder.encode(plain)
        second = self.encoder.encode(plain)
        third = self.encoder.encode(plain)
        with self.assertRaises(ValueError):
            self.decoder.decode(second)
        self.assertEqual(self.decoder.decode(first), plain)
        for bad in [third, first]:
            with self.assertRaises(ValueError):
                self.decoder.decode(bad)
        self.assertEqual(self.decoder.decode(second), plain)
        self.assertEqual(self.decoder.decode(third), plain)
        with self.assertRaises(ValueError):
            codec.Decoder().decode(third)
        # A different first read on another transport must not satisfy the ref.
        wrong = codec.Decoder()
        wrong.decode(codec.Encoder().encode(self.rng.randbytes(len(plain))))
        with self.assertRaises(ValueError):
            wrong.decode(second)

    def test_invalid_entries_do_not_modify_history(self):
        block = self.rng.randbytes(1024)
        self.send(block)
        valid = self.encoder.encode(block)

        def ref(n, distance=0, start=0):
            return struct.pack('!HHH', 0x8000 | (n - 1), distance, start)

        def record(plain, payload):
            return struct.pack('!2sQHI', b'E1', 1, 0x8000 | (len(plain) - 1), zlib.crc32(plain)) + payload

        x = ref(1024)
        literal = struct.pack('!H', 0) + b'a'
        bad = [
            b'X' + valid[1:], valid + b'z', valid + x, valid[:-1],
            record(block, ref(1024, 1)), record(block, ref(1024, 65535)),
            record(block, ref(1024, start=1)), record(block, ref(1024, start=65535)),
            record(block, ref(1025)), record(block, ref(1023)),
            record(block, ref(31) + ref(993, start=31)),
            record(b'aa' + block, literal + literal + x),
            record(b'a' + block, struct.pack('!H', 1024) + b'a' + x),
            record(block[:32] * 129, ref(32) * 129),
            record(block, ref(512) + ref(512)),  # valid lengths, wrong content
        ]
        for packet in bad:
            with self.assertRaises(ValueError):
                self.decoder.decode(packet)
        self.assertEqual(self.decoder._sequence, 1)
        self.assertEqual(self.decoder.decode(valid), block)

    def test_truncated_changed_and_trailing_bytes(self):
        a = self.rng.randbytes(1000)
        for data in (a, b'lead' + a + b'trail'):
            encoded = self.encoder.encode(data)
            for index in range(len(encoded)):
                with self.assertRaises(ValueError):
                    self.decoder.decode(encoded[:index])
            for index in (0, 8, 11, 14, 16, len(encoded) - 1):
                edited = bytearray(encoded)
                edited[index] ^= 0x80
                with self.assertRaises(ValueError):
                    self.decoder.decode(bytes(edited))
            with self.assertRaises(ValueError):
                self.decoder.decode(encoded + b'x')
            self.assertEqual(self.decoder.decode(encoded), data)


if __name__ == '__main__':
    unittest.main()
