"""Run one isolated authority engine and publish one private ZIP per player."""

import argparse
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import uuid
import zipfile

import authority
from check_replay import ROW, check_clock
from roundtrip import read_hud, snapshot


def read_ticket(path):
    """Parse only the two lines written atomically by AuthorityProbe.Lobby."""
    with path.open("rb") as stream:
        lines = stream.read(128)
    try:
        if len(lines) == 128:
            raise ValueError
        port, token = lines.decode("ascii").splitlines()
        if not port.isdecimal() or not 1 <= int(port) <= 65535:
            raise ValueError
        ticket = uuid.UUID(token)
        if not ticket.int or str(ticket) != token:
            raise ValueError
    except ValueError:
        raise ValueError(f"Invalid ticket {path.name}") from None
    return int(port), token


def publish_seats(room, world, players, ticks):
    """Publish the entire set together so a client cannot join a partial room."""
    # Keep the archive within the Windows JoinRoom reader's limits. Reserve
    # space for seat.txt so no player gets a package the launcher must reject.
    mib = 1024 * 1024
    remaining = 256 * mib - 128
    for name in authority.START:
        size = (world / name).stat().st_size
        maximum = mib if name == 'header.txt' else 128 * mib
        if not 0 < size <= min(remaining, maximum):
            raise ValueError(f'Invalid size for {name} in Windows seat package')
        remaining -= size
    tickets = [read_ticket(room / f"seat-{slot}.txt") for slot in range(1, players + 1)]
    ports = {port for port, _ in tickets}
    if len(ports) != 1 or len({token for _, token in tickets}) != players:
        raise ValueError("Inconsistent room tickets")
    port = ports.pop()
    target = room / "seats"
    staging = Path(tempfile.mkdtemp(prefix=".seats-", dir=room))
    try:
        for slot, (_, token) in enumerate(tickets, 1):
            path = staging / f"seat-{slot}.zip"
            with path.open("xb") as stream:
                os.fchmod(stream.fileno(), 0o600)
                with zipfile.ZipFile(stream, 'w', zipfile.ZIP_DEFLATED, compresslevel=1) as archive:
                    for name in authority.START:
                        archive.write(world / name, name)
                    spec = f"TABMP-SEAT-1\n{slot}\n{players}\n{ticks}\n{port}\n{token}\n"
                    archive.writestr("seat.txt", spec.encode("ascii"))
        staging.rename(target)
    except BaseException:
        shutil.rmtree(staging, ignore_errors=True)
        raise
    return port, target


def await_seats(process, room, players, timeout=300, stopping=None):
    deadline = time.monotonic() + timeout
    tickets = [room / f"seat-{n}.txt" for n in range(1, players + 1)]
    while True:
        if stopping and stopping():
            raise KeyboardInterrupt
        code = process.poll()
        if code is not None:
            raise ValueError(f"Server exited with {code} before publishing all seats. See {room / 'world-0'}")
        if all(path.is_file() for path in tickets):
            return
        if time.monotonic() >= deadline:
            raise TimeoutError("Timed out waiting for all authority seats")
        time.sleep(0.1)


def clear_seats(room, players):
    """Only remove handoff files from this run's private output directory."""
    for slot in range(1, players + 1):
        for suffix in (".txt", ".txt.tmp"):
            (room / f"seat-{slot}{suffix}").unlink(missing_ok=True)
        (room / "seats" / f"seat-{slot}.zip").unlink(missing_ok=True)
    if (room / "seats").is_dir():
        (room / "seats").rmdir()


def stop_engine(process, env):
    """Stop only the launcher and Wine server belonging to this room's clone."""
    def kill(flag):
        try:
            subprocess.run(['wineserver', flag], env=env, timeout=5, check=False)
        except (OSError, subprocess.SubprocessError) as exc:
            print(f'Wine stop warning: {exc}', file=sys.stderr)

    if process.poll() is None:
        kill('-k')
        try:
            process.wait(timeout=10)
        except subprocess.TimeoutExpired:
            kill('-k9')
            process.kill()
            process.wait(timeout=5)

    # A launcher that exited (including with code 0) can leave Wine services
    # behind. Verify termination after each attempt, without waiting forever.
    for flag in (None, '-k', '-k9'):
        if flag:
            kill(flag)
        try:
            subprocess.run(['wineserver', '-w'], env=env, timeout=8, check=True)
            return
        except subprocess.SubprocessError as exc:
            if flag == '-k9':
                raise
            print(f'Wine still active in this room, retrying shutdown: {exc}', file=sys.stderr)


def finish(process, env, scratch, room, world, players, failed):
    # Each step runs even if a previous one failed. Keep the engine's original
    # failure as the primary diagnostic, including when the lobby expired.
    errors = []

    def attempt(action, *args):
        try:
            action(*args)
        except (OSError, ValueError, subprocess.SubprocessError) as exc:
            errors.append(exc)
            print(f'Room cleanup warning: {exc}', file=sys.stderr)

    if process is not None:
        attempt(stop_engine, process, env)
    attempt(clear_seats, room, players)
    logs = scratch / '0/bin/logs'
    if logs.exists():
        attempt(logs.rename, world / 'logs')
    attempt(shutil.rmtree, scratch)
    if errors and not failed:
        raise errors[0]


def run(game, source, room, ticks, players, server_workers=0, smooth=False, *, stopping=None):
    prefix = Path(os.environ['WINEPREFIX']).resolve(strict=True)
    program = Path(os.environ.get('TABMP_PROBE_BIN', authority.HERE)).resolve(strict=True)
    if room.is_relative_to(prefix) or not (prefix / 'system.reg').is_file():
        raise ValueError('Choose a separate, prepared test prefix')
    world = authority.prepare_seat(source, room, 0)
    scratch = Path(tempfile.mkdtemp(dir=room)).resolve()
    process = env = None
    failed = True
    try:
        env = authority.clone(prefix, program, scratch, 0)
        if Path(env['WINEPREFIX']).resolve(strict=True) != scratch / '0/prefix':
            raise ValueError('Refusing to run or stop Wine outside the private room clone')
        if stopping and stopping():
            raise KeyboardInterrupt
        env.update(authority.seat_settings(0, server_workers, smooth))
        env.update(TABMP_PROBE_PLAYERS=str(players), TABMP_AUTHORITY_ROOM='1')
        args = ['bash', authority.HERE / 'run-headless.sh', game, world, str(ticks), '--authority']
        with (world / 'console.log').open('wb') as log:
            process = subprocess.Popen(args, env=env, stdout=log, stderr=subprocess.STDOUT,
                                       start_new_session=True)
        # 300 s for Wine startup, 600 s for admission, plus the bounded game
        # and 90 s for startup verification, final ACKs and the shell timeout.
        deadline = time.monotonic() + 990 + ticks // 10
        await_seats(process, room, players, stopping=stopping)
        port, target = publish_seats(room, world, players, ticks)
        print(f'PORT  {port}', flush=True)
        for slot in range(1, players + 1):
            print(f'SEAT  {slot} {target / f"seat-{slot}.zip"}', flush=True)
        while True:
            if stopping and stopping():
                raise KeyboardInterrupt
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise TimeoutError(f'Server exceeded the room deadline. See {world}')
            try:
                code = process.wait(timeout=min(1, remaining))
                break
            except subprocess.TimeoutExpired:
                continue
        if code:
            raise ValueError(f'Server exited with {code}. See {world}')
        failed = False
    finally:
        finish(process, env, scratch, room, world, players, failed)


def verify(room, ticks, players, server_workers=0, smooth=False):
    result, = (room / 'world-0').glob('replay-*')
    log = (result / 'probe-replay.log').read_text(encoding='utf-8-sig', errors='replace')
    authority.check_loaded(log)
    authority.verify_engine(log, 0, server_workers)
    authority.check_smoothing(log, ticks, smooth)
    elapsed, _ = check_clock(log, ticks, slot=0)
    snapshot((result / 'probe-replayed.bin').read_bytes())
    data = (result / 'commands.bin').read_bytes()
    events = read_hud(data, ticks) if data else []
    hashes = result / 'hashes.bin'
    if hashes.stat().st_size != ROW.size * ticks:
        raise ValueError('Wrong number of checksums')
    with hashes.open('rb') as stream:
        for tick in range(ticks):
            recorded, checksum, *_ = ROW.unpack(stream.read(ROW.size))
            if recorded != tick:
                raise ValueError(f'Missing checksum at tick {tick}')
            if tick == 0:
                authority.verify_start(log, events, players, checksum)
    # Check the server's global sequence and dispatch without any bot transcripts.
    authority.verify_orders([log], events, ticks)
    finals = re.findall(r'AUTH FINAL slot=(\d+) ack=(-?\d+) duplicates=\d+ failure=([^\r\n]+)', log)
    if [int(slot) for slot, _, _ in finals] != list(range(1, players + 1)):
        raise ValueError('Incomplete seat results')
    healthy = [int(ack) for _, ack, failure in finals if failure == 'none']
    if not healthy or any(ack != ticks - 1 for ack in healthy):
        raise ValueError('Missing final acknowledgement')
    print(f'COMPLETE  {len(healthy)}/{players} players, {ticks} ticks, {len(events)} orders, '
          f'{elapsed} ms, {ticks * 1000 / elapsed:.3f} TPS', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('game', type=Path)
    parser.add_argument('recording', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--ticks', type=int, default=600)
    parser.add_argument('--players', type=int, choices=range(1, 7), default=2)
    parser.add_argument('--server-workers', type=int, choices=range(1, 5), default=0)
    parser.add_argument('--smooth', action='store_true')
    args = parser.parse_args()
    if not 240 <= args.ticks <= 100000:
        parser.error('Require 240..100000 ticks')

    # Record stop requests instead of interrupting prefix cleanup or log moves.
    stopped = False

    def interrupt(signum, frame):
        nonlocal stopped
        stopped = True

    signal.signal(signal.SIGINT, interrupt)
    signal.signal(signal.SIGTERM, interrupt)
    signal.signal(signal.SIGHUP, interrupt)
    try:
        args.output.mkdir(exist_ok=True, parents=True)
        room = Path(tempfile.mkdtemp(prefix='room-', dir=args.output.resolve()))
        print(f'ROOM  {room}', flush=True)
        run(args.game.resolve(), args.recording, room, args.ticks, args.players,
            args.server_workers, args.smooth, stopping=lambda: stopped)
        if stopped:
            raise KeyboardInterrupt
        verify(room, args.ticks, args.players, args.server_workers, args.smooth)
    except KeyboardInterrupt:
        parser.exit(130, 'Authority room interrupted\n')
    except (OSError, KeyError, ValueError, subprocess.SubprocessError) as exc:
        parser.exit(1, f'Authority room failed: {exc}\n')


if __name__ == '__main__':
    main()
