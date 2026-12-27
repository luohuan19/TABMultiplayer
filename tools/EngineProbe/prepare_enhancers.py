"""Compile the existing coverage getters once, never memoize game state."""


def apply(path):
    text = path.read_text(encoding='utf-8')
    for old, new in (
        ('using System.Reflection;', 'using System.Reflection;\nusing System.Linq.Expressions;'),
        ('public static long FreshLists;', 'public static long FreshLists;\n' + FAST),
        ('_cellArea = typeof(DXEntity).GetProperty("CellArea");',
         '_cellArea = typeof(DXEntity).GetProperty("CellArea");\n\t\t_fastCoverage = BuildCoverage(type);'),
        ('object obj = Hud.LevelState();', '''object obj = Hud.LevelState();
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
