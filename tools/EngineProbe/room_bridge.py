"""Forward loopback and optional allowlisted NetBird clients to an isolated Docker room."""

import argparse
from contextlib import ExitStack, suppress
import inspect
import ipaddress
import json
import re
import select
import signal
import socket
import subprocess
import threading
import time


LOOPBACK = '127.0.0.1'
ADMISSION_SECONDS = 605
MAX_SECONDS = 4 * 60 * 60
MAX_CONNECTIONS = 6 * 3  # Six seats, their preflight checks and retiring connections.
NETBIRD_RANGE = ipaddress.IPv4Network('100.64.0.0/10')


def netbird_sources(address, allow):
    if address is None and not allow:
        return None
    if not address or not allow:
        raise ValueError('Use --netbird and at least one --allow together')
    for item in [address, *allow]:
        ip = ipaddress.IPv4Address(item)
        if str(ip) != item or ip not in NETBIRD_RANGE:
            raise ValueError('NetBird addresses must be individual IPv4 addresses in 100.64.0.0/10')
    command = ['ip', '-j', '-4', 'addr', 'show', 'dev', 'wt0']
    interfaces = json.loads(subprocess.check_output(command, timeout=5))
    if not any(interface['ifname'] == 'wt0' and addr['family'] == 'inet' and addr['local'] == address
               for interface in interfaces for addr in interface['addr_info']):
        raise ValueError('NetBird address is not assigned to wt0')
    return frozenset(allow)


def open_listener(stack, address, port):
    listener = stack.enter_context(socket.socket(socket.AF_INET, socket.SOCK_STREAM))
    if address != LOOPBACK:
        # Linux can accept traffic to a local address on another interface.
        # Require the NetBird interface as well as the exact destination IP.
        listener.setsockopt(socket.SOL_SOCKET, socket.SO_BINDTODEVICE, b'wt0\0')
    listener.bind((address, port))
    listener.listen(MAX_CONNECTIONS)
    listener.setblocking(False)
    return listener


def accept_client(listener, sources):
    try:
        client, peer = listener.accept()
    except (BlockingIOError, ConnectionAbortedError):
        return None
    if sources is not None and peer[0] not in sources:
        client.close()
        return None
    return client


def validate(container, port):
    if not re.fullmatch(r'[0-9a-f]{64}', container) or not 1 <= port <= 65535:
        raise ValueError('Expected a full container ID and a port in 1..65535')
    command = ['docker', 'inspect', '--type', 'container', container]
    item, = json.loads(subprocess.check_output(command, timeout=10))
    networks = item['NetworkSettings']['Networks']
    mode = item['HostConfig']['NetworkMode']
    # Docker retains the original mode after "docker network disconnect".
    # An empty network list alone is insufficient for a shared/host namespace.
    isolated = isinstance(networks, dict) and (
        (mode == 'none' and set(networks) <= {'none'}) or
        (mode in ('bridge', 'default') and not networks))
    if (item['Id'] != container or not item['State']['Running'] or
            (item['Config']['Labels'] or {}).get('tabmp.check') != 'managed' or
            item['Mounts'] != [] or not isolated):
        raise ValueError('Require a running tabmp.check=managed container with no mounts or network')


def _listening(rows, port):
    address = f'0100007F:{port:04X}'
    return any(len(row) >= 4 and row[1] == address and row[3] == '0A'
               for row in map(str.split, rows))


def _watch(port):
    # The only input here is a one-byte poll from the host bridge. The
    # container cannot choose the port, command or path. No TCP handshake.
    import sys

    while sys.stdin.buffer.read(1) == b'?':
        with open('/proc/net/tcp', encoding='ascii') as stream:
            ready = _listening(stream, port)
        sys.stdout.buffer.write(b'1' if ready else b'0')
        sys.stdout.buffer.flush()
        if not ready:
            return


class ListenerCheck:
    """Reuse the same isolated reader instead of starting Docker every two seconds."""

    def __init__(self, container, port):
        code = inspect.getsource(_listening) + '\n' + inspect.getsource(_watch) + '\nimport sys\n_watch(int(sys.argv[1]))'
        self.args = ['docker', 'exec', '-i', '-u', '1000:1000', container, 'python3', '-I', '-u', '-c', code, str(port)]
        self.proc = None

    def close(self):
        proc, self.proc = self.proc, None
        if proc is not None:
            with suppress(OSError):
                proc.stdin.close()
            proc.stdout.close()
            try:
                proc.wait(timeout=1)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=5)

    def __call__(self):
        try:
            if self.proc is None:
                self.proc = subprocess.Popen(self.args, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                             stderr=subprocess.DEVNULL, bufsize=0)
            p = self.proc
            if p.stdin.write(b'?') != 1:
                raise OSError('Cannot request listener status')
            if not select.select([p.stdout], [], [], 5)[0]:
                raise subprocess.TimeoutExpired('docker', 5)
            reply = p.stdout.read(1)
            if reply not in (b'0', b'1'):
                raise OSError('Missing listener status')
            return reply == b'1'
        except (OSError, subprocess.SubprocessError) as exc:
            self.close()
            raise subprocess.SubprocessError('Listener status unavailable') from exc


def listening(container, port):
    # A TCP probe would enter the game's handshake queue and delay a real player.
    command = ['docker', 'exec', '-u', '1000:1000', container, 'cat', '/proc/net/tcp']
    rows = subprocess.check_output(command, timeout=5, text=True).splitlines()
    return _listening(rows, port)


def relay(connection, incoming, outgoing):
    """Identical code at each end of docker exec. Zero length carries a TCP FIN."""
    import os
    import socket
    import threading
    from contextlib import suppress

    connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    connection.settimeout(630)  # A connected player can wait 600 seconds in the lobby.

    def read_exact(size):
        block = bytearray()
        while len(block) < size:
            chunk = incoming.read(size - len(block))
            if not chunk:
                raise EOFError
            block.extend(chunk)
        return block

    def transmit():
        while True:
            try:
                data = connection.recv(32768)
            except OSError:
                data = b''
            block = memoryview(len(data).to_bytes(2, 'big') + data)
            try:
                while block:
                    block = block[os.write(outgoing.fileno(), block):]
            except OSError:
                return
            if not data:
                return

    writer = threading.Thread(target=transmit, daemon=True)
    writer.start()
    try:
        while True:
            size = int.from_bytes(read_exact(2), 'big')
            if not size:
                # Do not tear down the other direction before its last ACK.
                connection.shutdown(socket.SHUT_WR)
                writer.join(15)
                return
            connection.sendall(read_exact(size))
    except EOFError:
        return
    finally:
        with suppress(OSError):
            connection.shutdown(socket.SHUT_RDWR)
        writer.join(1)


def command(container, port, *, unlimited=False):
    # Only the relay and its fixed loopback address run inside the container.
    # No shell, file transfer, bind mount, published Docker port or TTY.
    code = inspect.getsource(relay) + f"""
import signal, socket, sys
signal.alarm({0 if unlimited else MAX_SECONDS})
with socket.create_connection(('127.0.0.1', int(sys.argv[1])), timeout=5) as connection:
    relay(connection, sys.stdin.buffer, sys.stdout.buffer)
"""
    return ['docker', 'exec', '-i', '-u', '1000:1000', container, 'python3', '-u', '-c', code, str(port)]


def forward(client, process):
    with client, process:
        try:
            relay(client, process.stdout, process.stdin)
        except OSError:
            pass  # This connection can close independently of the other players.
        finally:
            process.stdin.close()
            try:
                process.wait(timeout=5)
            except subprocess.TimeoutExpired:
                process.kill()


def serve(container, port, netbird=None, allow=(), *, managed=False, unlimited=False):
    if unlimited and not managed:
        raise ValueError('--unlimited requires a managed room')
    validate(container, port)
    sources = netbird_sources(netbird, allow)
    if not listening(container, port):
        raise ValueError('Room is not listening on container loopback')
    args = command(container, port, unlimited=unlimited)
    started = time.monotonic()
    # Only the engine can authenticate a returning seat. Its ten-minute
    # initial lobby remains bounded even if the relay accepts later sockets.
    deadline = None if unlimited else started + MAX_SECONDS
    accept_until = deadline if managed else started + ADMISSION_SECONDS
    check_at = started + 2
    check_errors = 0
    sessions = []
    try:
        with ExitStack() as stack:
            monitor = ListenerCheck(container, port) if managed else None
            if monitor is not None:
                stack.callback(monitor.close)
            listeners = {open_listener(stack, LOOPBACK, port): None}
            if netbird:
                listeners[open_listener(stack, netbird, port)] = sources
            print(f'BRIDGE  {LOOPBACK}:{port}', flush=True)
            if netbird:
                print(f'NETBIRD  wt0 {netbird}:{port}', flush=True)
            while accept_until is None or time.monotonic() < accept_until:
                if time.monotonic() >= check_at:
                    try:
                        ready = monitor() if monitor is not None else listening(container, port)
                        if not ready:
                            break
                        check_errors = 0
                    except subprocess.SubprocessError:
                        # Do not strand every later reconnect because of a
                        # single Docker timeout. Fail closed while retrying.
                        check_errors += 1
                        if not managed or check_errors >= 3:
                            break
                        time.sleep(0.2)
                        continue
                    check_at = time.monotonic() + 2
                readable, _, _ = select.select(list(listeners), [], [], 0.5)
                for listener in readable:
                    client = accept_client(listener, listeners[listener])
                    if client is None:
                        continue
                    sessions = [session for session in sessions if session[0].is_alive()]
                    if len(sessions) >= MAX_CONNECTIONS:
                        client.close()
                        continue
                    try:
                        process = subprocess.Popen(args, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                                   stderr=subprocess.DEVNULL)
                    except BaseException:
                        client.close()
                        raise
                    worker = threading.Thread(target=forward, args=(client, process), daemon=True)
                    worker.start()
                    sessions.append((worker, client, process))
        # A one-shot game closes admissions before tick zero. The managed
        # listener stays open for reconnects until the engine shuts it down.
        for worker, _, _ in sessions:
            worker.join(None if deadline is None else max(0, deadline - time.monotonic()))
    finally:
        for worker, client, process in sessions:
            if worker.is_alive():
                with suppress(OSError):
                    client.shutdown(socket.SHUT_RDWR)
                if process.poll() is None:
                    process.kill()
                worker.join(3)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('container')
    parser.add_argument('port', type=int)
    parser.add_argument('--netbird', metavar='IP', help='Also listen on this local wt0 IPv4 address')
    parser.add_argument('--allow', action='append', metavar='IP', help='Allow this exact NetBird client IPv4')
    parser.add_argument('--managed', action='store_true', help='Accept reconnects while the engine is listening')
    parser.add_argument('--unlimited', action='store_true', help='Run until the managed room shuts down')
    args = parser.parse_args()

    def interrupt(signum, frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupt)
    signal.signal(signal.SIGHUP, interrupt)
    try:
        serve(args.container, args.port, args.netbird, args.allow, managed=args.managed, unlimited=args.unlimited)
    except KeyboardInterrupt:
        parser.exit(130, 'Room bridge interrupted\n')
    except (KeyError, TypeError, ValueError, OSError, subprocess.SubprocessError) as exc:
        parser.exit(1, f'Room bridge failed: {exc}\n')


if __name__ == '__main__':
    main()
