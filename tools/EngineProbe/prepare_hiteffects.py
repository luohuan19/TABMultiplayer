"""Observe the existing hit-effects finalizer in the private cloud build."""


def apply(lab):
    path = lab / 'TABMP.Sim' / 'HitEffects.cs'
    source = path.read_text(encoding='utf-8')
    if 'NativeEffects.' in source:
        raise ValueError('Duplicate native hit-effects hook')

    def replace(old, new):
        nonlocal source
        if source.count(old) != 1:
            raise ValueError(f'Unexpected native hit-effects hook in {path.name}: {old}')
        source = source.replace(old, new)

    # Prefix already restricts this observer to actual simulation hits.
    # A missing camera is equivalent to no visible targets on the authority,
    # but never replace the engine's real visibility grid with this sentinel.
    field = 'private static bool[,] _empty;'
    replace(field, field + '''

	private static readonly bool[,] NativeNoCamera = new bool[0, 0];

	private static bool NativeHits => ReplayClock.Native && !ReplayClock.NativeSeat &&
		global::TABMP.MP.NativeEffects.CapturingHits;''')
    grid = 'bool[,] visibleCells = DXWorldGrid.VisibleCells;'
    replace(grid, grid + '''
		if (visibleCells == null && NativeHits) __state = NativeNoCamera;''')
    replace('if (DXWorldGrid.VisibleCells == _empty)',
            'if (__state != NativeNoCamera && DXWorldGrid.VisibleCells == _empty)')
    replace('if (!DXWorldGrid.ExistCell(cell) || !__state[cell.X, cell.Y])',
            '''if (!DXWorldGrid.ExistCell(cell)) return null;
			bool native = NativeHits;
			bool visible = (!native || ((uint)cell.X < (uint)__state.GetLength(0) &&
				(uint)cell.Y < (uint)__state.GetLength(1))) && __state[cell.X, cell.Y];
			if (!visible && !native)''')

    # Both paths reach this point through the mod's existing damage,
    # target, weapon and size logic. Do not consume RNG for a hidden shot.
    sample = 'DXRandom global = DXRandom.Global;'
    height = 'Convert.ToSingle(_heightDiv2.GetValue(_entParams.Invoke(dXEntity2, null)))'
    if source.count(height) != 1:
        raise ValueError('Unexpected hit effect height lookup')
    replace(sample, '''if (!visible)
			{
				float halfHeight = 0f;
				try { halfHeight = ''' + height + '''; }
				catch { }
				global::TABMP.MP.NativeEffects.HiddenHit(cell, dXEntity2.Area, sizeF, halfHeight);
				return null;
			}
			''' + sample)

    # Keep the original visible spawn and tag its existing Class47 hook.
    # This local scope is restored on every exit, including a renderer error.
    spawn = '_spawn.Invoke(null, new object[6]'
    replace(spawn, '''using var hitScope = native ? new global::TABMP.MP.NativeEffects.HitScope(cell) : default;
			''' + spawn)
    path.write_text(source, encoding='utf-8')
