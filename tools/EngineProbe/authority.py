"""Run a paced authority and independent game replicas over isolated loopback."""

import argparse
import csv
import os
from pathlib import Path
import re
import shutil
from statistics import median
import subprocess
from tempfile import TemporaryDirectory, mkdtemp
import time

from check_replay import ROW, check_clock, compare
from roundtrip import PAIR, read_hud, check_dispatch, snapshot

HERE = Path(__file__).resolve().parent
START = (*PAIR, 'header.txt', 'start.bin', 'grid.bin')
PROGRAM = ('They Are Billions Unofficial Multiplayer Mod.exe', 'TABMP.Multiplayer.dll',
           '0Harmony.dll', 'Mono.Cecil.dll')


def prepare_seat(source, room, slot):
    # Deliberately exclude the reference recording's commands, checksums and camera.
    seat = room / f'world-{slot}'
    seat.mkdir()
    for name in START:
        shutil.copyfile(source / name, seat / name)
    return seat


def clone(prefix, program, scratch, slot):
    base = scratch / str(slot)
    binary = base / 'bin'
    binary.mkdir(parents=True)
    for name in PROGRAM:
        shutil.copyfile(program / name, binary / name)
    if slot == 0 and os.environ.get('TABMP_PROBE_SERVER_GC') == '1':
        with (binary / (PROGRAM[0] + '.config')).open('xb') as config:
            config.write(b'<configuration><runtime><gcServer enabled="true" /></runtime></configuration>')
    copy = base / 'prefix'
    subprocess.run(['cp', '-a', '--reflink=auto', '--', prefix, copy], check=True)
    if (copy / 'dosdevices/c:').resolve() != copy / 'drive_c':
        raise ValueError('The test prefix must map C: to its own drive_c')
    for doc in (copy / 'drive_c/users').glob('*/Documents'):
        if not doc.resolve().is_relative_to(copy):
            raise ValueError('Use an isolated prefix with a private Documents directory')
    return dict(os.environ, WINEPREFIX=str(copy), TABMP_PROBE_SLOT=str(slot), TABMP_PROBE_BIN=str(binary))


def seat_settings(slot, server_workers, smooth=False):
    # Keep both clients on the original code path as independent controls.
    return dict(TABMP_PROBE_WORKERS=str(server_workers if slot == 0 else 0),
                TABMP_PROBE_SMOOTH='1' if slot == 0 and smooth else '0',
                TABMP_PROBE_BASELINE='0' if slot == 0 else '1')


def run(game, source, room, ticks, players, pin_cores, server_workers=0, smooth=False):
    prefix = Path(os.environ['WINEPREFIX']).resolve(strict=True)
    program = Path(os.environ.get('TABMP_PROBE_BIN', HERE)).resolve(strict=True)
    if room.is_relative_to(prefix) or not (prefix / 'system.reg').is_file():
        raise ValueError('Choose a separate, prepared test prefix')
    cores = sorted(os.sched_getaffinity(0))[-(players + 1):] if pin_cores else []
    if pin_cores and (len(cores) != players + 1 or not shutil.which('taskset')):
        raise ValueError('Need taskset and a distinct available CPU per engine')
    if cores:
        print('CPUS ', *cores, flush=True)
    processes = []
    with TemporaryDirectory(dir=room) as tmp:
        seats = [prepare_seat(source, room, slot) for slot in range(players + 1)]
        envs = [clone(prefix, program, Path(tmp), slot) for slot in range(players + 1)]
        try:
            for slot, (seat, env) in enumerate(zip(seats, envs)):
                env['TABMP_PROBE_PLAYERS'] = str(players)
                env.update(seat_settings(slot, server_workers, smooth))
                with (seat / 'console.log').open('wb') as log:
                    args = ['bash', HERE / 'run-headless.sh', game, seat, str(ticks), '--authority']
                    if cores:
                        args = ['taskset', '-c', str(cores[slot]), *args]
                    processes.append(subprocess.Popen(args, env=env, stdout=log, stderr=subprocess.STDOUT))
            while True:
                codes = [p.poll() for p in processes]
                for slot, code in enumerate(codes):
                    if code:
                        raise ValueError(f'Slot {slot} exited with {code}. See {seats[slot]}')
                if all(code == 0 for code in codes):
                    break
                time.sleep(0.2)
        finally:
            # Only the disposable, per-seat prefixes have ever been started.
            for i, proc in enumerate(processes):
                if proc.poll() is None:
                    subprocess.run(['wineserver', '-k'], env=envs[i], check=False)
            for i, proc in enumerate(processes):
                proc.wait(timeout=15)
                subprocess.run(['wineserver', '-w'], env=envs[i], timeout=30, check=True)
                logs = Path(envs[i]['TABMP_PROBE_BIN']) / 'logs'
                if logs.exists():
                    shutil.copytree(logs, seats[i] / 'logs')
                (room / f'seat-{i}.txt').unlink(missing_ok=True)


def replay(game, room, ticks):
    """Verify the live journal with the ordinary offline replay clock."""
    server = room / 'world-0'
    authority, = server.glob('replay-*')
    proof = room / 'proof'
    proof.mkdir()
    for name in START:
        shutil.copyfile(server / name, proof / name)
    for name in ('commands.bin', 'hashes.bin'):
        shutil.copyfile(authority / name, proof / name)
    prefix = Path(os.environ['WINEPREFIX']).resolve(strict=True)
    program = Path(os.environ.get('TABMP_PROBE_BIN', HERE)).resolve(strict=True)
    with TemporaryDirectory(dir=room) as tmp:
        env = clone(prefix, program, Path(tmp), 0)
        env['TABMP_PROBE_SMOOTH'] = '0'
        try:
            with (proof / 'console.log').open('wb') as log:
                subprocess.run(['bash', HERE / 'run-headless.sh', game, proof, str(ticks), '--fast'],
                               env=env, stdout=log, stderr=subprocess.STDOUT, check=True)
        finally:
            subprocess.run(['wineserver', '-w'], env=env, timeout=30, check=True)
    result, = proof.glob('replay-*')
    log = (result / 'probe-replay.log').read_text(encoding='utf-8-sig', errors='replace')
    elapsed, _ = check_clock(log, ticks)
    check_smoothing(log, ticks, False)
    check_dispatch(read_hud((proof / 'commands.bin').read_bytes(), ticks), log)
    if (result / 'probe-replayed.bin').read_bytes() != (authority / 'probe-replayed.bin').read_bytes():
        raise ValueError('Server journal replay produced a different final snapshot')
    print(f'REPLAY  {ticks} ticks from the initial save, matching orders and final snapshot, {elapsed} ms')


def matches(pattern, log):
    return [tuple(map(int, m)) for m in re.findall(pattern, log)]


def progress(rows, ticks, players):
    """Measure contiguous server publishes and other seats' verified progress."""
    if len(rows) != ticks:
        raise ValueError('Incomplete progress trace')
    prev = [-1, 0] + [-1] * players
    for tick, row in enumerate(rows):
        if (len(row) != players + 2 or row[0] != tick or max(row[2:]) > tick or
                any(a < b for a, b in zip(row, prev))):
            raise ValueError(f'Invalid progress at tick {tick}')
        prev = row
    cut = ticks // 3
    stalled = [row for row in rows if row[-1] == cut]
    if len(stalled) < 6:
        raise ValueError('No sustained independent progress during stall')
    first, last = stalled[0], stalled[-1]
    healthy = min(b - a for a, b in zip(first[2:-1], last[2:-1]))
    if healthy < 5:
        raise ValueError('Another client stalled too')
    recovered = next((row for row in rows[last[0]+1:] if row[0] - row[-1] <= 2), None)
    if recovered is None or recovered[0] >= ticks - 1:
        raise ValueError('Slow client never caught up during play')
    return first, last, healthy, recovered

def verify_start(log, events, players, checksum):
    expected = f'AUTH START verified={players} tick=0 hash={checksum:016X}'
    starts = re.findall(r'AUTH START [^\r\n]*', log)
    if starts != [expected] or any(e[0] == 0 for e in events):
        raise ValueError('Initial verification missing or a command ran before admission')


def verify_orders(logs, events, ticks):
    accepted = matches(r'AUTH ACCEPT tick=(\d+) slot=(\d+) request=(\d+) seq=(\d+) kind=(\d+)', logs[0])
    if ([(t, s, k, n) for t, s, _, n, k in accepted] != events or
            [n for _, _, _, n, _ in accepted] != list(range(1, len(events) + 1))):
        raise ValueError('Unexpected server commands or sequence')
    for log in logs:
        check_dispatch(events, log)
    for slot, log in enumerate(logs[1:], 1):
        requests = matches(r'AUTH REQUEST slot=(\d+) request=(\d+) seen=(\d+) kind=(\d+)', log)
        sent = [(s, req, k) for s, req, _, k in requests]
        actual = [(s, req, k) for _, s, req, _, k in accepted if s == slot]
        if (not sent or sent != actual or [r for _, r, _ in sent] != list(range(1, len(sent)+1)) or
                any(t <= requests[req-1][2] for t, s, req, _, _ in accepted if s == slot)):
            raise ValueError(f'Slot {slot} orders missing, repeated or applied before request')
        if logs[0].count(f'AUTH FINAL slot={slot} ack={ticks-1} duplicates=1 failure=none') != 1:
            raise ValueError(f'Incomplete final acknowledgement or duplicate check for slot {slot}')
        responses = matches(r'AUTH RESPONSE seq=(\d+) elapsedMs=(\d+)', log)
        if [n for n, _ in responses] != [n for _, s, _, n in events if s == slot]:
            raise ValueError(f'Incomplete responses for slot {slot}')


def check_loaded(log):
    # The offline loader can log an application error and carry on. Two
    # independent processes could otherwise agree on the same wrong start.
    state = re.findall(r'Recorded start state applied: ([^\r\n]*)', log)
    grid = re.findall(r'World grid vs the recording: ([^\r\n]*)', log)
    if ('Applying the recorded start state failed' in log or len(state) != 1 or
            not re.match(r'\d+ values corrected on [1-9]\d* entities \(0 missing here, 0 only here, ', state[0])):
        raise ValueError('Start state missing or entity set differs')
    if (len(grid) != 1 or not re.match(r"(identical|\d+ cells differed - replaced with the recording's): grid ", grid[0])
            or any(s in grid[0] for s in ('missing or', 'not fixed', 'no terrain resource map'))):
        raise ValueError('Grid data missing, incompatible or not applied')


def check_preparation(log, enabled):
    lines = re.findall(r'ORDER PREP[^\r\n]*', log)
    expected = (r'ORDER PREP enabled=1 methods=[1-9][0-9]* elapsedUs=[1-9][0-9]*' if enabled else
                r'ORDER PREP enabled=0 methods=0 elapsedUs=0')
    if len(lines) != 1 or not re.fullmatch(expected, lines[0]):
        raise ValueError('Missing or incorrect order preparation')
    return lines[0]


def check_smoothing(log, ticks, enabled):
    lines = re.findall(r'PACE SMOOTH[^\r\n]*', log)
    if not enabled:
        if lines:
            raise ValueError('Unexpected pacing adjustment')
        return None
    pattern = r'PACE SMOOTH advanced=([0-9]+) maxLeadUs=([0-9]+)'
    result = re.fullmatch(pattern, lines[0]) if len(lines) == 1 else None
    if not result or int(result[1]) >= ticks or int(result[2]) > 8000:
        raise ValueError('Missing or invalid pacing adjustment')
    return lines[0]


def verify_engine(log, slot, server_workers):
    check_preparation(log, slot == 0)
    expected = f'AUTH ENGINE slot={slot} optimized={slot == 0} workers={server_workers if slot == 0 else 0}'
    if re.findall(r'AUTH ENGINE [^\r\n]*', log) != [expected]:
        raise ValueError(f'Unexpected engine configuration for slot {slot}')


def verify(room, ticks, players, server_workers=0, smooth=False):
    runs = []
    logs = []
    for slot in range(players+1):
        seat = room / f'world-{slot}'
        run, = seat.glob('replay-*')
        runs.append(run)
        log = (run / 'probe-replay.log').read_text(encoding='utf-8-sig', errors='replace')
        logs.append(log)
        check_loaded(log)
        verify_engine(log, slot, server_workers)
        adjustment = check_smoothing(log, ticks, slot == 0 and smooth)
        elapsed, _ = check_clock(log, ticks, slot=slot)
        if (run / 'hashes.bin').stat().st_size != ROW.size * ticks:
            raise ValueError('Wrong number of checksums')
        if slot == 0:
            duration = elapsed
            pacing = adjustment
            final = (run / 'probe-replayed.bin').read_bytes()
            snapshot(final)
        else:
            with (runs[0] / 'hashes.bin').open('rb') as ref, (run / 'hashes.bin').open('rb') as result:
                compare(ref, result, ticks)
            if final != (run / 'probe-replayed.bin').read_bytes():
                raise ValueError(f'Slot {slot} final snapshot differs')
    events = read_hud((runs[0] / 'commands.bin').read_bytes(), ticks)
    with (runs[0] / 'hashes.bin').open('rb') as f:
        verify_start(logs[0], events, players, ROW.unpack(f.read(ROW.size))[1])
    verify_orders(logs, events, ticks)
    stalled = matches(r'AUTH STALL after=(\d+) elapsedMs=(\d+)', logs[-1])
    if len(stalled) != 1 or stalled[0][0] != ticks // 3 or stalled[0][1] < 490:
        raise ValueError('Missing client stall')
    with (runs[0] / 'progress.csv').open(encoding='utf-8-sig') as f:
        rows = [list(map(int, row)) for row in csv.reader(f)]
    first, last, healthy, recovered = progress(rows, ticks, players)
    live = [t for t, s, _, _ in events if s == 1 and first[0] < t <= last[0]]
    if not live:
        raise ValueError('No command from player 1 during the stall')
    if pacing:
        print(pacing)
    for slot, log in enumerate(logs[1:], 1):
        times = [ms for _, ms in matches(r'AUTH RESPONSE seq=(\d+) elapsedMs=(\d+)', log)]
        print(f'INPUT  slot {slot}, {len(times)} orders, median {median(times)} ms, max {max(times)} ms')
    print(f'MATCH  {players} replicas, {ticks} ticks, 64 buckets, final snapshots, '
          f'{len(events)} orders, {players} duplicates ignored')
    print(f'CLOCK  server {duration} ms, {ticks*1000/duration:.3f} TPS, '
          f'{sum(b[1]-a[1] > 50 for a,b in zip(rows,rows[1:]))} gaps over 50 ms')
    print(f'STALL  slot {players} paused {stalled[0][1]} ms after tick {ticks//3}, '
          f'server advanced {last[0]-first[0]}, other replicas verified >= {healthy}, '
          f'player 1 command at {live[0]}, within 2 ticks at {recovered[0]} '
          f'({recovered[1]-first[1]} ms from first observed stalled acknowledgement)', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('game', type=Path)
    parser.add_argument('recording', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--ticks', type=int, default=600)
    parser.add_argument('--players', type=int, choices=range(2, 7), default=2)
    parser.add_argument('--pin-cores', action='store_true', help='Pin each engine to a distinct CPU for this run')
    parser.add_argument('--server-workers', type=int, choices=range(1, 5), default=0,
                        help='Tile workers on the server only, default automatic')
    parser.add_argument('--smooth', action='store_true', help='Advance heavy ticks on the server by up to 8 ms')
    parser.add_argument('--replay', action='store_true', help='Verify the server journal in a fresh offline process')
    args = parser.parse_args()
    if not 240 <= args.ticks <= 100000:
        parser.error('Require 240..100000 ticks')
    try:
        args.output.mkdir(exist_ok=True, parents=True)
        room = Path(mkdtemp(prefix='authority-', dir=args.output.resolve()))
        print(f'ROOM  {room}', flush=True)
        run(args.game.resolve(), args.recording, room, args.ticks, args.players, args.pin_cores,
            args.server_workers, args.smooth)
        verify(room, args.ticks, args.players, args.server_workers, args.smooth)
        if args.replay:
            replay(args.game.resolve(), room, args.ticks)
    except (OSError, KeyError, ValueError, subprocess.SubprocessError) as exc:
        parser.exit(1, f'Authority probe failed: {exc}\n')


if __name__ == '__main__':
    main()
