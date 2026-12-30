"""Optional server scan for the prepared GOG building coverage getter."""


def apply(lab):
    path = lab / 'TABMP.Sim/Enhancers.cs'
    source = path.read_text(encoding='utf-8')
    bind = 'var bind = typeof(Enhancers).GetMethod(nameof(TypedCoverage), BindingFlags.NonPublic | BindingFlags.Static);'
    anchor = '// Keep list order, version checks, and a fresh result for every call.'
    for check in (bind, anchor, 'if (_typedCoverage != null && ReplayClock.Optimize)', 'var margin = BindMargin<T>();'):
        if source.count(check) != 1:
            raise ValueError('Unexpected prepared coverage scan: ' + check)
    # Patches are installed before ReplayClock determines the room role.
    # The existing Optimize guard dispatches this binding on authority only.
    source = source.replace(bind, '''bool scan = Environment.GetEnvironmentVariable("TABMP_PROBE_COVERAGE_SCAN") == "1" &&
				Environment.GetEnvironmentVariable("TABMP_PROBE_GEOMETRY") == "1" &&
				ModInfo.Build?.Id == "gog" && ModInfo.Build.Md5 == ModInfo.ExpectedExeMd5 &&
				typeof(DXEntity).IsAssignableFrom(building);
			var bind = typeof(Enhancers).GetMethod(scan ? nameof(ScanCoverage) : nameof(TypedCoverage),
				BindingFlags.NonPublic | BindingFlags.Static);''')
    source = source.replace(anchor, SCAN + '\n\n\t' + anchor)
    path.write_text(source, encoding='utf-8')


SCAN = '''private struct Bounds
	{
		internal ulong Position, Size;
		internal int Margin, Left, Right, Top, Bottom;
		internal bool Valid;
	}
	[ThreadStatic] private static Bounds[] _bounds;

	// In the checked GOG build the seven resource getters consume all
	// eight results synchronously via SumFast. Keep different queries
	// independent until the entire colony recomputation has returned.
	// HUD getters and ordinary calls still receive fresh, owned lists.
	private const int MaxStatsLists = 4096;
	[ThreadStatic] private static IList[] _statsLists;
	[ThreadStatic] private static int _statsUsed;
	[ThreadStatic] private static bool _inStats;
	private static readonly bool PoolStats =
		Environment.GetEnvironmentVariable("TABMP_PROBE_STATS_LISTS") == "1";

	internal static void RecomputeStats(MethodInfo compute, object state)
	{
		if (!PoolStats || !ReplayClock.Optimize || _inStats)
		{
			compute.Invoke(state, null);
			return;
		}

		_inStats = true;
		try { compute.Invoke(state, null); }
		finally
		{
			_inStats = false;
			while (_statsUsed > 0)
			{
				int i = --_statsUsed;
				var list = _statsLists[i];
				if (list.Count > 64) _statsLists[i] = null;
				else list.Clear();
			}
		}
	}

	private static List<T> StatsList<T>()
	{
		if (!_inStats || _statsUsed >= MaxStatsLists) return new List<T>();
		var slots = _statsLists ??= new IList[MaxStatsLists];
		int i = _statsUsed;
		if (!(slots[i] is List<T> result)) slots[i] = result = new List<T>();
		_statsUsed = i + 1;
		return result;
	}

	// The checked GOG getters read pairs of floats. Compare raw bits to avoid
	// any tolerance or rounding. Never reuse non-finite geometry.
	private static unsafe ulong Pair(PointF p) => *(ulong*)&p;
	private static unsafe ulong Pair(SizeF s) => *(ulong*)&s;

	// Keep the engine type out of generic constraints. The launcher inspects
	// Enhancers+Geometry in reflection-only mode before DXVision is loaded.
	// The binder above already checked the actual building type.
	private static unsafe Func<object, IList> ScanCoverage<TState, T>() where TState : class where T : class
	{
		if (sizeof(PointF) != 8 || sizeof(SizeF) != 8) return TypedCoverage<TState, T>();
		var margin = BindMargin<T>();
		if (margin == null) return TypedCoverage<TState, T>();
		var level = (Func<TState>)Hud.LevelStateCurrent.CreateDelegate(typeof(Func<TState>));
		var current = (Func<TState, List<T>>)_enhancers.CreateDelegate(typeof(Func<TState, List<T>>));
		var cell = (Func<DXEntity, Rectangle>)_cellArea.GetGetMethod(true)
			.CreateDelegate(typeof(Func<DXEntity, Rectangle>));
		var area = (Func<T, Rectangle>)_enhArea.GetGetMethod(true).CreateDelegate(typeof(Func<T, Rectangle>));
		Log.Info("COVERAGE scan bound");
		return target =>
		{
			var state = level();
			var result = StatsList<T>();
			if (state == null || !(current(state) is List<T> items)) return result;
			Rectangle rect = cell((DXEntity)target);
			int left = rect.Left, right = rect.Right, top = rect.Top, bottom = rect.Bottom;
			var cache = _bounds ??= new Bounds[128];
			int slot = 0;
			foreach (T item in items)
			{
				if (ReferenceEquals(item, null)) continue;
				if (slot < cache.Length)
				{
					ref Bounds b = ref cache[slot++];
					var entity = (DXEntity)(object)item;
					ulong p = Pair(entity.Position), s = Pair(entity.Size);
					int d = margin(item);
					if (!b.Valid || b.Position != p || b.Size != s || b.Margin != d)
					{
						Rectangle box = area(item);
						b = new Bounds { Position = p, Size = s, Margin = d,
							Left = box.Left, Right = box.Right, Top = box.Top, Bottom = box.Bottom,
							Valid = Finite(p) && Finite(s) };
					}
					// Same inclusive edges as Rectangle.Contains(Rectangle),
					// including the framework's unchecked Right and Bottom.
					if (left < b.Left || right > b.Right || top < b.Top || bottom > b.Bottom) continue;
				}
				else if (!area(item).Contains(rect)) continue;
				int i = 0;
				while (i < result.Count && result[i].GetType() != item.GetType()) i++;
				if (i == result.Count) result.Add(item);
			}
			return result;
		};
	}

	private static bool Finite(ulong pair) =>
		(pair & 0x7f800000UL) != 0x7f800000UL && ((pair >> 32) & 0x7f800000UL) != 0x7f800000UL;'''
