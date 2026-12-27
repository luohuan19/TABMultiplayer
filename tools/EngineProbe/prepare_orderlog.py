"""Bound native authority diagnostic writes without changing game probes."""


def apply(lab):
    replay = lab / 'TABMP.MP/Replay.cs'
    source = replay.read_text(encoding='utf-8')
    head = '\t\t\tforeach (DXEntity item in sel)\n'
    end = '\n\t\t}\n\t\tcatch (Exception ex)\n\t\t{\n\t\t\tLog.Warn("Replay diagnose: "'
    line = '\t\t\t\t\t\tLog.Info($"Replay: {obj.GetType().Name} not executable on {item.GetType().Name}: {_reason.GetValue(obj)}");'
    if source.count(head) != 1 or source.count(end) != 1 or 'bool summarizeProbes =' in source:
        raise ValueError('Unexpected replay diagnostics')
    start, stop = source.index(head), source.index(end)
    loop = source[start:stop]
    if (loop.count(line) != 1 or loop.count('_canExecute.Invoke(') != 1 or
            loop.count('_reason.SetValue(obj, null);') != 1):
        raise ValueError('Unexpected per-actor command probe')

    # The game may consult each actor or mutate its reason field. Keep
    # reflection, order and the original catch. Only format the first
    # rejection when the normal authority would otherwise flush one line
    # per unit. Even on a later probe exception, log the earlier failures.
    failures = '''						if (!summarizeProbes)
	''' + line + '''
						else
						{
							object reason = _reason.GetValue(obj);
							if (++blockedProbes == 1)
								firstBlocked = $"Replay: {obj.GetType().Name} not executable on {item.GetType().Name}: {reason}";
						}'''
    loop = loop.replace(line, failures)
    wrapped = '''			bool summarizeProbes = ReplayClock.Native && !ReplayClock.NativeSeat && sel.Count > 1 &&
				Config.Current?.Verbose != true;
			int blockedProbes = 0;
			string firstBlocked = null;
			try
			{
''' + '\n'.join('\t' + s for s in loop.splitlines()) + '''
			}
			finally
			{
				if (blockedProbes > 0)
					Log.Info(blockedProbes == 1 ? firstBlocked :
						$"{firstBlocked} [blocked={blockedProbes} selected={sel.Count}]");
			}'''
    replay.write_text(source[:start] + wrapped + source[stop:], encoding='utf-8')
