"""Queue original physics callbacks and specialize synchronous GOG writeback."""

from pathlib import Path
import shutil


def install_writeback(physics):
    path = physics / 'PhysicsStep.cs'
    code = path.read_text(encoding='utf-8')
    loop = '''		for (int i = 0; i < bodies.Count; i++)
		{
			DXPhysicBody b = bodies[i];
			if (b.Handle != IntPtr.Zero && b.GameEntity != null && b.GameEntity.PhysicalType != DXBodyType.Static)
			{
				b.OnNewPositionComputed();
			}
		}'''
    if code.count(loop) != 1:
        raise ValueError('Unexpected physics writeback loop')
    path.write_text(code.replace(loop, '''		if (BodyWriteback.Enabled)
			BodyWriteback.Apply(bodies);
		else
''' + '\n'.join('\t' + line for line in loop.splitlines())), encoding='utf-8')
    shutil.copyfile(Path(__file__).with_name('BodyWriteback.cs'), physics / 'BodyWriteback.cs')


def apply(lab):
    path = lab / 'TABMP.Sim/TilePhase.cs'
    source = path.read_text(encoding='utf-8')
    hooks = lab / 'TABMP.Sim/SimHooks.cs'
    checks = hooks.read_text(encoding='utf-8')
    touch = 'public override bool OutsideSimulation => OutsideTouch.Outside;'
    if checks.count(touch) != 1:
        raise ValueError('Unexpected outside-touch hook')
    # DXSim.Touch uses this solely to guard OutsideTouch.Note. Mirror
    # Note's live config gate before querying three thread-static fields.
    # A missing config still reports touches as during early startup.
    checks = checks.replace(touch, '''public override bool OutsideSimulation
	{
		get
		{
			var config = Config.Current;
			return (config == null || config.Diagnostics) && OutsideTouch.Outside;
		}
	}''')

    def replace(old, new):
        nonlocal source
        if source.count(old) != 1:
            raise ValueError('Unexpected tile write hook: ' + old)
        source = source.replace(old, new)

    # A single queue retains the relative order of physics and ordinary
    # writes. The original commit loop owns exception handling and Clear().
    replace('public readonly List<Action> Ops = new List<Action>();',
            'internal readonly List<TileWrite> Ops = new List<TileWrite>();')
    header = 'public static class TilePhase\n{'
    replace(header, header + '''
	internal readonly struct TileWrite
	{
		private readonly Action action;
		private readonly bool physics;

		internal TileWrite(Action action, bool physics)
		{
			this.action = action;
			this.physics = physics;
		}

		internal void Replay()
		{
			if (physics) DXPhysicWorld.Invoke(action);
			else action();
		}
	}
''')
    replace('public static bool Capture(Action op)', '''public static bool Capture(Action op) => CaptureWrite(op, false);

	private static bool CaptureWrite(Action op, bool physics)''')
    replace('cur.Ops.Add(op);', 'cur.Ops.Add(new TileWrite(op, physics));')
    replace('''return !Capture(delegate
		{
			DXPhysicWorld.Invoke(action);
		});''', 'return !CaptureWrite(action, true);')
    replace('List<Action> ops = tiles[k].Ops;', 'var ops = tiles[k].Ops;')
    replace('ops[l]();', 'ops[l].Replay();')
    path.write_text(source, encoding='utf-8')
    hooks.write_text(checks, encoding='utf-8')
