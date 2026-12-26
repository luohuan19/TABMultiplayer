"""Reuse the tile classifier's unit check in the prepared cloud engine."""


def apply(lab):
    engine = lab / 'TABMP.Game/Engine.cs'
    driver = lab / 'TABMP.Sim/Driver.cs'
    context = lab / 'TABMP.Sim/SimContext.cs'

    def edit(path, old, new):
        source = path.read_text(encoding='utf-8')
        if source.count(old) != 1:
            raise ValueError(f'Unexpected shared update hook in {path.name}')
        return source.replace(old, new)

    # Only the shared tile pass has already checked ZXEntity membership.
    # Keep the event snapshot before sprite progress and OnUpdate, even if
    # OnUpdate replaces the event. Both entry points use the same dispatch.
    fast = edit(engine, '''			PlainSkipped++;
			return;
		}
		if (tInfo.IsZX)''', '''			PlainSkipped++;
			return;
		}
		DispatchUpdate(e, action, tInfo.IsZX);
	}

	internal static void UpdateSharedTile(DXEntity e)
	{
		if (Fast && (ReplayClock.Optimize || ReplayClock.SmoothSeat))
			DispatchUpdate(e, _eventOnUpdateEnt(e), true);
		else
			EntityUpdate(e);
	}

	private static void DispatchUpdate(DXEntity e, Action action, bool isZX)
	{
		if (isZX)''')
    shared_call = '''		int saved = (Ownership.On ? Ownership.EnterEntity(e) : 0);
		try
		{
			Engine.EntityUpdate(e);'''
    tile = edit(driver, shared_call, shared_call.replace('Engine.EntityUpdate', 'Engine.UpdateSharedTile'))
    # Trace.Draw and Trace.NativeDraw only read the context while enabled.
    # Leave both random streams and the order of all reseeds intact.
    reseed = edit(context, 'Trace.Context(a, b);', 'if (Trace.Enabled) Trace.Context(a, b);')
    for path, source in ((engine, fast), (driver, tile), (context, reseed)):
        path.write_text(source, encoding='utf-8')
