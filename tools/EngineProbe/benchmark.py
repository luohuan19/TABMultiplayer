"""Measure one headless engine against a verified authority journal."""

import argparse
import csv
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
from tempfile import mkdtemp

from authority import START
from check_replay import ROW, check_clock, compare
from roundtrip import BATCH, COMMAND, batches, check_dispatch, read_hud, snapshot


def check_journal(data, ticks):
    """Validate the authority's HUD-only subset before handing it to the game."""
    events = read_hud(data, ticks)
    previous = sequence = 0
    for tick, count, group, raw in batches(data, ticks):
        if tick <= previous or len(group) != count:
            raise ValueError('Expected ordered HUD batches after the opening tick')
        previous = tick
        last = 0
        offset = BATCH.size
        for _ in range(count):
            player, _, issued, seq, size = COMMAND.unpack_from(raw, offset)
            sequence += 1
            if not last < player <= 6 or issued != sequence or seq != sequence:
                raise ValueError('Invalid authority sequence or seat')
            last = player
            offset += COMMAND.size
            payload = raw[offset:offset+size]
            offset += size
            # Same selection limit and payload layout as AuthorityWire.ReadHud.
            if size < 69 or size > 69 + 128*8 or size != 69 + 8*int.from_bytes(payload[:4], 'little'):
                raise ValueError('Invalid HUD selection size')
            *coords, flag, modifiers = struct.unpack_from('<2f20x6fBi', payload, size-57)
            if flag > 1 or modifiers & ~0x107 or not all(abs(v) <= 1000000 for v in coords):
                raise ValueError('Invalid HUD position or modifiers')
    return events


def prepare(source, work):
    # An authority world has the start files at the top and the journal
    # in its replay directory. Also accept a single, flattened fixture.
    journal = source
    if not (source / 'hashes.bin').exists():
        candidates = [p for p in source.glob('replay-*') if p.is_dir()]
        if len(candidates) != 1:
            raise ValueError('Expected one authority replay directory')
        journal, = candidates
    ticks, remainder = divmod((journal / 'hashes.bin').stat().st_size, ROW.size)
    if remainder or not 1 <= ticks <= 100000:
        raise ValueError('Expected 1..100000 complete checksum rows')
    with (journal / 'hashes.bin').open('rb') as reference:
        for tick in range(ticks):
            row = reference.read(ROW.size)
            if len(row) != ROW.size or ROW.unpack(row)[0] != tick:
                raise ValueError(f'Invalid reference checksum at tick {tick}')
    final = (journal / 'probe-replayed.bin').read_bytes()
    snapshot(final)
    data = (journal / 'commands.bin').read_bytes()
    events = check_journal(data, ticks)
    # Keep the final snapshot out of the engine input.
    for name in START:
        shutil.copyfile(source / name, work / name)
    (work / 'commands.bin').write_bytes(data)
    shutil.copyfile(journal / 'hashes.bin', work / 'hashes.bin')
    return ticks, events, final


def read_timings(path, ticks):
    rows = []
    previous = 0
    with path.open(encoding='utf-8-sig', newline='') as stream:
        reader = csv.reader(stream, strict=True)
        if next(reader, None) != ['tick', 'work_us', 'elapsed_us']:
            raise ValueError('Invalid benchmark header')
        for i, row in enumerate(reader):
            if i >= ticks or len(row) != 3 or not all(v.isascii() and v.isdecimal() for v in row):
                raise ValueError(f'Invalid benchmark row at tick {i}')
            tick, work, elapsed = map(int, row)
            # Allow one microsecond of independent timestamp rounding.
            if tick != i or elapsed <= previous or not 0 < work <= elapsed - previous + 1:
                raise ValueError(f'Invalid benchmark timing at tick {i}')
            rows.append((work, elapsed))
            previous = elapsed
    if len(rows) != ticks:
        raise ValueError('Incomplete benchmark trace')
    return rows


def summary(rows, start=0):
    """Nearest-rank work percentiles. Elapsed time includes any pacing waits."""
    work = sorted(us for us, _ in rows[start:])
    n = len(work)
    elapsed = rows[-1][1] - (rows[start - 1][1] if start else 0)
    percentiles = ' '.join(f'p{p}_ms={work[(p*n-1)//100]/1000:.3f}' for p in (50, 95, 99))
    return (f'ticks={n} {percentiles} max_ms={work[-1]/1000:.3f} '
            f'over_budget={sum(t*30 > 1000000 for t in work)} over_50ms={sum(t > 50000 for t in work)} '
            f'work_tps={n*1000000/sum(work):.3f} actual_tps={n*1000000/elapsed:.3f}')


def verify(work, ticks, events, final, workers, baseline, paced):
    replay, = work.glob('replay-*')
    log = (replay / 'probe-replay.log').read_text(encoding='utf-8-sig', errors='replace')
    mode = f'BENCH START workers={workers} baseline={int(baseline)} paced={int(paced)}'
    if re.findall(r'BENCH START[^\r\n]*', log) != [mode]:
        raise ValueError('Missing or incorrect benchmark settings')
    ends = re.findall(r'BENCH END[^\r\n]*', log)
    end = re.fullmatch(r'BENCH END tileWorkers=(\d+) sorted=(\d+) skipped=(\d+)', ends[0]) if len(ends) == 1 else None
    if not end:
        raise ValueError('Missing or malformed benchmark completion')
    active, sorts, skips = map(int, end.groups())
    if active > 4 or (workers and active and active != workers):
        raise ValueError('Unexpected tile worker count')
    if sorts + skips != ticks or (baseline and skips):
        raise ValueError('Incorrect checksum sort counts')
    duration, _ = check_clock(log, ticks)
    check_dispatch(events, log)
    with (work / 'hashes.bin').open('rb') as ref, (replay / 'hashes.bin').open('rb') as result:
        compare(ref, result, ticks)
    if (replay / 'probe-replayed.bin').read_bytes() != final:
        raise ValueError('Final snapshot differs from the authority')
    rows = read_timings(replay / 'benchmark.csv', ticks)
    # The elapsed clock is stopped just after the last reference-hash lookup.
    if not -999 <= duration * 1000 - rows[-1][1] <= 5000:
        raise ValueError('Timing trace and engine clock disagree')
    print(mode)
    print(ends[0])
    print(f'MATCH ticks={ticks} orders={len(events)} buckets=64 final=identical')
    print('ALL', summary(rows))
    if ticks > 30:
        print('AFTER30', summary(rows, 30))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('game', type=Path)
    parser.add_argument('source', type=Path, help='Authority world-0 or flattened start and journal')
    parser.add_argument('output', type=Path, help='Parent directory for private results')
    parser.add_argument('--workers', type=int, choices=range(1, 5), default=0,
                        help='Tile worker count, default automatic')
    parser.add_argument('--baseline', action='store_true', help='Use the original algorithm')
    parser.add_argument('--paced', action='store_true', help='Target 30 ticks per second')
    args = parser.parse_args()
    try:
        args.output.mkdir(exist_ok=True, parents=True)
        work = Path(mkdtemp(prefix='benchmark-', dir=args.output.resolve()))
        print(f'Private run directory: {work}', flush=True)
        ticks, events, final = prepare(args.source, work)
        env = dict(os.environ, TABMP_PROBE_WORKERS=str(args.workers),
                   TABMP_PROBE_BASELINE=str(int(args.baseline)), TABMP_PROBE_PACED=str(int(args.paced)))
        runner = Path(__file__).with_name('run-headless.sh')
        with (work / 'console.log').open('xb') as log:
            subprocess.run(['bash', runner, args.game, work, str(ticks), '--benchmark'],
                           env=env, check=True, stdout=log, stderr=subprocess.STDOUT)
        verify(work, ticks, events, final, args.workers, args.baseline, args.paced)
    except (OSError, ValueError, csv.Error, subprocess.CalledProcessError) as exc:
        parser.exit(1, f'Benchmark failed: {exc}\n')


if __name__ == '__main__':
    main()
