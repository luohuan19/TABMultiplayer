"""Compile the existing coverage getters once, never memoize game state."""


def apply(path):
    text = path.read_text(encoding='utf-8')
    for old, new in (
        ('using System.Reflection;', 'using System.Reflection;\nusing System.Linq.Expressions;'),
        ('public static long FreshLists;', 'public static long FreshLists;\n' + FAST),
        ('_cellArea = typeof(DXEntity).GetProperty("CellArea");',
         '_cellArea = typeof(DXEntity).GetProperty("CellArea");\n\t\t_fastCoverage = BuildCoverage(type);'
         '\n\t\t_typedCoverage = BindCoverage(type);'
         '\n\t\tif (Environment.GetEnvironmentVariable("TABMP_PROBE_COVERAGE") == "1")'
         '\n\t\t\tLog.Info("COVERAGE typed getters bound=" + (_typedCoverage != null));'),
        ('object obj = Hud.LevelState();', '''if (_typedCoverage != null && ReplayClock.Optimize)
			{
				__result = _typedCoverage(__instance);
				FreshLists++;
				return false;
			}
			object obj = Hud.LevelState();
			if (_fastCoverage != null && (ReplayClock.Optimize || ReplayClock.NativeSeat))
			{
				__result = _fastCoverage(obj, __instance);
				FreshLists++;
				return false;
			}'''),
    ):
        if text.count(old) != 1:
            raise ValueError('Unexpected enhancer getter: ' + old)
        text = text.replace(old, new)
    path.write_text(text, encoding='utf-8')


FAST = '''
	private static Func<object, object, IList> _fastCoverage;
	private static Func<object, IList> _typedCoverage;

	private static Func<object, IList> BindCoverage(Type building)
	{
		if (_fastCoverage == null || Environment.GetEnvironmentVariable("TABMP_PROBE_COVERAGE") != "1")
			return null;
		try
		{
			var bind = typeof(Enhancers).GetMethod(nameof(TypedCoverage), BindingFlags.NonPublic | BindingFlags.Static);
			return (Func<object, IList>)bind.MakeGenericMethod(Hud.LevelStateCurrent.ReturnType, building)
				.Invoke(null, null);
		}
		catch (Exception)
		{
			// Keep the existing getter path on a different build or runtime.
			return null;
		}
	}

	// Bind the methods once, not their results. The current level, coverage
	// list and rectangles may change even between consecutive calls. A typed
	// foreach avoids boxing List<T>.Enumerator and retains its version checks.
	private static Func<object, IList> TypedCoverage<TState, T>() where TState : class where T : class
	{
		var level = (Func<TState>)Hud.LevelStateCurrent.CreateDelegate(typeof(Func<TState>));
		var current = (Func<TState, List<T>>)_enhancers.CreateDelegate(typeof(Func<TState, List<T>>));
		var cell = (Func<DXEntity, Rectangle>)_cellArea.GetGetMethod(true)
			.CreateDelegate(typeof(Func<DXEntity, Rectangle>));
		var area = (Func<T, Rectangle>)_enhArea.GetGetMethod(true).CreateDelegate(typeof(Func<T, Rectangle>));
		return target =>
		{
			var state = level();
			var result = new List<T>();
			if (state == null || !(current(state) is List<T> items)) return result;
			Rectangle rect = cell((DXEntity)target);
			foreach (T item in items)
			{
				if (item == null || !area(item).Contains(rect)) continue;
				int i = 0;
				while (i < result.Count && result[i].GetType() != item.GetType()) i++;
				if (i == result.Count) result.Add(item);
			}
			return result;
		};
	}

	private static Func<object, T> Getter<T>(MethodInfo method)
	{
		var obj = Expression.Parameter(typeof(object));
		var call = Expression.Call(Expression.Convert(obj, method.DeclaringType), method);
		return Expression.Lambda<Func<object, T>>(Expression.Convert(call, typeof(T)), obj).Compile();
	}

	// LevelStats reads coverage repeatedly, including between ticks when
	// the building's in-simulation cache must not be touched. Preserve the
	// first matching building of each exact type in the game's list order.
	private static Func<object, object, IList> BuildCoverage(Type building)
	{
		try
		{
			var type = typeof(List<>).MakeGenericType(building);
			if (_cellArea.PropertyType != typeof(Rectangle) || _enhArea.PropertyType != typeof(Rectangle) ||
				_enhancers.ReturnType != type) return null;
			var current = Getter<IList>(_enhancers);
			var cell = Getter<Rectangle>(_cellArea.GetGetMethod(true));
			var area = Getter<Rectangle>(_enhArea.GetGetMethod(true));
			var fresh = Expression.Lambda<Func<IList>>(Expression.Convert(Expression.New(type), typeof(IList))).Compile();
			return (state, target) =>
			{
				var result = fresh();
				if (state == null || !(current(state) is IList items)) return result;
				Rectangle rect = cell(target);
				foreach (object item in items)
				{
					if (item == null || !area(item).Contains(rect)) continue;
					int i = 0;
					while (i < result.Count && result[i].GetType() != item.GetType()) i++;
					if (i == result.Count) result.Add(item);
				}
				return result;
			};
		}
		catch (Exception)
		{
			// Use the original reflection path if the layout or runtime differs.
			return null;
		}
	}
'''
