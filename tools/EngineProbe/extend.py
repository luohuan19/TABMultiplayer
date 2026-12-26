"""Extend a journal or sample a fresh world, then replay it before publication."""

import argparse
import csv
import os
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import mkdtemp

from authority import START, check_loaded, check_preparation, check_smoothing
from benchmark import check_journal, prepare, verify
from check_replay import ROW, check_clock, compare
from roundtrip import check_dispatch

INPUTS = (*START, 'commands.bin', 'hashes.bin')


def run(game, work, ticks, workers, *, baseline, paced=False, mode='--benchmark'):
    env = dict(os.environ, TABMP_PROBE_WORKERS=str(workers), TABMP_PROBE_COLD='0', TABMP_PROBE_SMOOTH='0',
               TABMP_PROBE_VIEW='0', TABMP_PROBE_LIVE='0', TABMP_PROBE_SPECTATOR='0',
               TABMP_PROBE_BASELINE=str(int(baseline)), TABMP_PROBE_PACED=str(int(paced)))
    runner = Path(__file__).with_name('run-headless.sh')
    print(f'Running {work.name} for {ticks} ticks', flush=True)
    with (work / 'console.log').open('xb') as log:
        subprocess.run(['bash', runner, game, work, str(ticks), mode],
                       env=env, check=True, stdout=log, stderr=subprocess.STDOUT)


def check_inputs(original, copy, names=INPUTS):
    for name in names:
        if (original / name).read_bytes() != (copy / name).read_bytes():
            raise ValueError(f'Changed engine input {name}')


def check_generation(work, prefix, ticks, events, workers):
    replay, = work.glob('replay-*')
    log = (replay / 'probe-replay.log').read_text(encoding='utf-8-sig', errors='replace')
    commands = (replay / 'commands.bin').read_bytes()
    if prefix:
        expected = f'EXTEND GENERATED prefix={prefix} ticks={ticks} workers={workers}'
        if commands != (work / 'commands.bin').read_bytes():
            raise ValueError('Command bytes changed during extension')
    else:
        events = check_journal(commands, ticks)
        for tick, slot, kind, _ in events:
            seen = tick - 1
            if (slot != 1 or seen % 90 != 10 or seen >= ticks - 60 or
                    kind != (2 if seen // 90 % 3 == 0 else 1)):
                raise ValueError('Unexpected bot order or dispatch tick')
        expected = f'SAMPLE GENERATED seed=451 orders={len(events)} ticks={ticks} workers={workers}'
    if re.findall(r'(?:EXTEND|SAMPLE) GENERATED[^\r\n]*', log) != [expected]:
        raise ValueError('Missing or incorrect extension result')
    check_clock(log, ticks, slot=0)
    check_loaded(log)
    check_preparation(log, False)
    check_smoothing(log, ticks, False)
    check_dispatch(events, log)
    if (replay / 'hashes.bin').stat().st_size != ticks * ROW.size:
        raise ValueError('Incomplete generated reference')
    if prefix:
        # compare() permits extra rows only in its first argument.
        with (replay / 'hashes.bin').open('rb') as generated, (work / 'hashes.bin').open('rb') as original:
            compare(generated, original, prefix)
    return replay, events


def extend(game, source, output, ticks, workers=0, paced=False, from_start=False):
    output.mkdir(exist_ok=True, parents=True)
    root = Path(mkdtemp(prefix='extension-', dir=output.resolve()))
    print(f'Private run directory: {root}', flush=True)
    prefix, generation, proof = (root / name for name in ('prefix', 'generate', 'verify'))
    prefix.mkdir()
    if from_start:
        if not 240 <= ticks <= 100000:
            raise ValueError('A new sample requires 240..100000 ticks')
        if any((source / name).exists() for name in ('commands.bin', 'hashes.bin', 'probe-replayed.bin')) or any(
                source.glob('replay-*')):
            raise ValueError('Use a clean start without an existing journal')
        length, events = 0, []
        for name in START:
            shutil.copyfile(source / name, prefix / name)
    else:
        length, events, final = prepare(source, prefix)
        if not length < ticks <= 100000:
            raise ValueError(f'Expected a total length greater than {length} and at most 100000')
    generation.mkdir()
    inputs = START if from_start else INPUTS
    for name in inputs:
        shutil.copyfile(prefix / name, generation / name)

    # Only a separate prefix run can settle physics at the original boundary
    # without introducing an extra simulation step or pause in the extension.
    if not from_start:
        run(game, prefix, length, workers, baseline=True)
        check_inputs(generation, prefix)
        verify(prefix, length, events, final, workers, True, False)
        print(f'PREFIX verified {length} ticks including the settled snapshot', flush=True)

    run(game, generation, ticks, workers, baseline=True, mode='--sample' if from_start else '--extend')
    check_inputs(prefix, generation, inputs)
    generated, events = check_generation(generation, length, ticks, events, workers)
    candidate = root / 'candidate'
    candidate.mkdir()
    for name in START:
        shutil.copyfile(prefix / name, candidate / name)
    for name in ('commands.bin', 'hashes.bin', 'probe-replayed.bin'):
        shutil.copyfile(generated / name, candidate / name)

    proof.mkdir()
    total, replay_events, target = prepare(candidate, proof)
    if total != ticks or replay_events != events:
        raise ValueError('Unexpected extension length or new commands')
    run(game, proof, ticks, workers, baseline=False, paced=paced)
    check_inputs(candidate, proof)
    verify(proof, ticks, events, target, workers, False, paced)
    verified = candidate.rename(root / 'verified')
    if from_start:
        print(f'SAMPLE verified {ticks} ticks, {len(events)} bot orders. Fixture: {verified}')
    else:
        print(f'EXTENSION verified {ticks} ticks, {ticks-length} without new input. Fixture: {verified}')
    return verified


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('game', type=Path)
    parser.add_argument('source', type=Path, help='Authority world-0 or flattened start and journal')
    parser.add_argument('output', type=Path)
    parser.add_argument('--ticks', type=int, required=True, help='Total ticks including the original recording')
    parser.add_argument('--from-start', action='store_true', help='Sample a fresh start with bot seed 451')
    parser.add_argument('--workers', type=int, choices=range(1, 5), default=0)
    parser.add_argument('--paced', action='store_true', help='Pace the full independent replay at 30 ticks/s')
    args = parser.parse_args()
    try:
        extend(args.game, args.source, args.output, args.ticks, args.workers, args.paced, args.from_start)
    except (OSError, ValueError, csv.Error, subprocess.CalledProcessError) as exc:
        parser.exit(1, f'Extension failed: {exc}\n')


if __name__ == '__main__':
    main()
