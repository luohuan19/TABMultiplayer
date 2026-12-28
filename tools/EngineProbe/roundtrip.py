"""Record, save, restart and independently replay both halves of an offline game."""

import argparse
import math
from pathlib import Path
import re
import shutil
import struct
import subprocess
from tempfile import mkdtemp
import unicodedata

from check_replay import ROW, check_clock, compare

# RunWriter.Commands, NetCommand.Write, and Checksum.Serialize respectively.
BATCH = struct.Struct('<qBH')
COMMAND = struct.Struct('<BHqIi')
HEADER = struct.Struct('<qQi')
ENTITY = struct.Struct('<QiII')
PAIR = ('session.zxsav', 'session.zxcheck')


def mayor_round(payload):
    """Check the phase-zero choice written by AuthorityWire and return its round."""
    if not payload or payload[0] > 1:
        raise ValueError('Invalid mayor index')
    # Each BinaryWriter UTF-8 string has a canonical one-byte length here.
    ids = []
    offset = 1
    for _ in range(3):
        if offset >= len(payload):
            raise ValueError('Truncated mayor ID')
        size = payload[offset]
        offset += 1
        if not 1 <= size <= 120 or offset + size > len(payload):
            raise ValueError('Invalid mayor ID length')
        name = bytes(payload[offset:offset+size]).decode('utf-8')
        if any(unicodedata.category(c) == 'Cc' for c in name):
            raise ValueError('Invalid mayor ID character')
        ids.append(name)
        offset += size
    if ids[0] == ids[1] or ids[payload[0]] != ids[2]:
        raise ValueError('Mayor choice does not match the candidates')
    if len(payload) - offset != 4:
        raise ValueError('Missing or malformed mayor round')
    number, = struct.unpack_from('<i', payload, offset)
    if number <= 0:
        raise ValueError('Invalid mayor round')
    return number


def check_cancel_order(payload):
    """Match Queue.Execute and the room's bounded BinaryWriter identity."""
    if len(payload) < 13:
        raise ValueError('Truncated cancel order')
    entity, index, size = struct.unpack_from('<QiB', payload)
    if not entity or index < -1:
        raise ValueError('Invalid cancel target')
    offset = 13
    if size & 0x80:
        # At most 512 UTF-8 bytes, so only one continuation is possible.
        if len(payload) <= offset or not 1 <= payload[offset] <= 4:
            raise ValueError('Invalid cancel identity length prefix')
        size = (size & 0x7f) | (payload[offset] << 7)
        offset += 1
    if size > 512 or len(payload) != offset + size:
        raise ValueError('Invalid cancel identity length')
    identity = bytes(payload[offset:]).decode('utf-8')
    if any(unicodedata.category(c) == 'Cc' for c in identity):
        raise ValueError('Invalid cancel identity character')


def batches(data, ticks, *, room=False):
    """Yield each complete batch, including the original bytes for a lossless split."""
    stream = memoryview(data)
    last_mayor_tick, last_round = -1, 0
    while stream:
        before = stream
        if len(stream) < BATCH.size:
            raise ValueError('Truncated command batch')
        tick, phase, count = BATCH.unpack_from(stream)
        stream = stream[BATCH.size:]
        if not 0 <= tick < ticks or phase > 2 or count == 0:
            raise ValueError('Invalid command batch')
        events = []
        for _ in range(count):
            if len(stream) < COMMAND.size:
                raise ValueError('Truncated command header')
            player, kind, _, seq, size = COMMAND.unpack_from(stream)
            stream = stream[COMMAND.size:]
            if size < 0 or size > len(stream):
                raise ValueError('Invalid command length')
            if kind in (1, 2):
                if phase or not size:
                    raise ValueError('Invalid HUD order')
                events.append((tick, player, kind, seq))
            elif kind == 3 and phase == 0:
                # Legacy between-tick mayor choices have no round suffix.
                number = mayor_round(stream[:size])
                if tick <= last_mayor_tick or number <= last_round:
                    raise ValueError('Duplicate or out-of-order mayor choice')
                last_mayor_tick, last_round = tick, number
                events.append((tick, player, kind, seq))
            elif room:
                if phase or kind not in (6, 8):
                    raise ValueError('Unsupported room order')
                if kind == 6:  # RepairAll has no payload.
                    if size:
                        raise ValueError('Invalid repair-all order')
                else:
                    check_cancel_order(stream[:size])
                events.append((tick, player, kind, seq))
            stream = stream[size:]
        yield tick, count, events, before[:len(before) - len(stream)]


def read_hud(data, ticks, *, room=False):
    """Reject truncated command tails even if the normal replay reader ignored them."""
    events = [event for _, _, group, _ in batches(data, ticks, room=room) for event in group]
    if not events:
        raise ValueError('No phase-zero orders in recording')
    return events


def check_dispatch(events, log):
    pattern = r'PROBE HUD tick=(\d+) player=(\d+) kind=(\d+) seq=(\d+)'
    actual = [tuple(map(int, match)) for match in re.findall(pattern, log)]
    if actual != events:
        raise ValueError('Dispatched orders differ from commands.bin')
    if any(failure in log for failure in ('Command execution failed', 'Replay: no HUD',
                                         'Replay of HudExecute failed', 'Replay of HudRightClick failed',
                                         'Replay of RepairAll failed', 'CancelOrder failed',
                                         'ChooseMayor apply failed', 'ChooseMayor: no mayor window open')):
        raise ValueError('Command execution error')


def snapshot(data, *, expected_tick=-1):
    """Decode Checksum.Serialize. Boundary saves always use tick -1."""
    if len(data) < HEADER.size:
        raise ValueError('Missing checkpoint header')
    tick, checksum, n = HEADER.unpack_from(data)
    offset = HEADER.size + n * 8
    if tick != expected_tick or n < 1 or offset + 4 > len(data):
        raise ValueError('Invalid boundary snapshot')
    globals_ = struct.unpack_from(f'<{n}q', data, HEADER.size)
    count, = struct.unpack_from('<i', data, offset)
    if count < 1 or len(data) != offset + 4 + count * ENTITY.size:
        raise ValueError('Invalid boundary entity count')
    rows = {}
    for entity, kind, x, y in ENTITY.iter_unpack(data[offset + 4:]):
        if entity in rows:
            raise ValueError('Duplicate entity ID')
        rows[entity] = (kind, x, y)
    return checksum, globals_, rows


def point(row):
    return struct.unpack('<ff', struct.pack('<II', *row[1:]))


def difference(before, after):
    _, left, a = snapshot(before)
    _, right, b = snapshot(after)
    common = {key for key in a.keys() & b.keys() if a[key][0] == b[key][0]}
    distances = [math.dist(point(a[key]), point(b[key])) for key in common if a[key] != b[key]]
    return (f'entities={len(a)}->{len(b)}, same ID/type={len(common)}, '
            f'changed positions={len(distances)}, max displacement={max(distances, default=0):.9g}, '
            f'NextId={left[0]}->{right[0]}, remaining globals equal={left[1:] == right[1:]}')


def verify(directory, ticks):
    replays = list(directory.glob('replay-*'))
    if len(replays) != 1:
        raise ValueError('Expected one fresh replay')
    replay = replays[0]
    events = read_hud((directory / 'commands.bin').read_bytes(), ticks)
    for folder, mode in ((directory, 'record'), (replay, 'replay')):
        log = (folder / f'probe-{mode}.log').read_text(encoding='utf-8-sig', errors='replace')
        elapsed, _ = check_clock(log, ticks, recording=mode == 'record')
        check_dispatch(events, log)
        print(f'{directory.name} {mode}: {ticks} ticks in {elapsed} ms, {len(events)} orders')
    if (directory / 'hashes.bin').stat().st_size != ticks * ROW.size:
        raise ValueError('Unexpected recording length')
    with (directory / 'hashes.bin').open('rb') as ref, (replay / 'hashes.bin').open('rb') as result:
        compare(ref, result, ticks)
    saving = (directory / 'probe-saving.bin').read_bytes()
    replayed = (replay / 'probe-replayed.bin').read_bytes()
    details = difference(saving, replayed)
    if saving != replayed:
        raise ValueError(f'Replay diverged at the save boundary. {details}')
    print(f'{directory.name} replay boundary MATCH. {details}')
    return saving


def exercise(game, source, directory, ticks):
    directory.mkdir()
    for filename in PAIR:
        shutil.copyfile(source / filename, directory / filename)
    runner = Path(__file__).with_name('run-headless.sh')
    for option in ('--record', '--fast'):
        with (directory.parent / f'{directory.name}{option}.log').open('xb') as output:
            print(f'{directory.name} {option} → {output.name}', flush=True)
            subprocess.run(['bash', runner, game, directory, str(ticks), option],
                           check=True, stdout=output, stderr=subprocess.STDOUT)
    return verify(directory, ticks)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('game', type=Path)
    parser.add_argument('source', type=Path, help='Copy of a TABMP session save pair')
    parser.add_argument('output', type=Path, help='Parent directory for private results')
    parser.add_argument('--ticks', type=int, default=900)
    parser.add_argument('--resume-ticks', type=int, default=300)
    args = parser.parse_args()
    if not all(90 <= n <= 100000 for n in (args.ticks, args.resume_ticks)):
        parser.error('Use 90..100000 ticks in each leg')
    args.output.mkdir(parents=True, exist_ok=True)
    work = Path(mkdtemp(prefix='roundtrip-', dir=args.output)).resolve()
    print(f'Private run directory: {work}', flush=True)
    first, second = work / 'initial', work / 'resumed'
    try:
        saved = exercise(args.game, args.source, first, args.ticks)
        exercise(args.game, first / 'checkpoint', second, args.resume_ticks)
        loaded = (second / 'probe-loaded.bin').read_bytes()
        print('Native restore:', difference(saved, loaded))
        if saved != loaded:
            print('DRIFT: native restore differs. Both replays matched their own save boundaries.')
            return 2
        print('MATCH: native restore and both replays matched the measured snapshots.')
        return 0
    except (OSError, ValueError, subprocess.CalledProcessError) as exc:
        parser.exit(1, f'FAILED: {exc}\n')


if __name__ == '__main__':
    raise SystemExit(main())
