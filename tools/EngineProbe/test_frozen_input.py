"""Native event routing tests. Never open or send events to the user's display."""

from contextlib import redirect_stdout
from dataclasses import replace
from io import StringIO
from pathlib import Path
import socket
import struct
import sys
from types import SimpleNamespace
from unittest import TestCase, skipUnless
from unittest.mock import MagicMock, Mock, call, patch

import frozen_input as fi


GAME = fi.Window(10, 1234, 'They Are Billions', 100, 50, 800, 600)


class PrivateDisplayTests(TestCase):
    def test_only_local_numbered_display(self):
        self.assertEqual(fi.display_name(':97'), ':97')
        for name in ('', ':0', ':00', 'localhost:1', ':97.0', ':65536', 'unix:97'):
            with self.subTest(name=name), self.assertRaises(ValueError):
                fi.display_name(name)

    @skipUnless(sys.platform.startswith('linux'), 'Linux Xvfb peer credentials')
    def test_only_same_user_xvfb_on_requested_display(self):
        sock = MagicMock()
        sock.__enter__.return_value = sock
        sock.family = socket.AF_UNIX
        sock.getsockopt.return_value = struct.pack('iII', 99, 1000, 1000)
        with patch.object(socket, 'socket', return_value=sock), patch.object(fi.os, 'dup'), \
                patch.object(fi.os, 'geteuid', return_value=1000), \
                patch.object(Path, 'readlink', return_value=Path('/usr/bin/Xvfb')) as binary, \
                patch.object(Path, 'read_bytes', return_value=b'Xvfb\0:97\0-nolisten\0tcp\0') as args:
            fi.check_peer(4, ':97')
            sock.getsockopt.assert_called_once_with(socket.SOL_SOCKET, socket.SO_PEERCRED, 12)
            with self.assertRaises(ValueError):
                fi.check_peer(4, ':98')
            with patch.object(fi.os, 'geteuid', return_value=1001), self.assertRaises(ValueError):
                fi.check_peer(4, ':97')
            binary.return_value = Path('/usr/bin/Xorg')
            with self.assertRaises(ValueError):
                fi.check_peer(4, ':97')
            binary.return_value = Path('/usr/bin/Xvfb')
            args.return_value = b'Xvfb\0:97\0-listen\0tcp\0'
            with self.assertRaises(ValueError):
                fi.check_peer(4, ':97')

    def test_list_does_not_load_xtst_or_change_focus(self):
        x = Mock()
        x.XScreenCount.return_value = 1
        with patch.object(sys, 'argv', ['test', '--display', ':97', '--list']), \
                patch.object(fi.signal, 'signal'), patch.object(fi, 'check_peer') as peer, \
                patch.object(fi.c, 'CDLL', return_value=x) as load, \
                patch.object(fi.Desktop, 'visible', return_value=[GAME]), redirect_stdout(StringIO()) as out:
            fi.main()
        load.assert_called_once_with('libX11.so.6')
        peer.assert_called_once()
        x.XSetInputFocus.assert_not_called()
        x.XCloseDisplay.assert_called_once()
        self.assertIn("title='They Are Billions'", out.getvalue())

    def test_only_ignore_wines_exact_anonymous_placeholder(self):
        d = fi.Desktop.__new__(fi.Desktop)
        d.root = 5
        d.tree = lambda _: (0, [1, GAME.xid])
        placeholder = fi.Window(1, 0, '', 0, 0, 1, 1)
        windows = {GAME.xid: GAME}
        d.attributes = lambda xid: SimpleNamespace(**vars(windows[xid]), state=2, border=0)
        d.prop = lambda xid, name, pid=False: windows[xid].pid if pid else windows[xid].title
        windows[1] = placeholder
        self.assertEqual(d.visible(), [GAME])
        for changes in ({'x': 1}, {'y': 1}, {'height': 2}, {'width': 2}, {'title': 'x'}, {'pid': 1}):
            windows[1] = replace(placeholder, **changes)
            with self.subTest(changes=changes):
                self.assertEqual(d.visible(), [windows[1], GAME])

    def test_reject_ambiguous_or_incorrect_target(self):
        self.assertEqual(fi.target([GAME], GAME.pid, None), GAME)
        self.assertEqual(fi.target([GAME], None, GAME.title), GAME)
        for windows, pid, title in (
                ([], GAME.pid, None), ([GAME, GAME], GAME.pid, None),
                ([GAME], None, None), ([GAME], 0, None), ([GAME], 123, None),
                ([GAME], None, 'They Are'), ([replace(GAME, title='Terminal')], GAME.pid, None),
                ([replace(GAME, height=100)], GAME.pid, None)):
            with self.subTest(windows=windows, pid=pid, title=title), self.assertRaises(ValueError):
                fi.target(windows, pid, title)

    def test_box_in_window_pixels_or_percent(self):
        self.assertEqual(fi.box_pixels(['0%', '50%', '100%', '100%'], GAME), (0, 300, 799, 599))
        self.assertEqual(fi.box_pixels(['500', '100', '10', '50'], GAME), (500, 100, 10, 50))
        for value in ('-1', '800', '100.1%', 'xyz', '0'):
            with self.subTest(value=value), self.assertRaises(ValueError):
                fi.box_pixels(['0', '0', value, '1'], GAME)


class NativeInputTests(TestCase):
    def setUp(self):
        d = self.desktop = fi.Desktop.__new__(fi.Desktop)
        d.x, d.test = Mock(), Mock()
        d.d, d.root, d.window = 42, 5, GAME
        d.visible = Mock(return_value=[GAME])
        d.attributes = Mock(return_value=SimpleNamespace(width=1280, height=800))
        d.x.XKeysymToKeycode.side_effect = lambda _, key: {0xff53: 114, 0xff51: 113}[key]
        self.focus = GAME.xid
        d.x.XGetInputFocus.side_effect = lambda _, xid, mode: setattr(xid._obj, 'value', self.focus)

    def test_native_action_order_and_window_offsets(self):
        d = self.desktop
        with patch.object(fi.time, 'sleep'), redirect_stdout(StringIO()):
            fi.exercise(d, ['drag', 'keys', 'edge', 'wheel'], ['10', '11', '120', '121'], 1, .5)
        self.assertEqual(d.test.XTestFakeButtonEvent.call_args_list,
                         [call(42, code, state, 0) for code in (1, 4, 5) for state in (True, False)])
        self.assertEqual(d.test.XTestFakeKeyEvent.call_args_list,
                         [call(42, code, state, 0) for code in (114, 113) for state in (True, False)])
        motion = d.test.XTestFakeMotionEvent.call_args_list
        self.assertEqual(motion[0], call(42, 0, 500, 350, 0))
        self.assertEqual(motion[1], call(42, 0, 110, 61, 0))
        self.assertEqual(motion[13], call(42, 0, 220, 171, 0))
        self.assertIn(call(42, 0, 899, 350, 0), motion)
        self.assertIn(call(42, 0, 100, 350, 0), motion)
        self.assertEqual(motion[-1], motion[0])
        self.assertEqual(d.x.XGrabServer.call_count, d.x.XUngrabServer.call_count)

    def test_reject_pointer_or_window_outside_screen(self):
        d = self.desktop
        with self.assertRaises(ValueError):
            d.move(-1, 0)
        d.attributes.return_value.width = 899
        with self.assertRaises(ValueError):
            d.move(100, 100)
        d.test.XTestFakeMotionEvent.assert_not_called()

    def test_lost_focus_prevents_new_input(self):
        d = self.desktop
        self.focus = d.root
        with self.assertRaises(ValueError), d.press(button=1):
            self.fail('Expected a rejected button')
        d.test.XTestFakeButtonEvent.assert_not_called()
        d.x.XUngrabServer.assert_called_once_with(d.d)

    def test_placeholder_focus_is_still_rejected(self):
        d = self.desktop
        self.focus = 10485911
        d.tree = lambda _: (d.root, [])
        with self.assertRaises(ValueError):
            d.move(0, 0, first=True)
        d.test.XTestFakeMotionEvent.assert_not_called()
        d.x.XSetInputFocus.assert_not_called()

    def test_abort_drag_if_another_window_appears(self):
        d = self.desktop
        with self.assertRaises(ValueError), d.press(button=1):
            d.visible.return_value = [GAME, replace(GAME, xid=12)]
            d.move(100, 100)
        d.test.XTestFakeMotionEvent.assert_not_called()
        self.assertEqual(d.test.XTestFakeButtonEvent.call_args_list,
                         [call(42, 1, True, 0), call(42, 1, False, 0)])
        self.assertEqual(d.x.XGrabServer.call_count, d.x.XUngrabServer.call_count)

    def test_release_held_key_after_interruption(self):
        d = self.desktop
        with self.assertRaises(InterruptedError), d.press(key=0xff53):
            raise InterruptedError()
        self.assertEqual(d.test.XTestFakeKeyEvent.call_args_list,
                         [call(42, 114, True, 0), call(42, 114, False, 0)])
