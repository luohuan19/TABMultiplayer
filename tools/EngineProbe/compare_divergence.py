"""Compare only hashes.bin and globals.bin in an authority recording and replay.

Ticks are zero-based. Exit 0 for equal journals, 1 for different journals,
2 for incomplete data (including unequal lengths), 3 for invalid data.
"""

import argparse
from itertools import count, zip_longest
from pathlib import Path
import re
import struct

from check_replay import ROW
from compare_replay import global_names


HEADER = struct.Struct('<qi')  # RunWriter.Globals: tick, count, signed Int64 values


def rows(path, partial):
    header = ROW if path.name == 'hashes.bin' else HEADER
    values = None
    try:
        stream = path.open('rb')
    except FileNotFoundError:
        partial.append('missing')
        return
    with stream:
        for tick in count():
            data = stream.read(header.size)
            if not data:
                return
            if len(data) != header.size:
                partial.append('truncated')
                return
            current, *fields = header.unpack(data)
            if current != tick:
                raise ValueError(f'Out-of-order {path.name} at tick {tick}')
            if header is ROW:
                yield fields
                continue
            width, = fields
            if not 1 <= width <= 4096 or (values and values.size != width * 8):
                raise ValueError(f'Invalid or changing global field count at tick {tick}')
            if values is None:
                values = struct.Struct(f'<{width}q')
            data = stream.read(values.size)
            if len(data) != values.size:
                partial.append('truncated')
                return
            yield values.unpack(data)


def labels(dirs, log, width):
    if log:
        return global_names(log, width)
    for folder in dirs:
        for name in ('probe-replay.log', 'probe-record.log', 'TABMP.log'):
            try:
                return global_names(folder / name, width)
            except (OSError, ValueError):
                pass
    return ['NextId'] + [''] * (width - 1)


def compare(recording, replay, log=None):
    dirs = (recording, replay)
    paths = [folder / name for name in ('hashes.bin', 'globals.bin') for folder in dirs]
    for a, b in (paths[:2], paths[2:]):
        if a.exists() and b.exists() and a.samefile(b):
            raise ValueError('Specify two distinct journals')

    partial, lengths = [], [0] * 4
    first = state = buckets = globals_ = rejoin = None
    run = 0
    streams = (rows(p, partial) for p in paths)
    for tick, group in enumerate(zip_longest(*streams)):
        a, b, x, y = group
        for i, data in enumerate(group):
            if data is not None:
                lengths[i] += 1
        # A stopped run may flush one stream ahead of the other. Report
        # differences on either pair, but require both pairs to agree again.
        changed = False
        if a is not None and b is not None and a != b:
            changed = True
            if state is None and a[0] != b[0]:
                state = tick
            if buckets is None and a[1:] != b[1:]:
                buckets = tick, [i for i in range(64) if a[i + 1] != b[i + 1]]
        if x is not None and y is not None and x != y:
            if len(x) != len(y):
                raise ValueError('Different global field counts')
            changed = True
            if globals_ is None:
                globals_ = tick, x, y
        if changed and first is None:
            first = tick
        if first is not None and not changed and None not in group:
            if rejoin is None:
                rejoin = tick
            if tick == rejoin + run:
                run += 1

    if globals_:
        _, x, y = globals_
        names = labels(dirs, log, len(x))
    common = min(lengths)
    incomplete = partial or not common or max(lengths) != common
    status = 2 if incomplete else int(first is not None)
    result = ('MATCH', 'DIFFERENT', 'INCOMPLETE')[status]
    print(f'{result} hashes={lengths[0]}/{lengths[1]} globals={lengths[2]}/{lengths[3]} '
          f'compared={common} prefix={min(common, first) if first is not None else common}',
          *sorted(set(partial)))
    if first is not None:
        print(f'first={first} firstState={state} firstBuckets={buckets[0] if buckets else None} '
              f'firstGlobals={globals_[0] if globals_ else None}')
        if buckets:
            print(f'buckets={buckets[1]}')
        if globals_:
            indices = [i for i in range(len(x)) if x[i] != y[i]]
            print(f'changedGlobals={len(indices)}')
            for i in indices[:12]:
                # Never echo arbitrary log lines, paths or user-supplied text.
                label = names[i].strip()
                if (label not in ('LayerActivity (noise, hash)', 'LayerActivity (zombie-attracting noise grid, hash)')
                        and not re.fullmatch(r'(field )?[A-Za-z_#][A-Za-z_#0-9]{0,95}', label)):
                    label = '?'
                print(f'globals[{i}] {label}={x[i]}->{y[i]}')
        if rejoin is not None:
            print(f'rejoined={rejoin} through={rejoin+run-1} consecutive={run}')
        else:
            print('rejoined=unobserved' if incomplete else 'rejoined=never')
    return status


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('recording', type=Path)
    parser.add_argument('replay', type=Path)
    parser.add_argument('--globals-log', type=Path, help='Matching engine log with checksum field names')
    args = parser.parse_args(argv)
    try:
        return compare(args.recording, args.replay, args.globals_log)
    except OSError:
        print('INVALID cannot read journal or log')
    except ValueError as exc:
        print(f'INVALID {exc}')
    return 3


if __name__ == '__main__':
    raise SystemExit(main())
