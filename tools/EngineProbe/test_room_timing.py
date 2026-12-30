import os
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

import room_timing


def row(end, logic, peak):
    return (f'01:02:03.456 [INF] [T1] AUTH TIMING ticks={end} logicUs={logic} '
            f'physicsOrdersUs=2000 deferredUs=1000 publishUs=5000 otherUs=100 '
            f'totalUs={logic + 8100} maxUs={peak}\r\n')


def phases(end, shared, slow=''):
    detail = 'SLOW' if slow else 'PHASES'
    fields = ' '.join(f'{k}={shared if k == "sharedUs" else 1}' for k in room_timing.PHASES)
    return f'AUTH {detail} ticks={end} {slow}{fields}'


FIRST = ('AUTH PACE ticks=300 end20=299 us20=1001000 low20=1 count20=251 '
         'end100=299 us100=5001000 low100=1 count100=171 end300=0 us300=0 low300=0 count300=0')
SECOND = ('AUTH PACE ticks=600 end20=300 us20=1002000 low20=21 count20=551 '
          'end100=300 us100=5002000 low100=101 count100=471 end300=329 us300=15002000 low300=271 count300=271')


class RoomTimingTests(unittest.TestCase):
    def test_latest_uses_only_regular_archives_and_reports_missing_data(self):
        with TemporaryDirectory() as folder:
            logs = Path(folder)
            def save(name, end):
                directory = logs / name
                directory.mkdir()
                receipt = directory / 'native-authority.log'
                receipt.write_text(row(end, 15000, 45000))
                os.utime(receipt, (end, end))
                return receipt

            with self.assertRaisesRegex(ValueError, '尚无关房记录'):
                room_timing.latest(logs)
            save('room-AAAAAAAA', 10)
            current = save('room-BBBBBBBB', 20)
            other = save('private', 30)
            (logs / 'room-CCCCCCCC').symlink_to(other.parent, target_is_directory=True)
            link = logs / 'room-DDDDDDDD'
            link.mkdir()
            (link / other.name).symlink_to(other)
            report = room_timing.latest(logs)
            self.assertIn('记录 20 帧', report)
            self.assertIn('00:00:20 UTC', report)
            self.assertNotIn('BBBBBBBB', report)
            current.write_text('')
            with self.assertRaisesRegex(ValueError, '没有找到 AUTH TIMING'):
                room_timing.latest(logs)

    def test_legacy_totals_lower_median_and_final_partial(self):
        lines = ['a private note', '\ufeff' + row(300, 30000, 58000), row(600, 20000, 44000),
                 row(610, 60000, 120000)]
        text = room_timing.summary(lines)
        self.assertIn('完整窗口 2 个，其中 1 个', text)
        self.assertIn('中位窗口 300～599', text)
        self.assertIn('最慢窗口 0～299', text)
        self.assertIn('主模拟，每帧增加 10.00 ms', text)
        self.assertIn('单帧峰值 120.00 ms，窗口 600～609', text)
        self.assertIn('未记录含限速的实际推进速度', text)
        self.assertNotIn('private', text)

    def test_pace_includes_pacing_and_carries_over_across_reports(self):
        lines = [row(300, 15000, 45000), '01:02:03.456 [INF] [T1] ' + FIRST + '\r\n']
        self.assertIn('预热后不足 300 帧', room_timing.summary(lines))
        lines.extend([row(600, 15000, 45000), SECOND, row(631, 15000, 45000),
                      SECOND.replace('600', '631').replace('551', '582').replace('471', '502')
                      .replace('count300=271', 'count300=302')])
        report = room_timing.summary(lines)
        self.assertIn('含正常限速，排除前 30 帧', report)
        self.assertIn('连续 20 帧最慢 19.960 TPS（第 281～300 帧），低于 20 TPS 的窗口 21/582 个', report)
        self.assertIn('连续 100 帧最慢 19.992 TPS（第 201～300 帧），低于 20 TPS 的窗口 101/502 个', report)
        self.assertIn('连续 300 帧最慢 19.997 TPS（第 30～329 帧），低于 20 TPS 的窗口 271/302 个', report)
        self.assertIn('平均超出预算的完整窗口 0/2 个', report)

    def test_first_full_width_exactly_twenty(self):
        pace = ('AUTH PACE ticks=50 end20=49 us20=1000000 low20=0 count20=1 '
                'end100=0 us100=0 low100=0 count100=0 end300=0 us300=0 low300=0 count300=0')
        report = room_timing.summary([row(50, 15000, 45000), pace])
        self.assertIn('连续 20 帧最慢 20.000 TPS（第 30～49 帧），低于 20 TPS 的窗口 0/1 个', report)
        slow = pace.replace('1000000 low20=0', '1000001 low20=1')
        self.assertIn('最慢 19.999980 TPS', room_timing.summary([row(50, 15000, 45000), slow]))

    def test_reject_invalid_pace_and_mixed_reports(self):
        a, b = row(300, 15000, 45000), row(600, 15000, 45000)
        for lines in ([a, FIRST, b], [a, b, SECOND], [a, FIRST, FIRST], [a, SECOND],
                      [a, FIRST.replace('end20=299', 'end20=48')], [a, FIRST.replace('low20=1', 'low20=0')],
                      [a, FIRST.replace('us300=0', 'us300=1')], [a, FIRST + ' count300=0'],
                      [a, FIRST.replace(' low100=1', '')], [a, FIRST.replace('count20=251', 'count20=250')],
                      [a, FIRST, b, SECOND.replace('low20=21', 'low20=302')],
                      [a, FIRST, b, SECOND.replace('end20=300', 'end20=299')],
                      [a, FIRST, b, SECOND.replace('us20=1002000', 'us20=1000001')],
                      [a, FIRST, b, SECOND.replace('low300=271', 'low300=272')]):
            with self.subTest(lines=lines), self.assertRaises(ValueError):
                room_timing.read_windows(lines)

    def test_peak_and_average_from_different_windows(self):
        lines = [row(300, 20000, 98000), phases(300, 9000),
                 phases(300, 6000, 'tick=0 totalUs=98000 logicUs=10000 deferredUs=0 publishUs=84000 '),
                 row(600, 38000, 60000), phases(600, 27000)]
        report = room_timing.summary(lines)
        self.assertIn('最慢窗口 300～599', report)
        self.assertIn('单位和建筑，每帧增加 18.00 ms', report)
        self.assertIn('占总耗时净增量的 100.0%', report)
        self.assertIn('单帧峰值 98.00 ms，第 0 帧', report)
        self.assertIn('最大分项为发布，耗时 84.00 ms', report)

    def test_physics_is_nested_and_uses_the_worst_work_window(self):
        first = row(300, 25000, 70000)
        physics = 'AUTH PHYSICS ticks=300 steps=120 preUs=5100 solveUs=17000 postUs=3900'
        report = room_timing.summary([first, physics, row(600, 12000, 40000)])
        self.assertIn('120 次同步物理步，每步平均准备 5.10 ms、求解 17.00 ms、位置回写 3.90 ms', report)
        self.assertIn('最慢窗口 0～299，平均 33.10 ms', report)
        for bad in (physics.replace('steps=120', 'steps=0'), physics.replace(' postUs=3900', ''),
                    physics.replace('ticks=300', 'ticks=299'), physics + ' preUs=5100'):
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                room_timing.read_windows([first, bad])
        with self.assertRaises(ValueError):
            room_timing.read_windows([first, physics, physics])

    def test_partial_only(self):
        text = room_timing.summary([row(7, 523, 12000)])
        self.assertIn('窗口 0～6', text)
        self.assertIn('不足 300 帧，暂不判断 20 TPS', text)

    def test_twenty_tps_budget_uses_whole_windows_only(self):
        text = room_timing.summary([row(300, 41900, 100000), row(303, 60000, 100000)])
        self.assertIn('平均超出预算的完整窗口 0/1 个', text)
        self.assertNotIn('最长连续', text)
        costs = [41901, 41900, 41901, 60000, 40000, 45000, 45000]
        text = room_timing.summary([row(i * 300, cost, 100000) for i, cost in enumerate(costs, 1)])
        self.assertIn('平均超出预算的完整窗口 5/7 个，最长连续 2 个窗口（第 600～1199 帧）', text)

    def test_invalid_or_mixed_logs(self):
        start = row(300, 40000, 90000)
        for lines in ([], [start, start], [start, row(900, 20000, 50000)], [start, phases(301, 35)],
                      [start, phases(300, 1), phases(300, 2)], [start.replace('2000', '4000')],
                      [start.rstrip() + ' ticks=30'], [row(100, 1, 9000), start],
                      [start, phases(300, 60000)],
                      [start, phases(300, 85000, 'tick=2 totalUs=90000 logicUs=85000 deferredUs=0 publishUs=6000 ')],
                      [start, phases(300, 2, 'tick=300 totalUs=90000 logicUs=9 deferredUs=1 publishUs=1 ')],
                      [start, phases(300, 2, 'tick=299 totalUs=90001 logicUs=9 deferredUs=1 publishUs=1 ')]):
            with self.subTest(lines=lines), self.assertRaises(ValueError):
                room_timing.summary(lines)
