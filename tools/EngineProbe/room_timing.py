"""Summarize one completed room's numeric authority timings, including older logs."""

from datetime import datetime, timezone
from pathlib import Path
import re
import sys


WINDOW = 300
WARMUP = 30
WIDTHS = (20, 100, 300)
PACE_FIELDS = {f'{name}{width}' for width in WIDTHS for name in ('end', 'us', 'low', 'count')}
TOTALS = dict(logicUs='主模拟', physicsOrdersUs='物理与指令（含基地统计）', deferredUs='延迟回调',
              publishUs='发布', otherUs='其他')
PHASES = dict(physicsUs='物理', colonyUs='基地统计', ordersUs='指令', beginUs='系统启动',
              localUs='本地对象', tilesUs='分块', sharedUs='单位和建筑', spritesUs='精灵',
              systemsUs='系统收尾', pathsUs='寻路', interpUs='插值', checksumUs='校验')
RECORD = re.compile(r'(?:[0-9:.]+ \[INF\] \[T[0-9]+\] )?AUTH (TIMING|PHASES|SLOW|PACE|PHYSICS) (.*)')


def check_pace(data, window, previous):
    if set(data) != PACE_FIELDS:
        raise ValueError('推进速度记录不完整')
    for width in WIDTHS:
        end, us, low, count = (data[f'{key}{width}'] for key in ('end', 'us', 'low', 'count'))
        if count != max(0, window['end'] - WARMUP - width + 1) or low > count:
            raise ValueError('推进速度窗口数不一致')
        if not count:
            if end or us or low:
                raise ValueError('不足窗口长度却记录了推进速度')
            continue
        if not WARMUP + width - 1 <= end < window['end'] or not us or bool(low) != (us > width * 50_000):
            raise ValueError('最慢推进区间与窗口不匹配')
        if previous:
            old_end, old_us, old_low, old_count = (previous[f'{key}{width}']
                                                   for key in ('end', 'us', 'low', 'count'))
            if (not 0 <= low - old_low <= count - old_count or us < old_us or
                    (end == old_end and us != old_us) or
                    (end != old_end and (end < window['start'] or (low and low == old_low)))):
                raise ValueError('累计推进速度记录不一致')


def read_windows(lines):
    windows = []
    last = 0
    for line in lines:
        match = RECORD.fullmatch(line.rstrip().lstrip('\ufeff'))
        if not match:
            continue
        kind, fields = match.groups()
        if not re.fullmatch(r'[a-zA-Z]+[0-9]*=[0-9]{1,18}( [a-zA-Z]+[0-9]*=[0-9]{1,18})*', fields):
            raise ValueError('耗时记录格式错误')
        data = {k: int(v) for k, v in (field.split('=') for field in fields.split())}
        end = data.pop('ticks', 0)
        if len(data) + 1 != len(fields.split()):
            raise ValueError('缺少累计帧数或包含重复字段')
        if kind == 'TIMING':
            if last % WINDOW or not 0 < end - last <= WINDOW:
                raise ValueError('窗口不连续，请使用同一房间从开局起的日志')
            if (set(data) != set(TOTALS) | {'totalUs', 'maxUs'} or
                    sum(data[k] for k in TOTALS) != data['totalUs'] or data['maxUs'] < data['totalUs']):
                raise ValueError('平均耗时与分项不一致')
            windows.append(dict(start=last, end=end, TIMING=data))
            last = end
        else:
            if not windows or last != end or kind in windows[-1]:
                raise ValueError('分项与窗口不匹配')
            if kind == 'PHYSICS':
                if set(data) != {'steps', 'preUs', 'solveUs', 'postUs'} or not data['steps']:
                    raise ValueError('物理步记录不完整')
                windows[-1][kind] = data
                continue
            if kind == 'PACE':
                check_pace(data, windows[-1], windows[-2].get(kind) if len(windows) > 1 else None)
                windows[-1][kind] = data
                continue
            expected = set(PHASES)
            if kind == 'SLOW':
                expected.update(('tick', 'totalUs', 'logicUs', 'deferredUs', 'publishUs'))
                if (data.get('totalUs') != windows[-1]['TIMING']['maxUs'] or
                        not windows[-1]['start'] <= data.get('tick', -1) < end):
                    raise ValueError('最慢帧与窗口不匹配')
            if set(data) != expected:
                raise ValueError('分项记录不完整')
            total = data if kind == 'SLOW' else windows[-1]['TIMING']
            # Times are truncated to microseconds. Allow uninstrumented work,
            # but the non-overlapping measured phases cannot exceed the total.
            measured = sum(data[k] for k in PHASES) + total['deferredUs'] + total['publishUs']
            if measured > total['totalUs']:
                raise ValueError('已记录分项之和超过总耗时')
            windows[-1][kind] = data
    if not windows:
        raise ValueError('没有找到 AUTH TIMING 记录')
    if any('PACE' in w for w in windows) and not all('PACE' in w for w in windows):
        raise ValueError('缺少部分 AUTH PACE 记录')
    return windows


def summary(lines):
    windows = read_windows(lines)
    complete = [w for w in windows if w['end'] - w['start'] == WINDOW]
    # Compare like-sized windows. A short final flush can still contain the peak.
    ranked = sorted(complete or windows, key=lambda w: w['TIMING']['totalUs'])
    base, worst = ranked[(len(ranked) - 1) // 2], ranked[-1]
    over = sum(w['TIMING']['totalUs'] * 30 > 1_000_000 for w in complete)
    out = [f"记录 {windows[-1]['end']} 帧，完整窗口 {len(complete)} 个，其中 {over} 个平均超出 30 TPS 预算"]
    pace = windows[-1].get('PACE')
    if pace:
        out.append(f"实测房间推进速度含正常限速，排除前 {WARMUP} 帧、存档、投票、暂停及空房等待。各滑动窗口可能重叠。")
        for width in WIDTHS:
            count, low = pace[f'count{width}'], pace[f'low{width}']
            if not count:
                out.append(f"预热后不足 {width} 帧")
                continue
            end, us = pace[f'end{width}'], pace[f'us{width}']
            rate = width * 1_000_000 / us
            # A small overrun can round to exactly 20.000 at three decimals.
            digits = 6 if low and round(rate, 3) == 20 else 3
            out.append(f"连续 {width} 帧最慢 {rate:.{digits}f} TPS"
                       f"（第 {end - width + 1}～{end} 帧），低于 20 TPS 的窗口 {low}/{count} 个")
    else:
        out.append("未记录含限速的实际推进速度，仅能评估计算预算")
    # AUTH TIMING excludes pacing and pauses. Report the compute budget only,
    # without implying that the inverse mean is a measured delivery rate.
    if complete:
        count = streak = longest = 0
        first = None
        for w in complete:
            if w['TIMING']['totalUs'] <= 50_000:
                streak = 0
                continue
            count += 1
            streak += 1
            if streak > longest:
                longest = streak
                first = w['end'] - longest * WINDOW
        detail = f"，最长连续 {longest} 个窗口（第 {first}～{first + longest * WINDOW - 1} 帧）" if longest else ""
        out.append(f"20 TPS 计算预算为每帧 50 ms，平均超出预算的完整窗口 {count}/{len(complete)} 个{detail}")
    else:
        out.append(f"不足 {WINDOW} 帧，暂不判断 20 TPS 计算预算")
    selected = [('中位', base), ('最慢', worst)] if len(ranked) > 1 else [('唯一可比较', worst)]
    for label, w in selected:
        out.append(f"{label}窗口 {w['start']}～{w['end'] - 1}，平均 {w['TIMING']['totalUs']/1000:.2f} ms")
    physics = worst.get('PHYSICS')
    if physics:
        out.append(f"最慢窗口共 {physics['steps']} 次同步物理步，每步平均准备 {physics['preUs']/1000:.2f} ms、"
                   f"求解 {physics['solveUs']/1000:.2f} ms、位置回写 {physics['postUs']/1000:.2f} ms（已计入物理耗时）")
    # A fine phase is part of its parent. Never add the two levels together.
    for key, labels in [('TIMING', TOTALS), ('PHASES', PHASES)]:
        if key not in worst:
            continue
        values = worst[key]
        top = sorted(labels, key=values.get, reverse=True)[:3]
        out.append('、'.join(f"{labels[k]} {values[k]/1000:.2f} ms" for k in top))
        increase = worst['TIMING']['totalUs'] - base['TIMING']['totalUs']
        if key in base and increase > 0:
            delta = {k: values[k] - base[key][k] for k in labels}
            change = max(delta, key=delta.get)
            if delta[change] > 0:
                out.append(f"相对中位窗口增加最多的是{labels[change]}，每帧增加 {delta[change]/1000:.2f} ms"
                           f"，占总耗时净增量的 {delta[change]/increase:.1%}")
    peak = max(windows, key=lambda w: w['TIMING']['maxUs'])
    slow = peak.get('SLOW')
    ident = f"第 {slow['tick']} 帧" if slow else f"窗口 {peak['start']}～{peak['end'] - 1}"
    out.append(f"单帧峰值 {peak['TIMING']['maxUs']/1000:.2f} ms，{ident}")
    if slow:
        labels = dict(PHASES, deferredUs='延迟回调', publishUs='发布')
        top = max(labels, key=slow.get)
        out.append(f"峰值帧已记录的最大分项为{labels[top]}，耗时 {slow[top]/1000:.2f} ms")
    return '\n'.join(out)


def latest(logs):
    # Read the newest archived receipt only. Never inspect the live game,
    # follow links or silently substitute an older run when parsing fails.
    if logs.is_symlink() or not logs.is_dir():
        raise ValueError('没有找到房间日志目录')
    newest = None
    for room in logs.iterdir():
        if not re.fullmatch(r'room-[A-Za-z0-9]{8}', room.name) or room.is_symlink() or not room.is_dir():
            continue
        receipt = room / 'native-authority.log'
        if receipt.is_symlink() or not receipt.is_file():
            continue
        key = (receipt.stat().st_mtime_ns, receipt)
        if newest is None or key > newest:
            newest = key
    if newest is None:
        raise ValueError('尚无关房记录，请在关房完成后再试')
    modified, receipt = newest
    stamp = datetime.fromtimestamp(modified // 1_000_000_000, timezone.utc)
    with receipt.open(encoding='utf-8-sig') as stream:
        report = summary(stream)
    return f'最近归档于 {stamp:%Y-%m-%d %H:%M:%S} UTC，进行中的房间不计入\n{report}'


if __name__ == '__main__':
    try:
        if sys.argv[1:] == ['--latest']:
            print(latest(Path(__file__).resolve().parents[1] / 'logs'))
        elif len(sys.argv) == 1:
            print(summary(sys.stdin))
        else:
            sys.exit('请从标准输入传入单局日志，或在服务器上使用 --latest')
    except (OSError, UnicodeError):
        sys.exit('读取房间日志失败')
    except ValueError as error:
        sys.exit(str(error))
