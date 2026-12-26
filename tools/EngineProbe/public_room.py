"""Certificate-pinned TLS entrance to one local TABMP room bridge."""

import argparse
import asyncio
import base64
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
import subprocess
import tempfile
import zipfile


LOOPBACK = '127.0.0.1'
MAX_CONNECTIONS = 18  # Six seats, their preflight checks and retiring connections.
ADMISSION_SECONDS = 605
LIFETIME_SECONDS = 4 * 60 * 60
IDLE_SECONDS = 630
HANDSHAKE_SECONDS = 5
TOKEN_BYTES = 32


def check_address(text, public=False):
    address = ipaddress.IPv4Address(text)
    if (str(address) != text or address.is_unspecified or address.is_multicast
            or address.is_reserved or (public and not address.is_global)):
        raise ValueError('Expected a single unicast IPv4 address')


def identity(public, *, unlimited=False):
    """The private key only exists in a private temporary directory during setup."""
    check_address(public, public=True)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.minimum_version = ssl.TLSVersion.TLSv1_2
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


def publish(seats, target, public, port, fingerprint, token):
    """Stage all private handoff copies before publishing any of them."""
    encoded = base64.b64encode(token).decode('ascii')
    spec = f'TABMP-PUBLIC-1\n{public}\n{port}\n{fingerprint}\n{encoded}\n'.encode('ascii')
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


async def copy_stream(source, destination):
    while True:
        data = await asyncio.wait_for(source.read(32768), IDLE_SECONDS)
        if not data:
            return
        destination.write(data)
        await asyncio.wait_for(destination.drain(), 15)


async def close_stream(writer):
    writer.close()
    try:
        await asyncio.wait_for(writer.wait_closed(), 1)
    except (OSError, asyncio.TimeoutError):
        writer.transport.abort()


async def session(client, context, token, target):
    loop = asyncio.get_running_loop()
    writers = []
    pumps = []
    try:
        client.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        incoming = asyncio.StreamReader()
        protocol = asyncio.StreamReaderProtocol(incoming)
        transport, _ = await loop.connect_accepted_socket(
            lambda: protocol, client, ssl=context, ssl_handshake_timeout=HANDSHAKE_SECONDS)
        outgoing = asyncio.StreamWriter(transport, protocol, incoming, loop)
        writers.append(outgoing)
        # Consume exactly the outer token. A coalesced room hello remains buffered.
        supplied = await asyncio.wait_for(incoming.readexactly(TOKEN_BYTES), HANDSHAKE_SECONDS)
        if not secrets.compare_digest(token, supplied):
            return
        reader, writer = await asyncio.wait_for(
            asyncio.open_connection(LOOPBACK, target, family=socket.AF_INET), HANDSHAKE_SECONDS)
        writers.append(writer)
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
        await asyncio.gather(*(close_stream(w) for w in writers), return_exceptions=True)


async def serve(bind, public, port, target, seats, ready, *, managed=False, unlimited=False):
    """Bind a specific IPv4 address. A port of zero is for local tests only."""
    if unlimited and not managed:
        raise ValueError('--unlimited requires a managed room')
    check_address(bind)
    if not 1 <= target <= 65535 or not 0 <= port <= 65535 or (not port and bind != LOOPBACK):
        raise ValueError('Invalid port')
    context, fingerprint = identity(public, unlimited=unlimited)
    token = secrets.token_bytes(TOKEN_BYTES)
    loop = asyncio.get_running_loop()
    active = set()
    slots = asyncio.Semaphore(MAX_CONNECTIONS)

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
            task = asyncio.create_task(session(client, context, token, target))
            active.add(task)
            task.add_done_callback(retired)

    try:
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
            listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            listener.bind((bind, port))
            port = listener.getsockname()[1]
            publish(seats, target, public, port, fingerprint, token)
            listener.listen(MAX_CONNECTIONS)
            listener.setblocking(False)
            started = loop.time()
            lifetime = None if unlimited else LIFETIME_SECONDS
            # The engine still enforces admission time and seat ownership.
            # A managed room accepts a new TLS connection on a short outage.
            accept_for = lifetime if managed else ADMISSION_SECONDS
            ready(port)
            with suppress(asyncio.TimeoutError):
                await asyncio.wait_for(admit(listener), accept_for)
        # In a one-shot room the listener retires before the active players.
        if active:
            remaining = None if unlimited else max(0, started + LIFETIME_SECONDS - loop.time())
            await asyncio.wait(active, timeout=remaining)
    finally:
        remaining = list(active)
        for task in remaining:
            task.cancel()
        await asyncio.gather(*remaining, return_exceptions=True)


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
    args = parser.parse_args()
    try:
        asyncio.run(run(args))
    except (OSError, ValueError, KeyError, subprocess.SubprocessError, zipfile.BadZipFile):
        parser.exit(1, 'Unable to start the public room. Check addresses, ports and private packages.\n')


if __name__ == '__main__':
    main()
