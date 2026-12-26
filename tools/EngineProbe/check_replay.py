"""Verify complete, ordered TABMP state and bucket checksums against a recording."""

import argparse
import re
import struct
from pathlib import Path


# Row layout consumed by RunFiles.ReadHashes.
ROW = struct.Struct('<q65Q')


def compare(reference, replay, ticks, *, start=0):
    if not 0 <= start < ticks:
        raise ValueError('Expected a nonempty tick range')
    reference.seek(start * ROW.size)
    for tick in range(start, ticks):
        a = reference.read(ROW.size)
        b = replay.read(ROW.size)
        if len(a) != ROW.size or len(b) != ROW.size:
            raise ValueError(f'Missing or truncated record at tick {tick}')
        original, measured = ROW.unpack(a), ROW.unpack(b)
        if original[0] != tick or measured[0] != tick:
            raise ValueError(f'Expected tick {tick}, got {original[0]} and {measured[0]}')
        if a != b:
            groups = [i for i in range(64) if original[i + 2] != measured[i + 2]]
            raise ValueError(f'First mismatch at tick {tick}, state match {original[1] == measured[1]}, buckets {groups}')
    if replay.read(1):
        raise ValueError(f'Unexpected extra replay data after tick {ticks-1}')


def check_clock(log, ticks, strict_images=False, *, recording=False, start=0, slot=None):
    """Require an actual headless run, not an ordinary replay with a matching hash."""
    takeovers = re.findall(r'CLOCK PROBE took over at (\d+),', log)
    if not 0 <= start < ticks or takeovers != [str(start)] or 'HEADLESS platform selected' not in log:
        raise ValueError(f'No unique headless clock takeover at tick {start}')
    counters = re.findall(r'HEADLESS images=(\d+) drawRequests=(\d+) bitmaps=(\d+)', log)
    if len(counters) != 2 or counters[0][1:] != counters[1][1:]:
        raise ValueError(f'Missing counters or additional draw/bitmap requests during simulation {counters}')
    # NullPlatform.LoadImage hands the engine an opaque object. Entity creation
    # can request one without touching a pixel, drawing or allocating a bitmap.
    images = int(counters[1][0]) - int(counters[0][0])
    if images < 0 or (strict_images and images):
        raise ValueError(f'Unexpected change in placeholder image requests {images}')
    samples = re.findall(r'CLOCK PROBE tick=(\d+) advanced=(\d+) elapsedMs=(\d+)', log)
    if not samples or tuple(map(int, samples[-1][:2])) != (ticks, ticks - start):
        raise ValueError('Clock did not advance through the entire requested range')
    result = (f'PROBE SAVED ticks={ticks} elapsedMs=' if recording else
              f'Replay finished: MATCH: all {ticks - start} compared ticks ')
    if slot is not None:
        result = f'AUTH COMPLETE ticks={ticks} slot={slot}'
    if 'DIVERGED at tick' in log or result not in log:
        raise ValueError('No matching final result')
    elapsed = int(samples[-1][2])
    if elapsed <= 0:
        raise ValueError('Invalid elapsed time')
    return elapsed, images


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('reference', type=Path)
    parser.add_argument('replay', type=Path)
    parser.add_argument('ticks', type=int)
    parser.add_argument('--start', type=int, default=0, help='First absolute tick in the replay')
    parser.add_argument('--headless-log', type=Path,
                        help='Require headless takeover with no additional draws or bitmaps')
    parser.add_argument('--strict-images', action='store_true',
                        help='Also reject requests for placeholder image handles')
    args = parser.parse_args()
    if args.strict_images and not args.headless_log:
        parser.error('--strict-images requires --headless-log')
    try:
        if args.reference.samefile(args.replay):
            raise ValueError('Specify two distinct files')
        with args.reference.open('rb') as ref, args.replay.open('rb') as result:
            compare(ref, result, args.ticks, start=args.start)
        count = args.ticks - args.start
        if args.headless_log:
            log = args.headless_log.read_text(encoding='utf-8-sig', errors='replace')
            elapsed, images = check_clock(log, args.ticks, args.strict_images, start=args.start)
            print(f'CLOCK  {elapsed/1000:.3f} s, {1000*count/elapsed:.3f} TPS, '
                  f'0 draws, 0 bitmaps, {images} placeholder image requests')
    except (OSError, ValueError) as exc:
        parser.error(str(exc))
    print(f'MATCH  {count} ordered ticks, including all 64 buckets per tick')
