"""Verify four native benchmark work directories and pool the ABBA intervals."""

import argparse
from contextlib import redirect_stdout
import csv
from pathlib import Path
import re
from statistics import mean, median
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


def physics_summary(profiles, ticks):
    """Profiles include warmup. Only pool equally many complete steps per run."""
    pattern = re.compile(r'physics ms per synchronous step \(([1-9]\d*) steps\): '
                         r'pre=(\d+\.\d{3}) native=(\d+\.\d{3}) post=(\d+\.\d{3})')
    values = {}
    steps = None
    for label, profile in profiles.items():
        lines = [s.strip() for s in profile.read_text(encoding='utf-8-sig').splitlines()
                 if 'physics ms per synchronous step' in s]
        match = pattern.fullmatch(lines[0]) if len(lines) == 1 else None
        if not match:
            raise ValueError(f'{label} expected one complete synchronous physics breakdown')
        count = int(match[1])
        if steps is not None and count != steps:
            raise ValueError(f'{label} physics step count differs from A1')
        steps = count
        values[label] = tuple(map(float, match.groups()[1:]))
    results = []
    for group in ('A', 'B'):
        pre, native, post = [mean(pair) for pair in zip(values[group + '1'], values[group + '2'])]
        results.append(f'PHYSICS {group} ticks={2*ticks} steps={2*steps} '
                       f'pre_ms_per_step={pre:.4f} native_ms_per_step={native:.4f} '
                       f'post_ms_per_step={post:.4f} sync_ms_per_tick={(pre+native+post)*steps/ticks:.4f}')
    return results


def compare(recording, runs, workers=4, physics=False):
    if workers not in (3, 4):
        raise ValueError('Expected three or four tile workers')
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
        # A recording made before fire scheduling may have no clock. For
        # those runs compare the generated schedules to one another.
        clock = inputs / 'fire-clock.bin'
        fire = clock.read_bytes() if clock.exists() else None
        gaps = {}
        profiles = {}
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
            staged = work / clock.name
            if staged.exists() != clock.exists() or (clock.exists() and staged.read_bytes() != fire):
                raise ValueError(f'{label} input fire-clock.bin differs from the recording')
            output = replay / clock.name
            schedule = output.read_bytes() if output.exists() else None
            if not clock.exists() and label == 'A1':
                fire = schedule
            if schedule != fire:
                raise ValueError(f'{label} fire-clock.bin differs from the reference')
            # verify checks every measured hash, the final snapshot, command
            # dispatch, engine mode, pacing, fanout ACKs and the elapsed clock.
            with redirect_stdout(None):
                benchmark.verify(work, ticks, events, final, workers=workers, baseline=False, paced=True,
                                 smooth=True, room_timing=True, native=True, native_seats=5, rtt_ms=40)
            rows = benchmark.read_timings(timing, ticks)
            profiles[label] = replay / 'profile.txt'
            # Elapsed includes pacing. Each process starts a new clock.
            gaps[label] = [rows[i][1] - rows[i-1][1] for i in range(WARMUP, ticks)]
    for group in ('A', 'B'):
        gaps[group] = gaps[group + '1'] + gaps[group + '2']
    return [f'MATCH ticks={ticks} orders={len(events)} workers={workers} seats=5 rtt_ms=40 discard={WARMUP}',
            *(f'{label} {summary(samples)}' for label, samples in gaps.items()),
            *(physics_summary(profiles, ticks) if physics else [])]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--workers', type=int, choices=(3, 4), default=4,
                        help='Expected worker count for all four runs (3 for the four-core automatic profile)')
    parser.add_argument('--physics', action='store_true',
                        help='Require matching synchronous step counts and report costs including warmup')
    parser.add_argument('recording', type=Path, metavar='RECORDING')
    for label in LABELS:
        parser.add_argument(label, type=Path)
    args = parser.parse_args()
    try:
        print(*compare(args.recording, [getattr(args, label) for label in LABELS], args.workers,
                       physics=args.physics), sep='\n')
    except (OSError, ValueError, csv.Error) as exc:
        parser.exit(1, f'Comparison failed: {exc}\n')


if __name__ == '__main__':
    main()
