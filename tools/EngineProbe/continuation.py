"""Compare a restored save and a verified replay with one uninterrupted recording."""

import argparse
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import mkdtemp
from time import monotonic

from check_replay import ROW, check_clock, compare
from roundtrip import PAIR, batches, check_dispatch, difference, snapshot

# CatchUpAttempt.RequiredMatches. A different value in the DLL fails check_join.
PROOF = 8


class RejectedCheckpoint(ValueError):
    """A complete verification window contains a measured difference."""


def split_commands(data, ticks, cut):
    if not 0 < cut < ticks:
        raise ValueError('Expected 0 < cut < ticks')
    previous = -1
    offset = 0
    prefix, tail = [], []
    for tick, count, events, raw in batches(data, ticks):
        if tick < previous or count != len(events):
            raise ValueError('Expected ordered phase-zero HUD or mayor commands only')
        previous = tick
        if tick < cut:
            offset += len(raw)
            prefix.extend(events)
        else:
            tail.extend(events)
    if not prefix or not tail:
        raise ValueError('Need orders on both sides of the cut')
    return (data[:offset], prefix), (data[offset:], tail)


def prepare_run(directory, source, commands, *, checkpoint=None):
    directory.mkdir()
    state = checkpoint or source
    for name in (*PAIR, 'start.bin', 'grid.bin'):
        shutil.copyfile(state / name, directory / name)
    if checkpoint:
        for name in ('level.bin', 'clock.bin'):
            shutil.copyfile(state / name, directory / name)
    for name in ('header.txt', 'hashes.bin', 'camera.bin'):
        if name != 'camera.bin' or (source / name).exists():
            shutil.copyfile(source / name, directory / name)
    (directory / 'commands.bin').write_bytes(commands)


def check_join(log, cut, prefix, tail):
    end = cut + PROOF
    boundary = f'PROBE BOUNDARY next={cut} verifyThrough={end - 1}'
    if log.count(boundary) != 1 or boundary not in log.partition('PROBE JOIN verified')[0]:
        raise ValueError('Missing or incorrect verification window')
    matches = re.findall(r'PROBE JOIN verified next=(\d+) prefix=(\d+) orders=(\d+)', log)
    if matches != [(str(end), str(prefix + PROOF), str(len(tail)))]:
        raise ValueError('Missing or incorrect handoff')
    before, after = log.split('PROBE JOIN verified next=')
    if any(int(t) >= end for t in re.findall(r'PROBE HUD tick=(\d+)', before)):
        raise ValueError('A command ran before handoff')
    check_dispatch(tail, after)


def check_rejection(log, cut, events, reference, measured):
    """Identify a measured rejection independently of the engine's log message."""
    end = cut + PROOF
    verdict = re.findall(r'PROBE REJECT mismatch=(\d+) next=(\d+)', log)
    if ('PROBE JOIN' in log or f'PROBE BOUNDARY next={cut} verifyThrough={end - 1}' not in log
            or len(verdict) != 1):
        raise ValueError('Incomplete checkpoint rejection')
    check_dispatch([event for event in events if event[0] < end], log)
    reference.seek(cut * ROW.size)
    mismatches = []
    for tick in range(cut, end):
        a, b = reference.read(ROW.size), measured.read(ROW.size)
        if len(a) != ROW.size or len(b) != ROW.size or ROW.unpack(a)[0] != tick or ROW.unpack(b)[0] != tick:
            raise ValueError('Incomplete verification window')
        if a != b:
            mismatches.append(tick)
    if measured.read(1) or not mismatches or verdict != [(str(mismatches[0]), str(end))]:
        raise ValueError('Checkpoint rejection disagrees with replay data')
    return mismatches[0]


def execute(game, directory, mode, ticks, events, *, start=0, cut=None, tail=None, expected=None):
    runner = Path(__file__).with_name('run-headless.sh')
    began = monotonic()
    print(f'{mode} → {directory.name}', flush=True)
    with (directory.parent / f'{directory.name}.log').open('xb') as output:
        result = subprocess.run(['bash', runner, game, directory, str(ticks), '--' + mode],
                                stdout=output, stderr=subprocess.STDOUT)
    wall = monotonic() - began
    replay, = directory.glob('replay-*')
    log = (replay / 'probe-replay.log').read_text(encoding='utf-8-sig', errors='replace')
    if result.returncode:
        if (replay / 'probe-joined.bin').exists() and cut is not None:
            print('Handoff:', difference((directory / 'expected.bin').read_bytes(),
                                          (replay / 'probe-joined.bin').read_bytes()))
        if mode == 'resume' and result.returncode == 3 and 'PROBE REJECT' in log:
            if (replay / 'probe-joined.bin').read_bytes() != (directory / 'expected.bin').read_bytes():
                raise ValueError('Wrong handoff snapshot')
            with (directory / 'hashes.bin').open('rb') as ref, (replay / 'hashes.bin').open('rb') as measured:
                tick = check_rejection(log, cut, events, ref, measured)
            raise RejectedCheckpoint(f'first mismatch at tick {tick}, no orders released from {cut + PROOF}')
        failures = re.findall(r'(?:DIVERGED at tick |Boundary mismatch before tick )\d+', log)
        raise ValueError(f'{mode} exited {result.returncode}. {failures[:1]} See {replay}')
    elapsed, images = check_clock(log, ticks, start=start)
    check_dispatch(events, log)
    with (directory / 'hashes.bin').open('rb') as ref, (replay / 'hashes.bin').open('rb') as measured:
        compare(ref, measured, ticks, start=start)
    if cut is not None:
        check_join(log, cut, cut - start, tail)
        if (replay / 'probe-joined.bin').read_bytes() != (directory / 'expected.bin').read_bytes():
            raise ValueError('Wrong handoff snapshot')
    actual = (replay / 'probe-replayed.bin').read_bytes()
    snapshot(actual)
    if expected is not None and expected != actual:
        raise ValueError('Wrong final snapshot. ' + difference(expected, actual))
    print(f'{mode} MATCH ticks={start}..{ticks-1} commands={len(events)} '
          f'clock={elapsed} ms wall={wall:.2f} s placeholders={images}', flush=True)
    return actual


def exercise(game, source, work, cut):
    ticks, remainder = divmod((source / 'hashes.bin').stat().st_size, ROW.size)
    if remainder or not 1 < ticks <= 100000:
        raise ValueError('Expected a complete reference with 2..100000 ticks')
    final = (source / 'probe-saving.bin').read_bytes()
    snapshot(final)
    data = (source / 'commands.bin').read_bytes()
    (early, first), (_, later) = split_commands(data, ticks, cut)
    (history, _), (late, last) = split_commands(data, ticks, cut + PROOF)
    capture = work / 'capture'
    prepare_run(capture, source, early)
    boundary = execute(game, capture, 'capture', cut, first)
    status = 0
    for mode in ('resume', 'recover'):
        # Each path gets a separate process and a separate set of input files.
        native = mode == 'resume'
        directory = work / mode
        try:
            prepare_run(directory, source, b'' if native else early,
                        checkpoint=capture / 'checkpoint' if native else None)
            (directory / 'cut.txt').write_text(str(cut), encoding='ascii')
            (directory / 'expected.bin').write_bytes(boundary)
            (directory / 'proof').mkdir()
            (directory / 'proof' / 'commands.bin').write_bytes(history[len(early):])
            (directory / 'tail').mkdir()
            (directory / 'tail' / 'commands.bin').write_bytes(late)
            execute(game, directory, mode, ticks, later if native else first + later,
                    start=cut if native else 0, cut=cut, tail=last, expected=final)
        except RejectedCheckpoint as exc:
            print(f'{mode} REJECTED: {exc}', flush=True)
            status = 2
        except (OSError, ValueError) as exc:
            print(f'{mode} FAILED: {exc}', flush=True)
            status = 1
    return status


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('game', type=Path)
    parser.add_argument('source', type=Path, help='A complete --record directory with probe-saving.bin')
    parser.add_argument('output', type=Path, help='Parent directory for private test results')
    parser.add_argument('--split', type=int, default=300, help='First tick after the restart')
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    work = Path(mkdtemp(prefix='continuation-', dir=args.output)).resolve()
    print(f'Private run directory: {work}', flush=True)
    try:
        return exercise(args.game, args.source, work, args.split)
    except (OSError, ValueError) as exc:
        parser.exit(1, f'FAILED: {exc}\n')


if __name__ == '__main__':
    raise SystemExit(main())
