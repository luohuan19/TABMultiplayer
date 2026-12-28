"""Check one uninterrupted five-seat Windows run using its local numeric exports."""

import argparse
from pathlib import Path
import re
import sys

import verify_native
from verify_native import check


# Keep only typed numbers in reports. Never print paths, lines or session hashes.
RENDER = re.compile(
    r'NATIVE RENDER players=5 through=([0-9]+) frames=([0-9]+) focusedFrames=([0-9]+) '
    r'unfocusedFrames=([0-9]+) focusLosses=([0-9]+) intervals=([0-9]+) '
    r'elapsedMs=([0-9]+\.[0-9]) focusedMs=([0-9]+\.[0-9]) fps=([0-9]+\.[0-9]{2}) '
    r'p95FrameMs=([0-9]+\.[0-9]) p99FrameMs=([0-9]+\.[0-9]) over50ms=([0-9]+) maxFrameMs=([0-9]+\.[0-9])')
SOUND = re.compile(
    r'NATIVE EVENTS tick=([0-9]+) messages=[0-9]+ alerts=[0-9]+ effects=[0-9]+ unavailable=[0-9]+ '
    r'droppedSounds=([0-9]+) droppedNotices=[0-9]+ positional=([0-9]+) emptyGroups=([0-9]+) '
    r'mixerCalls=([0-9]+) mixerAccepted=([0-9]+) soundMissing=([0-9]+) soundErrors=([0-9]+)')
LOW = re.compile(
    r'SEAT fgLow=([0-9]+\.[0-9])/([0-9]+\.[0-9])/(?:-1\.0|[0-9]+\.[0-9])/([0-9]+)/[01] '
    r'fgWindow=([0-9]+\.[0-9])/[0-9]+/[0-9]+\.[0-9] fgFrame=[0-9]+\.[0-9]/[0-9]+\.[0-9]/[0-9]+\.[0-9]/[0-9]+')
PEAK = re.compile(r'SEAT sessionRttPeak=([0-9]+\.[0-9])/([0-9]+\.[0-9])/([0-9]+)')


def timing(record, ticks, slot):
    """FrozenStats counts intervals only between consecutive foreground draws."""
    if record is None:
        return '缺少关房时的前台帧记录', False
    through, frames, focused, other, losses, n = map(int, record.groups()[:6])
    elapsed, ms, fps, p95, p99, over, peak = map(float, record.groups()[6:])
    check(through == ticks - 1, f'席位 {slot} 的画面记录没有覆盖到末帧')
    check(frames == focused + other and n <= max(0, focused - 1) and losses <= focused - n
          and elapsed >= ms >= 0 and over <= n and peak <= ms
          and ms <= n * (peak + .0501) + .0501
          and 0 <= p95 <= p99 <= max(peak + .1, peak * 1.005)
          and (over <= n // 20 or p95 >= 50) and (over <= n // 100 or p99 >= 50)
          and (over == 0 and peak <= 50 or over > 0 and peak >= 50),
          f'席位 {slot} 的前台帧计数不一致')
    # The engine prints duration at 0.1 ms and rate at 0.01 FPS.
    check(abs(1000 * n - fps * ms) <= .0501 * fps + .0051 * ms + .001,
          f'席位 {slot} 的 FPS 与前台时长不一致')
    if n < 300 or ms <= 0 or p95 <= 0:
        return f'有效前台帧间隔 {n} 个，采样不足', False
    report = (f'前台 {ms / 1000:.1f} 秒，占绘制采样时长 {100 * ms / elapsed:.0f}%，'
              f'{n} 个间隔，{fps:.2f} FPS，P95 {p95:.1f} ms，'
              f'P99 {p99:.1f} ms，最长 {peak:.1f} ms，超过 50 ms 共 {int(over)} 次')
    if ms < .8 * elapsed:
        return report + '，前台覆盖不足 80%，仅供参考', False
    return report, fps >= 80 and p95 <= 16.7


def sound(record, ticks):
    # The last partial 300-tick segment has no complete event report.
    if record is None or int(record[1]) != ticks // 300 * 300 - 1:
        return None
    counts = tuple(map(int, record.groups()[1:]))
    check(counts[4] <= counts[3], '混音器计数无效')
    return counts


def seat(path, slot, ticks, authority_audio):
    complete = closed = False
    render = audio = low = peak = None
    for msg in verify_native.messages(path):
        if msg.startswith('SEAT READY '):
            check(msg.startswith(f'SEAT READY slot={slot} '), f'文件编号与席位 {slot} 不一致')
        if msg.startswith('NATIVE COMPLETE '):
            complete = True
        if msg.startswith('SEAT RECONNECT '):
            check(complete and not closed and msg == 'SEAT RECONNECT restored=0',
                  f'席位 {slot} 的连接记录不连续')
            closed = True
        if msg.startswith('NATIVE RENDER '):
            check(complete and render is None, '请提供脚本导出的关房记录')
            render = RENDER.fullmatch(msg)
            check(render, f'席位 {slot} 的前台记录格式无效')
        audio = SOUND.fullmatch(msg) or audio
        low = LOW.fullmatch(msg) or low
        peak = PEAK.fullmatch(msg) or peak
    check(closed, f'席位 {slot} 缺少关房时的连接记录')
    summary, passed = timing(render, ticks, slot)
    lines = [f'席位 {slot}　{summary}']
    if low:
        lines.append(f'  最低前台窗口 {low[1]} FPS，{low[2]} TPS，持续 {low[4]} ms，帧率上限 {low[3]}')
    if peak:
        lines.append(f'  RTT 峰值 {peak[1]} ms，同期最长收包间隔 {peak[2]} ms，积压峰值 {peak[3]} 帧')
    counts = sound(audio, ticks)
    if counts:
        dropped, positional, _, calls, accepted, missing, errors = counts
        lines.append(f'  位置音效 {positional} 次，混音器接受 {accepted}/{calls}，'
                     f'目录缺失 {missing}，调用异常 {errors}，丢弃 {dropped}')
        if authority_audio and positional != authority_audio[1]:
            lines.append('  位置音效计数与服务器不同，请复核')
    else:
        lines.append('  缺少对应的音效采样，未验证')
    return lines, passed


def audit(directory):
    server = directory / 'native-authority.log'
    clients = [directory / f'five-seat-{slot}.txt' for slot in range(1, 6)]
    check(all(p.is_file() and not p.is_symlink() for p in [server, *clients]) and
          set(directory.glob('five-seat-*.txt')) == set(clients),
          '请在同一目录放入服务器数字摘要和 1 至 5 号各一份导出文件')
    # Both checks are needed. --published alone permits different opening
    # hashes, and a normal verification alone permits returning seats.
    verify_native.compare(server, clients, min_ticks=600)
    verify_native.compare(server, clients, min_ticks=600, published=True)
    host = verify_native.Evidence(server, True)
    check(host.loaded and int(host.loaded[1]) == 5, '缺少五人房间开局校验')
    ticks = int(host.last[4])
    last = None
    for msg in verify_native.messages(server):
        last = SOUND.fullmatch(msg) or last
    source = sound(last, ticks)
    lines = [f'五席开局、状态采样和末帧确认一致，共 {ticks} 帧。']
    if source:
        lines.append(f'音效采样截至第 {last[1]} 帧，云端位置音效 {source[1]} 次，空音效组 {source[2]} 次，丢弃 {source[0]} 次。')
    else:
        lines.append('缺少云端对应的音效采样，未核对音效计数。')
    good = 0
    for slot, path in enumerate(clients, 1):
        report, passed = seat(path, slot, ticks, source)
        lines.extend(report)
        good += passed
    lines.append(f'前台达标 {good}/5，每席前台覆盖至少 80%，至少 300 个帧间隔，平均至少 80 FPS，P95 不超过 16.7 ms。')
    lines.append('实际听感、兵种栏闪烁与中文提示仍需玩家核对。')
    return lines, good == 5


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('directory', type=Path, help='one server summary and five Windows exports')
    try:
        lines, passed = audit(parser.parse_args().directory)
    except OSError:
        sys.exit('无法读取验收文件。')
    except ValueError as error:
        sys.exit(f'五席验收未通过。{error}')
    print(*lines, sep='\n')
    sys.exit(0 if passed else 1)


if __name__ == '__main__':
    main()
