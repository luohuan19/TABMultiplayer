"""Optionally warm a future GOG physics callback without dispatching it."""


DISTANCE = 6


def apply(lab):
    path = lab / 'TABMP.Sim/PhysicsStep.cs'
    code = path.read_text(encoding='utf-8')
    marker = 'private static Action<DXEntity> _startUpdate;'
    loop = '''			for (int i = 0; i < bodies.Count; i++)
			{
				DXEntity e = bodies[i].GameEntity;
				if (e != null)
				{
					_startUpdate(e);
				}
			}'''
    prefix = '''			_executeAll.Invoke(_postMethods.GetValue(null), null);
			List<DXPhysicBody> bodies = DXPhysicWorld.Bodies;
'''
    if code.count(marker) != 1 or code.count(prefix + loop) != 1 or 'BodyReadAhead' in code:
        raise ValueError('Unexpected physics preparation loop')
    # Both paths keep the live list, including the original read of the
    # current entity after the optional hint. Never retain a future callback.
    cold = '\n'.join('\t' + line for line in loop.splitlines())
    hot = loop.replace('				DXEntity e =', f'''				if (i + {DISTANCE} < bodies.Count)
				{{
					var future = bodies[i + {DISTANCE}]?.GameEntity;
					if (future != null) GC.KeepAlive(field(future)?.Target);
				}}
				DXEntity e =''')
    code = code.replace(marker, marker + BIND.replace('@distance', str(DISTANCE)))
    path.write_text(code.replace(prefix + loop, prefix + '''			var field = BodyReadAhead();
			if (field == null)
			{
''' + cold + '''
				return;
			}
''' + hot), encoding='utf-8')


BIND = '''
	private static readonly bool _readAheadRequested =
		Environment.GetEnvironmentVariable("TABMP_PROBE_BODY_READAHEAD") == "1";
	private static bool _readAheadChecked;
	private static HarmonyLib.AccessTools.FieldRef<DXEntity, Action> _readAheadField;

	// Called under DXPhysicWorld.Sync. Only the verified GOG body has the
	// side-effect-free GameEntity getter used for speculative reads.
	private static HarmonyLib.AccessTools.FieldRef<DXEntity, Action> BodyReadAhead()
	{
		if (!_readAheadRequested || !ReplayClock.Optimize || ModInfo.Build?.Id != "gog" ||
			ModInfo.Build.Md5 != ModInfo.ExpectedExeMd5) return null;
		if (_readAheadChecked) return _readAheadField;
		_readAheadChecked = true;
		try
		{
			var info = typeof(DXEntity).GetField("EventOnStartUpdatePhysics",
				BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
			if (info?.FieldType != typeof(Action)) return null;
			_readAheadField = HarmonyLib.AccessTools.FieldRefAccess<DXEntity, Action>("EventOnStartUpdatePhysics");
		}
		catch (Exception) { return null; }
		if (_readAheadField != null) Log.Info("BODY READAHEAD distance=@distance");
		return _readAheadField;
	}
'''
