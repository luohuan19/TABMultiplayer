"""Measure one headless engine against a verified authority journal."""

import argparse
from contextlib import ExitStack, contextmanager
import csv
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import subprocess
from tempfile import mkdtemp
from time import monotonic

from authority import START, check_loaded, check_preparation, check_smoothing
from check_replay import ROW, check_clock, compare
from roundtrip import BATCH, COMMAND, batches, check_dispatch, snapshot

COMMAND_FIELDS = ['tick', 'player', 'kind', 'seq', 'dispatch_us', 'deferred_us', 'lookup_us',
                  'overlap_us', 'diagnose_us', 'hud_us', 'site_us', 'refund_us']
VIEW_HEADER = struct.Struct('<4sqqQQi')
VIEW_LENGTH = struct.Struct('<i')
HUD_SLOT = struct.Struct('<4sQ')
NATIVE_SELECTION_LIMIT = 4096
NATIVE_ORDER_LIMIT = 16
# Each 19-byte journal command header also consumes a one-byte dispatch
# receipt on the native wire. Keep the original six full selections' budget.
NATIVE_RECEIPT_BYTES = 1
NATIVE_BATCH_BYTES = 6 * (COMMAND.size + NATIVE_RECEIPT_BYTES + 69 + NATIVE_SELECTION_LIMIT * 8 + HUD_SLOT.size)
LIVE_MODES = ('clean', 'stall', 'drop', 'corrupt', 'disconnect')
LIVE_FIELDS = ['seat', 'frames', 'keys', 'skipped', 'final', 'count', 'hash', 'bytes', 'max_queue',
               'connections', 'nacks']
FIRE_CLOCK_LIMIT = 8 * 1024 * 1024


def check_journal(data, ticks, *, native=False):
    """Validate each recorded order against the selected room protocol."""
    events = []
    # Match AuthorityWire.LegacySelectionLimit and NativePacket.SelectionLimit.
    selection_limit = NATIVE_SELECTION_LIMIT if native else 128
    previous = sequence = 0
    for tick, count, group, raw in batches(data, ticks, room=native):
        if tick <= previous or len(group) != count:
            raise ValueError('Expected ordered command batches after the opening tick')
        if native and (count > NATIVE_ORDER_LIMIT or
                       len(raw) - BATCH.size + count * NATIVE_RECEIPT_BYTES > NATIVE_BATCH_BYTES):
            raise ValueError('Native command batch exceeds order or byte limit')
        events.extend(group)
        previous = tick
        last = 0
        offset = BATCH.size
        for _ in range(count):
            player, kind, issued, seq, size = COMMAND.unpack_from(raw, offset)
            sequence += 1
            # Native batches preserve global acceptance order. A seat may
            # recur within a tick. Legacy batches still visit each seat once.
            if (not 1 <= player <= 6 or (not native and player <= last)
                    or issued != sequence or seq != sequence):
                raise ValueError('Invalid authority sequence or seat')
            last = player
            offset += COMMAND.size
            payload = raw[offset:offset+size]
            offset += size
            if kind in (3, 6, 8):
                # batches() checks the election, empty RepairAll and bounded
                # CancelOrder identity. The authority gives a vote its own tick.
                if native and kind == 3 and count != 1:
                    raise ValueError('Unexpected order alongside an election')
                continue
            selected = int.from_bytes(payload[:4], 'little')
            plain = 69 + selected * 8
            if selected > selection_limit or size < plain:
                raise ValueError('Invalid HUD selection size')
            if size != plain:
                if not native or kind != 1 or size != plain + HUD_SLOT.size:
                    raise ValueError('Invalid HUD slot size')
                tag, identity = HUD_SLOT.unpack_from(payload, plain - 4)
                if not identity or not (tag == b'BNS1' or tag in (b'GAR1', b'MRC1') and selected == 1):
                    raise ValueError('Invalid HUD slot identity')
            *coords, flag = struct.unpack_from('<2f20x6fB', payload, plain - 57)
            modifiers = int.from_bytes(payload[-4:], 'little')
            if flag > 1 or modifiers & ~0x107 or not all(abs(v) <= 1000000 for v in coords):
                raise ValueError('Invalid HUD position or modifiers')
    if not events:
        raise ValueError('No phase-zero orders in recording')
    return events


def copy_fire_clock(journal, work):
    # Older recordings have no fire schedule. The engine validates its contents.
    path = journal / 'fire-clock.bin'
    try:
        info = path.lstat()
    except FileNotFoundError:
        return
    if (journal.is_symlink() or not stat.S_ISREG(info.st_mode) or info.st_nlink != 1
            or info.st_size > FIRE_CLOCK_LIMIT):
        raise ValueError('Invalid fire-clock.bin (expected a regular file, no links, at most 8 MiB)')
    with path.open('rb') as source:
        if not os.path.samestat(info, os.fstat(source.fileno())):
            raise ValueError('Replaced fire-clock.bin')
        data = source.read(info.st_size + 1)
    if len(data) != info.st_size:
        raise ValueError('Changed fire-clock.bin size')
    with (work / path.name).open('xb') as target:
        target.write(data)


def prepare(source, work, *, native=False):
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
    events = check_journal(data, ticks, native=native)
    if native:
        copy_fire_clock(journal, work)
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


def timed_orders(events, log):
    """Verify every dispatch and match between-tick rewards before checking HUD timings."""
    check_dispatch(events, log)
    # RoomBetweenTicks detaches each decision before the driver's timed
    # order loop. Its separate receipt must advance the colony's mayor count.
    expected = [tick for tick, _, kind, _ in events if kind == 3]
    marker = 'ROOM MAYOR applied before='
    receipts = re.findall(r'ROOM MAYOR applied before=([0-9]+) count=([0-9]+)\r?$', log, re.MULTILINE)
    if log.count(marker) != len(receipts) or [int(tick) for tick, _ in receipts] != expected:
        raise ValueError('Election receipts differ from commands.bin')
    if receipts:
        first = int(receipts[0][1])
        if first < 1 or any(int(count) != first + index for index, (_, count) in enumerate(receipts)):
            raise ValueError('Unexpected mayor count after decision')
    return [event for event in events if event[2] != 3]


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


@contextmanager
def live_readers(work, dll, seats, ticks, ack_ms=0):
    """Start the loopback readers before Wine and reap every reader on all exits."""
    if any(mode != 'clean' for mode in seats) and ticks < 240:
        raise ValueError('Live view fault tests require at least 240 ticks')
    with ExitStack() as stack:
        readers = []
        for seat, mode in enumerate(seats, 1):
            path = work / f'view-seat-{seat}.log'
            with path.open('xb') as log:
                path.chmod(0o600)
                command = ['dotnet', dll, '--live', work, str(seat), str(ticks), mode]
                if ack_ms:
                    command.append(str(ack_ms))
                reader = stack.enter_context(subprocess.Popen(
                    command, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT))
                stack.callback(reader.kill)
                readers.append(reader)
        yield
        # The engine has finished the last ACK round. Bound the final drain
        # across all seats, independent of the simulation duration.
        deadline = monotonic() + 15
        for seat, reader in enumerate(readers, 1):
            if reader.wait(timeout=max(0, deadline - monotonic())) != 0:
                raise ValueError(f'Live reader {seat} failed. See view-seat-{seat}.log')


def read_live(replay, ticks, seats, ack_ms=0):
    """Cross-check each private reader report against verified server ACKs."""
    summaries = []
    suffix = f' ackMs={ack_ms}' if ack_ms else ''
    endpoint = None
    total = peak = 0
    with (replay / 'view-live.csv').open(encoding='utf-8-sig', newline='') as stream:
        records = csv.reader(stream, strict=True)
        if next(records, None) != LIVE_FIELDS:
            raise ValueError('Invalid live view header')
        for seat, mode in enumerate(seats, 1):
            row = next(records, [])
            if (len(row) != len(LIVE_FIELDS) or not re.fullmatch('[0-9A-F]{16}', row[6]) or
                    not all(v.isascii() and v.isdecimal() for v in row[:6] + row[7:])):
                raise ValueError(f'Invalid live view record for seat {seat}')
            index, frames, keys, skipped, final, count = map(int, row[:6])
            size, queued, connections, nacks = map(int, row[7:])
            if (index != seat or not 1 <= keys <= frames <= ticks or skipped != ticks - frames or
                    final != ticks - 1 or count > 262144 or size < frames * VIEW_HEADER.size or
                    not 1 <= queued <= 2 or connections != (2 if mode == 'disconnect' else 1) or
                    nacks != int(mode in ('drop', 'corrupt'))):
                raise ValueError(f'Inconsistent live view counters for seat {seat}')
            if endpoint is not None and endpoint != (count, row[6]):
                raise ValueError('Live readers disagree on the final world')
            endpoint = count, row[6]
            with (replay.parent / f'view-seat-{seat}.log').open(encoding='utf-8-sig') as log:
                line = log.read(1025)
            match = re.fullmatch(
                rf'LIVE seat={seat} mode={mode} frames={frames} keys={keys} skipped={skipped} '
                rf'fault=(-1|[0-9]+) recovered=(-1|[0-9]+) final={final} count={count} hash={row[6]}{suffix}\n?', line)
            if not match or len(line) > 1024:
                raise ValueError(f'Live reader {seat} disagrees with server ACKs')
            fault, recovered = map(int, match.groups())
            if mode == 'clean':
                if (keys, skipped, fault, recovered) != (1, 0, -1, -1):
                    raise ValueError(f'Uninterrupted live reader {seat} missed an update')
            elif (fault != 60 or not fault < recovered <= final or keys < 2 or skipped < 1 or
                  skipped < recovered - fault - int(mode == 'stall')):
                raise ValueError(f'Live reader {seat} did not recover from {mode}')
            summaries.append(line.rstrip())
            total += size
            peak = max(peak, queued)
        if next(records, None) is not None:
            raise ValueError('Unexpected extra live view record')
    summaries.append(f'LIVE TOTAL seats={len(seats)} bytes={total} maxQueue={peak}')
    return summaries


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


def rolling_tps(rows):
    """Report overlapping actual rates on verified completions, with inclusive tick bounds."""
    first = 30
    for width in (20, 100, 300):
        starts = range(first, len(rows) - width + 1)
        total = len(starts)
        prefix = f'after={first} ticks={width} mode=overlapping step_ticks=1 windows={total}'
        if not total:
            yield f'{prefix} status=insufficient'
            continue
        worst_start, longest, below = first, 0, 0
        for start in starts:
            # Sum the elapsed_us gaps from start through end in O(1).
            # Include the wait immediately before start, never its predecessor's work.
            elapsed = rows[start + width - 1][1] - rows[start - 1][1]
            if 20 * elapsed > width * 1_000_000:
                below += 1
            if elapsed > longest:  # Keep the earliest tied window.
                longest, worst_start = elapsed, start
        yield (f'{prefix} below_20_tps={below} below_20_pct={100 * below / total:.4f} '
               f'slowest_actual_tps={width * 1_000_000 / longest:.6f} '
               f'start_tick={worst_start} end_tick={worst_start + width - 1} elapsed_us={longest}')


def summary(rows, start=0):
    """Work statistics and throughput including any pacing waits."""
    work = sorted(us for us, _ in rows[start:])
    n = len(work)
    elapsed = rows[-1][1] - (rows[start - 1][1] if start else 0)
    return (f'ticks={n} {percentiles(work)} '
            f'over_budget={sum(t*30 > 1000000 for t in work)} over_50ms={sum(t > 50000 for t in work)} '
            f'work_tps={n*1000000/sum(work):.3f} actual_tps={n*1000000/elapsed:.3f}')


def check_native_seats(log, ticks, seats, rtt_ms):
    """Require one receipt per frame and per loopback client."""
    lines = re.findall(r'NATIVE FANOUT[^\r\n]*', log)
    if seats == 0 and not lines:
        return
    match = re.fullmatch(
        r'NATIVE FANOUT seats=(\d+) rttMs=(\d+) ticks=(\d+) bytes=(\d+) acks=(\d+) '
        r'p95Us=(\d+) maxUs=(\d+) maxPending=(\d+(?:,\d+)*)', lines[0]) if len(lines) == 1 else None
    if not match or not 1 <= seats <= 6 or not 0 <= rtt_ms <= 1000:
        raise ValueError('Missing or unexpected native seat results')
    count, delay, frames, size, acks, p95, peak = map(int, match.groups()[:7])
    pending = list(map(int, match[8].split(',')))
    if ((count, delay, frames) != (seats, rtt_ms, ticks) or acks != seats * ticks or
            size < 26 * acks or p95 > peak or len(pending) != count or
            not all(1 <= n <= min(900, ticks) for n in pending)):
        raise ValueError('Inconsistent native seat results')
    return lines[0]


def verify(work, ticks, events, final, workers, baseline, paced, cold=False, smooth=False, view_stream=False,
           live_seats=(), ack_ms=0, spectator=False, room_timing=False, native=False, native_seats=0, rtt_ms=0):
    if smooth and (not paced or baseline):
        raise ValueError('--smooth requires --paced and cannot be used with --baseline')
    if view_stream and (baseline or cold):
        raise ValueError('--view-stream cannot be used with --baseline or --cold')
    if live_seats and (not paced or baseline or cold or view_stream):
        raise ValueError('Live view requires the paced optimized engine without offline capture')
    replay, = work.glob('replay-*')
    log = (replay / 'probe-replay.log').read_text(encoding='utf-8-sig', errors='replace')
    mode = f'BENCH START workers={workers} baseline={int(baseline)} paced={int(paced)}'
    if re.findall(r'BENCH START[^\r\n]*', log) != [mode]:
        raise ValueError('Missing or incorrect benchmark settings')
    timing = 'BENCH ROOM TIMING periodicSnapshots=0'
    if re.findall(r'BENCH ROOM TIMING[^\r\n]*', log) != ([timing] if room_timing else []):
        raise ValueError('Incorrect room timing mode')
    if room_timing and (not paced or (replay / 'snaps.bin').stat().st_size != 0):
        raise ValueError('Unexpected periodic snapshots in room timing mode')
    publications = re.findall(r'NATIVE BENCH PUBLISH ticks=(\d+) p95Us=(\d+) maxUs=(\d+)', log)
    if len(publications) != int(native) or (native and int(publications[0][0]) != ticks):
        raise ValueError('Unexpected native publication count')
    if native:
        print(f'NATIVE PUBLISH p95_us={publications[0][1]} max_us={publications[0][2]}')
    if native_seats and not (native and paced):
        raise ValueError('Native seats require a paced native benchmark')
    fanout = check_native_seats(log, ticks, native_seats, rtt_ms)
    if fanout:
        print(fanout)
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
    timed = timed_orders(events, log)
    with (work / 'hashes.bin').open('rb') as ref, (replay / 'hashes.bin').open('rb') as result:
        compare(ref, result, ticks)
    if (replay / 'probe-replayed.bin').read_bytes() != final:
        raise ValueError('Final snapshot differs from the authority')
    rows = read_timings(replay / 'benchmark.csv', ticks)
    # The elapsed clock is stopped just after the last timing sample.
    if not -999 <= duration * 1000 - rows[-1][1] <= 5000:
        raise ValueError('Timing trace and engine clock disagree')
    first = read_commands(replay / 'commands.csv', timed, rows)
    view = read_view(replay, ticks) if view_stream else None
    live = read_live(replay, ticks, live_seats, ack_ms) if live_seats else []
    if live_seats and any(replay.glob('view-*.ready*')):
        raise ValueError('Live view endpoint was not removed')
    if live_seats or spectator:
        channel = 'SPECTATOR' if spectator else 'VIEW'
        metrics = re.findall(rf'{channel} PUBLISH[^\r\n]*', log)
        publish = re.fullmatch(rf'{channel} PUBLISH ticks={ticks} p95Us=([0-9]+) maxUs=([0-9]+)',
                               metrics[0]) if len(metrics) == 1 else None
        if not publish or int(publish[1]) > int(publish[2]):
            raise ValueError('Missing or malformed live publish timings')
        live.append(metrics[0])
    if spectator:
        if not paced or baseline or cold or view_stream or live_seats:
            raise ValueError('Spectator requires a separate paced optimized run')
        from spectator import verify_capture
        live.append(verify_capture(work, ticks))
    print(mode)
    if room_timing:
        print(timing)
    print(ends[0])
    print(prep)
    if pacing:
        print(pacing)
    if view:
        print(view)
    for line in live:
        print(line)
    for values in first:
        print('FIRST', *(f'{k}={v}' for k, v in zip(COMMAND_FIELDS, values)), f'work_us={rows[values[0]][0]}')
    print(f'MATCH ticks={ticks} orders={len(events)} buckets=64 final=identical')
    print('ALL', summary(rows))
    if ticks > 30:
        print('AFTER30', summary(rows, 30))
        print('INTERVAL', intervals(rows))
    if room_timing and paced:
        for line in rolling_tps(rows):
            print('ROLLING', line)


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
    parser.add_argument('--native', action='store_true',
                        help='Measure production native state frames against the original per-tick hashes')
    parser.add_argument('--legacy-unbound-slots', action='store_true',
                        help='Only for native journals from before the slot identity check')
    parser.add_argument('--native-seats', type=int, choices=range(1, 7),
                        help='Publish to 1..6 loopback wire clients with --native --paced')
    parser.add_argument('--native-rtt-ms', type=int, metavar='MS',
                        help='Simulated receipt delay in ms for --native-seats (0..1000, default 40)')
    parser.add_argument('--view-stream', action='store_true',
                        help='Capture and measure an offline entity stream on the optimized engine')
    parser.add_argument('--live-view', type=Path, metavar='ViewReplay.dll',
                        help='Run loopback readers alongside the paced engine')
    parser.add_argument('--view-seats', metavar='MODES',
                        help='Comma-separated modes for 1..6 readers: clean, stall, drop, corrupt, disconnect')
    parser.add_argument('--view-ack-ms', type=int, metavar='MS',
                        help='Delay acknowledgements by 0..160 ms on an all-clean live test')
    parser.add_argument('--spectator', action='store_true', help='Project shared colony data for the tactical viewer')
    parser.add_argument('--room-timing', action='store_true',
                        help='Match live rooms by omitting periodic diagnostic snapshots, keep all frame checks')
    args = parser.parse_args()
    if args.native and (args.baseline or args.view_stream or args.spectator or args.live_view):
        parser.error('--native requires a separate optimized benchmark')
    if args.legacy_unbound_slots and not args.native:
        parser.error('--legacy-unbound-slots requires --native')
    if args.native_seats and (not args.native or not args.paced or args.cold):
        parser.error('--native-seats requires --native --paced without --cold')
    if args.native_rtt_ms is not None and (not args.native_seats or not 0 <= args.native_rtt_ms <= 1000):
        parser.error('--native-rtt-ms requires --native-seats and a value between 0 and 1000')
    rtt_ms = 40 if args.native_rtt_ms is None else args.native_rtt_ms
    if args.room_timing and not args.paced:
        parser.error('--room-timing requires --paced')
    if args.smooth and (not args.paced or args.baseline):
        parser.error('--smooth requires --paced and cannot be used with --baseline')
    if args.view_stream and (args.baseline or args.cold):
        parser.error('--view-stream cannot be used with --baseline or --cold')
    seats = ()
    if args.spectator and (not args.paced or args.cold or args.baseline or args.view_stream or args.live_view):
        parser.error('--spectator requires --paced and a dedicated optimized run')
    ack_ms = args.view_ack_ms or 0
    if args.live_view is not None:
        if not args.paced or args.cold or args.baseline or args.view_stream:
            parser.error('--live-view requires --paced and excludes --cold, --baseline and --view-stream')
        seats = ('clean',) * 4 + ('stall',) if args.view_seats is None else args.view_seats.split(',')
        if not 1 <= len(seats) <= 6 or any(mode not in LIVE_MODES for mode in seats):
            parser.error('--view-seats expects 1..6 modes from ' + ', '.join(LIVE_MODES))
        if not 0 <= ack_ms <= 160:
            parser.error('--view-ack-ms must be between 0 and 160')
        if ack_ms and any(mode != 'clean' for mode in seats):
            parser.error('Nonzero --view-ack-ms requires all --view-seats to be clean')
        if not args.live_view.is_file():
            parser.error('Missing ViewReplay.dll')
        args.live_view = args.live_view.resolve()
    elif args.view_seats is not None or args.view_ack_ms is not None:
        parser.error('--view-seats and --view-ack-ms require --live-view')
    try:
        args.output.mkdir(exist_ok=True, parents=True)
        work = Path(mkdtemp(prefix='benchmark-', dir=args.output.resolve()))
        print(f'Private run directory: {work}', flush=True)
        ticks, events, final = prepare(args.source, work, native=args.native)
        if args.native_seats and any(player > args.native_seats for _, player, _, _ in events):
            raise ValueError('--native-seats must include the highest recorded player number')
        if args.spectator and ticks > 1800:
            raise ValueError('Spectator runs are limited to 1800 ticks')
        env = dict(os.environ, TABMP_PROBE_WORKERS=str(args.workers),
                   TABMP_PROBE_COLD=str(int(args.cold)),
                   TABMP_PROBE_SMOOTH=str(int(args.smooth)),
                   TABMP_PROBE_VIEW=str(int(args.view_stream)),
                   TABMP_PROBE_NATIVE=str(int(args.native)),
                   TABMP_PROBE_LEGACY_SLOTS=str(int(args.legacy_unbound_slots)),
                   TABMP_PROBE_NATIVE_SEATS=str(args.native_seats or 0),
                   TABMP_PROBE_RTT_MS=str(rtt_ms),
                   TABMP_PROBE_LIVE=str(len(seats)),
                   TABMP_PROBE_SPECTATOR=str(int(args.spectator)),
                   TABMP_PROBE_ROOM_TIMING=str(int(args.room_timing)),
                   TABMP_PROBE_BASELINE=str(int(args.baseline)), TABMP_PROBE_PACED=str(int(args.paced)))
        runner = Path(__file__).with_name('run-headless.sh')
        with (work / 'console.log').open('xb') as log, live_readers(work, args.live_view, seats, ticks, ack_ms):
            subprocess.run(['bash', runner, args.game, work, str(ticks), '--benchmark'],
                           env=env, check=True, stdout=log, stderr=subprocess.STDOUT)
        verify(work, ticks, events, final, args.workers, args.baseline, args.paced, args.cold, args.smooth,
               args.view_stream, seats, ack_ms, args.spectator, args.room_timing, args.native,
               args.native_seats or 0, rtt_ms)
    except (OSError, ValueError, csv.Error, subprocess.SubprocessError) as exc:
        parser.exit(1, f'Benchmark failed: {exc}\n')


if __name__ == '__main__':
    main()
