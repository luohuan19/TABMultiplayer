"""Summarize one completed room's numeric authority timings, including older logs."""

import re
import sys


WINDOW = 300
TOTALS = dict(logicUs='主模拟', physicsOrdersUs='物理与指令（含基地统计）', deferredUs='延迟回调',
              publishUs='发布', otherUs='其他')
PHASES = dict(physicsUs='物理', colonyUs='基地统计', ordersUs='指令', beginUs='系统启动',
              localUs='本地对象', tilesUs='分块', sharedUs='单位和建筑', spritesUs='精灵',
              systemsUs='系统收尾', pathsUs='寻路', interpUs='插值', checksumUs='校验')
RECORD = re.compile(r'(?:[0-9:.]+ \[INF\] \[T[0-9]+\] )?AUTH (TIMING|PHASES|SLOW) (.*)')


def read_windows(lines):
    windows = []
    last = 0
    for line in lines:
        match = RECORD.fullmatch(line.rstrip().lstrip('\ufeff'))
        if not match:
            continue
        kind, fields = match.groups()
        if not re.fullmatch(r'[a-zA-Z]+=[0-9]{1,18}( [a-zA-Z]+=[0-9]{1,18})*', fields):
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
    return windows


def summary(lines):
    windows = read_windows(lines)
    complete = [w for w in windows if w['end'] - w['start'] == WINDOW]
    # Compare like-sized windows. A short final flush can still contain the peak.
    ranked = sorted(complete or windows, key=lambda w: w['TIMING']['totalUs'])
    base, worst = ranked[(len(ranked) - 1) // 2], ranked[-1]
    over = sum(w['TIMING']['totalUs'] * 30 > 1_000_000 for w in complete)
    out = [f"记录 {windows[-1]['end']} 帧，完整窗口 {len(complete)} 个，其中 {over} 个平均超出 30 TPS 预算"]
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


if __name__ == '__main__':
    try:
        print(summary(sys.stdin))
    except ValueError as error:
        sys.exit(str(error))
