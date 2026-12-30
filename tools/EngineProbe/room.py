"""Run one isolated authority engine and publish one private ZIP per player."""

import argparse
import os
from pathlib import Path
import re
import shutil
import signal
import stat
import subprocess
import sys
import tempfile
import time
import uuid
import zipfile

import authority
from benchmark import check_journal
from check_replay import ROW, check_clock
from roundtrip import read_hud, snapshot

NATIVE_SOURCE = r'NATIVE BEGIN source=True count=[1-9]\d* rows=[A-F0-9]{16}'


def import_clr_crash(code, console):
    """Recognize only the Wine/.NET 4.8 crash seen in offline cloud imports."""
    if code != 2:
        return False
    # Wine prints literal backslash-n inside each quoted event. Require
    # adjacent records from a single Wine thread, ending the process log.
    with console.open('rb') as stream:
        end = stream.seek(0, os.SEEK_END)
        stream.seek(max(0, end - 2048))
        if end > 2048:
            stream.readline(2048)  # discard any partial line at the cut
        tail = stream.read(2048)
    return re.search(
        rb'^(?P<thread>[\da-fA-F]{4,8}):err:eventlog:ReportEventW L"Application: '
        rb'They Are Billions Unofficial Multiplayer Mod\.exe\\n"\r?\n'
        rb'(?P=thread):err:eventlog:ReportEventW L"Framework Version: v4\.0\.30319\\n"\r?\n'
        rb'(?P=thread):err:eventlog:ReportEventW L"Description: The process was terminated due to '
        rb'an internal error in the \.NET Runtime at IP [\da-fA-F]{16} \([\da-fA-F]{16}\) '
        rb'with exit code 80131506\.\\n"(?:\r?\n)?\Z', tail, re.MULTILINE) is not None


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
    # space for seat.txt and the optional public TLS entrance metadata.
    mib = 1024 * 1024
    remaining = 256 * mib - 128 - 352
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
    (room / 'host.vacant').unlink(missing_ok=True)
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


def runner_heartbeat(cloud):
    """The private Docker supervisor expires stale runners, not long games."""
    (cloud / 'runner.alive').touch(mode=0o600)
    # Leave space for the engine to write a checkpoint and the host to
    # archive it. Never evict a user's old saves to make room.
    if ((cloud / 'started').is_file() and not (cloud / 'finished').exists()
            and shutil.disk_usage(cloud).free < 1536 * 1024 * 1024):
        marker = cloud / 'finish.request'
        try:
            with marker.open('xb') as output:
                output.write(b'1')
            print('Low disk space, requested final save', flush=True)
        except FileExistsError:
            pass


def report_admissions(room, pending, was_recall=False):
    # The engine retires the private ticket only after the player's handshake.
    # Publish slot numbers only, never the ticket or the reconnect secret.
    vacant = (room / 'host.vacant').is_file()
    # After all handshakes the host can only use the saved return record.
    # A disconnect and the last admission may fall in the same polling interval.
    marker = room / 'host.recall'
    try:
        recall = (vacant and not marker.is_symlink() and marker.is_file()
                  and marker.stat().st_size == 1 and marker.read_bytes() == b'1')
    except FileNotFoundError:
        recall = False
    if vacant and (1 not in pending or recall != was_recall):
        pending.add(1)
        print('RECALL  1' if recall else 'VACANT  1', flush=True)
    for slot in sorted(pending):
        if slot == 1 and vacant:
            continue
        if not (room / f'seat-{slot}.txt').exists():
            pending.remove(slot)
            print(f'TAKEN  {slot}', flush=True)
    return recall


def guest_snapshot(room, cloud, players, port):
    """One phase byte and exactly 16 bytes per *guest*, on the private pipe only."""
    empty = bytes(16 * (players - 1))
    if any(os.path.lexists(cloud / name) for name in ('finish.request', 'finished', 'abandoned', 'cancelled')):
        return b'F' + empty
    start = cloud / 'started'
    if not os.path.lexists(start):
        return b'L' + empty
    if (start.is_symlink() or not start.is_file() or start.stat().st_size != 1 or
            start.read_bytes() != b'1'):
        return b'F' + empty
    data = bytearray(b'R')
    for slot in range(2, players + 1):
        # Authority deletes this file on admission. An offline player's
        # return credential is never available here. Only an explicit exit
        # publishes a new ticket, by rename, at this same path.
        path = room / f'seat-{slot}.txt'
        token = bytes(16)
        try:
            info = path.lstat()
            if stat.S_ISREG(info.st_mode) and info.st_nlink == 1:
                actual, text = read_ticket(path)
                if port == actual:
                    token = uuid.UUID(text).bytes
        except (OSError, ValueError):
            pass
        data.extend(token)
    return bytes(data)


def guest_feed(room, players, port):
    """Dedicated Docker exec, separate from the room.py log and SSH replies."""
    players, port = int(players), int(port)
    if not 2 <= players <= 6 or not 0 < port < 65536:
        raise ValueError('Invalid invitation room')
    if not re.fullmatch(r'/home/probe/active/room-[a-z0-9_-]+', room) or sys.stdout.isatty():
        raise ValueError('Invalid guest feed')
    room, cloud = Path(room), Path('/home/probe/cloud')
    previous, heartbeat = None, 0
    while (room / 'seats').is_dir():
        data = guest_snapshot(room, cloud, players, port)
        now = time.monotonic()
        if previous != data or now >= heartbeat:
            sys.stdout.buffer.write(data)
            sys.stdout.buffer.flush()
            heartbeat, previous = now + 5, data
        time.sleep(.4)


def lobby_cancelled(cloud):
    marker = cloud / 'cancelled'
    return (not any(os.path.lexists(cloud / name) for name in ('started', 'abandoned'))
            and not marker.is_symlink() and marker.is_file() and marker.stat().st_size == 1
            and marker.read_bytes() == b'1')


def ballot_abandoned(cloud):
    """A distinct engine acknowledgement, never a clean save or a lobby cancellation."""
    if any(os.path.lexists(cloud / name) for name in ('cancelled', 'finished')):
        return False
    for name in ('started', 'abandoned'):
        marker = cloud / name
        if (marker.is_symlink() or not marker.is_file() or marker.stat().st_nlink != 1
                or marker.stat().st_size != 1 or marker.read_bytes() != b'1'):
            return False
    return True


def run(game, source, room, ticks, players, server_workers=0, smooth=False, *, stopping=None):
    managed = bool(os.environ.get('TABMP_CLOUD_STORAGE'))
    if not ticks and not managed:
        raise ValueError('A room without a tick limit requires host controls')
    watchdog = managed and os.environ.get('TABMP_CLOUD_WATCH') == '1'
    prefix = Path(os.environ['WINEPREFIX']).resolve(strict=True)
    program = Path(os.environ.get('TABMP_PROBE_BIN', authority.HERE)).resolve(strict=True)
    if room.is_relative_to(prefix) or not (prefix / 'system.reg').is_file():
        raise ValueError('Choose a separate, prepared test prefix')
    world = authority.prepare_seat(source, room, 0)
    scratch = Path(tempfile.mkdtemp(dir=room)).resolve()
    process = env = None
    failed = True
    abandoned = False
    try:
        env = authority.clone(prefix, program, scratch, 0)
        if Path(env['WINEPREFIX']).resolve(strict=True) != scratch / '0/prefix':
            raise ValueError('Refusing to run or stop Wine outside the private room clone')
        if stopping and stopping():
            raise KeyboardInterrupt
        env.update(authority.seat_settings(0, server_workers, smooth))
        env.update(TABMP_PROBE_PLAYERS=str(players), TABMP_AUTHORITY_ROOM='1')
        # A seat with a fixed wire limit closes immediately on that packet.
        # Let the host finish a pending election and checkpoint before
        # explicitly closing a managed room, even when it has a timer.
        wire_ticks = 0 if managed else ticks
        env.pop('TABMP_CLOUD_TIMER', None)
        if managed and ticks:
            env['TABMP_CLOUD_TIMER'] = str(ticks)
        args = ['bash', authority.HERE / 'run-headless.sh', game, world, str(wire_ticks), '--authority']
        with (world / 'console.log').open('wb') as log:
            process = subprocess.Popen(args, env=env, stdout=log, stderr=subprocess.STDOUT,
                                       start_new_session=True)
        # Managed rooms can pause indefinitely, even with a finite tick
        # budget. Startup and admission remain bounded independently.
        deadline = None if managed else time.monotonic() + 990 + ticks // 10
        next_heartbeat = 0
        await_seats(process, room, players, stopping=stopping)
        if managed:
            # The room and its host gateway share the Linux monotonic clock.
            # Time spent compressing/copying the map counts towards admission.
            print(f'LOBBY  {int(time.monotonic())}', flush=True)
        port, target = publish_seats(room, world, players, wire_ticks)
        print(f'PORT  {port}', flush=True)
        for slot in range(1, players + 1):
            print(f'SEAT  {slot} {target / f"seat-{slot}.zip"}', flush=True)
        pending = set(range(1, players + 1)) if managed else set()
        cloud = Path('/home/probe/cloud')
        lobby = managed
        recall = False
        while True:
            if stopping and stopping():
                raise KeyboardInterrupt
            if lobby:
                recall = report_admissions(room, pending, recall)
                lobby = bool(pending) or not (cloud / 'started').is_file()
            now = time.monotonic()
            if watchdog and now >= next_heartbeat:
                runner_heartbeat(cloud)
                next_heartbeat = now + 30
            remaining = 1 if deadline is None else deadline - now
            if remaining <= 0:
                raise TimeoutError(f'Server exceeded the room deadline. See {world}')
            try:
                code = process.wait(timeout=min(1, remaining))
                break
            except subprocess.TimeoutExpired:
                continue
        if code == 20 and managed and lobby_cancelled(cloud):
            print('CANCELLED', flush=True)
            failed = False
            return False
        if code == 21 and managed and env.get('TABMP_NATIVE_ROOM') != '0' and ballot_abandoned(cloud):
            abandoned = True
            failed = False
            return False
        if code:
            raise ValueError(f'Server exited with {code}. See {world}')
        failed = False
        return True
    finally:
        finish(process, env, scratch, room, world, players, failed)
        if abandoned:
            print('ABANDONED', flush=True)


def live_summary(world):
    """Stream only the required room evidence, independent of play length."""
    log, = (world / 'logs').glob('TABMP_replay_woven_*.log')
    markers = ('HEADLESS platform selected', 'CLOCK PROBE took over', 'HEADLESS images=',
               'Recorded start state applied:', 'World grid vs the recording:', 'ORDER PREP',
               'AUTH ENGINE ', 'AUTH START ', 'AUTH FINAL ', 'AUTH COMPLETE ', 'PACE SMOOTH',
               'NATIVE BEGIN source=True ', 'NATIVE END ', 'NATIVE EMPTY closed ', 'CLOUD TIMER decision ',
               'DIVERGED at tick', 'Applying the recorded start state failed', 'CLOCK PROBE stopped')
    lines = []
    clock = ''
    with log.open(encoding='utf-8-sig', errors='replace') as source:
        for line in source:
            if 'CLOCK PROBE tick=' in line:
                clock = line
            elif (any(marker in line for marker in markers) or
                  ('CLOUD SAVE complete next=' in line and 'final=True' in line)):
                if len(lines) >= 64:
                    raise ValueError('Too many summary messages')
                lines.append(line)
    return ''.join(lines) + '\n' + clock


def engine_events(log, message):
    # Never count message fragments embedded in e.g. a peer's failure text
    # as a completed checkpoint, end result or seat acknowledgement.
    prefix = r'^(?:\d\d:\d\d:\d\d\.\d{3} \[INF\] \[T\d+\] )?'
    return re.findall(prefix + message + r'\r?$', log, flags=re.MULTILINE)


def completion(log, requested, managed):
    reported = engine_events(log, r'AUTH COMPLETE ticks=([1-9][0-9]*) slot=0')
    if len(reported) != 1 or log.count('AUTH COMPLETE ') != 1:
        raise ValueError('Missing unique room completion')
    actual = int(reported[0])
    decisions = engine_events(log, r'CLOUD TIMER decision tick=(\d+)')
    extra = max(0, actual - requested) if managed and requested else 0
    if (len(decisions) != log.count('CLOUD TIMER decision ') or len(decisions) != extra
            or any(tick != str(requested + i) for i, tick in enumerate(decisions))
            or (not managed and actual > requested)):
        raise ValueError('Unexpected room duration')
    saved = engine_events(log, r'CLOUD SAVE complete next=(\d+) final=True')
    outcomes = engine_events(log, r'NATIVE END next=(\d+) result=(Won|Lost)')
    empty = engine_events(log, r'NATIVE EMPTY closed next=(\d+)')
    if len(outcomes) != log.count('NATIVE END ') or len(empty) != log.count('NATIVE EMPTY closed '):
        raise ValueError('Malformed authority completion')
    if outcomes:
        if len(outcomes) != 1 or outcomes[0][0] != reported[0] or empty or saved:
            raise ValueError('Inconsistent native game result')
        return actual, outcomes[0][1], False
    if empty:
        if not managed or empty != reported or saved != reported:
            raise ValueError('Unconfirmed empty room archive')
        return actual, None, True
    if managed and saved != reported:
        raise ValueError('Missing final save at requested stop')
    if not managed and actual != requested:
        raise ValueError('Unexpected room duration')
    return actual, None, False


def verified_ticks(log, requested, managed):
    return completion(log, requested, managed)[0]


def verify_room_start(log, players, checksum=None, events=()):
    """Require a receipt for every seat except explicitly offline native seats."""
    starts = engine_events(log, r'AUTH START verified=([1-6]) tick=0 hash=([A-F0-9]{16})'
                               r'(?: nativeOffline=([1-6](?:,[1-6]){0,4}))?')
    if (len(starts) != 1 or log.count('AUTH START ') != 1 or
            any(event[0] == 0 for event in events)):
        raise ValueError('Missing or inconsistent room start verification')
    confirmed, digest, offline = starts[0]
    if checksum is not None and digest != f'{checksum:016X}':
        raise ValueError('Initial verification does not match the authority')
    missing = [int(slot) for slot in offline.split(',')] if offline else []
    if (int(confirmed) + len(missing) != players or missing != sorted(set(missing)) or
            (missing and (max(missing) > players or len(engine_events(log, NATIVE_SOURCE)) != 1))):
        raise ValueError('Incorrect native admission accounting')


def verify(room, ticks, players, server_workers=0, smooth=False, *, managed=False, timer=0):
    world = room / 'world-0'
    if timer and (ticks or not managed):
        raise ValueError('Managed timers require live seats')
    live = ticks == 0
    if live:
        log = live_summary(world)
    else:
        result, = world.glob('replay-*')
        log = (result / 'probe-replay.log').read_text(encoding='utf-8-sig', errors='replace')
    ticks, outcome, archived_empty = completion(log, timer or ticks, managed)
    authority.check_loaded(log)
    authority.verify_engine(log, 0, server_workers)
    authority.check_smoothing(log, ticks, smooth)
    elapsed, _ = check_clock(log, ticks, slot=0)
    if live:
        verify_room_start(log, players)
        orders = ''
    else:
        orders = f'{verify_journal(result, log, ticks, players)} orders, '
    finals = engine_events(log, r'AUTH FINAL slot=(\d+) ack=(-?\d+) duplicates=\d+ failure=([^\r\n]+)')
    if [int(slot) for slot, _, _ in finals] != list(range(1, players + 1)):
        raise ValueError('Incomplete seat results')
    healthy = [int(ack) for _, ack, failure in finals if failure == 'none']
    if (not healthy and not archived_empty) or any(ack != ticks - 1 for ack in healthy):
        raise ValueError('Missing final acknowledgement')
    print(f'COMPLETE  {len(healthy)}/{players} players, {ticks} ticks, {orders}'
          f'{elapsed} ms, {ticks * 1000 / elapsed:.3f} TPS', flush=True)
    if outcome:
        print('RESULT ' + outcome.upper(), flush=True)


def verify_journal(result, log, ticks, players):
    snapshot((result / 'probe-replayed.bin').read_bytes())
    data = (result / 'commands.bin').read_bytes()
    # Audit a finite native run with the same bounds used to replay it.
    # Empty rooms and legacy room recordings keep their existing checks.
    if data and engine_events(log, NATIVE_SOURCE):
        events = check_journal(data, ticks, native=True)
        if any(player > players for _, player, _, _ in events):
            raise ValueError('Native command from a seat outside the room')
    else:
        events = read_hud(data, ticks, room=True) if data else []
    hashes = result / 'hashes.bin'
    if hashes.stat().st_size != ROW.size * ticks:
        raise ValueError('Wrong number of checksums')
    with hashes.open('rb') as stream:
        for tick in range(ticks):
            recorded, checksum, *_ = ROW.unpack(stream.read(ROW.size))
            if recorded != tick:
                raise ValueError(f'Missing checksum at tick {tick}')
            if tick == 0:
                verify_room_start(log, players, checksum, events)
    # Check the server's global sequence and dispatch without any bot transcripts.
    authority.verify_orders([log], events, ticks)
    return len(events)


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
    managed = bool(os.environ.get('TABMP_CLOUD_STORAGE'))
    if not 240 <= args.ticks <= 100000 and not (managed and args.ticks == 0):
        parser.error('Require 240..100000 ticks or 0 for a managed room')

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
        completed = run(args.game.resolve(), args.recording, room, args.ticks, args.players,
                        args.server_workers, args.smooth, stopping=lambda: stopped)
        if stopped:
            raise KeyboardInterrupt
        if not completed:
            return
        verify(room, 0 if managed else args.ticks, args.players, args.server_workers, args.smooth,
               managed=managed, timer=args.ticks if managed else 0)
    except KeyboardInterrupt:
        parser.exit(130, 'Authority room interrupted\n')
    except (OSError, KeyError, ValueError, subprocess.SubprocessError) as exc:
        parser.exit(1, f'Authority room failed: {exc}\n')


if __name__ == '__main__':
    main()
