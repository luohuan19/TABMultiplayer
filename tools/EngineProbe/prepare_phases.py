"""Time live authority passes and split synchronous physics cost."""


def physics_breakdown(sim):
    """Measure complete synchronous steps. Never time individual bodies or callbacks."""
    physics = sim / 'PhysicsStep.cs'
    profiler = sim / 'Profiler.cs'
    step, report = (path.read_text(encoding='utf-8') for path in (physics, profiler))

    def once(text, marker, replacement):
        if text.count(marker) != 1:
            raise ValueError('Unexpected physics timing boundary: ' + marker)
        return text.replace(marker, replacement)

    # Preserve the original guard and order. A failed step must not contribute
    # any partial durations to the averages, even when Driver recovers from it.
    step = once(step, '''		Pre(g);
		if (DXPhysicWorld.Initialized && DXPhysicWorld.Enabled)
		{
			Native();
		}
		Post(g);''', '''		var live = global::TABMP.MP.Session.Instance?.roomTiming;
		bool profile = ReplayClock.Benchmark && Profiler.On;
		bool measure = profile || live != null;
		long start = measure ? Profiler.T : 0;
		Pre(g);
		long prepared = measure ? Profiler.T : 0;
		if (DXPhysicWorld.Initialized && DXPhysicWorld.Enabled)
		{
			Native();
		}
		long solved = measure ? Profiler.T : 0;
		Post(g);
		if (measure)
		{
			long end = Profiler.T;
			if (profile) Profiler.RecordWholeStep(start, prepared, solved, end);
			live?.StepTimes(prepared - start, solved - prepared, end - solved);
		}''')
    field = 'public static long Physics_Steps;'
    report = once(report, field, field + '''

	private static long _wholeSteps, _prepareTime, _solveTime, _writeTime;

	internal static void RecordWholeStep(long start, long prepared, long solved, long end)
	{
		_wholeSteps++;
		_prepareTime += prepared - start;
		_solveTime += solved - prepared;
		_writeTime += end - solved;
	}''')
    report = once(report, 'Physics_Steps = 0L;', '''Physics_Steps = 0L;
		_wholeSteps = _prepareTime = _solveTime = _writeTime = 0L;''')
    marker = 'if (PhysicsStep.AsyncSteps > 0)'
    report = once(report, marker, '''if (_wholeSteps > 0)
			stringBuilder.AppendLine(string.Format(global::System.Globalization.CultureInfo.InvariantCulture,
				"  physics ms per synchronous step ({0} steps): pre={1:F3} native={2:F3} post={3:F3}",
				_wholeSteps, Ms(_prepareTime) / _wholeSteps, Ms(_solveTime) / _wholeSteps, Ms(_writeTime) / _wholeSteps));
		''' + marker)
    physics.write_text(step, encoding='utf-8')
    profiler.write_text(report, encoding='utf-8')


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
    physics_breakdown(driver.parent)
    driver.write_text(text, encoding='utf-8')
