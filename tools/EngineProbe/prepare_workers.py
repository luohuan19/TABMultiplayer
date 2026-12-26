"""Let the cloud coordinator sleep during long worker phases."""


def apply(lab):
    path = lab / 'TABMP.Sim/TilePhase.cs'
    source = path.read_text(encoding='utf-8')

    def replace(old, new):
        nonlocal source
        if source.count(old) != 1:
            raise ValueError('Unexpected TilePhase completion barrier')
        source = source.replace(old, new)

    # Keep the coordinator out of the work queue. Entity updates reseed
    # thread-local RNGs, and the coordinator also holds the game logic lock.
    replace('private static int _pending;',
            'private static readonly object _completed = new object();\n\n\tprivate static int _pending;')
    replace('Interlocked.Decrement(ref _pending);', '''if (Interlocked.Decrement(ref _pending) == 0 && (ReplayClock.Optimize || ReplayClock.SmoothSeat))
			{
				lock (_completed) Monitor.Pulse(_completed);
			}''')
    replace('Thread.SpinWait(20);\n\t\t\tif ((++num & 0xFF) == 0)', '''Thread.SpinWait(20);
			if (++num == 32 && (ReplayClock.Optimize || ReplayClock.SmoothSeat))
			{
				// Poll only for short jobs. Check under the same lock as the
				// signal so an early completion cannot be missed, and a late
				// pulse from the previous generation cannot release this one.
				lock (_completed)
				{
					while (Volatile.Read(ref _pending) > 0) Monitor.Wait(_completed);
				}
				break;
			}
			if ((num & 0xFF) == 0)''')
    path.write_text(source, encoding='utf-8')
