using System;
using System.Collections.Generic;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

// Only for the verified GOG dynamic-body layout. Native physics has finished
// and the position setter is the first operation that can run game callbacks.
// Never retain a native position across bodies, setters, or simulation steps.
internal static class BodyWriteback
{
    private static readonly bool Requested =
        Environment.GetEnvironmentVariable("TABMP_PROBE_BODY_WRITEBACK") == "1";
    private static bool reported;

    internal static bool Enabled
    {
        get
        {
            if (!Requested || !ReplayClock.Optimize || ModInfo.Build?.Id != "gog" ||
                ModInfo.Build.Md5 != ModInfo.ExpectedExeMd5 ||
                (int)DXBodyType.Dynamic != 2 || DXProject.IsInDesigner) return false;
            if (!reported)
            {
                reported = true;
                Log.Info("BODY WRITEBACK enabled");
            }
            return true;
        }
    }

    internal static void Apply(List<DXPhysicBody> bodies)
    {
        for (int i = 0; i < bodies.Count; ++i)
        {
            var body = bodies[i];
            if (body.Handle == IntPtr.Zero) continue;
            var unit = body.GameEntity;
            if (unit == null) continue;
            var kind = unit.PhysicalType;
            if (kind == DXBodyType.Static) continue;
            if (kind != DXBodyType.Dynamic)
            {
                body.OnNewPositionComputed();
                continue;
            }

            var previous = unit.Position;
            var solved = body.PhysicPosition;
            // The first stationary step still advances interpolation history.
            if (previous == solved && unit.LastPosition == solved) continue;
            unit.LastPosition = previous;
            body.Velocity = body.PhysicVelocity;
            body.LastPositionComputed = body.PositionComputed;
            body.PositionComputed = solved;
            unit.Position = solved;
        }
    }
}
