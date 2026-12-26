"""Read the most recent uninterrupted run from a TABMP diagnostic log."""

import argparse
import re
from collections import deque
from pathlib import Path
from statistics import mean

FRAME = re.compile(r'stats: logic .*? of wall, tick (\d+), entities \d+, .*?paused=(True|False)')
COST = re.compile(r'stats\+: tick ([\d.,]+) ms avg / ([\d.,]+) ms max over (\d+) ticks')


def number(value):
    return float(value.replace(',', '.'))


def window(lines, intervals):
    """A sample covers time since the previous row. Discard the first partial interval."""
    if intervals < 1:
        raise ValueError('Choose at least one interval')
    rows = deque(maxlen=intervals + 1)
    for line in lines:
        frame = FRAME.search(line)
        if frame:
            if frame[2] == 'True':
                rows.clear()
                continue
            stamp = line.split()[0]
            hour, minute, second = stamp.split(':')
            t = int(hour) * 3600 + int(minute) * 60 + number(second)
            n = int(frame[1])
            if rows:
                # Timestamps in TABMP.log have no day field.
                dt = (t - rows[-1]['time']) % 86400
                if not 8 < dt < 12 or n <= rows[-1]['tick']:
                    rows.clear()
            rows.append(dict(stamp=stamp, time=t, tick=n))
            continue
        cost = COST.search(line)
        if cost and rows:
            rows[-1].update(avg=number(cost[1]), peak=number(cost[2]), count=int(cost[3]))
    if len(rows) <= intervals:
        raise ValueError(f'Need {intervals} continuous intervals, got {max(0, len(rows)-1)}')
    return list(rows)


def report(rows):
    start, end = rows[0], rows[-1]
    seconds = [(b['time'] - a['time']) % 86400 for a, b in zip(rows, rows[1:])]
    rates = [(b['tick'] - a['tick']) / dt for a, b, dt in zip(rows, rows[1:], seconds)]
    elapsed = sum(seconds)
    ticks = end['tick'] - start['tick']
    print(f"{start['stamp']} to {end['stamp']}   tick {start['tick']} to {end['tick']}")
    print(f'{ticks} ticks in {elapsed:.3f}s   TPS {ticks/elapsed:.3f}'
          f'   interval min {min(rates):.2f}   max {max(rates):.2f}')
    measured = rows[1:]
    if all(r.get('count', 0) > 0 for r in measured):
        total = sum(r['count'] for r in measured)
        cost = sum(r['avg'] * r['count'] for r in measured) / total
        peak = max(r['peak'] for r in measured)
        print(f'Measured tick time   avg {cost:.2f} ms   max {peak:.1f} ms   n {total}')


def resources(path):
    data = [line.split('\t') for line in path.read_text().splitlines() if line.strip()]
    if data:
        cores = mean(float(r[1]) for r in data)
        peak = max(float(r[2]) for r in data)
        swap = [float(r[3]) for r in data if float(r[3]) >= 0]
        swap_text = f'{max(swap):.1f} MiB' if swap else 'unavailable'
        print(f'Whole resource sample   n {len(data)}   avg CPU {cores:.2f} cores'
              f'   peak anon {peak:.1f} MiB   peak swap {swap_text}')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('log', type=Path, nargs='+')
    parser.add_argument('--intervals', type=int, default=6, help='Consecutive 10 s intervals')
    args = parser.parse_args()
    for path in args.log:
        print(path.name)
        try:
            with path.open(encoding='utf-8-sig', errors='replace') as f:
                report(window(f, args.intervals))
            sample = path.with_suffix('.mem.tsv')
            if sample.is_file():
                resources(sample)
        except (OSError, ValueError, IndexError) as error:
            parser.error(f'{path.name}  {error}')
