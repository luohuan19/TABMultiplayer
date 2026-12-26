"""Show a private benchmark's filtered tactical view on IPv4 loopback."""

import argparse
from contextlib import closing
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import secrets
from threading import BoundedSemaphore, Condition, Event, Lock, Thread
import time

from spectator import MAX_BYTES, MAX_LINE, MAX_TICKS, parse_frame, template, validate_aliases, verification


SOURCE = """<script>
(() => {
  const link = new EventSource('./frames'), view = window.spectator;
  const fail = () => {
    link.close();
    view.error('接收中断或记录未通过校验，请检查本次测试结果。');
  };
  link.onmessage = event => {
    try { view.push(JSON.parse(event.data)); } catch { fail(); }
  };
  link.addEventListener('finish', () => { link.close(); view.finish(); });
  link.addEventListener('abort', fail);
  link.onerror = fail;
  window.addEventListener('pagehide', () => link.close(), {once:true});
})();
</script>"""


def recording(work):
    paths = list(work.glob('replay-*'))
    if not paths:
        return None
    if len(paths) != 1 or paths[0].is_symlink() or not paths[0].is_dir():
        raise ValueError('Expected one replay directory')
    return paths[0] / 'spectator.jsonl'


def events(work, startup=240, idle=30, duration=600, stop=None):
    """Tail just the projected stream. Never emit an unfinished line."""
    marker = work / 'spectator.verified'
    start = last = heartbeat = time.monotonic()
    tick = total = 0
    digest = hashlib.sha256()
    previous, highest = {}, 0
    pending = b''
    source = None
    try:
        while stop is None or not stop.is_set():
            now = time.monotonic()
            if now - start > duration or now - last > (idle if tick else startup):
                raise TimeoutError('Spectator capture stopped')
            verified = marker.exists()
            if source is None:
                path = recording(work)
                if path is not None and path.exists():
                    if path.is_symlink() or not path.is_file():
                        raise ValueError('Expected a regular recording')
                    source = path.open('rb')
            if source is not None:
                chunk = source.readline(MAX_LINE + 1 - len(pending))
                if chunk:
                    total += len(chunk)
                    pending += chunk
                    if total > MAX_BYTES or len(pending) > MAX_LINE or tick >= MAX_TICKS:
                        raise ValueError('Spectator capture exceeds limits')
                    if pending.endswith(b'\n'):
                        frame = parse_frame(pending, tick)
                        previous, highest = validate_aliases(frame, previous, highest)
                        digest.update(pending)
                        line = json.dumps(frame, allow_nan=False, separators=(',', ':'))
                        tick += 1
                        pending = b''
                        last = time.monotonic()
                        yield b'data: ' + line.encode('ascii') + b'\n\n'
                    continue
            if verified:
                if (not tick or pending or recording(work) != path or path.is_symlink() or
                        path.stat().st_size != total or
                        not os.path.samestat(path.stat(), os.fstat(source.fileno()))):
                    raise ValueError('Incomplete spectator capture')
                if verification(marker) != (tick, digest.hexdigest()):
                    raise ValueError('Spectator stream differs from verified capture')
                yield b'event: finish\ndata: {}\n\n'
                return
            if now - heartbeat >= 5:
                heartbeat = now
                yield b': waiting\n\n'
            # Poll faster than the 33 ms simulation cadence once frames arrive.
            time.sleep(0.008 if tick else 0.05)
    finally:
        if source is not None:
            source.close()


class Broadcast:
    """One validator per live run. Each reader has its own cursor, never a send queue."""

    def __init__(self, work):
        self.changed = Condition()
        self.stop = Event()
        self.history = []
        self.done = False
        self.readers = 0
        self.worker = Thread(target=self.publish, args=(work,), daemon=True)
        self.worker.start()

    def publish(self, work):
        size = 0
        try:
            for event in events(work, stop=self.stop):
                size += len(event)
                if size > MAX_BYTES + MAX_TICKS * 16 + 8192:
                    raise ValueError('Spectator event stream exceeds limits')
                with self.changed:
                    self.history.append(event)
                    self.changed.notify_all()
        except (ValueError, OSError, RecursionError):
            with self.changed:
                self.history.append(b'event: abort\ndata: {}\n\n')
        finally:
            with self.changed:
                self.done = True
                self.changed.notify_all()

    def read(self):
        index = 0
        while True:
            with self.changed:
                self.changed.wait_for(lambda: index < len(self.history) or self.done)
                if index == len(self.history):
                    return
                data = self.history[index]
                index += 1
            # Never hold the condition while the caller writes to a socket.
            yield data


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass  # Never log capability URLs, including on failed requests.

    def do_GET(self):
        server = self.server
        page = self.path == server.route
        if (self.headers.get_all('Host') != [server.host] or
                self.headers.get_all('Origin', [server.origin]) != [server.origin] or
                self.headers.get('Sec-Fetch-Site', 'none') not in ('none', 'same-origin') or
                (not page and self.path != server.route + 'frames')):
            self.send_error(404)
            return
        self.send_response(200)
        self.send_header('Content-Type', 'text/html; charset=utf-8' if page else 'text/event-stream')
        self.send_header('Cache-Control', 'no-store')
        self.send_header('Referrer-Policy', 'no-referrer')
        self.send_header('X-Content-Type-Options', 'nosniff')
        self.send_header('Cross-Origin-Resource-Policy', 'same-origin')
        self.send_header('Content-Security-Policy', "default-src 'none'; script-src 'unsafe-inline'; "
                         "style-src 'unsafe-inline'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'")
        self.end_headers()
        if page:
            self.wfile.write(server.page)
            return
        with closing(server.subscribe()) as stream:
            for event in stream:
                self.wfile.write(event)


class Viewer(ThreadingHTTPServer):
    def __init__(self, work, port=0):
        self.work = Path(work).resolve(strict=True)
        if not self.work.is_dir():
            raise ValueError('Expected a benchmark directory')
        self.page = template(SOURCE).encode('utf-8')
        self.route = '/' + secrets.token_urlsafe(24) + '/'
        self.slots = BoundedSemaphore(8)
        self.lock = Lock()
        self.feed = None
        super().__init__(('127.0.0.1', port), Handler)
        self.host = f'127.0.0.1:{self.server_port}'
        self.origin = 'http://' + self.host

    def subscribe(self):
        with self.lock:
            if self.feed is None:
                self.feed = Broadcast(self.work)
            feed = self.feed
            feed.readers += 1
        try:
            yield from feed.read()
        finally:
            with self.lock:
                feed.readers -= 1
                if not feed.readers:
                    feed.stop.set()
                    self.feed = None

    def server_close(self):
        with self.lock:
            if self.feed is not None:
                self.feed.stop.set()
        super().server_close()

    def process_request(self, request, client_address):
        if not self.slots.acquire(blocking=False):
            self.shutdown_request(request)
            return
        try:
            request.settimeout(10)
            super().process_request(request, client_address)
        except Exception:
            self.slots.release()
            raise

    def process_request_thread(self, request, client_address):
        try:
            super().process_request_thread(request, client_address)
        finally:
            self.slots.release()

    def handle_error(self, request, client_address):
        pass  # A closed tab may interrupt any write.


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('work', type=Path, help='Private benchmark-* directory')
    parser.add_argument('--port', type=int, default=0)
    args = parser.parse_args()
    if not 0 <= args.port <= 65535:
        parser.error('Expected a port in 0..65535')
    try:
        with Viewer(args.work, args.port) as server:
            print(server.origin + server.route, flush=True)
            server.serve_forever()
    except KeyboardInterrupt:
        pass
    except (OSError, ValueError) as error:
        parser.exit(1, f'Viewer failed: {error}\n')


if __name__ == '__main__':
    main()
