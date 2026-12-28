using System;
using System.IO;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// The local sound manager already maintains the camera-dependent terrain
// layer. Never reload its level, walk its cells or start another mixer task.
// Only restore absent loops, leaving the original camera and gains intact.
internal sealed class NativeAmbience
{
    static class Mixer
    {
        // Keep failed binding inside the guarded client call.
        static Mixer() { }

        internal static readonly FieldInfo Current = G.F("Class51::class51_0"),
            Theme = G.F("Class51::int_7"), Battle = G.F("Class51::int_3"),
            Countdown = G.F("Class51::int_4"), Extra = OptionalExtra();
        static FieldInfo OptionalExtra()
        {
            try { return G.F("Class51::int_8"); }
            catch (MissingMemberException) { return null; }
        }
        internal static readonly MethodInfo Restore = G.M("Class51::method_33"),
            Volume = G.M("Class51::smethod_2");
        internal static readonly object[] Category = { Enum.Parse(G.T("ZX.ZXSoundCategory"), "Ambient") };
        internal static readonly Func<int, bool> Playing = (Func<int, bool>)typeof(DXGame).Assembly
            .GetType("DXVision.DXSoundSystem", true).GetMethod("IsSoundPlaying",
                G.All, null, new[] { typeof(int) }, null).CreateDelegate(typeof(Func<int, bool>));

        // The engine registers paused and fading sounds too. Checking the
        // live ID, rather than its instantaneous gain, protects both.
        internal static bool Active(object player, FieldInfo field) =>
            field.GetValue(player) is int id && id != 0 && Playing(id);
    }

    // Keep optional terrain bindings independent of the theme loop. The
    // ID property belongs to the existing listener, not the level or actor.
    static class Terrain
    {
        static Terrain() { }
        internal static readonly FieldInfo Level = G.F("Class51::dxlevel_0"),
            Layer = G.F("Class51::ambientSound_0");
        internal static readonly MethodInfo Id = G.M("Class51+AmbientSound::get_IDSound"),
            Assign = G.M("Class51+AmbientSound::set_IDSound"),
            Name = G.M("Class51+AmbientSound::get_Sound"),
            Folder = typeof(DXProject).GetMethod("get_SoundsFolderName", G.All);
        static readonly Type SystemType = typeof(DXGame).Assembly.GetType("DXVision.DXSoundSystem", true);
        internal static readonly Func<string, bool> Playing = (Func<string, bool>)SystemType
            .GetMethod("IsSoundPlaying", G.All, null, new[] { typeof(string) }, null)
            .CreateDelegate(typeof(Func<string, bool>));
        internal static readonly Func<string, int> Find = (Func<string, int>)SystemType
            .GetMethod("GetIDSoundFromFile", G.All, null, new[] { typeof(string) }, null)
            .CreateDelegate(typeof(Func<string, int>));
        internal static readonly Func<string, bool, int, float, int> Start =
            (Func<string, bool, int, float, int>)SystemType.GetMethod("PlaySound", G.All, null,
                new[] { typeof(string), typeof(bool), typeof(int), typeof(float) }, null)
                .CreateDelegate(typeof(Func<string, bool, int, float, int>));
    }

    bool quietBefore, missing, unavailable;
    double nextCheck, retryAt, retryDelay, nextReport;
    int checks, active, busy, muted, attempts, accepted, errors, extraMissing;
    object lastPlayer, lostLayer;
    DXScene scene;
    int lostId, terrainActive, terrainAttempts, terrainRestored, terrainErrors;
    double terrainRetry, terrainDelay;
    bool terrainUnavailable;

    void CheckTerrain(object player, double nowMs)
    {
        if (terrainUnavailable || nowMs < terrainRetry) return;
        object previous = lostLayer;
        lostLayer = null;
        try
        {
            var level = DXLevel.Current;
            var project = DXProject.Current;
            if (level == null || project == null || !ReferenceEquals(level, Terrain.Level.GetValue(player))) return;
            object layer = Terrain.Layer.GetValue(player);
            if (layer == null || !(Terrain.Id.Invoke(layer, null) is int id) || id == 0) return;
            if (Mixer.Playing(id))
            {
                terrainActive++;
                terrainDelay = 0;
                return;
            }
            // Require the same missing nonzero handle twice on the same
            // listener. Never create sound for a level without a binding.
            if (!ReferenceEquals(previous, layer) || lostId != id)
            {
                lostLayer = layer;
                lostId = id;
                return;
            }
            string name = Terrain.Name.Invoke(layer, null) as string;
            string folder = Terrain.Folder.Invoke(project, null) as string;
            if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(name) ||
                Path.IsPathRooted(name) || name.Contains("..")) return;
            string path = Path.Combine(folder, name);
            bool current() => ReferenceEquals(player, Mixer.Current.GetValue(null)) &&
                ReferenceEquals(scene, DXScene.Current) && scene.RootObject is DXIsometricGridObject &&
                ReferenceEquals(level, DXLevel.Current) && ReferenceEquals(level, Terrain.Level.GetValue(player)) &&
                ReferenceEquals(project, DXProject.Current) && ReferenceEquals(layer, Terrain.Layer.GetValue(player)) &&
                (int)Terrain.Id.Invoke(layer, null) == id;
            bool existing = Terrain.Playing(path);
            if (!current() || Mixer.Playing(id)) return;
            terrainAttempts++;
            // The native worker will adjust gain from this player's camera.
            int next = existing ? Terrain.Find(path) : Terrain.Start(path, true, 0, 0f);
            if (next != 0 && Mixer.Playing(next) && current())
            {
                Terrain.Assign.Invoke(layer, new object[] { next });
                terrainRestored++;
                terrainDelay = 0;
                return;
            }
        }
        catch (Exception ex)
        {
            terrainUnavailable = ex is TypeInitializationException;
            if (++terrainErrors <= 3)
                Log.Warn("NATIVE AMBIENCE terrain skipped " + (ex.InnerException ?? ex).GetType().Name);
        }
        terrainDelay = Math.Min(60000, Math.Max(12000, terrainDelay * 2));
        terrainRetry = nowMs + terrainDelay;
    }

    internal void Update(bool quiet, double nowMs)
    {
        if (unavailable || !ReplayClock.NativeSeat || ReplayClock.TestSeat || Driver.InTick || SimContext.InSim)
            return;
        if (!quiet)
        {
            quietBefore = missing = false;
            lostLayer = null;
            return;
        }
        if (!quietBefore)
        {
            // The original battle callback can run a second after dispatch.
            quietBefore = true;
            nextCheck = nowMs + 1500;
        }
        if (nowMs < nextCheck) return;
        nextCheck = nowMs + 1000;
        SimContext.EnterVisual();
        try
        {
            object player = Mixer.Current.GetValue(null);
            if (!ReferenceEquals(player, lastPlayer) || !ReferenceEquals(scene, DXScene.Current))
            {
                lastPlayer = player;
                scene = DXScene.Current;
                lostLayer = null;
                missing = false;
            }
            if (player == null || !(scene?.RootObject is DXIsometricGridObject) ||
                !ReferenceEquals(DXGame.Current?.Scene, scene) || DXLevel.Current == null)
            {
                lostLayer = null;
                missing = false;
                return;
            }
            checks++;
            if (Mixer.Active(player, Mixer.Battle) || Mixer.Active(player, Mixer.Countdown))
            {
                busy++;
                missing = false;
                lostLayer = null;
            }
            else if (!(Mixer.Volume.Invoke(null, Mixer.Category) is float gain && gain > 0))
            {
                muted++;
                missing = false;
                lostLayer = null;
            }
            else
            {
                CheckTerrain(player, nowMs);
                bool primary = Mixer.Active(player, Mixer.Theme);
                bool lost = Mixer.Extra?.GetValue(player) is int extra && extra != 0 && !Mixer.Playing(extra);
                if (primary) active++;
                if (lost) extraMissing++;
                if (primary && !lost)
                {
                    missing = false;
                    retryAt = retryDelay = 0;
                }
                else if (missing && nowMs >= retryAt)
                {
                    // The original transition reuses a playing theme and
                    // decides whether this map needs a second layer.
                    attempts++;
                    if (Mixer.Restore.Invoke(player, new object[] { 3000 }) is int id && id != 0 &&
                        (!lost || Mixer.Active(player, Mixer.Extra))) accepted++;
                    BackOff(nowMs);
                }
                else missing = true;
            }
        }
        catch (Exception ex)
        {
            unavailable = ex is TypeInitializationException;
            BackOff(nowMs);
            nextCheck = retryAt;
            if (++errors <= 3)
                Log.Warn("NATIVE AMBIENCE skipped " + (ex.InnerException ?? ex).GetType().Name);
        }
        finally { SimContext.ExitVisual(); }
        if (nowMs < nextReport) return;
        nextReport = nowMs + 30000;
        Log.Info($"NATIVE AMBIENCE checks={checks} active={active} busy={busy} muted={muted} " +
                 $"attempts={attempts} accepted={accepted} errors={errors} extraMissing={extraMissing} " +
                 $"terrainActive={terrainActive} terrainAttempts={terrainAttempts} " +
                 $"terrainRestored={terrainRestored} terrainErrors={terrainErrors}");
    }

    void BackOff(double nowMs)
    {
        missing = false;
        // Longer than the engine's ten-second fade. Missing resources or a
        // disconnected device must not turn every draw into a load attempt.
        retryDelay = Math.Min(60000, Math.Max(12000, retryDelay * 2));
        retryAt = nowMs + retryDelay;
    }
}
