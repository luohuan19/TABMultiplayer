"""Bind the existing worker random streams once for each sprite pull tile."""

from prepare_reseed import _body, _replace


def apply(lab):
    sim = lab / 'TABMP.Sim'
    paths = [sim / (name + '.cs') for name in ('SpritePull', 'SimContext', 'TilePhase')]
    sprites, context, tiles = (p.read_text(encoding='utf-8') for p in paths)
    one = 'private static void One(DXEntity e)'
    body = _body(sprites, one)
    # Derive the compiled path from One. Preserve the per-entity lifetime
    # checks, the live pullability lookup and both exception boundaries.
    start = '\n\t\ttry\n\t\t{'
    slow = '\n\t\t\tobject obj4 = _getSprite.Invoke(e, null);'
    failure = '\n\t\t}\n\t\tcatch (Exception e2)'
    if (any(body.count(marker) != 1 for marker in (start, slow, failure)) or
            'BindUnitThread(UnitLoop loop)' not in context or 'RunFast' in sprites):
        raise ValueError('Unexpected sprite update layout')
    fast = body[body.index(start):body.index(slow)]
    if (not fast.endswith('\n\t\t\t}') or fast.count('_fastPull(obj2);') != 1 or
            fast.count('_pullable.TryGetValue(') != 1 or 'e.Disposed || e.Body == null' not in fast):
        raise ValueError('Unexpected compiled sprite pull')
    # Engine.Fast is checked on entry, before any user callback. Keep its
    # second check in One for the fallback and first-use binding path.
    prefix, marker, block = fast.partition('\n\t\t\tif (Engine.Fast)\n\t\t\t{')
    if not marker:
        raise ValueError('Missing sprite pull fast path')
    fast = prefix + '\n' + '\n'.join(line[1:] for line in block.splitlines()[1:-1])
    fast = _replace(fast, 'SimContext.Reseed(e.ID, 364926uL);',
                    'SimContext.SeedUpdate(e.ID, 364926uL, ref installed, ref context, ref stream);')
    fast += body[body.index(failure):]
    sprites = _replace(sprites, one + '\n\t{\n' + body + '\n\t}',
                       one + '\n\t{\n' + body + '\n\t}\n' + BATCH + fast + '\n\t}')
    context = _replace(context, 'private static void SeedUpdate(', 'internal static void SeedUpdate(')
    tiles = _replace(tiles, 'dispatch(t);', '''dispatch(t);
			else if (dispatch != null && ReplayClock.Optimize &&
				ReferenceEquals(_update, SpritePull.OneAction) && SpritePull.UseFast)
				SpritePull.RunFast(t);''')
    for p, code in zip(paths, (sprites, context, tiles)):
        p.write_text(code, encoding='utf-8')


BATCH = '''
	internal static readonly bool UseFast =
		Environment.GetEnvironmentVariable("TABMP_PROBE_SPRITE_LOOP") == "1";
	internal static readonly Action<TilePhase.Tile> RunFast = SimContext.BindUnitThread(Batch);
	private static int _reported;

	private static void Batch(TilePhase.Tile t, ref bool installed, ref ulong context, ref ulong stream)
	{
		if (_reported == 0 && System.Threading.Interlocked.Exchange(ref _reported, 1) == 0)
			Log.Info("SPRITE LOOP enabled");
		for (int i = t.Start; i < t.Start + t.Count; i++)
		{
			var e = TilePhase.SharedEntityAt(i);
			if (e.Disposed || Engine.FreeingToPool(e)) continue;
			if (_broken || !Engine.Fast || _fastGet == null || _fastPull == null)
				One(e);
			else
				Single(e, ref installed, ref context, ref stream);
		}
	}

	private static void Single(DXEntity e, ref bool installed, ref ulong context, ref ulong stream)
	{'''
