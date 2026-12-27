"""Exercise native camera and selection input on a private, single-game Xvfb."""

import argparse
from contextlib import contextmanager
import ctypes as c
from dataclasses import dataclass
import os
from pathlib import Path
import re
import signal
import socket
import struct
import time


@dataclass(frozen=True)
class Window:
    xid: int
    pid: int
    title: str
    x: int
    y: int
    width: int
    height: int


def display_name(value):
    if not re.fullmatch(r':[1-9][0-9]{0,4}', value) or int(value[1:]) > 65535:
        raise ValueError('Specify a local numbered test display such as :97')
    return value


def check_peer(fd, name):
    # Check the server behind this connection, even when DISPLAY names a
    # forwarded socket or the lock file points to a stale server.
    with socket.socket(fileno=os.dup(fd)) as connection:
        if connection.family != socket.AF_UNIX:
            raise ValueError('Expected a local X socket')
        pid, uid, _ = struct.unpack('iII', connection.getsockopt(socket.SOL_SOCKET, socket.SO_PEERCRED, 12))
    proc = Path('/proc') / str(pid)
    args = (proc / 'cmdline').read_bytes().split(b'\0')
    if (uid != os.geteuid() or (proc / 'exe').readlink().name != 'Xvfb' or name.encode() not in args
            or b'-listen' in args):
        raise ValueError('Expected a dedicated Xvfb owned by this user')


def target(windows, pid, title):
    if len(windows) != 1:
        raise ValueError(f'Expected one visible window, found {len(windows)}')
    w = windows[0]
    if pid is None and title is None:
        raise ValueError('Specify the exact game title or PID')
    if pid is not None and (pid <= 0 or w.pid != pid):
        raise ValueError('Unexpected game PID')
    if title is not None and (not title or w.title != title):
        raise ValueError('Unexpected game title')
    if not w.title.casefold().startswith(('they are billions', '亿万僵尸')):
        raise ValueError('Expected the They Are Billions game window')
    if w.width < 640 or w.height < 480:
        raise ValueError('Game window is too small')
    return w


def box_pixels(box, w):
    def point(value, size):
        if re.fullmatch(r'[0-9]+(?:\.[0-9]+)?%', value) and float(value[:-1]) <= 100:
            return round((size - 1) * float(value[:-1]) / 100)
        if value.isdecimal() and int(value) < size:
            return int(value)
        raise ValueError(f'Outside game window: {value}')

    x, y, end_x, end_y = [point(v, n) for v, n in zip(box, (w.width, w.height) * 2)]
    if x == end_x or y == end_y:
        raise ValueError('Expected a nonempty drag box')
    return x, y, end_x, end_y


I, U, X, P = c.c_int, c.c_uint, c.c_ulong, c.c_void_p


class Attributes(c.Structure):
    # XWindowAttributes, including the fields following map_state.
    _fields_ = list(zip(
        'x y width height border depth visual root kind bit gravity backing planes pixel save colormap '
        'installed state all yours blocked override screen'.split(),
        [I] * 6 + [P, X] + [I] * 4 + [X, X, I, X, I, I, c.c_long, c.c_long, c.c_long, I, P]))


def declare(lib, name, result, *args):
    fn = getattr(lib, name)
    fn.restype = result
    fn.argtypes = args


class Desktop:
    def __init__(self, display):
        name = display_name(display)
        self.x = x = c.CDLL('libX11.so.6')
        declare(x, 'XOpenDisplay', P, c.c_char_p)
        declare(x, 'XCloseDisplay', I, P)
        declare(x, 'XConnectionNumber', I, P)
        declare(x, 'XScreenCount', I, P)
        declare(x, 'XDefaultRootWindow', X, P)
        declare(x, 'XGetWindowAttributes', I, P, X, P)
        declare(x, 'XQueryTree', I, P, X, P, P, P, P)
        declare(x, 'XInternAtom', X, P, c.c_char_p, I)
        declare(x, 'XGetWindowProperty', I, P, X, X, c.c_long, c.c_long, I, X, P, P, P, P, P)
        declare(x, 'XFree', I, P)
        declare(x, 'XGetInputFocus', I, P, P, P)
        declare(x, 'XSetInputFocus', I, P, X, I, X)
        declare(x, 'XKeysymToKeycode', c.c_ubyte, P, X)
        declare(x, 'XSync', I, P, I)
        declare(x, 'XGrabServer', I, P)
        declare(x, 'XUngrabServer', I, P)
        self.d = x.XOpenDisplay(name.encode())
        if not self.d:
            raise ValueError('Cannot open test display')
        try:
            check_peer(x.XConnectionNumber(self.d), name)
            if x.XScreenCount(self.d) != 1:
                raise ValueError('Expected one Xvfb screen')
            self.root = x.XDefaultRootWindow(self.d)
        except BaseException:
            self.close()
            raise

    def prepare_input(self):
        # Listing windows only requires libX11, even on a minimal Wine image.
        self.test = test = c.CDLL('libXtst.so.6')
        declare(test, 'XTestQueryExtension', I, P, P, P, P, P)
        declare(test, 'XTestFakeMotionEvent', I, P, I, I, I, X)
        declare(test, 'XTestFakeButtonEvent', I, P, U, I, X)
        declare(test, 'XTestFakeKeyEvent', I, P, U, I, X)
        if not test.XTestQueryExtension(self.d, *(c.byref(I()) for _ in range(4))):
            raise ValueError('XTEST unavailable')

    def close(self):
        self.x.XCloseDisplay(self.d)

    def prop(self, window, name, pid=False):
        atom = self.x.XInternAtom(self.d, name, True)
        actual, fmt, count, left, data = X(), I(), X(), X(), P()
        if not atom or self.x.XGetWindowProperty(
                self.d, window, atom, 0, 256, False, 0, c.byref(actual), c.byref(fmt),
                c.byref(count), c.byref(left), c.byref(data)) != 0 or not data:
            return 0 if pid else ''
        try:
            if pid:
                return X.from_address(data.value).value if fmt.value == 32 and count.value == 1 else 0
            if fmt.value != 8 or left.value:
                return ''
            return c.string_at(data, count.value).decode('utf-8', 'replace')
        finally:
            self.x.XFree(data)

    def tree(self, window):
        root, parent, children, count = X(), X(), c.POINTER(X)(), U()
        if not self.x.XQueryTree(self.d, window, c.byref(root), c.byref(parent),
                                 c.byref(children), c.byref(count)):
            raise ValueError('Lost X window')
        try:
            return parent.value, children[:count.value] if children else []
        finally:
            if children:
                self.x.XFree(children)

    def attributes(self, window):
        attr = Attributes()
        if not self.x.XGetWindowAttributes(self.d, window, c.byref(attr)):
            raise ValueError('Cannot query game window')
        return attr

    def visible(self):
        windows = []
        for xid in self.tree(self.root)[1]:
            a = self.attributes(xid)
            if a.state == 2:  # IsViewable
                title = self.prop(xid, b'_NET_WM_NAME') or self.prop(xid, b'WM_NAME')
                pid = self.prop(xid, b'_NET_WM_PID', True)
                # Wine's anonymous 1x1 placeholder is mapped even without a WM.
                if not pid and not title and (a.x, a.y, a.border, a.width, a.height) == (0, 0, 0, 1, 1):
                    continue
                windows.append(Window(xid, pid, title,
                                      a.x + a.border, a.y + a.border, a.width, a.height))
        return windows

    def check(self, first):
        w = self.window
        if self.visible() != [w]:
            raise ValueError('Game window changed or another window appeared')
        root = self.attributes(self.root)
        if w.x < 0 or w.y < 0 or w.x + w.width > root.width or w.y + w.height > root.height:
            raise ValueError('The entire game window must fit on the test display')
        focus = X()
        self.x.XGetInputFocus(self.d, c.byref(focus), c.byref(I()))
        if first and focus.value in (0, 1, self.root):
            self.x.XSetInputFocus(self.d, w.xid, 1, 0)
            self.x.XGetInputFocus(self.d, c.byref(focus), c.byref(I()))
        current = focus.value
        while current not in (0, 1, self.root, w.xid):
            current = self.tree(current)[0]
        if current != w.xid:
            raise ValueError('Game lost focus')

    def send(self, method, *args, first=False):
        # Validate and emit one event before other clients can change focus.
        # Never hold the server grab during the delay between events.
        try:
            self.x.XGrabServer(self.d)
            self.check(first)
            if not method(self.d, *args, 0):
                raise ValueError('XTEST event failed')
        finally:
            self.x.XUngrabServer(self.d)
            self.x.XSync(self.d, False)

    def move(self, x, y, first=False):
        if not (0 <= x < self.window.width and 0 <= y < self.window.height):
            raise ValueError('Pointer outside game window')
        self.send(self.test.XTestFakeMotionEvent, 0, self.window.x + x, self.window.y + y, first=first)

    @contextmanager
    def press(self, button=None, key=None):
        method, code = self.test.XTestFakeButtonEvent, button
        if key is not None:
            method, code = self.test.XTestFakeKeyEvent, self.x.XKeysymToKeycode(self.d, key)
            if not code:
                raise ValueError('Missing X keycode')
        sent = False

        def down(*args):
            nonlocal sent
            sent = True
            return method(*args)

        try:
            self.send(down, code, True)
            yield
        finally:
            # A release must still go out if focus changes during a drag.
            if sent:
                method(self.d, code, False, 0)
                self.x.XSync(self.d, False)


def exercise(desktop, actions, box, hold, delay):
    w = desktop.window
    x1, y1, x2, y2 = box_pixels(box, w)
    center = w.width // 2, w.height // 2
    desktop.move(*center, first=True)
    time.sleep(delay)
    for action in actions:
        print(f'FROZEN INPUT begin={action}', flush=True)
        if action == 'drag':
            desktop.move(x1, y1)
            time.sleep(delay)
            with desktop.press(button=1):
                for i in range(1, 13):
                    time.sleep(hold / 12)
                    desktop.move(round(x1 + (x2 - x1) * i / 12), round(y1 + (y2 - y1) * i / 12))
                time.sleep(delay)
        elif action == 'keys':
            for key in (0xff53, 0xff51):  # Right, Left
                with desktop.press(key=key):
                    time.sleep(hold)
                time.sleep(delay)
        elif action == 'edge':
            for x in (w.width - 1, 0):
                desktop.move(x, center[1])
                time.sleep(hold)
                desktop.move(*center)
                time.sleep(delay)
        elif action == 'wheel':
            for button in (4, 5):
                with desktop.press(button=button):
                    time.sleep(0.05)
                time.sleep(delay)
        desktop.move(*center)
        print(f'FROZEN INPUT end={action}', flush=True)
        time.sleep(delay)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--display', required=True)
    choice = parser.add_mutually_exclusive_group(required=True)
    choice.add_argument('--list', action='store_true')
    choice.add_argument('--target-pid', type=int)
    choice.add_argument('--window-title')
    parser.add_argument('--actions', nargs='+', choices=('drag', 'keys', 'edge', 'wheel'),
                        default=['drag', 'keys', 'edge', 'wheel'])
    parser.add_argument('--box', nargs=4, default=['16%', '18%', '82%', '72%'],
                        help='Drag corners in client pixels or percentages (x1 y1 x2 y2)')
    parser.add_argument('--hold-ms', type=int, default=1200)
    parser.add_argument('--delay-ms', type=int, default=500)
    args = parser.parse_args()
    if not 10 <= args.hold_ms <= 30000 or not 0 <= args.delay_ms <= 10000:
        parser.error('Out of range delay or hold time')

    def interrupt(signum, _):
        raise InterruptedError(f'Interrupted by signal {signum}')

    for sig in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
        signal.signal(sig, interrupt)
    try:
        desktop = Desktop(args.display)
        try:
            windows = desktop.visible()
            if args.list:
                for w in windows:
                    print(f'xid={w.xid} pid={w.pid} geometry={w.width}x{w.height}+{w.x}+{w.y} title={w.title!r}')
                return
            desktop.window = target(windows, args.target_pid, args.window_title)
            desktop.prepare_input()
            exercise(desktop, args.actions, args.box, args.hold_ms / 1000, args.delay_ms / 1000)
        finally:
            desktop.close()
    except (ValueError, OSError, AttributeError) as exc:
        parser.exit(1, f'Frozen input failed: {exc}\n')


if __name__ == '__main__':
    main()
