"""Optional GOG server specialization of the ordered shared-unit tile loop."""

from prepare_reseed import _body, _replace


def apply(lab):
    # Apply after the handler, tile and worker passes. Derive the optimized
    # path from their final code and keep all three ordinary paths intact.
    engine = lab / 'TABMP.Game/Engine.cs'
    driver = lab / 'TABMP.Sim/Driver.cs'
    tiles = lab / 'TABMP.Sim/TilePhase.cs'
    e, d, t = (p.read_text(encoding='utf-8') for p in (engine, driver, tiles))
    for check in ('AccessTools.FieldRefAccess<DXEntity, Action>("EventOnUpdate")',
                  'AccessTools.FieldRefAccess<DXEntity, float>("_H")',
                  'AccessTools.PropertyGetter(typeof(DXEntity), "FreeingToPool")',
                  'DispatchUpdate(e, _eventOnUpdateEnt(e), true);'):
        if e.count(check) != 1:
            raise ValueError('Unexpected shared entity access: ' + check)
    dispatch = 'private static void DispatchUpdate(DXEntity e, Action action, bool isZX)'
    body = _body(e, dispatch)
    end = '\n\t\te.LastH = _h(e);'
    if not body.endswith(end) or body.count('SpriteProgressZX(e);') != 1 or 'return' in body:
        raise ValueError('Unexpected shared event dispatch')
    # Only replace the two field access delegates. Keep the original event
    # snapshot, sprite progress, ID reads, reseeds and every callback in order.
    e = _replace(e, dispatch, _BIND + '\n\n\t' + dispatch.replace('DispatchUpdate', 'SharedEvents')
                 + '\n\t{\n' + body[:-len(end)] + '\n\t}\n\n\t' + dispatch)
    tick = 'public static void FastTick(long n, int entities)\n\t{'
    e = _replace(e, tick, tick + '''
		if (!_sharedLoopChecked && ReplayClock.Optimize) PrepareSharedLoop();''')

    start = 'private static readonly Action<DXEntity> _tileUpdate = delegate(DXEntity e)'
    if d.count(start) != 1:
        raise ValueError('Unexpected tile update delegate')
    original = d[d.index(start):]
    original = original[:original.index('\n\t};') + len('\n\t};')]
    enter = 'int saved = (Ownership.On ? Ownership.EnterEntity(e) : 0);'
    middle = '''try
		{
			Engine.UpdateSharedTile(e);
		}
		catch (Exception e2)
		'''
    extra = original.split('\n\t{', 1)[1].split(enter, 1)[0]
    if (original.count(enter + '\n\t\t' + middle) != 1 or
            any(line.strip() and not line.strip().startswith('//') for line in extra.splitlines())):
        raise ValueError('Unexpected tile ownership or exception boundary')
    catch, leave = original.split(middle)[1].split('\n\t\tfinally\n\t\t')
    d = _replace(d, original, original + '''

	internal static bool IsSharedAction(Action<DXEntity> action) => ReferenceEquals(action, _tileUpdate);

	internal static int EnterSharedOwner(DXEntity e) => ''' + enter.split(' = ')[1] + '''

	internal static void SharedError(DXEntity e, Exception e2)
	''' + catch.replace('\n\t', '\n') + '''

	internal static void LeaveSharedOwner(int saved)
	''' + leave.split('\n\t};')[0].replace('\n\t', '\n'))

    old = '''			for (int i = t.Start; i < t.Start + t.Count; i++)
			{
				DXEntity dXEntity = _ents[i];
				if (!dXEntity.Disposed && !Engine.FreeingToPool(dXEntity))
				{
					_update(dXEntity);
				}
			}'''
    t = _replace(t, old, '''			var dispatch = Engine.SharedLoop;
			if (dispatch != null && ReplayClock.Optimize && Driver.IsSharedAction(_update))
				dispatch(t);
			else
			{
''' + '\n'.join('\t' + line for line in old.splitlines()) + '''
			}''')
    field = 'private static DXEntity[] _ents;'
    t = _replace(t, field, field + '\n\n\tinternal static DXEntity SharedEntityAt(int i) => _ents[i];')
    for path, source in ((engine, e), (driver, d), (tiles, t)):
        path.write_text(source, encoding='utf-8')


_BIND = '''private static bool _sharedLoopChecked;
	internal static Action<TilePhase.Tile> SharedLoop { get; private set; }

	private static void PrepareSharedLoop()
	{
		_sharedLoopChecked = true;
		if (Environment.GetEnvironmentVariable("TABMP_PROBE_SHARED_LOOP") != "1" ||
			ModInfo.Build?.Id != "gog" || ModInfo.Build.Md5 != ModInfo.ExpectedExeMd5) return;
		try
		{
			SharedLoop = BindSharedLoop();
		}
		catch (Exception)
		{
			SharedLoop = null;
		}
		Log.Info("SHARED LOOP enabled=" + (SharedLoop != null));
	}

	// One compiled call per tile. Resolve each live entity at its original
	// index and check its current lifecycle, even after earlier callbacks.
	private static Action<TilePhase.Tile> BindSharedLoop()
	{
		const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic |
			BindingFlags.Public | BindingFlags.DeclaredOnly;
		var type = typeof(DXEntity);
		var onUpdate = type.GetField("EventOnUpdate", fields);
		var height = type.GetField("_H", fields);
		var last = type.GetProperty("LastH", fields)?.GetSetMethod(true);
		var freeing = AccessTools.PropertyGetter(type, "FreeingToPool");
		if (onUpdate?.FieldType != typeof(Action) || height?.FieldType != typeof(float) ||
			onUpdate.GetRequiredCustomModifiers().Length != 0 || height.GetRequiredCustomModifiers().Length != 0 ||
			last == null || last.IsVirtual || last.ReturnType != typeof(void) ||
			last.GetParameters().Length != 1 || last.GetParameters()[0].ParameterType != typeof(float) ||
			freeing == null || freeing.IsStatic || freeing.IsGenericMethod || freeing.ReturnType != typeof(bool) ||
			freeing.GetParameters().Length != 0) return null;

		Expression<Func<DXEntity, bool>> alive = entity => !entity.Disposed;
		Expression<Func<bool>> fast = () => Fast && ReplayClock.Optimize;
		var e = alive.Parameters[0];
		var t = Expression.Parameter(typeof(TilePhase.Tile), "tile");
		var i = Expression.Variable(typeof(int), "i");
		var saved = Expression.Variable(typeof(int), "owner");
		var error = Expression.Parameter(typeof(Exception), "error");
		var start = Expression.Field(t, nameof(TilePhase.Tile.Start));
		var count = Expression.Field(t, nameof(TilePhase.Tile.Count));
		var done = Expression.Label();

		// EventOnUpdate is captured before sprite progress. Read _H only
		// after the last callback and always use the actual LastH setter.
		var update = Expression.IfThenElse(fast.Body,
			Expression.Block(
				Expression.Call(typeof(Engine), nameof(SharedEvents), null,
					e, Expression.Field(e, onUpdate), Expression.Constant(true)),
				Expression.Call(e, last, Expression.Field(e, height))),
			Expression.Call(typeof(Engine), nameof(UpdateSharedTile), null, e));
		var owned = Expression.Block(
			Expression.Assign(saved, Expression.Call(typeof(Driver), nameof(Driver.EnterSharedOwner), null, e)),
			Expression.TryCatchFinally(update,
				Expression.Call(typeof(Driver), nameof(Driver.LeaveSharedOwner), null, saved),
				Expression.Catch(error, Expression.Call(typeof(Driver), nameof(Driver.SharedError), null, e, error))));
		var step = Expression.Block(
			Expression.Assign(e, Expression.Call(typeof(TilePhase), nameof(TilePhase.SharedEntityAt), null, i)),
			Expression.IfThen(Expression.AndAlso(alive.Body, Expression.Not(Expression.Call(e, freeing))), owned),
			Expression.PostIncrementAssign(i), Expression.Empty());
		var loop = Expression.Block(new[] { i, e, saved },
			Expression.Assign(i, start),
			Expression.Loop(Expression.IfThenElse(Expression.LessThan(i, Expression.Add(start, count)),
				step, Expression.Break(done)), done));
		var run = Expression.Lambda<Action<TilePhase.Tile>>(loop, t).Compile();
		RuntimeHelpers.PrepareDelegate(run);
		return run;
	}'''
