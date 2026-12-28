"""Time whole live authority passes without enabling the sampling profiler."""


def apply(driver):
    text = driver.read_text(encoding='utf-8')

    def replace(old, new):
        nonlocal text
        if text.count(old) != 1:
            raise ValueError('Unexpected room timing boundary: ' + old)
        text = text.replace(old, new)

    # The second, locked frame returns before Step reaches physics. On the
    # first frame these three measurements are outside Driver.LastTickMs.
    def before(line, code):
        replace(line, code + '\n\t\t' + line)

    before('using (s.SeatStats.Measure(SeatFrameStats.Part.Physics))',
           'var live = s.roomTiming;\n\t\tlive?.BeginPhase();')
    before('s.BetweenTicks(i, 2);', 'live?.Split(Session.RoomPhase.Physics);')
    replace('LevelStats.Tick();', 'live?.BeginPhase();\n\t\tLevelStats.Tick();\n\t\tlive?.Split(Session.RoomPhase.Colony);')
    before('List<NetCommand> list = ls.Take(i);', 'live?.BeginPhase();')
    before('_ticksSinceAnchor++;', 'live?.Split(Session.RoomPhase.Orders);')

    # Mirror the end boundaries of the existing Profiler.Add calls. These
    # marks stay outside the if (on) blocks. The room's own clock exists
    # only in Serve, and is absent on seats, followers and in benchmarks.
    replace('Profiler.BeginTick(n);', 'var live = Session.Instance?.roomTiming;\n\t\tlive?.BeginPhase();\n\t\tProfiler.BeginTick(n);')
    for index, name in ((1, 'Begin'), (2, 'Local'), (4, 'Tiles'), (3, 'Shared'),
                        (5, 'Sprites'), (7, 'Systems'), (8, 'Paths'), (9, 'Interp')):
        # Systems includes EventOnUpdate and OnFinishUpdate together.
        marker = 'if (on)\n\t\t\t\t\t{\n\t\t\t\t\t\tProfiler.Add(%d, since);' % index
        replace(marker, f'live?.Split(Session.RoomPhase.{name});\n\t\t\t\t\t' + marker)
    take = 'Checksum.Snapshot snapshot = Checksum.Take(n);'
    replace(take, 'live?.BeginPhase();\n\t\t\t\t' + take + '\n\t\t\t\tlive?.Split(Session.RoomPhase.Checksum);')
    driver.write_text(text, encoding='utf-8')
