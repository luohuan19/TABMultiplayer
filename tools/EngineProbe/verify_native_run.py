"""Read-only audit of a completed, finite native Wine room with original seats.

Run `python3 verify_native_run.py results/NAME --ticks 3000 --players 5` on the
private fixture containing room-*/world-0 and the separate p1..p5 Wine prefixes.
Use --managed for a timed live room with a manual save, pause and resume.
In this mode --ticks specifies the timer. There is no command journal.
Use --published to report pre-tick production differences separately. Use
verify_native.py directly for a room with process returns or exported logs.
"""

import argparse
from contextlib import redirect_stdout
import csv
from io import StringIO
from pathlib import Path
import sys

import authority
from check_replay import check_clock
import room
from roundtrip import snapshot
import verify_native
from verify_native import check


def single(paths, description):
    found = list(paths)
    check(len(found) == 1, f'Expected exactly one {description}')
    return found[0]


def progress(path, ticks, players):
    # Each CSV line is captured after publish and *before* the final ACK
    # drain. The receipts in the logs independently prove completion.
    prev = [-1] * players
    worst = [0] * players
    gaps = []
    elapsed = 0
    with path.open(encoding='utf-8-sig', newline='') as stream:
        for i, row in enumerate(csv.reader(stream)):
            check(i < ticks and len(row) == players + 2, 'Invalid progress dimensions')
            try:
                tick, now, *acks = map(int, row)
            except ValueError:
                raise ValueError(f'Invalid progress numbers at tick {i}') from None
            check(tick == i and now >= elapsed and all(p <= a <= i for p, a in zip(prev, acks)),
                  f'Inconsistent progress at tick {i}')
            if i >= 30:
                gaps.append(now - elapsed)
            elapsed, prev = now, acks
            worst = [max(w, i - a) for w, a in zip(worst, acks)]
    check(len(gaps) == ticks - 30 and sum(gaps) > 0, 'Incomplete progress trace')
    p95 = sorted(gaps)[(95 * len(gaps) - 1) // 100]
    return (f'PROGRESS after=30 tps={len(gaps) * 1000 / sum(gaps):.3f} p95IntervalMs={p95} '
            f'maxIntervalMs={max(gaps)} maxAtTick={30 + gaps.index(max(gaps))} '
            f'over50ms={sum(g > 50 for g in gaps)} maxPending={",".join(map(str, worst))}')


def managed_run(run, log, timer, players):
    # The wire limit is zero. An election may legitimately extend the
    # requested timer, but an early close is not a completed timed test.
    check(not (run / 'commands.bin').exists(), 'Unexpected command journal in managed room')
    ticks, outcome, empty = room.completion(log, timer, True)
    check(ticks >= timer and not outcome and not empty, 'Expected a full timer and final save with live seats')
    workers = single(room.engine_events(log, r'AUTH ENGINE slot=0 optimized=True workers=([0-4])'),
                     'managed engine configuration')
    # Run the same checks as room.py. Suppress its intermediate success
    # message until all client receipts and publications are verified too.
    with redirect_stdout(StringIO()):
        room.verify(run.parent.parent, 0, players, int(workers), 'PACE SMOOTH' in log,
                    managed=True, timer=timer)
    check('NATIVE REJOIN tick=' not in log, 'A seat rejoined the managed run')
    # Only controls after the opening barrier and before the room completed
    # can describe this run. Never splice in a post-exit save or pause.
    active = log.partition('AUTH START ')[2].partition('AUTH COMPLETE ')[0]
    events = room.engine_events(active, r'CLOUD (SAVE complete|PAUSE|RESUME) next=([1-9]\d*)(?: final=(True|False))?')
    check(len(events) == sum(log.count('CLOUD ' + name + ' ') for name in ('SAVE complete', 'PAUSE', 'RESUME')),
          'Malformed managed control event')
    saved = paused = resumed = 0
    previous = 0
    for event, value, final in events:
        tick = int(value)
        check(previous <= tick <= ticks and (not paused or tick == paused), 'Invalid managed control boundary')
        check(bool(final) == (event == 'SAVE complete'), 'Invalid managed control event')
        previous = tick
        if event == 'PAUSE':
            check(not paused, 'Duplicate pause')
            paused = tick
        elif event == 'RESUME':
            check(paused == tick, 'Unmatched resume')
            if saved and not resumed:
                resumed = tick
            paused = 0
        elif final == 'False' and not saved and not paused:
            saved = tick
    check(not paused and 0 < saved <= resumed < ticks and events[-1] == ('SAVE complete', str(ticks), 'True'),
          'Expected manual save, pause/resume, continued play and final save')
    return ticks, (f'MANAGED timer={timer} wireTicks=0 journal=absent savedNext={saved} '
                   f'pauseResumeNext={resumed} finalNext={ticks}')


def audit(root, ticks, players=5, *, published=False, min_orders=0, managed=False):
    check(240 <= ticks <= 100000 and 1 <= players <= 6 and min_orders >= 0, 'Invalid run size')
    run = single(root.glob('room-*/world-0/replay-*'), 'authority run')
    if managed:
        check(not min_orders, 'Cannot verify minimum orders without a command journal')
        server = single((run.parent / 'logs').glob('TABMP_replay_woven_*.log'), 'managed authority log')
    else:
        server = run / 'probe-replay.log'
    log = server.read_text(encoding='utf-8-sig', errors='replace')
    authority.check_loaded(log)
    controls = []
    if managed:
        ticks, report = managed_run(run, log, ticks, players)
        controls.append(report)
        orders = 'unavailable'
    else:
        orders = room.verify_journal(run, log, ticks, players)
        check(orders >= min_orders, 'Insufficient orders')
    elapsed, _ = check_clock(log, ticks, slot=0)
    timing = progress(run / 'progress.csv', ticks, players)
    world, fields, entities = snapshot((run / 'probe-loaded.bin').read_bytes())
    check(room.engine_events(log, rf'AUTH READY slot=0 players={players} start=([0-9A-F]{{16}})') ==
          [f'{world:016X}'], 'Authority load snapshot differs from log')

    clients, diagnostics = [], []
    load_hashes = {world}
    for slot in range(1, players + 1):
        base = single((root / f'p{slot}').glob('drive_c/users/*/AppData/Local/TABMP/probe/*'),
                      f'original process directory for seat {slot}')
        path = single(base.glob('mod/logs/TABMP_replay*.log'), f'log for seat {slot}')
        clients.append(path)
        start = base / 'start'
        check((start / 'verified.txt').read_text(encoding='utf-8-sig') == str(ticks),
              f'Seat {slot} missing final tick receipt')
        loaded = single(start.glob('replay-*/probe-loaded.bin'), f'load snapshot for seat {slot}')
        digest, values, rows = snapshot(loaded.read_bytes())
        ready = single((s for s in verify_native.messages(path) if s.startswith('SEAT READY ')),
                       f'start message for seat {slot}')
        check(ready == f'SEAT READY slot={slot} players={players} start={digest:016X}',
              f'Seat {slot} load snapshot differs from log')
        check(rows == entities and len(values) == len(fields) and values[0] == fields[0],
              f'Seat {slot} initial entities, NextId or field count differ')
        load_hashes.add(digest)
        changed = [i for i, (a, b) in enumerate(zip(fields, values)) if a != b]
        if changed or digest != world:
            diagnostics.append(f'LOAD slot={slot} hashMatch={int(digest == world)} '
                               f'changedGlobals={",".join(map(str, changed)) or "none"}')

    # Always check the bindings and published samples, even for a strictly
    # identical load. Include the authority in the independent hash check.
    reports = verify_native.compare(server, clients, min_ticks=ticks, published=True)
    if not published:
        check(len(load_hashes) == 1, 'Different pre-tick authority/seat checksums. '
              'Use --published to audit published state separately.')
        # The game checksum omits some cached totals, including food supply.
        # Verify those against the snapshot even if every hash agrees.
        check(not diagnostics, 'Different pre-tick global values despite matching checksums. '
              'Use --published to show the differing fields.')
        verify_native.compare(server, clients, min_ticks=ticks)
    return [f'ROOM players={players} ticks={ticks} orders={orders} tps={ticks * 1000 / elapsed:.3f} '
            f'loadChecksumsIncludingAuthority={len(load_hashes)}', timing, *controls, *diagnostics, *reports]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    parser.add_argument('--ticks', type=int, required=True)
    parser.add_argument('--players', type=int, default=5)
    parser.add_argument('--min-orders', type=int, default=0)
    parser.add_argument('--published', action='store_true')
    parser.add_argument('--managed', action='store_true', help='Timed live fixture with save and pause controls')
    args = parser.parse_args()
    try:
        print(*audit(args.root, args.ticks, args.players, published=args.published,
                     min_orders=args.min_orders, managed=args.managed), sep='\n')
    except (OSError, UnicodeError):
        sys.exit('Cannot read private room evidence')
    except ValueError as error:
        sys.exit(str(error))


if __name__ == '__main__':
    main()
