"""Check a completed native room against each participant's final process log."""

import argparse
import math
from pathlib import Path
import re
import sys


INFO = re.compile(r'^\d\d:\d\d:\d\d\.\d{3} \[INF\] \[T\d+\] (.*)$')
STATE = re.compile(
    r'NATIVE (PUBLISH|MIRROR|SOURCE|COMPLETE)(?: slot=([1-6]) localTicks=(\d+))? '
    r'ticks=([1-9]\d*) rows=(\d+) hash=([0-9A-F]{16}) colony=([0-9A-F]{16}) '
    r'grid=([0-9A-F]{16}) updates=(\d+) created=(\d+) removed=(\d+) poses=\d+ '
    r'bytes=(\d+) maxBytes=\d+ workMs=[\d.,]+ .*')
START = re.compile(r'AUTH START verified=([1-6]) tick=0 hash=([0-9A-F]{16})(?: nativeOffline=([1-6](?:,[1-6]){0,4}))?')
FINAL = re.compile(r'AUTH FINAL slot=([1-6]) ack=(\d+) duplicates=\d+ failure=none')
READY = re.compile(r'NATIVE READY authorityTick=0 authorityHash=([0-9A-F]{16}) localTicks=0')
RETURN = re.compile(r'NATIVE RETURN slot=([1-6]) tick=(\d+) localTicks=0 retained=(?:True|False)')
SEAT = re.compile(r'SEAT READY slot=([1-6]) players=([1-6]) start=([0-9A-F]{16})')
LOADED = re.compile(r'AUTH READY slot=0 players=([1-6]) start=([0-9A-F]{16})')
OPENING = re.compile(r'SEAT OPENING local=([0-9A-F]{16}) restored=([0-9A-F]{16})')
BEGIN = re.compile(r'NATIVE BEGIN source=(True|False) count=([1-9]\d*) rows=([0-9A-F]{16})')
END = re.compile(r'AUTH COMPLETE ticks=([1-9]\d*) slot=0')
RENDER = re.compile(r'NATIVE RENDER players=([1-6]) through=(\d+) .* intervals=(\d+) .* '
                    r'fps=(\d+[.,]\d+) p95FrameMs=(\d+[.,]\d+) p99FrameMs=(\d+[.,]\d+) '
                    r'over50ms=(\d+) maxFrameMs=\d+[.,]\d+')


def check(condition, reason):
    if not condition:
        raise ValueError(reason)


def messages(path):
    # Accept only whole lines from the logger. Do not copy player names,
    # paths, invitations, messages or free-form exception text to stdout.
    with path.open(encoding='utf-8-sig', errors='replace') as log:
        for line in log:
            match = INFO.fullmatch(line.rstrip('\r\n'))
            if match:
                yield match[1]


class Evidence:
    def __init__(self, path, server):
        self.states = {}
        self.acks = {}
        self.render = None
        self.bindings = []
        self.loaded = self.opening = None
        self.start = self.end = self.seat = self.origin = self.last = None
        for msg in messages(path):
            m = STATE.fullmatch(msg)
            if m:
                periodic = m[1] in ('PUBLISH', 'MIRROR')
                check(server == (m[1] in ('SOURCE', 'PUBLISH')), 'Mixed log roles')
                if periodic:
                    check(int(m[4]) not in self.states, 'Duplicate sample')
                    self.states[int(m[4])] = m
                else:
                    check(self.last is None, 'Duplicate final state')
                    self.last = m
            elif msg.startswith('NATIVE BEGIN '):
                self.bindings.append(BEGIN.fullmatch(msg))
            elif server:
                if msg.startswith('AUTH READY '):
                    check(self.loaded is None, 'Duplicate authority opening')
                    self.loaded = LOADED.fullmatch(msg)
                    check(self.loaded, 'Invalid authority opening')
                elif msg.startswith('AUTH START '):
                    check(self.start is None, 'Duplicate start')
                    self.start = START.fullmatch(msg)
                    check(self.start, 'Invalid start')
                elif msg.startswith('AUTH COMPLETE '):
                    check(self.end is None, 'Duplicate completion')
                    self.end = END.fullmatch(msg)
                    check(self.end, 'Invalid completion')
                elif msg.startswith('AUTH FINAL '):
                    final = FINAL.fullmatch(msg)
                    check(final and int(final[1]) not in self.acks, 'Missing or duplicate receipt')
                    self.acks[int(final[1])] = int(final[2])
            elif msg.startswith('SEAT OPENING '):
                check(self.opening is None and self.seat is None, 'Duplicate or late seat opening')
                self.opening = OPENING.fullmatch(msg)
                check(self.opening, 'Invalid seat opening')
            elif msg.startswith('SEAT READY '):
                check(self.seat is None, 'Duplicate seat')
                self.seat = SEAT.fullmatch(msg)
                check(self.seat, 'Invalid seat')
            elif msg.startswith(('NATIVE READY ', 'NATIVE RETURN ')):
                check(self.origin is None, 'Duplicate client start')
                self.origin = READY.fullmatch(msg) or RETURN.fullmatch(msg)
                check(self.origin, 'Invalid initial state or local simulation ran')
            elif msg.startswith('NATIVE RENDER '):
                self.render = RENDER.fullmatch(msg)
                check(self.render, 'Invalid frame timing summary')
        check(self.last, 'Final state missing')


def compare(server_path, clients, *, min_ticks=1, require_fps=None, max_p95_ms=None, published=False):
    """Return a numeric report or fail on missing evidence, divergence or an unmet FPS target."""
    for limit in (min_ticks, require_fps, max_p95_ms):
        check(limit is None or (math.isfinite(limit) and limit > 0), 'Thresholds must be finite and positive')
    seats = len(clients)
    check(1 <= seats <= 6, 'Supply a full set of one to six client logs')
    host = Evidence(server_path, True)
    ticks = int(host.last[4])
    check(host.start and host.end and int(host.end[1]) == ticks and ticks >= min_ticks, 'Incomplete authority')
    check(host.acks == {slot: ticks - 1 for slot in range(1, seats + 1)}, 'Incomplete acknowledgements')
    # These are the actual publication boundaries, not averaged windows.
    offline = [int(x) for x in host.start[3].split(',')] if host.start[3] else []
    check(len(offline) == len(set(offline)) and all(slot in host.acks for slot in offline) and
          int(host.start[1]) + len(offline) == seats, 'Incorrect initial seat count')
    expected = host.states.keys()
    check(1 in expected and len(expected) == 1 + ticks // 300 and
          all(t == 1 or t <= ticks and t % 300 == 0 for t in expected), 'Missing authority samples')
    # Some legacy logs lack the authority's initial hash. Whenever present,
    # compare it even if the seats predate the optional restoration record.
    # A separate publication audit requires identical entity bindings, the
    # verified first tick and all published samples, with no returns.
    initial = set()
    restored = 0
    if published:
        check(not offline and len(host.bindings) == 1 and host.bindings[0] and
              host.bindings[0][1] == 'True', 'Missing authority binding or late admission')
    reports = {}
    for client in clients:
        peer = Evidence(client, False)
        check(peer.seat and peer.origin and peer.last[3] == '0', 'Missing initial state or local simulation ran')
        slot = int(peer.seat[1])
        check(slot not in reports and peer.last[2] == str(slot) and int(peer.seat[2]) == seats,
              'Mismatched or duplicate seat')
        initial.add(peer.seat[3])
        returned = peer.origin.re is RETURN
        if published:
            check(not returned and len(peer.bindings) == 1 and peer.bindings[0] and
                  peer.bindings[0][1] == 'False' and
                  peer.bindings[0].groups()[1:] == host.bindings[0].groups()[1:],
                  f'Seat {slot} missing or mismatched initial binding, or returned')
        else:
            check(len(initial) == 1, 'Different pre-tick load checksums')
            if host.loaded:
                check(int(host.loaded[1]) == seats and host.loaded[2] == peer.seat[3],
                      f'Seat {slot} differs from authority before tick zero')
            if peer.opening:
                restored += 1
                check(host.loaded and peer.opening[2] == peer.seat[3],
                      f'Seat {slot} has inconsistent opening evidence')
        first = 1
        if returned:
            first = int(peer.origin[2]) + 1
            check(int(peer.origin[1]) == slot and 1 <= first <= ticks, 'Invalid return')
        else:
            check(slot not in offline and peer.origin[1] == host.start[2], 'First tick differs')
        check(peer.states.keys() == {n for n in expected if n >= first}, 'Missing client samples')

        def same(source, mirror):
            # Counts of creations, removals, changes and bytes restart when a
            # fresh process loads a checkpoint. The displayed state must match.
            end = 8 if returned else 12
            check(source.groups()[3:end] == mirror.groups()[3:end],
                  f'Seat {slot} differs after {source[4]} ticks')

        for number, state in peer.states.items():
            same(host.states[number], state)
        same(host.last, peer.last)
        report = f'slot={slot} start={first} samples={len(peer.states)} localTicks=0'
        render = peer.render
        if render:
            check(int(render[1]) == seats and first <= int(render[2]) + 1 <= ticks, 'Incorrect render range')
            report += f' intervals={render[3]} fps={render[4]} p95_ms={render[5]} p99_ms={render[6]} over50={render[7]}'
        if require_fps is not None or max_p95_ms is not None:
            check(render and int(render[2]) == ticks - 1 and int(render[3]) >= 300,
                  f'Seat {slot} has insufficient focused renders')
        if require_fps is not None:
            check(float(render[4].replace(',', '.')) >= require_fps, f'Seat {slot} missed FPS target')
        if max_p95_ms is not None:
            check(0 < float(render[5].replace(',', '.')) <= max_p95_ms,
                  f'Seat {slot} missed P95 frame time target')
        reports[slot] = report
    check(restored in (0, seats), 'Incomplete seat opening evidence')
    label = f'PUBLISHED MATCH loadChecksums={len(initial)}' if published else 'MATCH'
    return [f'{label} players={seats} ticks={ticks} rows={host.last[5]} bytes={host.last[12]}'] + [
        reports[n] for n in sorted(reports)]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('authority', type=Path)
    parser.add_argument('clients', nargs='+', type=Path)
    parser.add_argument('--min-ticks', type=int, default=1)
    parser.add_argument('--published', action='store_true',
                        help='Audit initial entity bindings and published states for original seats only. '
                             'Report distinct pre-tick checksums separately.')
    parser.add_argument('--require-fps', type=int, metavar='FPS',
                        help='Require this average over at least 300 focused render intervals per seat')
    parser.add_argument('--max-p95-ms', type=float, metavar='MS',
                        help='Require each seat to meet the P95 frame time over at least 300 focused intervals')
    args = parser.parse_args()
    try:
        print(*compare(args.authority, args.clients, min_ticks=args.min_ticks,
                       require_fps=args.require_fps, max_p95_ms=args.max_p95_ms, published=args.published), sep='\n')
    except OSError:
        sys.exit('Cannot read an input log')
    except ValueError as error:
        sys.exit(str(error))


if __name__ == '__main__':
    main()
