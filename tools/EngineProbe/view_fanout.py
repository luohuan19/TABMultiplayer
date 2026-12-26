"""Pace one local view capture into five independent ViewReplay processes."""

import argparse
from contextlib import ExitStack
from pathlib import Path
import re
import subprocess
import sys
from threading import Timer
import time


def frames(source, ticks):
    remaining = 256 * 1024 * 1024
    for tick in range(ticks):
        prefix = source.read(4)
        size = int.from_bytes(prefix, 'little')
        remaining -= size + 4
        if len(prefix) != 4 or not 40 <= size <= 8 * 1024 * 1024 or remaining < 0:
            raise ValueError(f'Invalid packet length at tick {tick}')
        packet = source.read(size)
        if len(packet) != size:
            raise ValueError(f'Truncated packet at tick {tick}')
        yield prefix + packet
    if source.read(1):
        raise ValueError('Unexpected trailing data')


def summarize(process, index, ticks):
    # The CLI emits three short text lines. Bound output as well as input.
    output = process.stdout.read(4097)
    if len(output) > 4096:
        raise ValueError(f'Oversized summary from reader {index}')
    lines = output.decode(errors='replace').splitlines()
    if process.wait() != 0:
        raise ValueError(f'Reader {index} failed: {lines[-1][:200] if lines else "no output"}')
    if (len(lines) < 2 or not lines[-2].startswith(f'DECODE samples={ticks} ') or
            not re.fullmatch(rf'FINAL tick={ticks-1} count=[0-9]+ entityHash=[0-9A-F]{{16}}', lines[-1])):
        raise ValueError(f'Invalid summary from reader {index}')
    print(f'READER {index} {lines[-2]}')
    return lines[-1]


def fanout(command, capture, ticks, tps, grace=60):
    with capture.open('rb') as source, ExitStack() as stack:
        children = []
        for _ in range(5):
            process = stack.enter_context(subprocess.Popen(
                [*command, '-', str(ticks)], stdin=subprocess.PIPE,
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT))
            stack.callback(process.kill)
            children.append(process)

        # Closing stalled readers also wakes a writer blocked on a full pipe.
        timed_out = False

        def stop():
            nonlocal timed_out
            timed_out = True
            for process in children:
                process.kill()

        timer = Timer((ticks / tps if tps else 0) + grace, stop)
        start = time.monotonic()
        timer.start()
        try:
            for tick, packet in enumerate(frames(source, ticks)):
                if tps:
                    time.sleep(max(0, start + tick / tps - time.monotonic()))
                for process in children:
                    process.stdin.write(packet)
                    process.stdin.flush()
            for process in children:
                process.stdin.close()
            results = {summarize(p, index, ticks) for index, p in enumerate(children, 1)}
        finally:
            timer.cancel()
            timer.join()
            if timed_out:
                raise TimeoutError('View replay timed out')
        if len(results) != 1:
            raise ValueError('Readers disagreed on the last frame')
        elapsed = time.monotonic() - start
        print(f'FANOUT readers=5 ticks={ticks} targetTps={tps} elapsedSec={elapsed:.3f} {results.pop()}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('dll', type=Path)
    parser.add_argument('capture', type=Path)
    parser.add_argument('ticks', type=int)
    parser.add_argument('--tps', type=int, default=0, help='Target ticks/s (0 for unpaced)')
    args = parser.parse_args()
    if not 1 <= args.ticks <= 100000 or not 0 <= args.tps <= 1000:
        parser.error('Expected 1..100000 ticks and 0..1000 TPS')
    try:
        fanout(['dotnet', args.dll], args.capture, args.ticks, args.tps)
    except (ValueError, OSError) as error:
        sys.exit(f'View replay failed: {error}')


if __name__ == '__main__':
    main()
