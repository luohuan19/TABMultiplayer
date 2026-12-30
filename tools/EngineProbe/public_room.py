"""Certificate-pinned TLS entrance to one local TABMP room bridge."""

import argparse
import asyncio
import base64
from collections import deque
from contextlib import suppress
import hashlib
import ipaddress
import os
from pathlib import Path
import secrets
import shutil
import signal
import socket
import ssl
import stat
import struct
import subprocess
import sys
import tempfile
import unicodedata
import uuid
import zipfile


LOOPBACK = '127.0.0.1'
MAX_CONNECTIONS = 18  # Six seats, their preflight checks and retiring connections.
ADMISSION_SECONDS = 605
LIFETIME_SECONDS = 4 * 60 * 60
IDLE_SECONDS = 630
HANDSHAKE_SECONDS = 5
TOKEN_BYTES = 32
INVITE = b'TABMP-INVITE-1'.ljust(TOKEN_BYTES, b'\0')
REQUEST = struct.Struct('<B8s16sH')
REPLY = struct.Struct('<BBI')
CHECK, CLAIM, RELEASE, RESUME = 1, 2, 3, 4
RANGE = struct.Struct('<BII')  # Confirmed slot, original full size, next byte.
OK, DENIED, FULL, CLOSED, THROTTLED, RETRY = range(6)
RESERVE_SECONDS = 180
DOWNLOAD_SECONDS = 7 * 60  # A download in progress is distinct from a seat reservation.
DOWNLOAD_IDLE = 15  # Also allow the final TLS records to drain on slow links.
INVITE_SECONDS = 570  # The engine needs at least 30 seconds left for preflight.
MAX_ZIP = 257 * 1024 * 1024


async def _bounded(operation, seconds):
    """Honor a room stop even when the last network event completes with it."""
    # Direct rooms extract only this script. Keep the Python 3.9+ timeout
    # path independent of the optional distribution modules. wait_for on
    # 3.9–3.11 can discard cancellation and start another 630-second read.
    if seconds is None:
        return await operation
    if hasattr(asyncio, 'timeout'):
        async with asyncio.timeout(seconds):
            return await operation
    task = asyncio.ensure_future(operation)
    try:
        done, _ = await asyncio.wait([task], timeout=seconds)
        if not done:
            raise asyncio.TimeoutError()
        return task.result()
    except BaseException:
        task.cancel()
        await asyncio.gather(task, return_exceptions=True)
        raise


def check_address(text, public=False):
    address = ipaddress.IPv4Address(text)
    if (str(address) != text or address.is_unspecified or address.is_multicast
            or address.is_reserved or (public and not address.is_global)):
        raise ValueError('Expected a single unicast IPv4 address')


def identity(public, *, unlimited=False, directory=None):
    """Invitation clients pin the installation certificate before sending a password."""
    check_address(public, public=True)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    if directory is not None:
        cert, key = directory / 'cert.pem', directory / 'key.pem'
        info = key.lstat()
        if (directory.is_symlink() or not stat.S_ISREG(cert.lstat().st_mode)
                or not stat.S_ISREG(info.st_mode) or stat.S_IMODE(info.st_mode) != 0o600
                or info.st_uid != os.getuid() or info.st_nlink != 1):
            raise ValueError('Expected a private room identity')
        context.load_cert_chain(cert, key, password=b'')
        der = ssl.PEM_cert_to_DER_cert(cert.read_text(encoding='ascii'))
        return context, hashlib.sha256(der).hexdigest().upper()
    with tempfile.TemporaryDirectory(prefix='tabmp-tls-') as directory:
        key = Path(directory) / 'key.pem'
        cert = Path(directory) / 'cert.pem'
        subprocess.run([
            'openssl', 'req', '-x509', '-newkey', 'rsa:2048', '-sha256', '-nodes',
            # Returning seats still check validity as well as this room's pin.
            '-days', '30' if unlimited else '1', '-subj', '/CN=tabmp-room',
            '-addext', 'subjectAltName=DNS:tabmp-room,IP:' + public,
            '-keyout', str(key), '-out', str(cert),
        ], check=True, timeout=15, stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        context.load_cert_chain(cert, key)
        der = ssl.PEM_cert_to_DER_cert(cert.read_text(encoding='ascii'))
    return context, hashlib.sha256(der).hexdigest().upper()


def publish(seats, target, public, port, fingerprint, token, *, edge=None):
    """Stage all private handoff copies before publishing any of them."""
    encoded = base64.b64encode(token).decode('ascii')
    version = 2 if edge is not None else 1
    spec = f'TABMP-PUBLIC-{version}\n{public}\n{port}\n{fingerprint}\n{encoded}\n'.encode('ascii')
    if edge is not None:
        spec += edge.ticket()
        if len(spec) > 352 or edge.token == token or edge.identity.fingerprint == fingerprint:
            raise ValueError('Invalid secondary gateway')
    paths = sorted(seats.glob('seat-*.zip'))
    if not 1 <= len(paths) <= 6:
        raise ValueError('Expected 1..6 seat packages')
    with tempfile.TemporaryDirectory(dir=seats) as staging:
        for slot, path in enumerate(paths, 1):
            if path.name != f'seat-{slot}.zip' or path.is_symlink() or not path.is_file():
                raise ValueError('Unexpected seat package')
            staged = Path(staging) / path.name
            shutil.copyfile(path, staged)
            staged.chmod(0o600)
            with zipfile.ZipFile(staged, 'a') as archive:
                names = [name.lower() for name in archive.namelist()]
                if ('public.txt' in names or names.count('seat.txt') != 1
                        or archive.getinfo('seat.txt').file_size > 128):
                    raise ValueError('Unexpected seat metadata')
                fields = archive.read('seat.txt').splitlines()
                if (len(fields) != 6 or fields[0] != b'TABMP-SEAT-1' or int(fields[1]) != slot
                        or int(fields[2]) != len(paths) or int(fields[4]) != target):
                    raise ValueError('Seat belongs to another room')
                archive.writestr('public.txt', spec)
        for path in paths:
            os.replace(Path(staging) / path.name, path)
    return len(paths)


def _revision(stream):
    info = os.fstat(stream.fileno())
    return info.st_dev, info.st_ino, info.st_mtime_ns, info.st_ctime_ns, info.st_size


def _rotate_guest(path, slot, ticket):
    """Replace the private handoff, never a live stream or the host's package."""
    if slot < 2 or slot > 6 or ticket.int == 0:
        raise ValueError('Invalid guest slot')
    with tempfile.TemporaryDirectory(dir=path.parent) as staging:
        tmp = Path(staging) / 'seat.zip'
        with zipfile.ZipFile(path) as source, tmp.open('xb') as stream:
            os.fchmod(stream.fileno(), 0o600)
            fields = source.read('seat.txt').splitlines()
            if len(fields) != 6 or fields[0] != b'TABMP-SEAT-1' or int(fields[1]) != slot:
                raise ValueError('Invalid guest ticket')
            fields[5] = str(ticket).encode('ascii')
            with zipfile.ZipFile(stream, 'w', zipfile.ZIP_DEFLATED, compresslevel=1) as dest:
                for info in source.infolist():
                    if info.filename == 'seat.txt':
                        dest.writestr('seat.txt', b'\n'.join(fields) + b'\n')
                    else:
                        with source.open(info) as src, dest.open(info.filename, 'w') as dst:
                            shutil.copyfileobj(src, dst, 256 * 1024)
        os.replace(tmp, path)


class _Download:
    """One claimed ZIP. Reconnecting does not restart the transfer clock."""

    def __init__(self, revision, deadline):
        self.revision, self.size = revision, revision[-1]
        self.deadline = deadline
        self.digest = None

    async def prepare(self, stream, offset):
        # Only a resumed transfer pays for the full read. Files are published
        # once, private to this lobby, and checked on the same open handle.
        if self.digest is None:
            digest = hashlib.sha256()
            while True:
                block = await asyncio.to_thread(stream.read, 256 * 1024)
                if not block:
                    break
                digest.update(block)
            if stream.tell() != self.size or _revision(stream) != self.revision:
                return False
            self.digest = digest.digest()
        stream.seek(offset)
        return True


class Invitations:
    """Allocate guest seats on this event loop. The engine alone admits players."""

    def __init__(self, seats, count, password, now):
        if not password or len(password) > 256 or any(
                c == '\ufeff' or unicodedata.category(c) == 'Cc' for c in password.decode('utf-8')):
            raise ValueError('Invalid room password')
        self.seats = seats
        self.directory = seats / 'invited'
        self.slots = range(2, count + 1)
        self.deadline = now + INVITE_SECONDS
        with (seats / 'room.log').open('rb') as log:
            for line in log.read(65536).splitlines():
                if line.startswith(b'LOBBY  '):
                    started = line[7:]
                    if not started.isdigit() or len(started) > 16:
                        raise ValueError('Invalid lobby timestamp')
                    self.deadline = min(now, int(started)) + INVITE_SECONDS
                    if self.deadline <= now:
                        raise ValueError('Lobby expired before publication')
                    break
        self.password = password
        self.code = str(secrets.randbelow(90000000) + 10000000).encode('ascii')
        self.failures = deque()
        self.reserved = {}  # slot -> (opaque client ID, expiry)
        self.downloads = {}  # slot -> source of the current claim, never a new allocation
        self.taken = set()
        self.sending = set()
        self.live = False
        self.stopped = False
        self.packaged = {}   # current ZIP credential, never a return key
        self.available = {}  # authority-confirmed guest credentials
        line = os.getenv('TABMP_EDGE_UPLINK_KBPS', '').strip()
        kbps = int(line) if len(line) <= 7 and line.isascii() and line.isdigit() else 0
        # Match the paired delivery service's live download share for
        # direct connections too. The lobby still uses the entire line.
        self.live_bytes = kbps * 25 if 1000 <= kbps <= 1_000_000 else 0

    def publish(self):
        # A lobby uses either manual guest ZIPs or automatic assignments.
        # Seat 1 stays in its original location for the host's SSH download.
        if not self.slots or not (self.seats / 'room.log').is_file() or (self.seats / 'code').exists():
            raise ValueError('Invalid invitation lobby')
        self.directory.mkdir(mode=0o700)
        try:
            for slot in self.slots:
                name = f'seat-{slot}.zip'
                os.replace(self.seats / name, self.directory / name)
            tmp = self.directory / 'code'
            with tmp.open('xb') as output:
                os.fchmod(output.fileno(), 0o600)
                output.write(self.code)
            os.replace(tmp, self.seats / 'code')
        except BaseException:
            self.close()
            raise

    def close(self):
        (self.seats / 'code').unlink(missing_ok=True)
        shutil.rmtree(self.directory, ignore_errors=True)

    def snapshot(self, frame):
        if len(frame) != 1 + len(self.slots) * 16:
            raise ValueError('Invalid guest feed')
        phase = frame[:1]
        if phase == b'F':
            self.stopped = True
            return
        if phase == b'L' and not self.live:
            return
        if phase != b'R':
            raise ValueError('Invalid guest phase')
        offers = [uuid.UUID(bytes=frame[i:i + 16]) for i in range(1, len(frame), 16)]
        tickets = [ticket for ticket in offers if ticket.int]
        if len(set(tickets)) != len(tickets):
            raise ValueError('Repeated guest credential')
        for slot, ticket in zip(self.slots, offers):
            if not ticket.int:
                self.taken.add(slot)
                self.available.pop(slot, None)
                continue
            # Never recycle the captured ZIP that authenticated a departed
            # player. Only a freshly generated authority ticket can reopen it.
            if slot in self.taken and self.packaged[slot] == ticket:
                continue
            if ticket != self.available.get(slot, self.packaged[slot]) or slot in self.taken:
                self.reserved.pop(slot, None)
                self.downloads.pop(slot, None)
            self.taken.discard(slot)
            self.available[slot] = ticket
        # An authenticated room is now in play. Keep the lobby's original
        # admission limit intact until the first verified game tick.
        self.live = True
        self.stopped = False
        self.deadline = float('inf')

    async def follow(self, feed, ready=None):
        """Read only the dedicated container pipe. EOF closes new admissions,
        leaving all existing game streams and recovery paths alone."""
        reader = asyncio.StreamReader()
        transport = None
        try:
            for slot in self.slots:
                with zipfile.ZipFile(self.directory / f'seat-{slot}.zip') as archive:
                    self.packaged[slot] = uuid.UUID(archive.read('seat.txt').splitlines()[5].decode('ascii'))
            loop = asyncio.get_running_loop()
            transport, _ = await loop.connect_read_pipe(lambda: asyncio.StreamReaderProtocol(reader), feed)
            while True:
                data = await _bounded(reader.readexactly(1 + len(self.slots) * 16), 20)
                self.snapshot(data)
                if ready is not None and not ready.done():
                    ready.set_result(True)
        except (OSError, ValueError, KeyError, zipfile.BadZipFile, asyncio.IncompleteReadError, asyncio.TimeoutError):
            print('Guest admission pipe closed', file=sys.stderr, flush=True)
        finally:
            self.stopped = True
            if ready is not None and not ready.done():
                ready.set_result(False)
            if transport is not None:
                transport.close()

    def allocate(self, address, operation, code, owner, password, now):
        # All admission decisions, including starting a download, run without
        # yielding. Limit the size and lifetime of the failed-attempt list.
        while self.failures and now - self.failures[0][0] >= 30:
            self.failures.popleft()
        if len(self.failures) >= 64 or sum(ip == address for _, ip in self.failures) >= 6:
            return THROTTLED, 0
        if not (secrets.compare_digest(code, self.code) & secrets.compare_digest(password, self.password)):
            self.failures.append((now, address))
            return DENIED, 0
        if operation not in (CHECK, CLAIM, RELEASE, RESUME) or not any(owner):
            return DENIED, 0
        if self.stopped or now >= self.deadline:
            return CLOSED, 0
        if not self.live:
            # The original lobby has no ticket recycling. TAKEN describes
            # its first admissions only, never a replacement generation.
            try:
                with (self.seats / 'room.log').open('rb') as log:
                    data = log.read(65537)
            except OSError:
                return RETRY, 0
            if len(data) > 65536 or not data.endswith(b'\n'):
                return RETRY, 0
            for line in data.splitlines():
                if line.startswith(b'COMPLETE'):
                    return CLOSED, 0
                if line.startswith(b'TAKEN'):
                    fields = line.split()
                    if len(fields) != 2 or fields[1] not in (b'1', b'2', b'3', b'4', b'5', b'6'):
                        return RETRY, 0
                    self.taken.add(int(fields[1]))
        existing = None
        for slot, (client, expires) in list(self.reserved.items()):
            if slot in self.taken:
                if owner == client:
                    return CLOSED, 0
            elif expires <= now and slot not in self.sending:
                del self.reserved[slot]
                self.downloads.pop(slot, None)
            elif owner == client:
                existing = slot
        if existing in self.sending:
            return RETRY, 0
        if operation == RESUME:
            return (OK, existing) if existing else (CLOSED, 0)
        if operation == RELEASE:
            if existing:
                del self.reserved[existing]
                self.downloads.pop(existing, None)
            return OK, existing or 0
        slot = existing or next((s for s in self.slots if s not in self.reserved
                                 and s not in self.taken and s not in self.sending), 0)
        if not slot:
            return FULL, 0
        if operation == CLAIM:
            self.reserved[slot] = (owner, now + RESERVE_SECONDS)
            self.downloads.pop(slot, None)
        return OK, slot

    async def respond(self, incoming, outgoing, address):
        header = await _bounded(incoming.readexactly(REQUEST.size), HANDSHAKE_SECONDS)
        operation, code, owner, size = REQUEST.unpack(header)
        if not 1 <= size <= 256:
            outgoing.write(REPLY.pack(DENIED, 0, 0))
            return
        password = await _bounded(incoming.readexactly(size), HANDSHAKE_SECONDS)
        offset = 0
        if operation == RESUME:
            requested, total, offset = RANGE.unpack(
                await _bounded(incoming.readexactly(RANGE.size), HANDSHAKE_SECONDS))
        loop = asyncio.get_running_loop()
        now = loop.time()
        status, slot = self.allocate(address, operation, code, owner, password, now)
        if status != OK or operation not in (CLAIM, RESUME):
            outgoing.write(REPLY.pack(status, 0, 0))
            return
        if operation == RESUME:
            source = self.downloads.get(slot)
            if (requested != slot or source is None or now >= source.deadline
                    or total != source.size or offset >= total):
                outgoing.write(REPLY.pack(CLOSED, 0, 0))
                return
        path = self.directory / f'seat-{slot}.zip'
        if self.live and self.packaged[slot] != self.available[slot]:
            ticket = self.available[slot]
            self.sending.add(slot)
            try:
                # Only a new generation needs a repack. Keep the TLS and
                # room traffic responsive, then re-check the reservation.
                await asyncio.to_thread(_rotate_guest, path, slot, ticket)
                self.packaged[slot] = ticket
            except (OSError, ValueError, KeyError, zipfile.BadZipFile):
                self.reserved.pop(slot, None)
                outgoing.write(REPLY.pack(RETRY, 0, 0))
                return
            finally:
                self.sending.discard(slot)
            if self.stopped or self.available.get(slot) != ticket or slot not in self.reserved:
                outgoing.write(REPLY.pack(CLOSED, 0, 0))
                return
        try:
            stream = path.open('rb')
        except OSError:
            if operation == CLAIM:
                self.reserved.pop(slot)
            outgoing.write(REPLY.pack(RETRY if operation == CLAIM else CLOSED, 0, 0))
            return
        with stream:
            revision = _revision(stream)
            size = revision[-1]
            if operation == CLAIM:
                if not 1 <= size <= MAX_ZIP:
                    self.reserved.pop(slot)
                    outgoing.write(REPLY.pack(RETRY, 0, 0))
                    return
                source = _Download(revision, min(self.deadline, now + DOWNLOAD_SECONDS))
                self.downloads[slot] = source
            elif revision != source.revision:
                outgoing.write(REPLY.pack(CLOSED, 0, 0))
                return
            self.sending.add(slot)
            ready = False
            try:
                header = REPLY.pack(OK, slot, size)
                if operation == RESUME:
                    if not await _bounded(source.prepare(stream, offset), source.deadline - loop.time()):
                        outgoing.write(REPLY.pack(CLOSED, 0, 0))
                        return
                    header += source.digest
                ready = True
                outgoing.write(header)
                # Avoid stalling active game traffic on disk I/O or a slow guest.
                return await _bounded(self.download(stream, outgoing, size - offset), source.deadline - loop.time())
            finally:
                self.sending.discard(slot)
                # The same client can retry a partial transfer; a crashed
                # launcher cannot hold a slot for the rest of the lobby.
                if ready and self.downloads.get(slot) is source:
                    self.reserved[slot] = (owner, loop.time() + RESERVE_SECONDS)

    async def download(self, stream, outgoing, remaining):
        # Keep large saves within the existing seven-minute transfer
        # deadline, even if the nominal share would be too small.
        minimum = remaining / (DOWNLOAD_SECONDS * .8)
        while remaining:
            paced = self.live and self.live_bytes
            chunk = await asyncio.to_thread(stream.read, min(8192 if paced else 65536, remaining))
            if not chunk:
                return False
            if paced:
                # No accumulated burst after a stall. The rate tracks the
                # number of concurrent claims, including resumed downloads.
                rate = max(minimum, self.live_bytes / max(1, len(self.sending)))
                await asyncio.sleep(len(chunk) / rate)
            remaining -= len(chunk)
            outgoing.write(chunk)
            await _bounded(outgoing.drain(), DOWNLOAD_IDLE)
        return True


async def copy_stream(source, destination):
    while True:
        data = await _bounded(source.read(32768), IDLE_SECONDS)
        if not data:
            return
        destination.write(data)
        await _bounded(destination.drain(), 15)


async def close_stream(writer, timeout=1):
    writer.close()
    try:
        await _bounded(writer.wait_closed(), timeout)
    except asyncio.CancelledError:
        writer.transport.abort()
        raise
    except (OSError, asyncio.TimeoutError):
        writer.transport.abort()


async def session(client, context, token, target, invites=None, *, origin=None):
    loop = asyncio.get_running_loop()
    writers = []
    pumps = []
    download = None

    async def connect_bridge():
        # Register ownership before handing the result back to the caller.
        # Cancellation can coincide with completion of the legacy subtask.
        pair = await asyncio.open_connection(LOOPBACK, target, family=socket.AF_INET)
        writers.append(pair[1])
        return pair

    try:
        if origin is None:
            client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        incoming = asyncio.StreamReader()
        protocol = asyncio.StreamReaderProtocol(incoming)
        transport, _ = await loop.connect_accepted_socket(
            lambda: protocol, client, ssl=context, ssl_handshake_timeout=HANDSHAKE_SECONDS)
        outgoing = asyncio.StreamWriter(transport, protocol, incoming, loop)
        writers.append(outgoing)
        # Consume exactly the outer token. A coalesced room hello remains buffered.
        supplied = await _bounded(incoming.readexactly(TOKEN_BYTES), HANDSHAKE_SECONDS)
        if invites is not None and supplied == INVITE:
            if await invites.respond(incoming, outgoing, origin or outgoing.get_extra_info('peername')[0]):
                # drain() only signals the transport's low-water mark. The
                # last part of a ZIP may still be in TLS or socket buffers.
                download = outgoing
            await _bounded(outgoing.drain(), 5)
            return
        if origin is not None:
            return  # This endpoint cannot be used to open a game stream.
        if not secrets.compare_digest(token, supplied):
            return
        reader, writer = await _bounded(connect_bridge(), HANDSHAKE_SECONDS)
        writer.get_extra_info('socket').setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        pumps = [asyncio.create_task(copy_stream(incoming, writer)),
                 asyncio.create_task(copy_stream(reader, outgoing))]
        # The inner protocol keeps both directions open through the last ACK.
        # TLS cannot half-close. Flush both writers when either peer is done.
        await asyncio.wait(pumps, return_when=asyncio.FIRST_COMPLETED)
    except (OSError, asyncio.IncompleteReadError, asyncio.TimeoutError):
        pass  # Bad handshakes and retiring clients affect only this connection.
    finally:
        for task in pumps:
            task.cancel()
        await asyncio.gather(*pumps, return_exceptions=True)
        if not writers:
            client.close()
        await asyncio.gather(*(close_stream(w, DOWNLOAD_IDLE if w is download else 1)
                               for w in writers), return_exceptions=True)


async def serve(bind, public, port, target, seats, ready, *, managed=False, unlimited=False,
                invite_identity=None, password=None, edge_identity=None, guest_feed=None):
    """Bind a specific IPv4 address. A port of zero is for local tests only."""
    if unlimited and not managed:
        raise ValueError('--unlimited requires a managed room')
    if invite_identity is not None and (not managed or not password):
        raise ValueError('Invitations require a password and managed room')
    if (edge_identity is not None or guest_feed is not None) and invite_identity is None:
        raise ValueError('Distribution and guest admission require a managed invitation room')
    check_address(bind)
    if not 1 <= target <= 65535 or not 0 <= port <= 65535 or (not port and bind != LOOPBACK):
        raise ValueError('Invalid port')
    context, fingerprint = identity(public, unlimited=unlimited, directory=invite_identity)
    token = secrets.token_bytes(TOKEN_BYTES)
    loop = asyncio.get_running_loop()
    active = set()
    slots = asyncio.Semaphore(MAX_CONNECTIONS)
    invites = edge = follower = None

    async def entry(client, address):
        # One TLS session directly between the launcher and this host. The
        # authenticated distribution service supplies the socket peer address
        # separately, so direct and forwarded requests share the same limits.
        if invites is None or loop.time() >= invites.deadline:
            client.close()
            return
        await session(client, context, None, None, invites, origin=address)

    def retired(task):
        active.discard(task)
        slots.release()
        if not task.cancelled():
            task.result()

    async def admit(listener):
        while True:
            # Bound TLS work too, before accepting any unauthenticated socket.
            await slots.acquire()
            client, _ = await loop.sock_accept(listener)
            task = asyncio.create_task(session(client, context, token, target, invites))
            active.add(task)
            task.add_done_callback(retired)

    try:
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            listener.bind((bind, port))
            port = listener.getsockname()[1]
            if edge_identity is not None:
                from edge_link import Engine, Identity, entry_enabled
                try:
                    handler = entry if entry_enabled(edge_identity) else None
                    edge = Engine(Identity(edge_identity, False), target, entry=handler)
                    await edge.start(listener=listener, public=public)
                except (ValueError, OSError, asyncio.IncompleteReadError, asyncio.TimeoutError):
                    # The independent original entrance is still usable. Do
                    # not publish a secondary ticket before its acceptance.
                    if edge is not None:
                        await edge.close()
                    edge = None
                    print('EDGE unavailable, using direct connections', file=sys.stderr, flush=True)
            count = publish(seats, target, public, port, fingerprint, token, edge=edge)
            if invite_identity is not None:
                desk = Invitations(seats, count, password, loop.time())
                desk.publish()
                invites = desk
                if guest_feed is not None:
                    # A broken pipe at launch must not advertise a room
                    # that cannot hand out guest seats.
                    initialized = loop.create_future()
                    follower = asyncio.create_task(invites.follow(guest_feed, initialized))
                    if not await _bounded(initialized, 10):
                        raise ValueError('Guest admission feed unavailable')
            listener.listen(MAX_CONNECTIONS)
            listener.setblocking(False)
            started = loop.time()
            lifetime = None if unlimited else LIFETIME_SECONDS
            # The engine still enforces admission time and seat ownership.
            # A managed room accepts a new TLS connection on a short outage.
            accept_for = lifetime if managed else ADMISSION_SECONDS
            ready(port)
            with suppress(asyncio.TimeoutError):
                await _bounded(admit(listener), accept_for)
        # In a one-shot room the listener retires before the active players.
        if active:
            remaining = None if unlimited else max(0, started + LIFETIME_SECONDS - loop.time())
            await asyncio.wait(active, timeout=remaining)
    finally:
        remaining = list(active)
        for task in remaining:
            task.cancel()
        await asyncio.gather(*remaining, return_exceptions=True)
        if follower is not None:
            follower.cancel()
            await asyncio.gather(follower, return_exceptions=True)
        if invites is not None:
            invites.close()
        if edge is not None:
            await edge.close()


async def run(args):
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP):
        loop.add_signal_handler(sig, asyncio.current_task().cancel)
    try:
        await serve(**vars(args), ready=lambda port: print('PUBLIC', port, flush=True))
    except asyncio.CancelledError:
        pass


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--bind', required=True)
    parser.add_argument('--public', required=True)
    parser.add_argument('--port', type=int, required=True)
    parser.add_argument('--target', type=int, required=True)
    parser.add_argument('--seats', type=Path, required=True)
    parser.add_argument('--managed', action='store_true', help='Accept reconnects for a managed room')
    parser.add_argument('--unlimited', action='store_true', help='Run until the managed room shuts down')
    parser.add_argument('--invite-identity', type=Path, help='Enable managed guest invitations with a pinned certificate')
    parser.add_argument('--edge-identity', type=Path, help='Optional paired distribution node')
    parser.add_argument('--guest-feed', action='store_true', help='Follow the private authority pipe on fd 3')
    args = parser.parse_args()
    try:
        if args.invite_identity is not None:
            args.password = sys.stdin.buffer.read(257)
        args.guest_feed = os.fdopen(3, 'rb', buffering=0) if args.guest_feed else None
        asyncio.run(run(args))
    except (OSError, ValueError, KeyError, subprocess.SubprocessError, zipfile.BadZipFile):
        parser.exit(1, 'Unable to start the public room. Check addresses, ports and private packages.\n')


if __name__ == '__main__':
    main()
