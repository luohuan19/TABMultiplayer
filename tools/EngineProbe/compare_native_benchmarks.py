"""Verify four native benchmark work directories and pool the ABBA intervals."""

import argparse
from contextlib import redirect_stdout
import csv
from pathlib import Path
from statistics import median
from tempfile import TemporaryDirectory

import benchmark


LABELS = ('A1', 'B1', 'B2', 'A2')
WARMUP = 30


def summary(gaps):
    samples = sorted(gaps)
    elapsed = sum(samples)
    return (f'ticks={len(samples)} elapsed_us={elapsed} actual_tps={len(samples)*1e6/elapsed:.3f} '
            f'median_ms={median(samples)/1000:.4f} {benchmark.percentiles(samples)} '
            f'over_50ms={sum(t > 50000 for t in samples)}')


def compare(recording, runs):
    if len(runs) != 4 or not (recording / 'hashes.bin').is_file():
        raise ValueError('Expected a flattened authority recording and four ABBA runs')
    # prepare validates the journal and stages just the inputs. Never modify a run.
    with TemporaryDirectory() as tmp:
        inputs = Path(tmp)
        ticks, events, final = benchmark.prepare(recording, inputs, native=True)
        if ticks <= WARMUP or any(player > 5 for _, player, _, _ in events):
            raise ValueError('Expected more than 30 ticks with seats 1 through 5')
        values = (recording / 'globals.bin').read_bytes()
        if not values:
            raise ValueError('Empty recording globals.bin')
        gaps = {}
        seen = set()
        for label, work in zip(LABELS, runs):
            replay, = work.glob('replay-*')
            timing = replay / 'benchmark.csv'
            for path in (work, replay, timing):
                stat = path.stat()
                key = stat.st_dev, stat.st_ino
                if key in seen:
                    raise ValueError(f'{label} reuses a benchmark path')
                seen.add(key)
            for name in (*benchmark.START, 'commands.bin', 'hashes.bin'):
                if (work / name).read_bytes() != (inputs / name).read_bytes():
                    raise ValueError(f'{label} input differs from the recording: {name}')
            if (replay / 'globals.bin').read_bytes() != values:
                raise ValueError(f'{label} globals.bin differs from the recording')
            # verify checks every measured hash, the final snapshot, command
            # dispatch, engine mode, pacing, fanout ACKs and the elapsed clock.
            with redirect_stdout(None):
                benchmark.verify(work, ticks, events, final, workers=4, baseline=False, paced=True,
                                 smooth=True, room_timing=True, native=True, native_seats=5, rtt_ms=40)
            rows = benchmark.read_timings(timing, ticks)
            # Elapsed includes pacing. Each process starts a new clock.
            gaps[label] = [rows[i][1] - rows[i-1][1] for i in range(WARMUP, ticks)]
    for group in ('A', 'B'):
        gaps[group] = gaps[group + '1'] + gaps[group + '2']
    return [f'MATCH ticks={ticks} orders={len(events)} workers=4 seats=5 rtt_ms=40 discard={WARMUP}',
            *(f'{label} {summary(samples)}' for label, samples in gaps.items())]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('recording', type=Path, metavar='RECORDING')
    for label in LABELS:
        parser.add_argument(label, type=Path)
    args = parser.parse_args()
    try:
        print(*compare(args.recording, [getattr(args, label) for label in LABELS]), sep='\n')
    except (OSError, ValueError, csv.Error) as exc:
        parser.exit(1, f'Comparison failed: {exc}\n')


if __name__ == '__main__':
    main()
