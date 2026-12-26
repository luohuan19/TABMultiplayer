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

from authority import START, check_loaded, check_preparation, check_smoothing
from check_replay import ROW, check_clock, compare
from roundtrip import BATCH, COMMAND, batches, check_dispatch, read_hud, snapshot

COMMAND_FIELDS = ['tick', 'player', 'kind', 'seq', 'dispatch_us', 'deferred_us', 'lookup_us',
                  'overlap_us', 'diagnose_us', 'hud_us', 'site_us', 'refund_us']
VIEW_HEADER = struct.Struct('<4sqqQQi')
VIEW_LENGTH = struct.Struct('<i')


def check_journal(data, ticks):
    """Validate the authority's HUD and mayor orders before starting the engine."""
    events = read_hud(data, ticks)
    previous = sequence = 0
    for tick, count, group, raw in batches(data, ticks):
        if tick <= previous or len(group) != count:
            raise ValueError('Expected ordered command batches after the opening tick')
        previous = tick
        last = 0
        offset = BATCH.size
        for _ in range(count):
            player, kind, issued, seq, size = COMMAND.unpack_from(raw, offset)
            sequence += 1
            if not last < player <= 6 or issued != sequence or seq != sequence:
                raise ValueError('Invalid authority sequence or seat')
            last = player
            offset += COMMAND.size
            payload = raw[offset:offset+size]
            offset += size
            if kind == 3:  # batches() already validated the payload and round.
                continue
            # Same selection limit and payload layout as AuthorityWire.ValidHud.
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


def read_commands(path, events, rows):
    """Check every order against its enclosing frame. Retain only the first of each kind."""
    first = {}
    previous = None
    frame_us = 0
    with path.open(encoding='utf-8-sig', newline='') as stream:
        reader = csv.reader(stream, strict=True)
        if next(reader, None) != COMMAND_FIELDS:
            raise ValueError('Invalid command timing header')
        for event in events:
            row = next(reader, [])
            if len(row) != len(COMMAND_FIELDS) or not all(v.isascii() and v.isdecimal() for v in row):
                raise ValueError('Invalid or incomplete command timing trace')
            values = tuple(map(int, row))
            if values[:4] != event:
                raise ValueError('Timed orders differ from commands.bin')
            tick, _, kind, seq = event
            dispatch, deferred, lookup, overlap, diagnose, hud, site, refund = values[4:]
            # These are nested in dispatch. Site and refund can overlap inside the HUD call.
            if lookup + overlap + diagnose + hud > dispatch or max(site, refund) > hud:
                raise ValueError(f'Invalid nested timings for order {seq}')
            if tick != previous:
                previous, frame_us = tick, 0
            frame_us += dispatch + deferred
            if frame_us > rows[tick][0] + 2:
                raise ValueError(f'Command timings exceed frame work at tick {tick}')
            first.setdefault(kind, values)
        if next(reader, None) is not None:
            raise ValueError('Unexpected extra command timing')
    return first.values()


def read_view(replay, ticks):
    """Cross-check ViewTrace framing and timings. ViewDelta.Reader validates the payloads."""
    encode, decode = [], []
    previous_hash = key_bytes = 0
    with (replay / 'view.bin').open('rb') as packets, (replay / 'view.csv').open(
            encoding='utf-8-sig', newline='') as trace:
        total = os.fstat(packets.fileno()).st_size
        if not 1 <= ticks <= 100000 or total > 256 * 1024 * 1024:
            raise ValueError('View capture exceeds tick or size limits')
        reader = csv.reader(trace, strict=True)
        if next(reader, None) != ['tick', 'rows', 'bytes', 'encode_us', 'decode_us']:
            raise ValueError('Invalid view timing header')
        for i in range(ticks):
            row = next(reader, [])
            if len(row) != 5 or not all(v.isascii() and v.isdecimal() for v in row):
                raise ValueError(f'Invalid or incomplete view timing at tick {i}')
            tick, rows, size, encode_us, decode_us = map(int, row)
            prefix = packets.read(VIEW_LENGTH.size)
            if (len(prefix) != VIEW_LENGTH.size or VIEW_LENGTH.unpack(prefix)[0] != size or
                    not VIEW_HEADER.size <= size <= min(8388608, total - packets.tell())):
                raise ValueError(f'Invalid or truncated view packet at tick {i}')
            header = packets.read(VIEW_HEADER.size)
            if len(header) != VIEW_HEADER.size:
                raise ValueError(f'Truncated view header at tick {i}')
            magic, current, previous, base_hash, entity_hash, count = VIEW_HEADER.unpack(header)
            if (magic != b'TMV1' or current != i or tick != i or previous != i - 1 or
                    base_hash != previous_hash or count != rows or not 0 <= count <= 262144):
                raise ValueError(f'Invalid view metadata at tick {i}')
            if i == 0:
                if size != VIEW_HEADER.size + 20 * count:
                    raise ValueError('Invalid view keyframe size')
                key_bytes = size
            packets.seek(size - VIEW_HEADER.size, os.SEEK_CUR)
            previous_hash = entity_hash
            encode.append(encode_us)
            decode.append(decode_us)
        if packets.tell() != total or next(reader, None) is not None:
            raise ValueError('Unexpected extra view data')
    p95 = (95 * ticks - 1) // 100
    # Steady traffic includes a 4-byte prefix per delta, excluding the initial keyframe.
    delta_bytes = total - key_bytes - ticks * VIEW_LENGTH.size
    average = delta_bytes / (ticks - 1) if ticks > 1 else 0
    mbps = (average + VIEW_LENGTH.size) * 5 * 30 * 8 / 1000000 if ticks > 1 else 0
    return (f'VIEW ticks={ticks} keyBytes={key_bytes} deltaAvgBytes={average:.2f} '
            f'steadyFiveAt30Mbps={mbps:.4f} encodeP95Us={sorted(encode)[p95]} decodeP95Us={sorted(decode)[p95]}')


def percentiles(samples):
    """Nearest-rank percentiles and peak for sorted microsecond samples."""
    n = len(samples)
    values = ' '.join(f'p{p}_ms={samples[(p*n-1)//100]/1000:.3f}' for p in (50, 95, 99))
    return f'{values} max_ms={samples[-1]/1000:.3f}'


def intervals(rows):
    """Frame 30 starts at the previous completion, including the wait for its turn."""
    gaps = sorted(rows[i][1] - rows[i-1][1] for i in range(30, len(rows)))
    return (f'after=30 {percentiles(gaps)} '
            f'over_40ms={sum(t > 40000 for t in gaps)} over_50ms={sum(t > 50000 for t in gaps)}')


def summary(rows, start=0):
    """Work statistics and throughput including any pacing waits."""
    work = sorted(us for us, _ in rows[start:])
    n = len(work)
    elapsed = rows[-1][1] - (rows[start - 1][1] if start else 0)
    return (f'ticks={n} {percentiles(work)} '
            f'over_budget={sum(t*30 > 1000000 for t in work)} over_50ms={sum(t > 50000 for t in work)} '
            f'work_tps={n*1000000/sum(work):.3f} actual_tps={n*1000000/elapsed:.3f}')


def verify(work, ticks, events, final, workers, baseline, paced, cold=False, smooth=False, view_stream=False):
    if smooth and (not paced or baseline):
        raise ValueError('--smooth requires --paced and cannot be used with --baseline')
    if view_stream and (baseline or cold):
        raise ValueError('--view-stream cannot be used with --baseline or --cold')
    replay, = work.glob('replay-*')
    log = (replay / 'probe-replay.log').read_text(encoding='utf-8-sig', errors='replace')
    mode = f'BENCH START workers={workers} baseline={int(baseline)} paced={int(paced)}'
    if re.findall(r'BENCH START[^\r\n]*', log) != [mode]:
        raise ValueError('Missing or incorrect benchmark settings')
    check_loaded(log)
    prep = check_preparation(log, not (baseline or cold))
    pacing = check_smoothing(log, ticks, smooth)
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
    first = read_commands(replay / 'commands.csv', events, rows)
    view = read_view(replay, ticks) if view_stream else None
    print(mode)
    print(ends[0])
    print(prep)
    if pacing:
        print(pacing)
    if view:
        print(view)
    for values in first:
        print('FIRST', *(f'{k}={v}' for k, v in zip(COMMAND_FIELDS, values)), f'work_us={rows[values[0]][0]}')
    print(f'MATCH ticks={ticks} orders={len(events)} buckets=64 final=identical')
    print('ALL', summary(rows))
    if ticks > 30:
        print('AFTER30', summary(rows, 30))
        print('INTERVAL', intervals(rows))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('game', type=Path)
    parser.add_argument('source', type=Path, help='Authority world-0 or flattened start and journal')
    parser.add_argument('output', type=Path, help='Parent directory for private results')
    parser.add_argument('--workers', type=int, choices=range(1, 5), default=0,
                        help='Tile worker count, default automatic')
    parser.add_argument('--baseline', action='store_true', help='Use the original algorithm without order preparation')
    parser.add_argument('--cold', action='store_true', help='Skip order precompilation only')
    parser.add_argument('--paced', action='store_true', help='Target 30 ticks per second')
    parser.add_argument('--smooth', action='store_true', help='Advance heavy ticks by up to 8 ms with --paced')
    parser.add_argument('--view-stream', action='store_true',
                        help='Capture and measure an offline entity stream on the optimized engine')
    args = parser.parse_args()
    if args.smooth and (not args.paced or args.baseline):
        parser.error('--smooth requires --paced and cannot be used with --baseline')
    if args.view_stream and (args.baseline or args.cold):
        parser.error('--view-stream cannot be used with --baseline or --cold')
    try:
        args.output.mkdir(exist_ok=True, parents=True)
        work = Path(mkdtemp(prefix='benchmark-', dir=args.output.resolve()))
        print(f'Private run directory: {work}', flush=True)
        ticks, events, final = prepare(args.source, work)
        env = dict(os.environ, TABMP_PROBE_WORKERS=str(args.workers),
                   TABMP_PROBE_COLD=str(int(args.cold)),
                   TABMP_PROBE_SMOOTH=str(int(args.smooth)),
                   TABMP_PROBE_VIEW=str(int(args.view_stream)),
                   TABMP_PROBE_BASELINE=str(int(args.baseline)), TABMP_PROBE_PACED=str(int(args.paced)))
        runner = Path(__file__).with_name('run-headless.sh')
        with (work / 'console.log').open('xb') as log:
            subprocess.run(['bash', runner, args.game, work, str(ticks), '--benchmark'],
                           env=env, check=True, stdout=log, stderr=subprocess.STDOUT)
        verify(work, ticks, events, final, args.workers, args.baseline, args.paced, args.cold, args.smooth,
               args.view_stream)
    except (OSError, ValueError, csv.Error, subprocess.CalledProcessError) as exc:
        parser.exit(1, f'Benchmark failed: {exc}\n')


if __name__ == '__main__':
    main()
