"""Capture the room's native energy map at the normal start-state boundary."""


def apply(lab):
    path = lab / 'TABMP.MP' / 'Session.cs'
    source = path.read_text(encoding='utf-8')
    if 'NativePower.' in source:
        raise ValueError('Native power already installed')

    def replace(anchor, value):
        nonlocal source
        if source.count(anchor) != 1:
            raise ValueError('Unexpected native power anchor: ' + anchor)
        source = source.replace(anchor, value)

    # The same paused capture covers both generated and imported saves.
    # Advertise the suffix separately so removing it cannot look like a
    # legitimate older recording. No additional files in the seat package.
    start = 'private void BeginRecording()\n\t{'
    replace(start, start + '\n\t\tbool capturePower = !Coop && NativePower.Capturing;')
    write = 'Colonies.Write(binaryWriter);'
    replace(write, write + '\n\t\t\t\tif (capturePower) NativePower.Write(binaryWriter, seed);')
    error = 'Log.Error("Capturing the start state failed", e);'
    replace(error, error + '\n\t\t\tif (capturePower) Environment.Exit(3);')
    header = 'RunFiles.WriteHeader(dir, list);'
    replace(header, '''if (Recording && !Coop && NativePower.Capturing)
			list.Add(new KeyValuePair<string, string>(NativePower.Key, NativePower.Version));
		''' + header)

    # Use the unmodified reader cursor after ownership and colony data.
    # Stage before applying any entity state. Install only after grid.bin
    # has been restored and its terrain resource writes have been frozen.
    opening = '\t\ttry\n\t\t{\n\t\t\tEngine.WaitForGameLogic.Invoke(DXGame.Current, null);\n' \
              '\t\t\tPhysicsRebuild.RunQueue("replay start");'
    replace(opening, '''		NativePower initialPower = null;
		bool verifyPower = !Coop && _restoring == null &&
			(ReplayClock.Native || _ref?.ContainsKey(NativePower.Key) == true);
''' + opening)
    read = 'Colonies.Read(binaryReader);'
    replace(read, read + '''
				if (!Coop && (verifyPower || binaryReader.BaseStream.Position != binaryReader.BaseStream.Length))
				{
					verifyPower = true;
					initialPower = NativePower.Read(binaryReader,
						_ref.TryGetValue(NativePower.Key, out var powerVersion) ? powerVersion : null, Get("seed"));
				}''')
    grid = 'Log.Info("World grid vs the recording: " + text4);'
    replace(grid, 'initialPower?.Restore();\n\t\t\t' + grid)
    # The original offline replay logs an application error and keeps
    # running. Never allow that fallback for a damaged power snapshot.
    error = 'Log.Error("Applying the recorded start state failed", ex);'
    replace(error, error + '\n\t\t\tif (verifyPower) Environment.Exit(3);')
    path.write_text(source, encoding='utf-8')
