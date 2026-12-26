"""Exercise the private HTTP adapter without Wine or game data."""

from http.client import HTTPConnection
import json
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Thread
from unittest import TestCase
from unittest.mock import patch

import spectator_live as live
from spectator import verify_capture


def frame(tick):
    unit = dict(id=1, kind='Ranger', x=5, y=0, hp=24, max=30, building=False)
    record = dict(tick=tick, units=[unit], gold=1, wood=0, stone=0, iron=0, oil=0, food=0, energy=None)
    return json.dumps(record, separators=(',', ':')).encode('ascii') + b'\n'


class LiveSpectatorTest(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.work = Path(temp.name)
        self.replay = self.work / 'replay-123'
        self.replay.mkdir()
        self.path = self.replay / 'spectator.jsonl'
        self.marker = self.work / 'spectator.verified'

    def test_tail_complete_lines_and_wait_for_verification(self):
        self.path.write_bytes(frame(0) + frame(1)[:5])
        source = live.events(self.work)
        self.assertEqual(next(source), b'data: ' + frame(0) + b'\n')

        def append(delay):
            self.assertEqual(delay, .008)
            with self.path.open('ab') as stream:
                stream.write(frame(1)[5:-1] + b'\r\n')
        with patch.object(live.time, 'sleep', append):
            self.assertEqual(next(source), b'data: ' + frame(1) + b'\n')
        verify_capture(self.work, 2)
        self.assertEqual(list(source), [b'event: finish\ndata: {}\n\n'])

    def test_refuse_incomplete_invalid_or_ambiguous_capture(self):
        self.path.write_bytes(frame(0))
        verify_capture(self.work, 1)
        for data in (b'', frame(0)[:-1], frame(3), frame(0) + frame(1),
                     frame(0).replace(b'Ranger', b'Zombie'),
                     b'x' * (live.MAX_LINE + 1)):
            self.path.write_bytes(data)
            with self.subTest(size=len(data)), self.assertRaises(ValueError):
                list(live.events(self.work))
        self.path.write_bytes(frame(0))
        (self.work / 'replay-456').mkdir()
        with self.assertRaises(ValueError):
            list(live.events(self.work))

    def test_deadlines(self):
        with self.assertRaises(TimeoutError):
            list(live.events(self.work, startup=-1))
        self.path.write_bytes(frame(0))
        with self.assertRaises(TimeoutError):
            list(live.events(self.work, idle=-1))

    def test_reject_reused_or_nonlocal_alias_before_streaming(self):
        self.path.write_bytes(frame(0).replace(b'"id":1', b'"id":7'))
        with self.assertRaises(ValueError):
            next(live.events(self.work))
        self.path.write_bytes(frame(0) + frame(1).replace(b'Ranger', b'Sniper'))
        source = live.events(self.work)
        next(source)
        with self.assertRaises(ValueError):
            next(source)

    def test_refuse_replacement_during_stream(self):
        self.path.write_bytes(frame(0))
        source = live.events(self.work)
        next(source)
        replacement = self.replay / 'other'
        replacement.write_bytes(frame(0))
        replacement.replace(self.path)
        verify_capture(self.work, 1)
        with self.assertRaises(ValueError):
            list(source)

    def test_five_readers_share_validation_and_can_advance_independently(self):
        server = live.Viewer(self.work)
        self.addCleanup(server.server_close)
        self.path.write_bytes(frame(0))
        readers = [server.subscribe() for _ in range(5)]
        for reader in readers:
            self.addCleanup(reader.close)
        with patch.object(live, 'parse_frame', wraps=live.parse_frame) as parser:
            for reader in readers:
                self.assertEqual(next(reader), b'data: ' + frame(0) + b'\n')
            feed = server.feed
            readers[1].close()
            with self.path.open('ab') as stream:
                stream.write(frame(1) + frame(2))
            verify_capture(self.work, 3)
            # Leave the first reader blocked at its socket until three have finished.
            expected = [b'data: ' + frame(i) + b'\n' for i in (1, 2)] + [b'event: finish\ndata: {}\n\n']
            for reader in readers[2:]:
                self.assertEqual(list(reader), expected)
            self.assertEqual(feed.readers, 1)
            self.assertEqual(list(readers[0]), expected)
            self.assertEqual(parser.call_count, 3)
            self.assertIsNone(server.feed)
            self.assertTrue(feed.stop.is_set())

    def test_last_tab_closes_pending_stream(self):
        server = live.Viewer(self.work)
        self.addCleanup(server.server_close)
        self.path.write_bytes(frame(0))
        reader = server.subscribe()
        next(reader)
        worker = server.feed.worker
        reader.close()
        worker.join(2)
        self.assertFalse(worker.is_alive())
        self.assertIsNone(server.feed)

    def test_only_capability_url_and_local_origin(self):
        with patch.object(live, 'template', lambda source: '<html>' + source + '</html>'):
            server = live.Viewer(self.work)
        self.addCleanup(server.server_close)
        thread = Thread(target=server.serve_forever, args=(0.02,), daemon=True)
        thread.start()
        self.addCleanup(thread.join, 2)
        self.addCleanup(server.shutdown)
        self.assertEqual(server.server_address[0], '127.0.0.1')

        def request(path, **headers):
            client = HTTPConnection(server.host, timeout=2)
            try:
                client.request('GET', path, headers=headers)
                response = client.getresponse()
                self.assertIsNone(response.getheader('Access-Control-Allow-Origin'))
                return response.status, response.read()
            finally:
                client.close()

        root = server.route
        self.assertIn(b'EventSource', request(root)[1])
        for path in ('/', root + 'spectator.jsonl', root + '../', root + 'frames?stream=1'):
            self.assertEqual(request(path)[0], 404)
        for headers in ({'Host': 'example.org'}, {'Origin': 'https://example.org'},
                        {'Sec-Fetch-Site': 'cross-site'}):
            self.assertEqual(request(root, **headers)[0], 404)
        self.path.write_bytes(frame(0))
        verify_capture(self.work, 1)
        self.assertEqual(request(root + 'frames', Origin=server.origin),
                         (200, b'data: ' + frame(0) + b'\nevent: finish\ndata: {}\n\n'))
        self.path.write_bytes(frame(0).replace(b'"gold":1', b'"gold":2'))
        self.assertIn(b'event: abort', request(root + 'frames')[1])
        self.path.write_bytes(frame(0))
        self.marker.write_bytes(b'1')
        self.assertIn(b'event: abort', request(root + 'frames')[1])
