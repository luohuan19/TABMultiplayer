"""Read unchanged GOG scenery through one delegate in the short classifier."""


def _replace(source, old, new):
    if source.count(old) != 1:
        raise ValueError('Unexpected plain scenery hook: ' + old)
    return source.replace(old, new)


def apply(lab):
    engine = lab / 'TABMP.Game/Engine.cs'
    driver = lab / 'TABMP.Sim/Driver.cs'
    e = engine.read_text(encoding='utf-8')
    d = driver.read_text(encoding='utf-8')
    for check in ('AccessTools.FieldRefAccess<DXEntity, Action>("EventOnUpdate")',
                  'AccessTools.FieldRefAccess<DXEntity, float>("_H")',
                  '''if (_eventOnUpdateEnt(e) != null) return false;
		float current = _h(e), recorded = e.LastH;
		return *(uint*)&current == *(uint*)&recorded;'''):
        if e.count(check) != 1:
            raise ValueError('Unexpected plain scenery accessor')

    e = _replace(e, 'using System.Reflection;', 'using System.Reflection;\nusing System.Reflection.Emit;')
    tick = 'public static void FastTick(long n, int entities)\n\t{'
    e = _replace(e, tick, tick + '''
		if (!_plainReadChecked && ReplayClock.Optimize)
			PreparePlainRead();''')
    accessor = '''[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static unsafe bool SamePlainHeight(DXEntity e)'''
    e = _replace(e, accessor, _READER + '\n\n\t' + accessor)
    # Cache the reference once per worker chunk, after the GOG guard. Keep
    # the existing direct method call as the fallback (including its inlining).
    guard = 'bool readPlain = known != null && Checksum.ShortCheck.ReadPlain;'
    d = _replace(d, guard, guard + '''
		var plainRead = readPlain ? Engine.PlainRead : null;''')
    d = _replace(d, 'Engine.SamePlainHeight(dXEntity))',
                 '(plainRead != null ? plainRead(dXEntity) : Engine.SamePlainHeight(dXEntity)))')
    engine.write_text(e, encoding='utf-8')
    driver.write_text(d, encoding='utf-8')


_READER = '''private static bool _plainReadChecked;
	internal static Func<DXEntity, bool> PlainRead { get; private set; }

	private static void PreparePlainRead()
	{
		_plainReadChecked = true;
		if (Environment.GetEnvironmentVariable("TABMP_PROBE_PLAIN_READ") != "1" ||
			ModInfo.Build?.Id != "gog" || ModInfo.Build.Md5 != ModInfo.ExpectedExeMd5) return;
		try
		{
			PlainRead = BindPlainRead();
		}
		catch (Exception)
		{
			PlainRead = null;
		}
		Log.Info("PLAIN READ enabled=" + (PlainRead != null));
	}

	private static Func<DXEntity, bool> BindPlainRead()
	{
		const BindingFlags fields = BindingFlags.Instance | BindingFlags.Public |
			BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
		var type = typeof(DXEntity);
		var onUpdate = type.GetField("EventOnUpdate", fields);
		var height = type.GetField("_H", fields);
		var last = type.GetProperty("LastH", fields)?.GetGetMethod(true);
		if (onUpdate?.FieldType != typeof(Action) || height?.FieldType != typeof(float) ||
			onUpdate.GetRequiredCustomModifiers().Length != 0 || height.GetRequiredCustomModifiers().Length != 0 ||
			last == null || last.IsVirtual || last.IsGenericMethod || last.IsAbstract ||
			last.ReturnType != typeof(float) || last.GetParameters().Length != 0) return null;

		var method = new DynamicMethod("ReadPlainHeight", typeof(bool), new[] { type }, type, true);
		var il = method.GetILGenerator();
		var current = il.DeclareLocal(typeof(float));
		var recorded = il.DeclareLocal(typeof(float));
		var compare = il.DefineLabel();
		il.Emit(OpCodes.Ldarg_0);
		il.Emit(OpCodes.Ldfld, onUpdate);
		il.Emit(OpCodes.Brfalse_S, compare);
		il.Emit(OpCodes.Ldc_I4_0);
		il.Emit(OpCodes.Ret);
		il.MarkLabel(compare);
		il.Emit(OpCodes.Ldarg_0);
		il.Emit(OpCodes.Ldfld, height);
		il.Emit(OpCodes.Stloc, current);
		// Use the original getter once, in the same order. In particular do
		// not access its backing field or retry after a getter exception.
		il.Emit(OpCodes.Ldarg_0);
		il.Emit(OpCodes.Callvirt, last);
		il.Emit(OpCodes.Stloc, recorded);
		il.Emit(OpCodes.Ldloca_S, current);
		il.Emit(OpCodes.Ldind_U4);
		il.Emit(OpCodes.Ldloca_S, recorded);
		il.Emit(OpCodes.Ldind_U4);
		il.Emit(OpCodes.Ceq);
		il.Emit(OpCodes.Ret);
		var read = (Func<DXEntity, bool>)method.CreateDelegate(typeof(Func<DXEntity, bool>));
		RuntimeHelpers.PrepareDelegate(read);
		return read;
	}'''
