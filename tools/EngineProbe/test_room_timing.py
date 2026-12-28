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


class RoomTimingTests(unittest.TestCase):
    def test_legacy_totals_lower_median_and_final_partial(self):
        lines = ['a private note', '\ufeff' + row(300, 30000, 58000), row(600, 20000, 44000),
                 row(610, 60000, 120000)]
        text = room_timing.summary(lines)
        self.assertIn('完整窗口 2 个，其中 1 个', text)
        self.assertIn('中位窗口 300～599', text)
        self.assertIn('最慢窗口 0～299', text)
        self.assertIn('主模拟，每帧增加 10.00 ms', text)
        self.assertIn('单帧峰值 120.00 ms，窗口 600～609', text)
        self.assertNotIn('private', text)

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
