"""Cut repeated selection reads and packet allocations in the cloud build."""


def apply(lab):
    patches = lab / 'TABMP/Patches.cs'
    snapshot = lab / 'TABMP.MP/HudSnapshot.cs'
    hud = lab / 'TABMP.Game/Hud.cs'
    files = {path: path.read_text(encoding='utf-8') for path in (patches, snapshot, hud)}

    def replace(path, old, new, count=1):
        if files[path].count(old) != count:
            raise ValueError(f'Unexpected input hook in {path.name}: {old}')
        files[path] = files[path].replace(old, new)

    # Both patches already take a copy of the selection to validate the click.
    # Do not keep it past that click or skip the ownership filter in Capture.
    signature = 'public static HudSnapshot Capture(object hud)'
    replace(snapshot, signature, signature + ''' => Capture(hud, Hud.SelectedEntities());

	internal static HudSnapshot Capture(object hud, System.Collections.Generic.List<DXEntity> selected)''')
    replace(snapshot, 'from e in Hud.SelectedEntities()', 'from e in selected')
    replace(patches, 'if (Hud.SelectedEntities().Count == 0)',
            'List<DXEntity> list = Hud.SelectedEntities();\n\t\t\tif (list.Count == 0)')
    replace(patches, 'HudSnapshot hudSnapshot = HudSnapshot.Capture(__instance);',
            'HudSnapshot hudSnapshot = ReplayClock.SmoothSeat ? HudSnapshot.Capture(__instance, list) '
            ': HudSnapshot.Capture(__instance);', 2)

    # A held placement can call the HUD on every render. Its duplicate key
    # already uses the target and selection, not the binary packet. For all
    # other commands keep the original, pre-feedback bytes as the comparison
    # key. Never modify that buffer when setting the instant feedback bit.
    replace(patches, 'byte[] array = hudSnapshot.Serialize();',
            'byte[] array = ReplayClock.SmoothSeat ? null : hudSnapshot.Serialize();')
    key = 'byte[] array2 = (flag ? Encoding.ASCII.GetBytes('
    replace(patches, key, 'if (!flag && array == null) array = hudSnapshot.Serialize();\n\t\t\t' + key)
    replace(patches, 'Session.Instance.QueueCommand(CmdKind.HudExecute, array);',
            'Session.Instance.QueueCommand(CmdKind.HudExecute, array ?? hudSnapshot.Serialize());')
    for action in ('HudExecute', 'HudRightClick'):
        line = f'Log.Debug("Captured {action} " + hudSnapshot);'
        replace(patches, line, 'if (Config.Current?.Verbose == true) ' + line)

    # Keep BinaryWriter's exact layout. A fresh, exactly sized MemoryStream
    # can transfer ownership of its buffer without growing it or copying it.
    # If the wire format changes, never expose trailing capacity.
    replace(snapshot, 'using MemoryStream memoryStream = new MemoryStream();',
            'using MemoryStream memoryStream = new MemoryStream(checked(69 + 8 * Selection.Length));')
    replace(snapshot, 'return memoryStream.ToArray();',
            'return memoryStream.Length == memoryStream.Capacity ? memoryStream.GetBuffer() : memoryStream.ToArray();')

    # DelayActivation has four toolbar buttons with one raw command ID
    # and no NSlot. Use the game's Delay value as the slot only in a
    # native room. Both capture and lookup use CommandId. Do not write
    # the mixed ID back into the game or change other kinds of recording.
    replace(hud, 'if (!_slotProps.TryGetValue(type, out var value))', '''PropertyInfo value;
		if (ReplayClock.Native && type == MineDelay.Command)
			value = MineDelay.Setting;
		else if (!_slotProps.TryGetValue(type, out value))''')
    end_id = 'return num;\n\t}\n\n\t/// <summary>True for commands that place'
    replace(hud, end_id, '''return num;
	}

	private static class MineDelay
	{
		internal static readonly Type Command = G.T("ZX.Commands.DelayActivation");
		internal static readonly PropertyInfo Setting = Command.GetProperty("Delay", BindingFlags.Instance | BindingFlags.Public)
			?? throw new MissingMemberException(Command.FullName, "Delay");
	}

	/// <summary>True for commands that place''')

    # Only cache metadata for the initialized HUD types. Every command still
    # creates its own selection set and resolves components on live entities.
    replace(hud, 'private static MethodInfo _commandable;', '''private static MethodInfo _commandable;

	private static MethodInfo _selectionAdd, _selectionComponent;''')
    replace(hud, 'MethodInfo method = SelectionSet.FieldType.GetMethod("Add");',
            'MethodInfo method = _selectionAdd ??= SelectionSet.FieldType.GetMethod("Add");')
    lookup = 'MethodInfo methodInfo = typeof(DXEntity).GetMethods('
    replace(hud, lookup, 'MethodInfo methodInfo = _selectionComponent ??= typeof(DXEntity).GetMethods(')
    replace(hud, 'SelectableType = G.T("ZX.Components.CSelectable");',
            'SelectableType = G.T("ZX.Components.CSelectable");\n\t\t_selectionAdd = _selectionComponent = null;')

    for path, source in files.items():
        path.write_text(source, encoding='utf-8')
