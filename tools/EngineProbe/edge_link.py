"""TLS distribution for one TABMP room with a bandwidth-limited simulation host.

The hosts rendezvous on the private network and may move the mutually
authenticated link to their public addresses. The second node accepts
players only while this link is live. Optional invitation channels carry
opaque TLS to the original host, which retains admission and save ownership.
"""

import argparse
import asyncio
import base64
from collections import deque
from contextlib import suppress
from dataclasses import dataclass
import hashlib
import ipaddress
import os
from pathlib import Path
import secrets
import signal
import socket
import ssl
import stat
import struct
import sys
import time

from edge_codec import Decoder, Encoder, MAX_ENCODED, MAX_RAW


MAX_STREAMS = 18
MAX_QUEUE = 2 * 1024 * 1024
HELLO = b'TABMP-EDGE-1\n'
REVERSE = b'TABMP-EDGE-2\n'
WITH_ENTRY = b'TABMP-EDGE-3\n'
HISTORY_ALPN = 'tabmp-edge-4m-v1'
ENTRY = b'TABMP-ENTRY-1\n'
ENTRY_LIMIT = 6
ENTRY_WINDOW = 8  # At most 8 x MAX_RAW bytes in flight per download.
ENTRY_DRAIN_LIMIT = 15  # Match the launcher's per-read download deadline.
ENTRY_IDLE = 7 * 60 + 20  # No further client writes during an active seat download.
ACCEPT = b'\xa5'
HEADER = struct.Struct('!BIH')  # message, channel, payload bytes
OPEN, READY, INPUT, RAW, SHARED, CLOSE, PULSE, DELIVERED = range(1, 9)
EXCEPTIONS = (OSError, asyncio.TimeoutError, asyncio.IncompleteReadError, ValueError)
PRIVATE = ipaddress.IPv4Network('100.64.0.0/10')
IDLE = 630
LINK_DEAD = 15
DRAIN_LIMIT = 8


def note(message):
    print('EDGE', message, file=sys.stderr, flush=True)


def _read(directory, name):
    path = directory / name
    info = path.lstat()
    if (not stat.S_ISREG(info.st_mode) or info.st_uid != os.getuid() or
            info.st_nlink != 1 or info.st_mode & 0o077 or not 0 < info.st_size <= 16384):
        raise ValueError('Expected a private edge configuration file')
    return path


@dataclass(frozen=True)
class Profile:
    public: str
    edge: str
    engine: str
    game_port: int
    link_port: int

    @classmethod
    def read(cls, directory):
        info = directory.lstat()
        if (not stat.S_ISDIR(info.st_mode) or stat.S_IMODE(info.st_mode) != 0o700 or
                info.st_uid != os.getuid()):
            raise ValueError('Expected a private edge directory')
        raw = _read(directory, 'profile.txt').read_bytes()
        if len(raw) > 128 or not raw.startswith(HELLO):
            raise ValueError('Invalid edge configuration')
        public, edge, engine, port, link, end = raw[len(HELLO):].decode('ascii').split('\n')
        addresses = [ipaddress.IPv4Address(x) for x in (public, edge, engine)]
        ports = [int(port), int(link)]
        if (end or not addresses[0].is_global or addresses[0].is_multicast or addresses[0].is_reserved
                or not all(x in PRIVATE for x in addresses[1:]) or edge == engine
                or [str(x) for x in addresses] != [public, edge, engine]
                or [str(n) for n in ports] != [port, link] or port == link
                or not all(1 <= n <= 65535 for n in ports)):
            raise ValueError('Invalid edge addresses or ports')
        return cls(public, edge, engine, *ports)

    def describe(self):
        return f'{self.public}\n{self.edge}\n{self.game_port}\n'.encode('ascii')


class Identity:
    def __init__(self, directory, gateway):
        self.profile = Profile.read(directory)
        self.bbr = _prefer_bbr(directory)
        self.engine_public = _public_engine(directory, self.profile)
        cert = _read(directory, 'cert.pem')
        key = _read(directory, 'key.pem')
        peer = _read(directory, 'peer.pem')
        self.peer = ssl.PEM_cert_to_DER_cert(peer.read_text(encoding='ascii'))
        own = ssl.PEM_cert_to_DER_cert(cert.read_text(encoding='ascii'))
        if own == self.peer:
            raise ValueError('The two nodes must have separate identities')
        self.fingerprint = hashlib.sha256(own if gateway else self.peer).hexdigest().upper()
        method = ssl.PROTOCOL_TLS_SERVER if gateway else ssl.PROTOCOL_TLS_CLIENT
        self.context = ssl.SSLContext(method)
        self.context.minimum_version = ssl.TLSVersion.TLSv1_2
        self.context.load_cert_chain(cert, key, password=b'')
        self.context.load_verify_locations(cafile=str(peer))
        self.context.verify_mode = ssl.CERT_REQUIRED
        # Only the paired nodes negotiate the larger E1 history. Older
        # nodes omit ALPN and keep using the original 1 MiB window.
        if ssl.HAS_ALPN:
            self.context.set_alpn_protocols([HISTORY_ALPN])
        if gateway:
            self.players = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
            self.players.minimum_version = ssl.TLSVersion.TLSv1_2
            self.players.load_cert_chain(cert, key, password=b'')

    def check(self, writer, host):
        tls = writer.get_extra_info('ssl_object')
        if (writer.get_extra_info('peername')[0] != host or tls is None or
                not secrets.compare_digest(tls.getpeercert(binary_form=True), self.peer)):
            raise ValueError('Unexpected edge peer')


def _configure(writer):
    writer.get_extra_info('socket').setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)


def _public_engine(directory, profile):
    """A callback address is local policy, never supplied by the remote end."""
    try:
        text = _read(directory, 'engine-public').read_bytes().decode('ascii').strip()
        address = ipaddress.IPv4Address(text)
        if (str(address) == text and text != profile.public and address.is_global
                and not address.is_multicast and not address.is_reserved):
            return text
    except FileNotFoundError:
        return None
    except (OSError, ValueError):
        pass
    note('ignoring invalid engine-public preference')
    return None


def _prefer_bbr(directory):
    """An optional local preference. Never change the host's default."""
    try:
        mode = _read(directory, 'tcp-congestion').read_bytes().strip()
        if mode in (b'system', b'bbr'):
            return mode == b'bbr'
    except FileNotFoundError:
        return False
    except (OSError, ValueError):
        pass
    note('ignoring invalid tcp-congestion preference')
    return False


def entry_enabled(directory):
    try:
        return _read(directory, 'entry-enabled').read_bytes().strip() == b'1'
    except FileNotFoundError:
        return False
    except (OSError, ValueError):
        note('ignoring invalid entry preference')
        return False


class _Uplink:
    """One byte budget on the paired engine socket, shared by all seats."""

    @classmethod
    def configured(cls, writer):
        value = os.getenv('TABMP_EDGE_UPLINK_KBPS', '').strip()
        if value in ('', '0'):
            return None
        if (not 4 <= len(value) <= 7 or not value.isascii() or not value.isdigit()
                or not 1000 <= int(value) <= 1_000_000):
            note('ignoring invalid TABMP_EDGE_UPLINK_KBPS')
            return None
        kbps = int(value)
        # Also bound kernel bursts after a loss or a TLS flush. This is
        # only a ceiling, never a substitute for TCP congestion control.
        # Linux asm-generic/socket.h uses 47 on the two deployment ABIs.
        pacing = False
        if sys.platform.startswith('linux'):
            option = getattr(socket, 'SO_MAX_PACING_RATE', None)
            if option is None and os.uname().machine in ('x86_64', 'aarch64'):
                option = 47
            if option is not None:
                try:
                    writer.get_extra_info('socket').setsockopt(socket.SOL_SOCKET, option, kbps * 117)
                    pacing = True
                except (OSError, AttributeError):
                    pass
        note(f'uplinkKbps={kbps} gameBudgetKbps={kbps * 88 // 100} '
             f'liveEntryKbps={kbps // 5} kernelPacing={int(pacing)}')
        return cls(kbps)

    def __init__(self, kbps):
        # Decimal line rate in kbit/s. Leave room for TCP, TLS and control
        # traffic. Ordinary 30 Hz updates fit in one game read at 5 Mbit/s.
        self.rate = kbps * 110  # bytes/s at 88% of the uplink
        self.entry_rate = kbps * 25
        self.game_chunk = min(16384, max(4096, self.rate // 40))
        self.entry_chunk = min(8192, max(1024, self.rate // 125))
        self._lane = asyncio.Lock()
        self._downloads = asyncio.Lock()
        self._ready = self._next_entry = self._live_until = 0.0

    async def _admit(self, lead):
        # The FIFO only waits for time, never for a read, ACK or drain.
        # Leaving it and charging the actual encoded length happen in the
        # same event-loop turn. Cancelling a waiter consumes no capacity.
        async with self._lane:
            delay = self._ready - asyncio.get_running_loop().time() - lead
            if delay > 0:
                await asyncio.sleep(delay)

    async def game(self):
        # Allow one small invitation fragment's worth of lead. Do not
        # accumulate a burst allowance during idle periods.
        await self._admit(self.entry_chunk / self.rate)

    def sent(self, size, live):
        now = asyncio.get_running_loop().time()
        if live:
            self._live_until = now + .5
        self._ready = max(now, self._ready) + size / self.rate

    async def download(self, size):
        # Only one downloader may compete with games for the next turn.
        # During the lobby downloads can borrow the entire idle link.
        async with self._downloads:
            delay = min(self._next_entry, self._live_until) - asyncio.get_running_loop().time()
            if delay > 0:
                await asyncio.sleep(delay)
            await self._admit(0)
            self._next_entry = asyncio.get_running_loop().time() + size / self.entry_rate
            self.sent(size, False)


class Downstream:
    """Measure the two sending hops separately, without recording player details."""

    SAMPLE_SECONDS = .2

    def __init__(self, writer, hop, bbr):
        self.sock = writer.get_extra_info('socket')
        self.hop = hop
        self.resent = 0
        self.congested = False
        self.timer = None
        self.start_at = self.last = self.reported = time.monotonic_ns()
        self.first_sent = self.sent = None
        self.samples = self.peak_queue = self.peak_srtt = self.max_gap = 0
        if bbr:
            try:
                self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_CONGESTION, b'bbr')
            except (OSError, AttributeError):
                note(f'{hop} BBR unavailable, keeping system default')
            else:
                note(f'{hop} BBR enabled')

    def start(self):
        # Each live sender owns one timer. The link only walks all channels
        # at its normal four-second pulse, never on the packet path.
        self.start_at = self.last = self.reported = time.monotonic_ns()
        if self._capture():
            self.timer = asyncio.get_running_loop().call_later(self.SAMPLE_SECONDS, self._poll)

    def _poll(self):
        self._capture()
        self.timer = asyncio.get_running_loop().call_later(self.SAMPLE_SECONDS, self._poll)

    def close(self):
        if self.timer is not None:
            self.timer.cancel()
            self.timer = None
        self.sample()

    def _capture(self):
        if not sys.platform.startswith('linux') or not hasattr(socket, 'TCP_INFO'):
            return False
        # Linux tcp_info. Older kernels may return only the initial fields.
        try:
            info = self.sock.getsockopt(socket.IPPROTO_TCP, socket.TCP_INFO, 208)
        except (OSError, AttributeError):
            return False
        if len(info) < 104:
            return False
        now = time.monotonic_ns()
        self.max_gap = max(self.max_gap, now - self.last)
        self.last = now
        self.samples += 1
        self.total, = struct.unpack_from('=I', info, 100)  # tcpi_total_retrans
        self.queued = struct.unpack_from('=I', info, 144)[0] if len(info) >= 148 else 0
        self.peak_queue = max(self.peak_queue, self.queued)
        self.peak_srtt = max(self.peak_srtt, struct.unpack_from('=I', info, 68)[0])
        # TCP payload sent, including TLS overhead and retransmissions.
        # Do not include the TLS handshake in the first transfer rate.
        self.sent = struct.unpack_from('=Q', info, 200)[0] if len(info) >= 208 else None
        if self.samples == 1 and self.first_sent is None:
            self.first_sent = self.sent
        return True

    def sample(self):
        # A closed socket can still have a partial window worth reporting.
        self._capture()
        if not self.samples:
            return
        delta = (self.total - self.resent) & 0xffffffff
        elapsed = self.last - self.start_at
        sent = -1 if self.sent is None or self.first_sent is None else self.sent - self.first_sent
        rate = sent * 8_000_000 // elapsed if elapsed > 0 and sent >= 0 else -1
        stalled = self.peak_queue >= 16384 or self.peak_srtt >= 150000 or self.max_gap >= 500_000_000
        # A pulse alone should not fill the log during a long empty lobby.
        baseline = sent >= 1024 and self.last - self.reported >= 60_000_000_000
        if delta or stalled or self.congested or baseline:
            note(f'{self.hop} retrans={delta} total={self.total} unsent={self.queued} '
                 f'peakUnsent={self.peak_queue} peakSrttUs={self.peak_srtt} '
                 f'sentBytes={sent} kbps={rate} intervalMs={elapsed // 1_000_000} '
                 f'maxSampleGapMs={self.max_gap // 1_000_000} utcMs={time.time_ns() // 1_000_000}')
            self.reported = self.last
        self.resent = self.total
        self.congested = stalled
        self.start_at = self.last
        self.first_sent = self.sent
        self.samples = self.peak_queue = self.peak_srtt = self.max_gap = 0


async def _bounded(operation, seconds, *, opening=False):
    # On older Python versions wait_for can lose a simultaneous outer
    # cancellation and completion. A retiring channel must never go back
    # to reading until the next 630-second idle deadline.
    if hasattr(asyncio, 'timeout'):
        async with asyncio.timeout(seconds):
            return await operation
    job = asyncio.ensure_future(operation)
    returned = False
    try:
        done, _ = await asyncio.wait([job], timeout=seconds)
        if not done:
            raise asyncio.TimeoutError()
        result = job.result()
        returned = True
        return result
    finally:
        if not job.done():
            job.cancel()
            await asyncio.gather(job, return_exceptions=True)
        if not returned and not job.cancelled() and job.exception() is None and opening:
            # A TCP connection may be established in the same loop turn
            # in which its owner is cancelled. Never leave it to finalizers.
            await _close(job.result()[1])


async def _close(writer, *, timeout=1):
    if writer is None:
        return
    writer.close()
    try:
        await _bounded(writer.wait_closed(), timeout)
    except asyncio.CancelledError:
        # Another shutdown can interrupt a graceful close already in flight.
        writer.transport.abort()
        raise
    except (OSError, asyncio.TimeoutError):
        writer.transport.abort()


async def _cancel(jobs):
    jobs = list(jobs)
    for job in jobs:
        job.cancel()
    await asyncio.gather(*jobs, return_exceptions=True)


MAIN_HELLO = b'TABMP-REPAIR-MAIN-1'.ljust(32, b'\0')
COPY_HELLO = b'TABMP-REPAIR-COPY-1'.ljust(32, b'\0')
REPAIR_HEADER = struct.Struct('<QI')  # exclusive end, trailing payload size
REPAIR_CURSOR = struct.Struct('<Q')
MORE_REPAIR = 1 << 63


class RepairWindow:
    """One authenticated player's recent downstream bytes, never a second engine seat.

    The companion reports its contiguous receive cursor. A healthy path uses
    only small progress notices. Repair bytes are strictly optional and never
    enter the input mux. Drop this window on primary close or room change.
    """

    LIMIT = 1024 * 1024
    RECORDS = 768
    CHUNK = 96 * 1024
    PRIVATE_PREFIX = 1024

    def __init__(self):
        self.grant = secrets.token_bytes(32)
        self.history = deque()
        self.end = self.bytes_sent = self.copies = 0
        self.changed = asyncio.Event()
        self.worker = None

    def publish(self, block):
        start = self.end
        self.end += len(block)
        if self.end <= self.PRIVATE_PREFIX:
            return
        if start < self.PRIVATE_PREFIX:
            block = block[self.PRIVATE_PREFIX - start:]
            start = self.PRIVATE_PREFIX
        self.history.append((start, block))
        while len(self.history) > self.RECORDS or self.end - self.history[0][0] > self.LIMIT:
            self.history.popleft()
        self.changed.set()

    def suffix(self, cursor):
        if not self.history or cursor < self.history[0][0] or cursor >= self.end:
            return b''
        stop = min(self.end, cursor + self.CHUNK)
        parts = []
        for start, block in reversed(self.history):
            if start < stop:
                parts.append(block[max(0, cursor - start):stop - start])
            if start <= cursor:
                break
        return b''.join(reversed(parts))

    def close(self):
        self.grant = None
        self.history.clear()
        if self.worker is not None:
            self.worker.cancel()

    async def serve(self, reader, writer, key, bbr):
        self.worker = asyncio.current_task()
        self.grant = None  # single claim, even if the companion later fails
        cursor = sent = 0
        follow = False
        try:
            if bbr:
                with suppress(OSError, AttributeError):
                    writer.get_extra_info('socket').setsockopt(socket.IPPROTO_TCP, socket.TCP_CONGESTION, b'bbr')
            writer.write(ACCEPT)
            await _bounded(writer.drain(), DRAIN_LIMIT)
            while True:
                # No unbounded backup send queue. One notification or copy
                # may be outstanding. No need to poll an idle room.
                if self.end <= self.PRIVATE_PREFIX or cursor == self.end or (
                        self.history and cursor < self.history[0][0] and sent == self.end):
                    self.changed.clear()
                    await _bounded(self.changed.wait(), IDLE)
                # If the previous copy arrived ahead of the primary, send
                # the next available suffix immediately. Still require a
                # fresh receipt for each copy. Stop as soon as TCP catches up.
                data = self.suffix(cursor) if follow or cursor < sent else b''
                sent = cursor + len(data) if data else self.end
                writer.write(REPAIR_HEADER.pack(sent, len(data)) + data)
                await _bounded(writer.drain(), DRAIN_LIMIT)
                if data:
                    self.copies += 1
                    self.bytes_sent += len(data)
                message = await _bounded(reader.readexactly(REPAIR_CURSOR.size), DRAIN_LIMIT)
                acknowledged, = REPAIR_CURSOR.unpack(message)
                follow = bool(acknowledged & MORE_REPAIR)
                if follow and not data:
                    raise ValueError('Unexpected repair continuation')
                acknowledged &= MORE_REPAIR - 1
                if not cursor <= acknowledged <= sent or (data and acknowledged != sent):
                    raise ValueError('Invalid repair cursor')
                cursor = acknowledged
                if not data:
                    # Limit notice frequency even on a LAN.
                    await asyncio.sleep(.008)
        finally:
            self.worker = None
            note(f'repair channel={key} copies={self.copies} bytes={self.bytes_sent}')


class Channel:
    """Bounded independent writer. A slow seat never blocks the link reader."""

    def __init__(self, origin=None, *, input_key=None):
        self.queue = asyncio.Queue(384)
        self.queued = 0
        self._tail = None
        self.merged = 0
        self.origin = origin
        self.input_key = input_key
        self.credits = asyncio.BoundedSemaphore(ENTRY_WINDOW) if origin is not None else None
        self.downstream = None
        self.repair = None
        self.opened = False
        self.closed = False
        self.task = None

    def offer(self, payload, *, ready=False):
        if self.closed:
            return
        if self.queue.full() or self.queued + len(payload) > MAX_QUEUE:
            if self.downstream is not None or self.input_key is not None:
                hop = (self.downstream.hop if self.downstream is not None
                       else f'edge-to-engine channel={self.input_key}')
                reason = 'bytes' if self.queued + len(payload) > MAX_QUEUE else 'records'
                note(f'{hop} queue-drop={reason} queued={self.queued} '
                     f'blocks={self.queue.qsize()} next={len(payload)} byteLimit={MAX_QUEUE} '
                     f'blockLimit={self.queue.maxsize} merged={self.merged}')
            self.closed = True
            self.task.cancel()
            return
        self.queued += len(payload)
        # Mirror immutable records as they arrive. A congested primary can
        # already be blocked in drain(), before the primary write queue runs.
        if self.repair is not None and not ready and payload:
            self.repair.publish(bytes(payload))
        # Only a gateway's game downlink can combine already decoded bytes.
        # Leave the ready marker, short queues and per-block invitation
        # receipts alone. Never wait for a second fragment before sending.
        if self.downstream is not None and payload:
            if self._tail is not None and len(self._tail) + len(payload) <= MAX_RAW:
                self._tail.extend(payload)
                self.merged += 1
                return
            self._tail = None
            if self.queue.qsize() >= 16 and len(payload) < MAX_RAW:
                self._tail = payload = bytearray(payload)
        self.queue.put_nowait(payload)
        if not payload:
            self.closed = True

    async def flush(self, writer, delivered=None):
        timeout = DRAIN_LIMIT
        if delivered is not None:
            # Only the gateway's raw TCP writer for an invitation. TLS ends
            # at the original host. The default high-water mark lets drain()
            # leave a final partial ZIP in asyncio when the backhaul closes.
            # Return credit only once this block is in the kernel's hands.
            writer.transport.set_write_buffer_limits(high=0, low=0)
            timeout = ENTRY_DRAIN_LIMIT
        while True:
            payload = await self.queue.get()
            if not payload:
                return
            # TLS may retain the buffer after write(). Only a block still
            # owned by this queue can be extended by a concurrent offer.
            if payload is self._tail:
                self._tail = None
            self.queued -= len(payload)
            writer.write(payload)
            await _bounded(writer.drain(), timeout)
            if delivered is not None:
                delivered()


class Link:
    """One ordered history per link and independent duplex channels per seat.

    Only game bytes from the fixed loopback bridge can enter the history.
    Player input, bootstrap, tickets and the first bytes of each connection
    are always separate. Never wait for another seat to receive a full frame.
    """

    def __init__(self, reader, writer, *, target=None, bbr=False, entry=None):
        self.reader, self.writer, self.target = reader, writer, target
        self.engine = target is not None
        self.entry = entry
        # Check the actual data stream on every connection. A callback or
        # a reconnect may have negotiated differently from the control hop.
        tls = writer.get_extra_info('ssl_object')
        extended = ssl.HAS_ALPN and tls is not None and tls.selected_alpn_protocol() == HISTORY_ALPN
        self.codec = (Encoder if self.engine else Decoder)(extended_history=extended)
        if self.engine:
            note(f'historyMiB={4 if extended else 1}')
        self.channels = {}
        self.highest = 0
        self.raw = self.encoded = self.connections = 0
        self.stopping = False
        self.uplink = _Uplink.configured(writer) if self.engine else None
        _configure(writer)
        self.bbr = bbr
        self.downstream = Downstream(writer, 'engine-to-edge', bbr) if self.engine else None

    def send(self, kind, key=0, data=b''):
        if self.stopping:
            raise ConnectionError('Edge link closed')
        try:
            self.writer.write(HEADER.pack(kind, key, len(data)) + data)
        except Exception:
            # Never leave a missing dictionary entry on an otherwise live link.
            self.writer.transport.abort()
            raise

    async def pulse(self):
        while True:
            await asyncio.sleep(4)
            self.send(PULSE)
            if self.downstream:
                self.downstream.sample()
            else:
                for channel in self.channels.values():
                    if channel.downstream:
                        channel.downstream.sample()
            await _bounded(self.writer.drain(), DRAIN_LIMIT)

    async def forward(self, key, reader):
        prefix = 1024
        budget = self.uplink
        chunk = budget.game_chunk if budget else MAX_RAW
        batch = 0
        while True:
            block = await _bounded(reader.read(chunk), IDLE)
            if not block:
                return
            if self.engine:
                if budget:
                    # Yield even when a backlog of cheap references fits
                    # the budget and both read() and drain() stay ready.
                    if batch == 8:
                        await asyncio.sleep(0)
                        batch = 0
                    batch += 1
                    await budget.game()
                    before = self.encoded
                self.raw += len(block)
                if prefix:
                    n = min(prefix, len(block))
                    self.send(RAW, key, block[:n])
                    self.encoded += HEADER.size + n
                    block = block[n:]
                    prefix -= n
                if block:
                    # No await between encoding and write. The peer must
                    # decode these records in precisely the same order.
                    if len(block) >= 128:
                        coded = self.codec.encode(block)
                        self.send(SHARED, key, coded)
                    else:
                        coded = block
                        self.send(RAW, key, coded)
                    self.encoded += HEADER.size + len(coded)
                if budget:
                    budget.sent(self.encoded - before, len(block) >= 128)
            else:
                self.send(INPUT, key, block)
            await _bounded(self.writer.drain(), DRAIN_LIMIT)

    async def forward_entry(self, key, channel, reader):
        # The original host terminates the client's TLS. Never share, inspect
        # or cache these bytes. The player sends one small request per TLS
        # connection. In the reverse direction a ZIP can be hundreds of MiB.
        allowance = 65536
        chunk = self.uplink.entry_chunk if self.uplink else MAX_RAW
        while True:
            if self.engine:
                await _bounded(channel.credits.acquire(), ENTRY_DRAIN_LIMIT)
            # A guest does not need to write anything during a large download.
            # Only the response direction expects regular progress.
            block = await _bounded(reader.read(chunk), 20 if self.engine else ENTRY_IDLE)
            if not block:
                return
            if not self.engine:
                allowance -= len(block)
                if allowance < 0:
                    return
            elif self.uplink:
                await self.uplink.download(HEADER.size + len(block))
            self.send(RAW if self.engine else INPUT, key, block)
            await _bounded(self.writer.drain(), DRAIN_LIMIT)

    async def run_channel(self, key, channel, reader=None, writer=None):
        jobs = []
        local = remote = None
        entry = channel.origin is not None
        try:
            if channel.downstream:
                channel.downstream.start()
            if self.engine:
                if entry:
                    # Only an in-process invitation handler. No routable
                    # destination and no second connection to the game port.
                    local, remote = socket.socketpair()
                    local.setblocking(False)
                    remote.setblocking(False)
                    reader, writer = await _bounded(
                        asyncio.open_connection(sock=local), 3, opening=True)
                    local = None  # owned by writer
                    jobs.append(asyncio.create_task(self.entry(remote, channel.origin)))
                else:
                    reader, writer = await _bounded(
                        asyncio.open_connection('127.0.0.1', self.target, family=socket.AF_INET), 3, opening=True)
                    _configure(writer)
                channel.opened = True
                self.send(READY, key)
            else:
                self.send(OPEN, key, socket.inet_aton(channel.origin) if entry else b'')
                # No client data reaches the engine before this handshake.
                marker = await _bounded(channel.queue.get(), 4)
                if marker != ACCEPT:
                    return
                channel.queued -= 1
                writer.write(marker if channel.repair is None else marker + channel.repair.grant)
                await _bounded(writer.drain(), DRAIN_LIMIT)
            if not entry:
                self.connections += 1
            delivered = (lambda: self.send(DELIVERED, key)) if entry and not self.engine else None
            upstream = self.forward_entry(key, channel, reader) if entry else self.forward(key, reader)
            # Let the stream drain even when the local TLS responder has
            # already finished writing the complete reply into the socket.
            pumps = [asyncio.create_task(channel.flush(writer, delivered)), asyncio.create_task(upstream)]
            jobs.extend(pumps)
            await asyncio.wait(pumps, return_when=asyncio.FIRST_COMPLETED)
        except EXCEPTIONS:
            pass
        finally:
            self.channels.pop(key, None)
            if channel.repair is not None:
                channel.repair.close()
            if channel.downstream:
                channel.downstream.close()
            if not self.stopping:
                with suppress(OSError):
                    self.send(CLOSE, key)
            await _cancel(jobs)
            if self.engine:
                await _close(writer)
            if local is not None:
                local.close()
            if remote is not None:
                remote.close()

    def entry_full(self):
        # A check can finish and a claim arrive in the same batch of link
        # records. CLOSE marks the stream closed synchronously; its writer
        # may still need a turn to flush and remove it. Count only live
        # requests here, and keep every draining stream in MAX_STREAMS.
        return sum(ch.origin is not None and not ch.closed
                   for ch in self.channels.values()) >= ENTRY_LIMIT

    async def accept_entry(self, reader, writer):
        if (self.stopping or len(self.channels) >= MAX_STREAMS or self.highest == 0xffffffff or
                self.entry_full()):
            return
        # The peer comes from accept(), not from a player-supplied header.
        # The paired link authenticates the sender of OPEN at the engine.
        self.highest += 1
        key = self.highest
        channel = self.channels[key] = Channel(writer.get_extra_info('peername')[0])
        channel.task = asyncio.current_task()
        await self.run_channel(key, channel, reader, writer)

    async def accept_player(self, reader, writer, token, *, via='local'):
        supplied = await _bounded(reader.readexactly(32), 5)
        mode = None
        if supplied in (MAIN_HELLO, COPY_HELLO) and not secrets.compare_digest(supplied, token):
            mode = supplied
            supplied = await _bounded(reader.readexactly(32), 5)
        if mode == COPY_HELLO:
            if self.stopping or not secrets.compare_digest(token, supplied):
                return
            grant = await _bounded(reader.readexactly(32), 3)
            for number, active in self.channels.items():
                repair = active.repair
                if (repair is not None and repair.grant is not None and
                        not active.closed and secrets.compare_digest(grant, repair.grant)):
                    await repair.serve(reader, writer, number, self.bbr)
                    return
            return
        if (not secrets.compare_digest(token, supplied) or self.stopping or
                len(self.channels) >= MAX_STREAMS or self.highest == 0xffffffff):
            return
        self.highest += 1
        key = self.highest
        channel = self.channels[key] = Channel()
        if mode == MAIN_HELLO:
            channel.repair = RepairWindow()
        channel.task = asyncio.current_task()
        channel.downstream = Downstream(writer, f'edge-to-player path={via} channel={key}', self.bbr)
        await self.run_channel(key, channel, reader, writer)

    async def receive(self):
        batch_bytes = batch_records = 0
        while True:
            header = await _bounded(self.reader.readexactly(HEADER.size), LINK_DEAD)
            kind, key, size = HEADER.unpack(header)
            if kind == PULSE and not key and not size:
                continue
            if not key or size > MAX_ENCODED:
                raise ValueError('Invalid edge header')
            if self.engine and kind == OPEN and (not size or size == 4 and self.entry is not None):
                if key != self.highest + 1:
                    raise ValueError('Invalid edge channel number')
                self.highest = key
                origin = socket.inet_ntoa(await _bounded(self.reader.readexactly(4), LINK_DEAD)) if size else None
                if len(self.channels) >= MAX_STREAMS or (size and self.entry_full()):
                    self.send(CLOSE, key)
                else:
                    channel = self.channels[key] = Channel(origin, input_key=None if origin else key)
                    channel.task = asyncio.create_task(self.run_channel(key, channel))
                continue
            if key > self.highest:
                raise ValueError('Unopened edge channel')
            channel = self.channels.get(key)
            if self.engine and kind == DELIVERED and not size and self.entry is not None:
                if channel is not None:
                    if channel.origin is None or not channel.opened:
                        raise ValueError('Unexpected entry receipt')
                    channel.credits.release()
                continue
            if kind == CLOSE and not size:
                if channel is not None:
                    channel.offer(b'')
                continue
            if not self.engine and kind == READY and not size:
                if channel is not None:
                    if channel.opened:
                        raise ValueError('Duplicate edge ready')
                    channel.opened = True
                    channel.offer(ACCEPT, ready=True)
                continue
            if (not size or kind not in ((INPUT,) if self.engine else (SHARED, RAW))
                    or (size > MAX_RAW and kind != SHARED)):
                raise ValueError('Invalid edge record')
            block = await _bounded(self.reader.readexactly(size), LINK_DEAD)
            # Decode even if the destination has disconnected. A later
            # record for another channel can still reference these bytes.
            if kind == SHARED:
                if channel is not None and channel.origin is not None:
                    raise ValueError('Unexpected shared invitation data')
                block = self.codec.decode(block)
            if channel is not None:
                if not channel.opened:
                    raise ValueError('Unconfirmed edge channel')
                channel.offer(block)
            # Buffered reads can complete synchronously. A burst of small ACKs
            # can exhaust the record limit just as replay data can exhaust
            # the byte limit. Give writers on either side a turn to drain.
            batch_bytes += len(block)
            batch_records += 1
            if batch_bytes >= 256 * 1024 or batch_records >= 64:
                batch_bytes = batch_records = 0
                await asyncio.sleep(0)

    async def run(self, *, listeners_own_clients=False):
        jobs = [asyncio.create_task(self.receive()), asyncio.create_task(self.pulse())]
        try:
            if self.downstream:
                self.downstream.start()
            done, _ = await asyncio.wait(jobs, return_when=asyncio.FIRST_COMPLETED)
            for task in done:
                task.result()
        finally:
            self.stopping = True
            if self.downstream:
                self.downstream.close()
            await _cancel(jobs)
            # The gateway must retire both listeners before waiting for any
            # player's TLS shutdown. Their accept tasks own every client,
            # including those still in the middle of a handshake.
            if not listeners_own_clients:
                await _cancel(ch.task for ch in self.channels.values())
                self.channels.clear()
            if self.engine:
                note(f'sessions={self.connections} raw={self.raw} encoded={self.encoded}')


async def _server_stream(client, context, timeout=5):
    # The distribution node is always the TLS server, even when it initiated
    # the underlying TCP connection. Keep the existing certificate purposes.
    loop = asyncio.get_running_loop()
    reader = asyncio.StreamReader()
    protocol = asyncio.StreamReaderProtocol(reader)
    client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    transport, _ = await loop.connect_accepted_socket(
        lambda: protocol, client, ssl=context, ssl_handshake_timeout=timeout)
    return reader, asyncio.StreamWriter(transport, protocol, reader, loop)


async def _is_entry(client):
    """Leave normal game TLS completely untouched, even with a split hello."""
    loop = asyncio.get_running_loop()
    fd = client.fileno()
    readable = asyncio.Event()
    loop.add_reader(fd, readable.set)
    try:
        await readable.wait()
    finally:
        loop.remove_reader(fd)
    if client.recv(1, socket.MSG_PEEK) != ENTRY[:1]:
        return False
    pending = ENTRY
    while pending:
        part = await loop.sock_recv(client, len(pending))
        if not part or not pending.startswith(part):
            raise ValueError('Unrecognized entry marker')
        pending = pending[len(part):]
    return True


class Listener:
    """Bound handshakes as well as established channels on an explicit IPv4."""

    def __init__(self, address, port, context, handler, limit, peer=None, entry=None):
        self.active = set()
        self.context, self.handler, self.peer = context, handler, peer
        self.entry = entry
        self.slots = asyncio.Semaphore(limit)
        self.socket = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        try:
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            self.socket.bind((address, port))
            self.socket.listen(limit)
            self.socket.setblocking(False)
        except BaseException:
            self.socket.close()
            raise

    async def serve(self, client):
        writer = None
        close_timeout = 1
        try:
            if self.entry is not None and await _bounded(_is_entry(client), 5):
                reader, writer = await _bounded(asyncio.open_connection(sock=client), 3, opening=True)
                _configure(writer)
                await self.entry(reader, writer)
            else:
                reader, writer = await _server_stream(client, self.context)
                await self.handler(reader, writer)
        except asyncio.CancelledError:
            # A cancelled player must not hold up the next engine pairing.
            # Keep normal closes and the paired control listener unchanged.
            if self.peer is None:
                close_timeout = .1
            raise
        except EXCEPTIONS:
            pass
        finally:
            if writer is None:
                client.close()
            else:
                await _close(writer, timeout=close_timeout)

    def retired(self, task):
        self.active.discard(task)
        self.slots.release()
        if not task.cancelled() and task.exception() is not None:
            note('connection failed')

    async def accept(self):
        loop = asyncio.get_running_loop()
        try:
            while True:
                await self.slots.acquire()
                client, peer = await loop.sock_accept(self.socket)
                if self.peer and self.peer != peer[0]:
                    client.close()
                    self.slots.release()
                    continue
                task = asyncio.create_task(self.serve(client))
                self.active.add(task)
                task.add_done_callback(self.retired)
        finally:
            self.socket.close()
            await _cancel(self.active)


class Gateway:
    """The public-facing service holds no map, seat file or room password."""

    def __init__(self, identity, bind):
        self.identity, self.bind = identity, bind
        self.current = None

    async def attach(self, reader, writer):
        cfg = self.identity.profile
        self.identity.check(writer, cfg.engine)
        if self.current is not None:
            return
        # Validate both ends' advertised endpoints before releasing the ticket.
        expected = HELLO + cfg.describe()
        data = await _bounded(reader.readexactly(len(expected) + 32), 5)
        if self.current is not None:
            return
        token = data[len(expected):]
        if data.startswith((expected, WITH_ENTRY + cfg.describe())):
            await self.room(reader, writer, token, 'netbird', entry=data.startswith(WITH_ENTRY))
        elif self.identity.engine_public and data.startswith(REVERSE + cfg.describe()):
            # Only a mutually authenticated engine can request this. The
            # address is fixed by the administrator on both ends. The four
            # bytes below are an assertion, never a connection destination.
            check = await _bounded(reader.readexactly(4), 2)
            if check != ipaddress.IPv4Address(self.identity.engine_public).packed:
                return
            await self.callback(writer, token)

    async def callback(self, control, token):
        cfg, engine = self.identity.profile, self.identity.engine_public
        client = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        writer = None
        try:
            client.setblocking(False)
            client.bind((self.bind, 0))
            await _bounded(asyncio.get_running_loop().sock_connect(client, (engine, cfg.game_port)), 2)
            control.write(ACCEPT)
            await _bounded(control.drain(), 1)
            reader, writer = await _server_stream(client, self.identity.context, 3)
            self.identity.check(writer, engine)
            expected = cfg.describe() + token
            greeting = await _bounded(reader.readexactly(len(HELLO) + len(expected)), 3)
            if (not greeting.startswith((HELLO, WITH_ENTRY)) or
                    not secrets.compare_digest(greeting[len(HELLO):], expected)):
                return
            control.close()
            await self.room(reader, writer, token, 'public', entry=greeting.startswith(WITH_ENTRY))
        finally:
            if writer is None:
                client.close()
            else:
                await _close(writer)

    async def room(self, reader, writer, token, route, *, entry=False):
        if self.current is not None:
            return
        cfg = self.identity.profile
        note('data path=' + route)
        mux = self.current = Link(reader, writer, bbr=self.identity.bbr)
        listeners, jobs = [], []

        async def seat(client, outgoing):
            local = outgoing.get_extra_info('sockname')
            via = 'netbird' if local and local[0] == cfg.edge else 'public'
            await mux.accept_player(client, outgoing, token, via=via)

        try:
            for ip in (cfg.edge, self.bind):
                admission = mux.accept_entry if entry and ip == self.bind else None
                listeners.append(Listener(ip, cfg.game_port, self.identity.players, seat, MAX_STREAMS,
                                          entry=admission))
            jobs = [asyncio.create_task(listener.accept()) for listener in listeners]
            writer.write(ACCEPT)
            await _bounded(writer.drain(), 3)
            note('room ready')
            jobs.append(asyncio.create_task(mux.run(listeners_own_clients=True)))
            done, _ = await asyncio.wait(jobs, return_when=asyncio.FIRST_COMPLETED)
            for task in done:
                task.result()
        finally:
            mux.stopping = True
            for listener in listeners:
                listener.socket.close()
            try:
                await _cancel(jobs)
            finally:
                self.current = None
                note('room closed')

    async def serve(self):
        cfg = self.identity.profile
        listener = Listener(cfg.edge, cfg.link_port, self.identity.context, self.attach, 3, cfg.engine)
        note('waiting for paired engine')
        await listener.accept()


class Engine:
    """Keep the original host reachable even if the distribution node is down."""

    def __init__(self, identity, target, *, entry=None):
        self.identity, self.target = identity, target
        self.entry = entry
        self.token = secrets.token_bytes(32)
        self.job = None
        self.online = asyncio.Event()
        self.current = None

    def ticket(self):
        return (self.identity.profile.describe() + self.identity.fingerprint.encode('ascii') + b'\n'
                + base64.b64encode(self.token) + b'\n')

    async def _control(self):
        cfg = self.identity.profile
        return await _bounded(asyncio.open_connection(
            cfg.edge, cfg.link_port, ssl=self.identity.context, ssl_handshake_timeout=3,
            local_addr=(cfg.engine, 0), server_hostname='tabmp-room', family=socket.AF_INET), 4, opening=True)

    async def _accept(self, listener):
        # The room has not admitted players yet. Stop consuming the socket
        # before publishing invitations. No public listener stays reserved
        # for control connections once the room is running.
        loop = asyncio.get_running_loop()
        while True:
            client, peer = await loop.sock_accept(listener)
            if peer[0] == self.identity.profile.public:
                break
            client.close()
            await asyncio.sleep(0)
        try:
            return await _bounded(asyncio.open_connection(
                sock=client, ssl=self.identity.context, ssl_handshake_timeout=3,
                server_hostname='tabmp-room'), 4, opening=True)
        except BaseException:
            client.close()
            raise

    async def connect(self, listener=None):
        cfg = self.identity.profile
        reader, writer = await self._control()
        try:
            self.identity.check(writer, cfg.edge)
            if listener is not None:
                writer.write(REVERSE + cfg.describe() + self.token +
                             ipaddress.IPv4Address(self.identity.engine_public).packed)
                await _bounded(writer.drain(), 2)
                if await _bounded(reader.readexactly(1), 3) != ACCEPT:
                    raise ValueError('Public route not confirmed')
                control = writer
                reader, writer = await _bounded(self._accept(listener), 5, opening=True)
                # Only the new, separately authenticated data stream is
                # retained. Its lifetime is independent of the rendezvous.
                control.close()
                self.identity.check(writer, cfg.public)
            hello = WITH_ENTRY if self.entry is not None else HELLO
            writer.write(hello + cfg.describe() + self.token)
            await _bounded(writer.drain(), 3)
            if await _bounded(reader.readexactly(1), 4) != ACCEPT:
                raise ValueError('Distribution node did not confirm')
            note('data path=' + ('public' if listener is not None else 'netbird'))
            return Link(reader, writer, target=self.target, bbr=self.identity.bbr, entry=self.entry)
        except BaseException:
            await _close(writer)
            raise

    async def hold(self, link):
        delay = 0.25
        while True:
            if link is not None:
                self.current = link
                self.online.set()
                note('link ready')
                try:
                    with suppress(*EXCEPTIONS):
                        await link.run()
                finally:
                    self.online.clear()
                    self.current = None
                    await _close(link.writer)
                    link = None
            await asyncio.sleep(delay)
            try:
                link = await self.connect()
                delay = 0.25
            except EXCEPTIONS:
                delay = min(5, delay * 2)

    async def start(self, *, listener=None, public=None):
        link = None
        if (listener is not None and public is not None and public == self.identity.engine_public
                and listener.getsockname()[1] == self.identity.profile.game_port and hasattr(asyncio, 'timeout')):
            try:
                # Bound this first attempt so a blocked public port cannot
                # consume the room's start deadline. On a later outage hold()
                # dials over the private path without touching the listener.
                listener.listen(MAX_STREAMS)
                listener.setblocking(False)
                async with asyncio.timeout(7):
                    link = await self.connect(listener)
            except EXCEPTIONS:
                note('public path unavailable, trying NetBird')
        if link is None:
            link = await self.connect()
        self.job = asyncio.create_task(self.hold(link))
        try:
            await self.online.wait()
        except BaseException:
            await self.close()
            await _close(link.writer)
            raise

    async def close(self):
        if self.job is not None:
            await _cancel([self.job])
            self.job = None


async def run(directory, bind):
    ip = ipaddress.IPv4Address(bind)
    if ip.is_unspecified or ip.is_multicast or ip.is_reserved or str(ip) != bind:
        raise ValueError('Expected an explicit local interface')
    gateway = Gateway(Identity(directory, True), bind)
    if bind == gateway.identity.profile.edge:
        raise ValueError('Player interfaces must differ')
    loop = asyncio.get_running_loop()
    for sig in (signal.SIGINT, signal.SIGTERM):
        loop.add_signal_handler(sig, asyncio.current_task().cancel)
    with suppress(asyncio.CancelledError):
        await gateway.serve()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('command', choices=['serve'])
    parser.add_argument('--identity', type=Path, required=True)
    parser.add_argument('--bind', required=True, help='Local IPv4 for the public-facing interface')
    args = parser.parse_args()
    try:
        asyncio.run(run(args.identity, args.bind))
    except (OSError, ValueError):
        parser.exit(1, 'Check the paired identity, private network and listening addresses.\n')


if __name__ == '__main__':
    main()
