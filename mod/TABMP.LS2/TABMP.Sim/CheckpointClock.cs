using DXVision;
using TABMP.MP;

namespace TABMP.Sim;

public static partial class Driver
{
	internal static bool CheckpointSafe(long tick) => !InTick && !PhysicsStep.Pending && _physicsBeforeStage == 0 &&
		_physicsDoneFor != tick && DeferredRanFor == tick && SimContext.Tick == tick - 1 &&
		!PhysicsRebuild.HasPendingActions();

	internal static void SaveClock(RollingCheckpoint point)
	{
		DXGame game = DXGame.Current;
		point.BaseTime = _baseGameTime;
		point.GameTime = game.GameTime;
		point.LastAI = DXGame.LastGameTimeIAUpdate;
		point.LastPhysics = DXPhysicWorld.LastGameTimeUpdatePhysics;
		point.Iteration = game.IAIteration;
		point.IterationInt = game.IAIterationInt;
	}

	// Begin initializes a fresh level at tick zero. Restore all clocks before
	// running checkpoint tick N, including the fractional physics step remainder.
	internal static void RestoreClock(RollingCheckpoint point)
	{
		DXGame game = DXGame.Current;
		_baseGameTime = point.BaseTime;
		game.GameTime = point.GameTime;
		DXGame.LastGameTimeIAUpdate = point.LastAI;
		DXPhysicWorld.LastGameTimeUpdatePhysics = point.LastPhysics;
		game.IAIteration = point.Iteration;
		game.IAIterationInt = point.IterationInt;
		SimContext.Tick = point.NextTick - 1;
		TicksRun = point.NextTick;
		DeferredRanFor = point.NextTick;
		RebuildPhysicsAt = point.NextTick;
	}
}
