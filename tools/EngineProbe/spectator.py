"""Validate a private, player-only projection and package a portable viewer."""

import argparse
import hashlib
import json
import math
from pathlib import Path
import re
import sys

MAX_TICKS = 1800
MAX_LINE = 1024 * 1024
MAX_BYTES = 64 * 1024 * 1024
ARMY = set('Ranger SoldierRegular Sniper Lucifer Titan Thanatos Mutant'.split())
BUILDINGS = set('''CommandCenter TentHouse CottageHouse StoneHouse HunterCottage FishermanCottage
    Farm AdvancedFarm Quarry AdvancedQuarry Sawmill OilPlatform WareHouse Bank Market PowerPlant
    MillWood MillIron EnergyWoodTower EnergyIronTower SoldiersCenter EngineersCenter WoodWorkshop
    StoneWorkshop Foundry Ballista Executor ShockingTower LookoutTower RadarTower WatchTowerStone
    WatchTowerWood GateStone GateWood WallStone WallWood TrapBlades TrapStakes TrapMine
    TheAcademy TheCrystalPalace TheGreatTelescope TheInn TheSpire TheTransmutator TheVictorious'''.split())
STOCKS = ('gold', 'wood', 'stone', 'iron', 'oil', 'food', 'energy')
FIELDS = {'tick', 'units', *STOCKS}
UNIT_FIELDS = {'id', 'kind', 'x', 'y', 'hp', 'max', 'building'}


def _object(pairs):
    value = dict(pairs)
    if len(value) != len(pairs):
        raise ValueError('Duplicate field in spectator data')
    return value


def _number(n, minimum):
    return n is None or (type(n) is int and minimum <= n <= 2147483647)


def parse_frame(line, expected_tick):
    if len(line) > MAX_LINE or not line.endswith(b'\n') or not 0 <= expected_tick < MAX_TICKS:
        raise ValueError('Invalid spectator framing')
    try:
        frame = json.loads(line.decode('ascii'), object_pairs_hook=_object)
    except RecursionError as exc:
        raise ValueError('Nested spectator data') from exc
    if (not isinstance(frame, dict) or frame.keys() != FIELDS or type(frame['tick']) is not int
            or frame['tick'] != expected_tick or not isinstance(frame['units'], list)
            or not int(expected_tick == 0) <= len(frame['units']) <= 4096
            or not all(_number(frame[field], -2147483648) for field in STOCKS)):
        raise ValueError(f'Invalid spectator frame {expected_tick}')
    ids = set()
    for u in frame['units']:
        if (not isinstance(u, dict) or u.keys() != UNIT_FIELDS or type(u['id']) is not int
                or not 1 <= u['id'] <= 4096 * MAX_TICKS or u['id'] in ids
                or type(u['building']) is not bool or not isinstance(u['kind'], str)
                or u['kind'] not in (BUILDINGS if u['building'] else ARMY)
                or not all(type(n) in (int, float) and abs(n) <= 4096 and math.isfinite(n)
                           for n in (u['x'], u['y']))
                or not _number(u['hp'], 0) or not _number(u['max'], 1)
                or (u['max'] is not None and (u['hp'] is None or u['hp'] > u['max']))):
            raise ValueError(f'Invalid spectator entity at {expected_tick}')
        ids.add(u['id'])
    return frame


def validate_aliases(frame, previous, highest):
    current = {u['id']: u['kind'] for u in frame['units']}
    for key in sorted(current):
        if key in previous and previous[key] == current[key]:
            continue
        if key != highest + 1:
            raise ValueError('Reused or nonlocal spectator ID')
        highest = key
    return current, highest


def frames(work, ticks, digest=None):
    if not 1 <= ticks <= MAX_TICKS:
        raise ValueError('Expected 1..1800 spectator frames')
    replay, = work.glob('replay-*')
    path = replay / 'spectator.jsonl'
    if replay.is_symlink() or path.is_symlink() or not path.is_file() or path.stat().st_size > MAX_BYTES:
        raise ValueError('Missing or oversized spectator capture')
    total = highest = 0
    previous = {}
    with path.open('rb') as source:
        for tick in range(ticks):
            line = source.readline(MAX_LINE + 1)
            total += len(line)
            if total > MAX_BYTES:
                raise ValueError('Spectator data exceeds the capture budget')
            frame = parse_frame(line, tick)
            previous, highest = validate_aliases(frame, previous, highest)
            if digest is not None:
                digest.update(line)
            yield frame
        if source.read(1):
            raise ValueError('Unexpected extra spectator frames')


def verify_capture(work, ticks):
    peak = health = resources = 0
    digest = hashlib.sha256()
    for frame in frames(work, ticks, digest):
        peak = max(peak, len(frame['units']))
        health += sum(u['hp'] is not None for u in frame['units'])
        resources += sum(frame[k] is not None for k in STOCKS)
    tmp = work / 'spectator.verified.tmp'
    with tmp.open('xb') as file:
        file.write(f'{ticks} {digest.hexdigest()}\n'.encode('ascii'))
    tmp.replace(work / 'spectator.verified')
    return f'SPECTATOR ticks={ticks} peakUnits={peak} hpSamples={health} stockSamples={resources}'


def verification(marker):
    if marker.is_symlink() or not marker.is_file():
        raise ValueError('Missing verified spectator run')
    with marker.open('rb') as file:
        record = file.read(72)  # At most 4 digits, a space, 64 hex digits and CRLF.
    match = re.fullmatch(rb'([1-9][0-9]{0,3}) ([0-9a-f]{64})\r?\n', record)
    if not match or int(match[1]) > MAX_TICKS:
        raise ValueError('Invalid verification marker')
    return int(match[1]), match[2].decode('ascii')


def template(source):
    page = (Path(__file__).parent / 'Spectator' / 'index.html').read_text(encoding='utf-8')
    marker = '<!--TABMP_SOURCE-->'
    if page.count(marker) != 1:
        raise ValueError('Missing or ambiguous viewer source')
    return page.replace(marker, source)


def pack(work, target):
    count, expected = verification(work / 'spectator.verified')
    digest = hashlib.sha256()
    # Embed only re-serialized fields, never any raw capture or HTML fragments.
    data = ','.join(json.dumps(frame, allow_nan=False, separators=(',', ':'))
                    for frame in frames(work, count, digest)).replace('<', r'\u003c')
    if digest.hexdigest() != expected:
        raise ValueError('Spectator capture changed after verification')
    html = template('<script>for (const f of [' + data +
                    ']) window.spectator.push(f);window.spectator.finish();</script>')
    with target.open('x', encoding='utf-8') as output:
        output.write(html)
    print(f'PACK ticks={count} output={target}')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('work', type=Path, help='Verified benchmark-... directory')
    parser.add_argument('output', type=Path, help='New standalone HTML file')
    args = parser.parse_args()
    try:
        pack(args.work, args.output)
    except (ValueError, OSError) as error:
        sys.exit(f'Spectator export failed: {error}')


if __name__ == '__main__':
    main()
