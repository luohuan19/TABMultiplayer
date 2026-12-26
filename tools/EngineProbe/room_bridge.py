"""Forward an SSH tunnel's local endpoint to a room in an isolated Docker container."""

import argparse
from contextlib import suppress
import inspect
import json
import re
import signal
import socket
import subprocess
import threading
import time


LOOPBACK = '127.0.0.1'
MAX_SECONDS = 3 * 60 * 60
MAX_SEATS = 6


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


def listening(container, port):
    # A TCP probe would enter the game's handshake queue and delay a real player.
    command = ['docker', 'exec', '-u', '1000:1000', container, 'cat', '/proc/net/tcp']
    rows = subprocess.check_output(command, timeout=5, text=True).splitlines()
    address = f'0100007F:{port:04X}'
    return any(len(row) >= 4 and row[1] == address and row[3] == '0A'
               for row in map(str.split, rows))


def relay(connection, incoming, outgoing):
    """Identical code at each end of docker exec. Zero length carries a TCP FIN."""
    import os
    import socket
    import threading
    from contextlib import suppress

    connection.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    connection.settimeout(330)  # A connected player can wait 300 seconds in the lobby.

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


def command(container, port):
    # Only the relay and its fixed loopback address run inside the container.
    # No shell, file transfer, bind mount, published Docker port or TTY.
    code = inspect.getsource(relay) + """
import signal, socket, sys
signal.alarm(10800)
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


def serve(container, port):
    validate(container, port)
    if not listening(container, port):
        raise ValueError('Room is not listening on container loopback')
    args = command(container, port)
    started = time.monotonic()
    check_at = started + 2
    sessions = []
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as listener:
            listener.bind((LOOPBACK, port))
            listener.listen(MAX_SEATS)
            listener.settimeout(0.5)
            print(f'BRIDGE  {LOOPBACK}:{port}', flush=True)
            while time.monotonic() - started < 305:
                if time.monotonic() >= check_at:
                    try:
                        if not listening(container, port):
                            break
                    except subprocess.SubprocessError:
                        # Closing admissions is safe even when Docker's status
                        # check fails. Leave the players' existing pipes alone.
                        break
                    check_at = time.monotonic() + 2
                try:
                    client, _ = listener.accept()
                except socket.timeout:
                    continue
                sessions = [session for session in sessions if session[0].is_alive()]
                if len(sessions) >= MAX_SEATS:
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
        # The game closes its listener on admission, before it simulates tick zero.
        for worker, _, _ in sessions:
            worker.join(max(0, started + MAX_SECONDS - time.monotonic()))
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
    args = parser.parse_args()

    def interrupt(signum, frame):
        raise KeyboardInterrupt

    signal.signal(signal.SIGTERM, interrupt)
    signal.signal(signal.SIGHUP, interrupt)
    try:
        serve(args.container, args.port)
    except KeyboardInterrupt:
        parser.exit(130, 'Room bridge interrupted\n')
    except (KeyError, TypeError, ValueError, OSError, subprocess.SubprocessError) as exc:
        parser.exit(1, f'Room bridge failed: {exc}\n')


if __name__ == '__main__':
    main()
