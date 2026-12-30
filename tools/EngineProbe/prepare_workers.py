"""Let the cloud coordinator sleep during long worker phases."""


def apply(lab):
    path = lab / 'TABMP.Sim/TilePhase.cs'
    source = path.read_text(encoding='utf-8')

    def replace(old, new):
        nonlocal source
        if source.count(old) != 1:
            raise ValueError('Unexpected TilePhase completion barrier')
        source = source.replace(old, new)

    # Keep the coordinator out of the work queue. Entity updates reseed
    # thread-local RNGs, and the coordinator also holds the game logic lock.
    replace('private static int _pending;',
            'private static readonly object _completed = new object();\n\n\tprivate static int _pending;')
    replace('private static long _spinTicks = Stopwatch.Frequency / 2000;', TIMING)
    replace('_workers = new Thread[n];', '''if (ReplayClock.Optimize) ConfigureWorkers(n);
		_workers = new Thread[n];''')
    # Capture usually ends the simulation work for this tick. Let each
    # admitted worker remember its own wait until the next generation.
    # Reading the shared value after LeaveRound would race the next dispatch.
    replace('SimContext.Enter();', '''SimContext.Enter();
		long nextSpin = _spinTicks;''')
    replace('Stopwatch.GetTimestamp() + _spinTicks;', 'Stopwatch.GetTimestamp() + nextSpin;')
    replace('num = Volatile.Read(ref _gen);\n\t\t\ttry', '''num = Volatile.Read(ref _gen);
			if (_elastic && !JoinRound(num)) continue;
			nextSpin = _roundSpinTicks;
			var timing = _timing;
			if (timing != null)
			{
				timing.Marks[me].Generation = num;
				timing.Marks[me].Begin = Stopwatch.GetTimestamp();
			}
			try''')
    # Keep the decrement itself intact for prepare_tileperf's per-worker
    # counter merge. Each mark precedes publication of the completed phase.
    replace('Interlocked.Decrement(ref _pending);', '''if (_elastic && !LeaveRound()) continue;
			if (Interlocked.Decrement(ref _pending) == 0 && _canPark)
			{
				lock (_completed) Monitor.Pulse(_completed);
			}''')
    replace('_failure = failure;\n\t\t\t}', '''_failure = failure;
			}
			if (timing != null) timing.Marks[me].End = Stopwatch.GetTimestamp();''')
    replace('public static void ParallelFor(int count, Action<int> body, int threads)',
            '''public static void ParallelFor(int count, Action<int> body, int threads,
		WaitPhase phase = WaitPhase.Default,
		[System.Runtime.CompilerServices.CallerMemberName] string caller = null, Action captureOwner = null)''')
    replace('EnsureWorkers(Math.Max(1, threads));\n\t\t_job = body;', '''if (captureOwner != null && phase != WaitPhase.Capture)
			throw new ArgumentException("Owner work is only valid during visual capture");
		EnsureWorkers(Math.Max(1, threads));
		_job = body;''')
    # The two near passes still use four colour barriers each. Only the time
    # the coordinator polls before parking can change. Use an explicit flag
    # from RunPass, independent of diagnostics, delegate names and worker TLS.
    replace('Action<DXEntity> update, int threads)',
            'Action<DXEntity> update, int threads, bool near = false)')
    replace('ParallelFor(count, _tileJob, threads);',
            'ParallelFor(count, _tileJob, threads, near ? WaitPhase.Near : WaitPhase.Shared);')
    replace('_next = 0;', '''// Only independent reads and private finders can borrow
		// the coordinator here. No gameplay callbacks.
		// Reserve block zero before allowing any worker to claim a block.
		bool assist = ReplayClock.Optimize && (
			(phase == WaitPhase.Classify && count >= 8 && _assistClassify) ||
			(phase == WaitPhase.Checksum && count >= 8 && _assistChecksum) ||
			(phase == WaitPhase.Cells && count >= 4 && BalanceTiles) ||
			(phase == WaitPhase.Routes && count >= 4 && _workers.Length == 3));
		_next = assist ? 1 : 0;''')
    replace('Volatile.Write(ref _pending, _workers.Length);', '''Volatile.Write(ref _pending, _elastic ? 1 : _workers.Length);
		if (_elastic) Volatile.Write(ref _round, (long)unchecked(_gen + 1) << 32);''')
    # Decide once for both ends of this generation. After a mode switch a
    # retained server budget must never park a caller without a matching pulse.
    replace('Interlocked.Increment(ref _gen);', '''bool authority = ReplayClock.Optimize;
		_canPark = authority || ReplayClock.SmoothSeat;
		_roundSpinTicks = authority && phase == WaitPhase.Capture ? _captureSpinTicks : _spinTicks;
		long budget = !authority ? 0 : phase == WaitPhase.Near ? _nearCoordinatorTicks :
			phase == WaitPhase.Shared ? _sharedCoordinatorTicks : _coordinatorTicks;
		var timing = _timing;
		int part = timing == null ? 0 : timing.Part(caller, _update);
		bool waited = false;
		int parked = timing == null ? 0 : Volatile.Read(ref _sleepers);
		long dispatched = timing == null ? 0 : Stopwatch.GetTimestamp();
		Interlocked.Increment(ref _gen);''')
    replace('int num = 0;\n\t\twhile (Volatile.Read(ref _pending) > 0)', '''long assistStart = 0, assistEnd = 0;
		Exception coordinatorFailure = null;
		if (captureOwner != null)
		{
			// The publisher owns both streams. Its work is independent of
			// every visual block, and must not escape a live worker generation.
			if (timing != null) assistStart = Stopwatch.GetTimestamp();
			try
			{
				captureOwner();
				// Let workers start at block zero while the owner writes
				// motion and grid data. Then claim only unstarted blocks.
				if (authority && _assistCapture && count >= 8)
				{
					int block;
					while ((block = Interlocked.Increment(ref _next) - 1) < count)
						body(block);
				}
			}
			catch (Exception ex) { coordinatorFailure = ex; }
			if (timing != null) assistEnd = Stopwatch.GetTimestamp();
		}
		else if (assist)
		{
			// The owner cannot dispatch another generation until this call
			// returns. Even if a worker closes admission first, the owner
			// finishes its reserved block and drains the worker fence below.
			if (timing != null) assistStart = Stopwatch.GetTimestamp();
			try
			{
				int block = 0;
				do
				{
					body(block);
					block = Interlocked.Increment(ref _next) - 1;
				} while (block < count);
			}
			catch (Exception ex) { coordinatorFailure = ex; }
			if (timing != null) assistEnd = Stopwatch.GetTimestamp();
		}
		int num = 0;
		long sleepAt = budget == 0 ? 0 : Stopwatch.GetTimestamp() + budget;
		while (Volatile.Read(ref _pending) > 0)''')
    replace('Thread.SpinWait(20);\n\t\t\tif ((++num & 0xFF) == 0)', '''Thread.SpinWait(20);
			++num;
			if (sleepAt != 0 ? Stopwatch.GetTimestamp() >= sleepAt :
				num == 32 && _canPark)
			{
				// Poll only for short jobs. Check under the same lock as the
				// signal so an early completion cannot be missed, and a late
				// pulse from the previous generation cannot release this one.
				lock (_completed)
				{
					while (Volatile.Read(ref _pending) > 0)
					{
						waited = true;
						Monitor.Wait(_completed);
					}
				}
				break;
			}
			if ((num & 0xFF) == 0)''')
    replace('_job = null;', '''if (timing != null) timing.Record(part, count, parked, waited, dispatched, Stopwatch.GetTimestamp(), phase == WaitPhase.Near, budget, assistStart, assistEnd);
		_job = null;
		if (coordinatorFailure != null)
			throw new InvalidOperationException(captureOwner != null ? "capture coordinator failed" :
				"coordinator work failed in " + phase, coordinatorFailure);''')
    path.write_text(source, encoding='utf-8')


TIMING = r'''private static long _spinTicks = Stopwatch.Frequency / 2000;
	public enum WaitPhase { Default, Shared, Near, Capture, Classify, Routes, Cells, Checksum }
	private static bool _assistClassify, _assistChecksum, _assistCapture;
	internal static bool BalanceTiles { get; private set; }
	private static long _coordinatorTicks, _nearCoordinatorTicks, _sharedCoordinatorTicks;
	private static long _captureSpinTicks, _roundSpinTicks;
	private static PhaseTiming _timing;
	private static bool _elastic, _canPark;
	private static long _round;
	private const long Closed = 1L << 31;

	// Some worker threads can still be waking up when a short batch is
	// already finished. Publish generation, admission gate and participant
	// count as a single word. A stale wake must not even read _job or _next.
	private static bool JoinRound(int generation)
	{
		while (true)
		{
			long state = Volatile.Read(ref _round);
			if ((int)(state >> 32) != generation || (state & Closed) != 0) return false;
			if (Interlocked.CompareExchange(ref _round, state + 1, state) == state) return true;
		}
	}

	// The first worker to exhaust the job counter seals admission. Every
	// registered worker still has to leave, even on an exception. Only the
	// last one signals completion, after publishing all results and counters.
	private static bool LeaveRound()
	{
		while (true)
		{
			long state = Volatile.Read(ref _round);
			long next = (state | Closed) - 1;
			if (Interlocked.CompareExchange(ref _round, next, state) == state)
				return (next & (Closed - 1)) == 0;
		}
	}

	// Read once on the coordinator, before publishing the first worker.
	// Never introduce environment reads on a worker or a path used by a seat.
	private static int SpinOption(string name, int fallback)
	{
		string setting = Environment.GetEnvironmentVariable(name);
		if (string.IsNullOrEmpty(setting)) return fallback;
		if (setting == "50") return 50;
		if (setting == "200") return 200;
		if (setting == "500") return 500;
		if (setting == "1000") return 1000;
		if (setting == "2000") return 2000;
		if (setting == "5000") return 5000;
		throw new InvalidOperationException("Invalid worker timing option " + name);
	}

	private static void ConfigureWorkers(int n)
	{
		int worker = SpinOption("TABMP_PROBE_SPIN_US", 500);
		int coordinator = SpinOption("TABMP_PROBE_COORD_US", 0);
		int near = SpinOption("TABMP_PROBE_NEAR_COORD_US", coordinator);
		int shared = SpinOption("TABMP_PROBE_SHARED_COORD_US", coordinator);
		int capture = SpinOption("TABMP_PROBE_CAPTURE_SPIN_US", worker);
		string elastic = Environment.GetEnvironmentVariable("TABMP_PROBE_ELASTIC");
		if (!string.IsNullOrEmpty(elastic) && elastic != "1" && elastic != "0")
			throw new InvalidOperationException("Invalid TABMP_PROBE_ELASTIC");
		_elastic = elastic == "1";
		_assistClassify = (n == 3 || n == 4) && Environment.GetEnvironmentVariable("TABMP_PROBE_CLASSIFY") == "1";
		_assistChecksum = n == 3 && Environment.GetEnvironmentVariable("TABMP_PROBE_CHECK_ASSIST") == "1";
		_assistCapture = n == 3 && Environment.GetEnvironmentVariable("TABMP_PROBE_CAPTURE_ASSIST") == "1";
		if (_assistChecksum || _assistCapture)
			Log.Info($"BARRIER assist checksum={(_assistChecksum ? 1 : 0)} capture={(_assistCapture ? 1 : 0)}");
		BalanceTiles = n == 3 && Environment.GetEnvironmentVariable("TABMP_PROBE_TILE_BALANCE") == "1";
		string measure = Environment.GetEnvironmentVariable("TABMP_PROBE_BARRIER");
		if (!string.IsNullOrEmpty(measure) && measure != "1" && measure != "0")
			throw new InvalidOperationException("Invalid TABMP_PROBE_BARRIER");
		_spinTicks = Stopwatch.Frequency * worker / 1000000;
		_coordinatorTicks = Stopwatch.Frequency * coordinator / 1000000;
		_nearCoordinatorTicks = Stopwatch.Frequency * near / 1000000;
		_sharedCoordinatorTicks = Stopwatch.Frequency * shared / 1000000;
		_captureSpinTicks = Stopwatch.Frequency * capture / 1000000;
		if (measure == "1") _timing = new PhaseTiming(n);
		if (_timing != null || coordinator != 0 || worker != 500 || near != 0 || shared != 0 || capture != worker)
			Log.Info($"BARRIER config workers={n} workerUs={worker} coordUs={coordinator} " +
				$"coordLoops={(coordinator == 0 ? 32 : 0)} measure={(_timing != null ? 1 : 0)} elastic={(_elastic ? 1 : 0)} " +
				$"nearCoordUs={near} nearCoordLoops={(near == 0 ? 32 : 0)} " +
				$"sharedCoordUs={shared} captureSpinUs={capture}");
	}

	private sealed class PhaseTiming
	{
		// One cache line per worker. No timing atomics, per-job clocks, or
		// changes to the order in which workers claim jobs and publish results.
		[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 128)]
		internal struct Stamp { internal long Begin, End; internal int Generation; }
		internal readonly Stamp[] Marks;

		private struct Totals
		{
			internal int Calls, Jobs, Parked, Waits, NearCalls;
			internal long First, Last, Work, Tail, Wall, MaxWall, MaxLast, MaxTail, Budget;
		}

		private static readonly string[] Names = { "local", "sort", "shared", "sprite", "pose", "checksum", "other" };
		private readonly Totals[] totals = new Totals[Names.Length];
		private readonly Action<DXEntity>[] updates = new Action<DXEntity>[3];
		private int barriers, window;

		internal PhaseTiming(int n) { Marks = new Stamp[n]; }

		internal int Part(string caller, Action<DXEntity> update)
		{
			switch (caller)
			{
				case "LocalPassParallel": return 0;
				case "BuildTiles": return 1;
				case "RunColour":
					for (int i = 0; i < updates.Length; i++)
						if (ReferenceEquals(update, updates[i])) return i + 2;
					string method = update.Method.Name;
					int index = method == "One" ? 1 : method == "InterpolateOne" ? 2 : 0;
					updates[index] = update;
					return index + 2;
				case "FillParallel": return 5;
				default: return 6;
			}
		}

		// Completion fences all participating workers' timestamps.
		internal void Record(int part, int count, int parked, bool waited, long sent, long done, bool near, long budget, long assistStart, long assistEnd)
		{
			long first = assistStart == 0 ? done : assistStart, last = sent, end = Math.Max(sent, assistEnd);
			for (int i = 0; i < Marks.Length; i++)
			{
				if (Marks[i].Generation != _gen) continue;
				first = Math.Min(first, Marks[i].Begin);
				last = Math.Max(last, Marks[i].Begin);
				end = Math.Max(end, Marks[i].End);
			}
			ref Totals t = ref totals[part];
			t.Calls++;
			t.Jobs += count;
			t.Parked += parked;
			if (waited) t.Waits++;
			if (near) t.NearCalls++;
			t.Budget += budget;
			t.First += first - sent;
			t.Last += last - sent;
			t.Work += end - first;
			t.Tail += done - end;
			t.Wall += done - sent;
			t.MaxWall = Math.Max(t.MaxWall, done - sent);
			t.MaxLast = Math.Max(t.MaxLast, last - sent);
			t.MaxTail = Math.Max(t.MaxTail, done - end);
			if (++barriers < 4096 && totals[5].Calls < 100) return;
			window++;
			double us = 1000000.0 / Stopwatch.Frequency;
			for (int i = 0; i < totals.Length; i++)
			{
				ref Totals p = ref totals[i];
				if (p.Calls == 0) continue;
				double avg = us / p.Calls;
				Log.Info(string.Format(System.Globalization.CultureInfo.InvariantCulture,
					"BARRIER window={0} part={1} calls={2} jobs={3} parked={4} waits={5} " +
					"firstUs={6:F2} lastUs={7:F2} workUs={8:F2} tailUs={9:F2} wallUs={10:F2} " +
					"maxLastUs={11:F2} maxTailUs={12:F2} maxWallUs={13:F2} totalMs={14:F3} " +
					"nearCalls={15} coordBudgetUs={16:F2}",
					window, Names[i], p.Calls, p.Jobs, p.Parked, p.Waits, p.First * avg, p.Last * avg,
					p.Work * avg, p.Tail * avg, p.Wall * avg, p.MaxLast * us, p.MaxTail * us, p.MaxWall * us,
					p.Wall * us / 1000.0, p.NearCalls, p.Budget * avg));
			}
			Array.Clear(totals, 0, totals.Length);
			barriers = 0;
		}
	}'''
