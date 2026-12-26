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
    internal static void ProbeOrder(Session session, int action)
    {
        if (_r == null) Init(session);
        var units = Engine.Entities(DXGame.Current).Where(e => e != null && !e.Disposed).ToList();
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
            Directory.GetFileSystemEntries(cfg.Continue).Length != Extensions.Length ||
            Extensions.Any(ext => !File.Exists(Path.Combine(cfg.Continue, "session" + ext))))
            throw new InvalidOperationException("Use a fresh test copy of just the save pair and a nonzero bot seed.");
    }

    internal static void Begin(Session session)
    {
        if (session.Coop || !session.Recording || session.Lock.NextTick != 0)
            throw new InvalidOperationException("Not a fresh offline recording");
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
        if (__0.Kind == (ushort)CmdKind.HudExecute || __0.Kind == (ushort)CmdKind.HudRightClick)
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
                File.Move(slot + ext, backup + ext);
            G.M("Class39::method_25").Invoke(game, new object[] { Session.RecSave, null, false, true });
            long total = 0;
            foreach (string ext in Extensions)
            {
                long size = new FileInfo(slot + ext).Length;
                total += size;
                if (size <= 0 || total > CheckpointSave.Limit)
                    throw new InvalidDataException("Invalid checkpoint file size");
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
