"""Exercise the five-reader harness without .NET or a game installation."""

from contextlib import redirect_stdout
from io import BytesIO, StringIO
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from unittest import TestCase
from unittest.mock import patch

from view_fanout import fanout, frames


PACKET = (90000).to_bytes(4, 'little') + bytes(90000)
READER = """
import sys
assert sys.argv[-2:] == ['-', '2']
assert sys.stdin.buffer.read() == ((90000).to_bytes(4, 'little') + bytes(90000)) * 2
print('DECODE samples=2 avgUs=2.50 p95Us=4.00')
print('FINAL tick=1 count=3 entityHash=00000000000000FF')
"""


class FanoutTest(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.capture = Path(temp.name) / 'view.bin'
        self.capture.write_bytes(PACKET * 2)

    def test_reject_bad_framing(self):
        for data in (b'', PACKET[:3], bytes(4), b'\xff'*4, PACKET[:-1], PACKET + b'x'):
            with self.assertRaises(ValueError):
                list(frames(BytesIO(data), 1))

    def replay(self, script, *, first=None, tps=0, grace=5):
        processes = []
        create = subprocess.Popen

        def launch(cmd, **kwargs):
            if not processes and first:
                cmd[2] = first
            process = create(cmd, **kwargs)
            processes.append(process)
            return process

        try:
            with patch('view_fanout.subprocess.Popen', launch), redirect_stdout(StringIO()) as output:
                fanout([sys.executable, '-c', script], self.capture, 2, tps, grace)
                return output.getvalue()
        finally:
            self.assertEqual(len(processes), 5)
            self.assertTrue(all(process.returncode is not None for process in processes))

    def test_all_readers_match(self):
        output = self.replay(READER, tps=30)
        self.assertEqual(output.count('DECODE samples=2 '), 5)
        self.assertIn('FANOUT readers=5 ticks=2 targetTps=30', output)
        self.assertIn('FINAL tick=1 count=3 entityHash=00000000000000FF', output)

    def test_different_hash_or_bad_summary(self):
        with self.assertRaisesRegex(ValueError, 'disagreed'):
            self.replay(READER, first=READER.replace('FF', 'FA'))
        with self.assertRaisesRegex(ValueError, 'Invalid summary'):
            self.replay(READER.replace('tick=1', 'tick=2'))

    def test_nonzero_exit_even_with_summary(self):
        with self.assertRaisesRegex(ValueError, 'Reader 1 failed'):
            self.replay(READER, first=READER + 'sys.exit(1)')

    def test_stalled_reader_is_reaped(self):
        with self.assertRaises(TimeoutError):
            self.replay(READER, first='import time; time.sleep(15)', grace=0.2)
