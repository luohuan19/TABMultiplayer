"""Diagnose a stopped authority replay using two run directories or hashes.bin files.

Read optional commands.bin and probe-tick-N.bin beside each hash file. A benchmark
normally has no output command journal. Use check_replay.py for full verification.
"""

import argparse
from itertools import zip_longest
from pathlib import Path
import re
import struct

from check_replay import ROW
from roundtrip import batches, point, snapshot


def capture(path, tick, state):
    """Read the raw Checksum.Serialize snapshot for this exact hash row."""
    checksum, globals_, rows = snapshot(path.read_bytes(), expected_tick=tick)
    if checksum != state:
        raise ValueError(f'Snapshot does not match tick {tick} and state {state:016X} in {path}')
    return globals_, rows


def show_entities(paths, tick, states, log):
    files = [p.with_name(f'probe-tick-{tick}.bin') for p in paths]
    if not all(p.is_file() for p in files):
        print(f'No paired probe-tick-{tick}.bin snapshots')
        return
    left, right = (capture(p, tick, s) for p, s in zip(files, states))
    show_changes(*left, *right, log, paths)


def compare_loaded(reference, replay, log=None):
    paths = [p / 'probe-loaded.bin' if p.is_dir() else p for p in (reference, replay)]
    if paths[0].samefile(paths[1]):
        raise ValueError('Specify two distinct load snapshots')
    a, b = (snapshot(p.read_bytes()) for p in paths)
    print(f'Pre-tick load state={a[0]:016X}->{b[0]:016X}')
    show_changes(*a[1:], *b[1:], log, paths)
    # Include the diagnostic globals, even those outside the multiplayer hash.
    return a == b


def global_names(log, count):
    # Checksum.Globals appends a final label containing a comma. Use the
    # declared number of fields rather than splitting that label in two.
    with log.open(encoding='utf-8-sig', errors='replace') as stream:
        for line in stream:
            match = re.search(r'Checksum globals \((\d+)\): (NextId,.+)', line)
            if match:
                labels = match[2].split(',', count - 1)
                if int(match[1]) == count and len(labels) == count:
                    return labels
                break
    raise ValueError('Missing or incompatible checksum field names in the supplied log')


def type_names(path):
    """Read the optional type map written by Session.WriteTypes."""
    names = {}
    table = path.with_name('types.txt')
    if table.is_file():
        with table.open(encoding='utf-8-sig', errors='replace') as stream:
            for line in stream:
                key, _, label = line.rstrip('\r\n').partition('\t')
                if re.fullmatch('[0-9a-fA-F]{8}', key) and label and label.isprintable():
                    names[int(key, 16)] = label
    return names


def show_changes(left_globals, left, right_globals, right, log, paths):
    if len(left_globals) != len(right_globals):
        raise ValueError('Different global field counts, check the game and Mod builds')
    labels = global_names(log, len(left_globals)) if log else None
    changes = [(i, a, b) for i, (a, b) in enumerate(zip(left_globals, right_globals)) if a != b]
    for i, a, b in changes[:20]:
        label = f' {labels[i]}' if labels else ''
        print(f'  globals[{i}]{label}={a}->{b}')
    changed = sorted(i for i in left.keys() | right.keys() if left.get(i) != right.get(i))
    print(f'NextId={left_globals[0]}->{right_globals[0]} changedEntities={len(changed)} changedGlobals={len(changes)}')
    if not changed:
        return
    types = [type_names(p) for p in paths]
    for key in changed[:20]:
        if key not in left:
            detail = 'only in replay'
        elif key not in right:
            detail = 'only in reference'
        else:
            # Match the checksum's exact float bits, including signed zero.
            detail = ' '.join(f'{name}=0x{a & 0xffffffff:08X}->0x{b & 0xffffffff:08X}'
                              for name, a, b in zip(('Type', 'X', 'Y'), left[key], right[key]) if a != b)
        kind = (left.get(key) or right[key])[0] & 0xffffffff
        name = types[0].get(kind) or types[1].get(kind)
        extra = f' type={name}' if name else ''
        if key in left and key in right and left[key][1:] != right[key][1:]:
            x, y = point(left[key])
            u, v = point(right[key])
            extra += f' position=({x:.9g},{y:.9g})->({u:.9g},{v:.9g})'
        print(f'  id={key} bucket={key % 64} {detail} typeHash={kind:08X}{extra}')


def compare_orders(paths, ticks, stop):
    files = [p.with_name('commands.bin') for p in paths]
    left, right = [list(batches(p.read_bytes(), ticks, room=True)) if p.is_file() else None for p in files]
    if left is not None and stop is not None:
        last = next((batch for batch in reversed(left) if batch[0] <= stop), None)
        if last:
            print(f'Last reference orders (tick, player, kind, seq)={last[2]}')
    if left is None or right is None:
        print('No paired commands.bin journals')
        return True
    for a, b in zip_longest(left, right):
        if a is None or b is None or a[3] != b[3]:
            print(f'First command batch mismatch (tick, player, kind, seq)={a and a[2]}->{b and b[2]}')
            if a and b and a[2] == b[2]:
                print('  Order metadata matches, issue time or payload differs')
            return False
    print(f'Matching command batches={len(left)}')
    return True


def compare(reference, replay, log=None):
    paths = [p / 'hashes.bin' if p.is_dir() else p for p in (reference, replay)]
    if paths[0].samefile(paths[1]):
        raise ValueError('Specify two distinct hash files')
    sizes = [divmod(p.stat().st_size, ROW.size) for p in paths]
    if any(tail for _, tail in sizes):
        raise ValueError('Truncated hash row')
    counts = [count for count, _ in sizes]
    if not max(counts):
        raise ValueError('Both hash files are empty')
    print(f'Rows reference={counts[0]} replay={counts[1]}')
    stop = None
    with paths[0].open('rb') as ref, paths[1].open('rb') as result:
        for tick in range(min(counts)):
            a, b = ROW.unpack(ref.read(ROW.size)), ROW.unpack(result.read(ROW.size))
            if a[0] != tick or b[0] != tick:
                raise ValueError(f'Expected tick {tick}, got {a[0]} and {b[0]}')
            if a != b:
                stop = tick
                groups = [i for i in range(64) if a[2 + i] != b[2 + i]]
                print(f'First mismatch at tick {tick} state={a[1]:016X}->{b[1]:016X}')
                print(f'Buckets (entity ID % 64)={groups}' if groups else 'Entity buckets agree, check globals')
                show_entities(paths, tick, (a[1], b[1]), log)
                break
    if stop is None and counts[0] != counts[1]:
        stop = min(counts)
        print(f'Common prefix matches, first missing tick={stop}')
    orders_match = compare_orders(paths, max(counts), stop)
    return stop is None and orders_match


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('reference', type=Path)
    parser.add_argument('replay', type=Path)
    parser.add_argument('--loaded', action='store_true',
                        help='Compare two probe-loaded.bin files or their run directories before tick zero')
    parser.add_argument('--globals-log', type=Path,
                        help='Use the matching engine log to label differing global fields')
    args = parser.parse_args(argv)
    try:
        check = compare_loaded if args.loaded else compare
        if not check(args.reference, args.replay, args.globals_log):
            return 1
    except (OSError, ValueError, struct.error) as exc:
        parser.error(str(exc))
    print('MATCH load snapshots' if args.loaded else 'MATCH all hash rows')
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
