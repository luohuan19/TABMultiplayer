"""Keep the original colony end decision and script callbacks on the authority."""


def apply(lab):
    end = lab / 'TABMP.MP' / 'EndGame.cs'
    clock = lab / 'ReplayClock.cs'
    source = end.read_text(encoding='utf-8')
    entry = clock.read_text(encoding='utf-8')
    branch = 'if (Session.LockstepRunning && !Active)'
    install = 'NativeWorld.Install(h);'
    reset = 'Active = false;'
    guard = 'if (Session.LockstepRunning && Fallen.SuppressLoss(__0))'
    if (source.count(branch) != 1 or source.count(guard) != 1 or source.index(guard) > source.index(branch)
            or source.count(reset) != 1 or entry.count(install) != 1
            or 'NativeEnd.Reset();' in source or 'NativeEnd.Install(h);' in entry):
        raise ValueError('Unexpected native end-of-game hook')
    # A mirror cannot start an independent end sequence. On the authority
    # a script may defer completion, so mark Active only at set_EndStatus.
    source = source.replace(guard, 'if (ReplayClock.NativeSeat) return false;\n\t\t' + guard)
    source = source.replace(branch, 'if (ReplayClock.Native) return true;\n\t\t' + branch)
    source = source.replace(reset, reset + '\n\t\tif (ReplayClock.Native) NativeEnd.Reset();')
    entry = entry.replace(install, 'NativeEnd.Install(h);\n            ' + install)
    end.write_text(source, encoding='utf-8')
    clock.write_text(entry, encoding='utf-8')
