using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
    internal string ProbeRunDirectory => _runDir;
}

// This part is compiled only into prepare.py's copy. Exercise the same command
// builders as co-op, with choices driven by ticks rather than the wall clock.
public static partial class Bot
{
    // --headless --test-orders only. Exercise the two real click handlers
    // after the movement order, including their Harmony capture prefixes.
    internal static void ProbeSharedActions()
    {
        if (!ReplayClock.TestSeat || !Session.LockstepRunning || Session.OrdersOnHold ||
            Replay.Active || SimContext.InSim || _army == null) return;
        var hud = Hud.Current();
        if (hud != null) Hud.RepairAll.Invoke(hud, null);
        var component = G.M("ZX.Entities.ZXEntity::method_2");
        var current = G.M("ZX.Components.CCommandable::method_0");
        foreach (var unit in Engine.Entities(DXGame.Current))
        {
            if (unit == null || unit.Disposed || !_army.IsInstanceOfType(unit)) continue;
            var queue = component.Invoke(unit, null);
            if (queue == null || current.Invoke(queue, null) == null) continue;
            G.M("ZX.Components.CCommandable::method_7").Invoke(queue, null);
            break;
        }
    }

    internal static void ProbeOrder(Session session, int action)
    {
        if (_r == null) Init(session);
        var units = Engine.Entities(DXGame.Current).Where(e => e != null && !e.Disposed).ToList();
        // An isolated --headless --test-orders seat can exercise the original
        // firing and impact paths. Drive a normal ground move toward combat,
        // never spawn an enemy or replay a weapon callback on the client.
        if (ReplayClock.TestSeat && ReplayClock.NativeSeat &&
            Environment.GetEnvironmentVariable("TABMP_SEAT_TEST_COMBAT") == "1")
        {
            var army = units.Where(e => e.InScene && _army.IsInstanceOfType(e)).Take(8).ToArray();
            if (army.Length == 0) return;
            var target = units.Where(e => e.InScene && _zombie.IsInstanceOfType(e))
                .OrderBy(e => Dist(e.Position, army[0].Position)).FirstOrDefault();
            if (target == null) return;
            var snap = new HudSnapshot
            {
                Selection = army.Select(e => e.ID).ToArray(),
                MousePoint = target.Position,
                MouseCell = target.Cell
            };
            session.QueueCommand(CmdKind.HudRightClick, snap.Serialize());
            return;
        }
        if (action == 0) Move(session, units);
        else if (action == 1) Build(session, units);
        else Train(session, units);
    }
}

internal static class ProbeRecording
{
    static readonly string[] Extensions = { ".zxsav", ".zxcheck" };

    internal static void Validate(Config cfg)
    {
        if (string.IsNullOrEmpty(cfg.Continue) || cfg.Mode != Mode.Record || cfg.BotSeed == 0 ||
            cfg.ChecksumInterval != 1 || cfg.QuickStart || cfg.TwoProcess || cfg.Bot ||
            !CloudImport.ValidInput(cfg.Continue))
            throw new InvalidOperationException("Use a fresh test copy of just the save pair and a nonzero bot seed.");
    }

    internal static void Begin(Session session)
    {
        if (session.Coop || !session.Recording || session.Lock.NextTick != 0)
            throw new InvalidOperationException("Not a fresh offline recording");
        if (CloudImport.TryPrepare(session)) return;
        Boundary("loaded");
        session.SetLocalPaused(false);
    }

    internal static void Order(Session session, long tick)
    {
        // Run once after a completed tick. Failed affordability / placement
        // checks are normal. Only commands consumed by the driver are counted.
        if (tick % 45 == 15) Bot.ProbeOrder(session, (int)(tick / 45 % 3));
    }

    // Harmony postfix on the normal command dispatcher, also used in replays.
    // A return from the dispatcher does not guarantee an order was affordable.
    public static void Dispatched(NetCommand __0)
    {
        // Desktop seats report per-window order counts. Do not flush a log
        // record on the UI thread for each command. Keep verification traces.
        if (ReplayClock.SmoothSeat) return;
        if (__0.Kind == (ushort)CmdKind.HudExecute || __0.Kind == (ushort)CmdKind.HudRightClick ||
            (__0.Kind == (ushort)CmdKind.CancelOrder || __0.Kind == (ushort)CmdKind.RepairAll) && ReplayClock.Streaming)
            Log.Info($"PROBE HUD tick={SimContext.Tick} player={__0.Player} kind={__0.Kind} seq={__0.Seq}");
    }

    static void Boundary(string stage)
    {
        var state = Checksum.Take(-1);
        var census = StateDump.Census();
        string name = Path.Combine(Session.Instance.ProbeRunDirectory, "probe-" + stage + ".bin");
        using (var file = new FileStream(name, FileMode.CreateNew, FileAccess.Write))
        {
            var snapshot = Checksum.Serialize(state);
            file.Write(snapshot, 0, snapshot.Length);
        }
        var globals = string.Join(",", state.Globals.Skip(1).Take(Checksum.HashedGlobals - 1));
        Log.Info($"PROBE WORLD {stage} hash={state.Hash:X16} census={census.hash:X16} count={state.Count} globals={globals}");
        Log.Info($"PROBE TYPES {stage} {census.summary}");
    }

    internal static void Replayed(Session session)
    {
        session.SetLocalPaused(true);
        Driver.SettlePhysics();
        Boundary("replayed");
    }

    internal static void Finish(Session session, DXGame game, long ticks)
    {
        // The last checksum is delivered on the next frame. Drain it while
        // paused, without consuming a command or starting another logic tick.
        session.SetLocalPaused(true);
        Driver.OnFrame(game);
        Engine.WaitForGameLogic.Invoke(game, null);
        Driver.SettlePhysics();
        if (!game.Paused || Driver.TicksRun != ticks || Driver.DeferredRanFor != ticks ||
            session.Lock?.NextTick != ticks || EndGame.Active)
            throw new InvalidOperationException("Not at the requested save boundary");
        Boundary("saving");
        SavePair(game, session.Cfg.Continue, ticks);
        session.Shutdown("headless recording complete");
        Diag.Shutdown("headless recording complete");
        Environment.Exit(0);
    }

    internal static void SavePair(DXGame game, string directory, long ticks, Action<string> capture = null)
    {
        var output = Path.Combine(directory, "checkpoint");
        if (Directory.Exists(output)) throw new IOException("Use a fresh checkpoint directory");
        var pending = output + ".pending-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(pending);
        capture?.Invoke(pending);
        string slot = Path.Combine(Session.SaveDir(), Session.RecSave);
        // The game's slot name must stay the same. The isolated test slot
        // contains only the input copy. Keep it separate from new output.
        var backup = slot + ".input-" + Guid.NewGuid().ToString("N");
        var elapsed = Stopwatch.StartNew();
        try
        {
            foreach (string ext in Extensions)
                if (!CloudImport.Active || File.Exists(slot + ext)) File.Move(slot + ext, backup + ext);
            G.M("Class39::method_25").Invoke(game, new object[] { Session.RecSave, null, false, true });
            long total = 0;
            foreach (string ext in Extensions)
            {
                long size = new FileInfo(slot + ext).Length;
                total += size;
                if (size <= 0 || total > CheckpointSave.Limit)
                    // This output cannot be published, but the state check in
                    // CloudSave still decides whether the live game is intact.
                    throw new IOException("Invalid checkpoint file size");
                File.Copy(slot + ext, Path.Combine(pending, "session" + ext));
            }
            Directory.Move(pending, output);
        }
        finally
        {
            foreach (string ext in Extensions)
                if (File.Exists(backup + ext))
                {
                    File.Delete(slot + ext);
                    File.Move(backup + ext, slot + ext);
                }
        }
        Log.Info($"PROBE SAVED ticks={ticks} elapsedMs={elapsed.ElapsedMilliseconds}");
    }
}
