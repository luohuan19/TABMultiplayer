"""Ordered authority journals, including partially flushed replays."""

from contextlib import redirect_stdout
from io import StringIO
from pathlib import Path
import struct
from tempfile import TemporaryDirectory
from unittest import TestCase

from check_replay import ROW
from compare_divergence import main


def write(folder, ticks=6, *, states=(), buckets=(), deaths=(), noise=()):
    with (folder / 'hashes.bin').open('wb') as hashes, (folder / 'globals.bin').open('wb') as fields:
        for i in range(ticks):
            hashes.write(ROW.pack(i, (1 << 63) + (i in states), *([0] * 63), int(i in buckets)))
            fields.write(struct.pack('<qi3q', i, 3, 20, 100 - (i in deaths), -(i in noise)))


class Divergence(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.a = Path(tmp.name)
        self.b = self.a / 'replay-private'
        self.b.mkdir()
        write(self.a)
        write(self.b)

    def check(self, status, *args):
        output = StringIO()
        with redirect_stdout(output):
            code = main([str(self.a), str(self.b), *map(str, args)])
        text = output.getvalue()
        self.assertEqual(code, status, text)
        self.assertTrue(text.startswith(('MATCH', 'DIFFERENT', 'INCOMPLETE', 'INVALID')[status]), text)
        self.assertNotIn(str(self.a), text)
        self.assertNotIn('private', text)
        return text

    def test_equal_and_read_only(self):
        (self.a / 'commands.bin').write_bytes(b'private')
        files = [p for p in self.a.rglob('*') if p.is_file()]
        before = {p: p.read_bytes() for p in files}
        self.assertIn('compared=6 prefix=6', self.check(0))
        self.assertEqual(before, {p: p.read_bytes() for p in self.a.rglob('*') if p.is_file()})

    def test_first_differences_and_only_first_recovery(self):
        write(self.b, states=(2,), deaths=(1,), noise=(1,), buckets=(4,))
        (self.b / 'probe-replay.log').write_text(
            'private\nChecksum globals (3): NextId,NZombiesDead,LayerActivity (noise, hash)\n')
        text = self.check(1)
        for expected in ('prefix=1', 'first=1 firstState=2 firstBuckets=4 firstGlobals=1',
                         'buckets=[63]', 'NZombiesDead=100->99', 'LayerActivity (noise, hash)=0->-1',
                         'rejoined=3 through=3 consecutive=1'):
            self.assertIn(expected, text)

    def test_only_state_or_bucket_or_diagnostic_global(self):
        for kind in ('states', 'buckets', 'noise'):
            write(self.b, **{kind: (0,)})
            text = self.check(1)
            self.assertIn('first=0 ', text)
            self.assertIn('rejoined=1 through=5 consecutive=5', text)
            if kind == 'noise':
                self.assertIn('globals[2] ?=0->-1', text)

    def test_persistent_and_explicit_log(self):
        write(self.b, deaths=(4, 5), noise=(4,))
        log = self.b / 'private.log'
        log.write_text('Checksum globals (3): NextId,field int_39,/home/private\n')
        text = self.check(1, '--globals-log', log)
        self.assertIn('field int_39=100->99', text)
        self.assertIn('rejoined=never', text)
        log.write_text('Checksum globals (2): NextId,Other\n')
        self.check(3, '--globals-log', log)

    def test_short_long_empty_and_unflushed_side(self):
        for ticks in (0, 3, 7):
            write(self.b, ticks)
            self.assertIn(f'compared={min(6, ticks)}', self.check(2))
        write(self.b, 4, deaths=(1,))
        self.assertIn('rejoined=2 through=3 consecutive=2', self.check(2))
        write(self.b, 3, buckets=(2,))
        (self.b / 'globals.bin').unlink()
        text = self.check(2)
        self.assertIn('firstBuckets=2', text)
        self.assertIn('rejoined=unobserved', text)
        write(self.a, 0)
        write(self.b, 0)
        self.check(2)

    def test_truncated_headers_and_values_in_either_journal(self):
        for folder in (self.a, self.b):
            for name, length in (('hashes.bin', 2), ('globals.bin', 1), ('globals.bin', 14)):
                path = folder / name
                original = path.read_bytes()
                path.write_bytes(original + struct.pack('<qiq', 6, 3, 1)[:length])
                self.assertIn('truncated', self.check(2))
                path.write_bytes(original)

    def test_invalid_tick_even_after_difference_or_in_unpaired_tail(self):
        write(self.b, 2, deaths=(0,))
        for name in ('hashes.bin', 'globals.bin'):
            path = self.a / name
            data = bytearray(path.read_bytes())
            struct.pack_into('<q', data, len(data) // 2, 2)
            path.write_bytes(data)
            self.assertIn('tick 3', self.check(3))
            write(self.a)

    def test_invalid_width_or_same_file(self):
        path = self.b / 'globals.bin'
        for n in (0, -1, 2**31 - 1, 2):
            path.write_bytes(struct.pack('<qi2q', 0, n, 1, 1))
            self.check(3)
        path.write_bytes(struct.pack('<qi3qqi', 0, 3, 1, 1, 1, 1, 2))
        self.check(3)
        path.unlink()
        path.hardlink_to(self.a / path.name)
        self.check(3)
