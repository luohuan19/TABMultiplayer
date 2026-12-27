using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// Keep loading, rendering, input and HUD on the game's own thread. No
// simulation, bot, network or recorder is allowed to advance this session.
public sealed partial class Session
{
    internal static bool FrozenExecuteInstalled, FrozenRightInstalled, FrozenLogicInstalled, FrozenPhysicsInstalled;
    static int durationSeconds;
    FrozenWorld frozen;
    string FrozenStatus => frozen?.Status ?? "正在载入只读副本…";

    internal static void ValidateDisplay(Config cfg)
    {
        if (!FrozenExecuteInstalled || !FrozenRightInstalled ||
            (!EngineHooks.Active && (!FrozenLogicInstalled || !FrozenPhysicsInstalled)))
            throw new InvalidOperationException("Missing simulation or order interceptors");
        if (cfg.MaxTicks != 1 || string.IsNullOrWhiteSpace(cfg.Continue) || CloudImport.Active ||
            cfg.QuickStart || cfg.ShowFullMap || cfg.NoFog || !cfg.SaveFilter || !SaveFilter.Installed ||
            !int.TryParse(Environment.GetEnvironmentVariable("TABMP_FROZEN_SECONDS") ?? "0",
                NumberStyles.None, CultureInfo.InvariantCulture, out durationSeconds) || durationSeconds > 3600)
            throw new InvalidOperationException("Expected a filtered, private, display-only start");
    }

    bool TryFrozenLoad()
    {
        if (!ReplayClock.Display) return false;
        _replayLoadStarted = true;
        if (!Recording || Coop || !CloudImport.ValidInput(Cfg.Continue))
            throw new InvalidDataException("Expected only the two private start files");
        _runDir = Path.GetFullPath(Cfg.Continue);
        string parent = Directory.GetParent(Path.GetFullPath(Cfg.ModDir).TrimEnd(Path.DirectorySeparatorChar)).FullName;
        if (!string.Equals(_runDir, Path.Combine(parent, "start"), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Start directory must be adjacent to the private Mod");
        _cloudSlot = CloudImport.ReadSlot(_runDir, true);
        CheckSeatSaveDirectory(SaveDir());
        foreach (string ext in new[] { ".zxsav", ".zxcheck" })
            File.Copy(Path.Combine(_runDir, "session" + ext), Path.Combine(seatSaves, _cloudSlot + ext));
        State = SessionState.Loading;
        QueueMenuLoad();
        return true;
    }

    void BeginFrozen()
    {
        if (frozen != null || !Recording || Coop || _runDir == null || !SaveFilter.Installed ||
            SaveFilter.Blocked != 0 || !DXGame.Current.Paused || SimContext.InSim || EndGame.Active)
            throw new InvalidDataException("Display requires a single clean, paused load");
        Type center = G.T("ZX.Entities.CommandCenter") ?? throw new InvalidDataException("Unknown colony type");
        if (DXGame.Current.EntitiesOfType(center).Take(2).Count() > 1)
            throw new InvalidDataException("A multi-base world needs its original party state");
        BeginLockstep(451UL, SimContext.NextId, 0, paused: true, replay: true);
        Lock.Preload(new Dictionary<long, List<NetCommand>>(), -1L);
        frozen = new FrozenWorld(DXGame.Current);
        CheckFrozen(DXGame.Current);
        Log.Info($"FROZEN READY ticks=0 entities={frozen.Count} hash={frozen.Hash:X16} seconds={durationSeconds}");
    }

    void CheckFrozen(DXGame game)
    {
        if (!LockstepRunning || !ReferenceEquals(game, DXGame.Current) || !ReferenceEquals(frozen.Scene, DXScene.Current) ||
            Lock.NextTick != 0 || Lock.CanRun(0) || Driver.TicksRun != 0 || Driver.InTick || Driver.DeferredRanFor != -1 ||
            PhysicsStep.Pending || SimContext.InSim || SimContext.NextId != frozen.NextId || seat != null || ProbeSubmit != null ||
            game.GameTime != frozen.Time || DXGame.LastGameTimeIAUpdate != frozen.AI ||
            DXPhysicWorld.LastGameTimeUpdatePhysics != frozen.Physics || DXPhysicWorld.Iteration != frozen.Iteration ||
            game.IAIteration != frozen.IASteps || SaveFilter.Blocked != 0)
            throw new InvalidDataException($"Display state advanced ticks={Driver.TicksRun} next={Lock?.NextTick} " +
                $"time={game.GameTime}/{frozen.Time} ids={SimContext.NextId}/{frozen.NextId} physics={DXPhysicWorld.Iteration}/{frozen.Iteration}");
    }

    internal void DisplayFrame(DXGame game)
    {
        if (frozen == null) return;
        CheckFrozen(game);
        if (!game.Paused) SetLocalPaused(true);
        double ms = frozen.Clock.Elapsed.TotalMilliseconds;
        if (ms >= frozen.NextUpdate)
        {
            frozen.Update(ms);
            if (ms >= frozen.NextReport)
            {
                Log.Info("FROZEN DISPLAY " + frozen.Report());
                frozen.NextReport = ms + 5000;
            }
        }
        if ((durationSeconds == 0 || ms < durationSeconds * 1000.0) &&
            !(game.Focused && Replay.IsRealKeyDown(DXKeys.ControlKey) &&
              Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.Q))) return;
        CheckSeatSaveDirectory(SaveDir());
        var end = Checksum.Take(-1L);
        if (frozen.Draws < 2 || frozen.Hash != end.Hash || frozen.Count != end.Count)
            throw new InvalidDataException($"Display validation failed draws={frozen.Draws} entities={end.Count}/{frozen.Count} hash={end.Hash:X16}/{frozen.Hash:X16}");
        string result = $"ticks=0 physicsSteps=0 entities={end.Count} hash={end.Hash:X16} " + frozen.Report();
        Log.Info("FROZEN OK " + result);
        string report = Path.Combine(_runDir, "frozen.txt");
        using (var file = new FileStream(report + ".tmp", FileMode.CreateNew, FileAccess.Write))
        using (var writer = new StreamWriter(file, new UTF8Encoding(false)))
            writer.WriteLine("FROZEN OK\r\n" + result);
        File.Move(report + ".tmp", report);
        Diag.Shutdown("display complete");
        Environment.Exit(0);
    }

    internal void FrozenDraw(DXScene scene)
    {
        if (frozen != null && ReferenceEquals(scene, frozen.Scene))
        {
            frozen.Stats.Frame(frozen.Clock.Elapsed.TotalMilliseconds, DXGame.Current.Focused);
            frozen.Draws++;
        }
    }

    internal void ObserveFrozenInput()
    {
        try { frozen?.Input(); }
        catch (Exception ex) { FailSeat(ex); }
    }

    sealed class FrozenWorld
    {
        internal readonly Stopwatch Clock;
        internal readonly FrozenStats Stats = new FrozenStats();
        internal readonly DXScene Scene = DXScene.Current;
        internal readonly double Time, AI, Physics;
        internal readonly long NextId, Iteration, IASteps;
        internal readonly ulong Hash;
        internal readonly int Count;
        internal long Draws;
        internal double NextUpdate, NextReport = 5000;
        internal string Status = "只读 · 世界已冻结 · Ctrl+Shift+Q 完成";
        readonly Type army = G.T("ZX.Entities.HumanArmyUnit") ?? throw new InvalidDataException("Unknown army type");
        RectangleF camera;
        ulong[] selection, beforeDrag;
        Point down;
        bool left;
        double pendingUntil = -1, lastStatus;
        long lastDraws;
        int cameraMoves, zooms, changes, drags, successfulDrags, units, mostUnits;

        internal FrozenWorld(DXGame game, Checksum.Snapshot start = null)
        {
            var snap = start ?? Checksum.Take(-1L);
            Hash = snap.Hash;
            Count = snap.Count;
            NextId = SimContext.NextId;
            Time = game.GameTime;
            AI = DXGame.LastGameTimeIAUpdate;
            Physics = DXPhysicWorld.LastGameTimeUpdatePhysics;
            Iteration = DXPhysicWorld.Iteration;
            IASteps = game.IAIteration;
            camera = Scene.CameraArea;
            selection = Selection();
            Clock = Stopwatch.StartNew();
        }

        ulong[] Selection()
        {
            units = 0;
            var selected = Hud.SelectedEntities();
            if (selected.Count == 0) return Array.Empty<ulong>();
            var ids = new List<ulong>(selected.Count);
            foreach (var e in selected)
            {
                if (e == null || e.Disposed || !Hud.ZXEntityType.IsInstanceOfType(e)) continue;
                ids.Add(e.ID);
                if (army.IsInstanceOfType(e) && TABMP.Sim.Trace.IsPlayerEntity(e)) units++;
            }
            ids.Sort();
            mostUnits = Math.Max(mostUnits, units);
            return ids.ToArray();
        }

        // Sample real button transitions. Count a successful box only if a
        // non-empty army selection differs from the one before the drag.
        internal void Input()
        {
            var mouse = DXMouseState.Current;
            if (!DXGame.Current.Focused || mouse == null)
            {
                left = false;
                pendingUntil = -1;
                return;
            }
            bool held = mouse.Buttons.Contains(DXMouseState.TButton.Left);
            if (left == held) return;
            left = held;
            Point p = mouse.WindowPosition;
            if (held)
            {
                pendingUntil = -1;
                down = p;
                beforeDrag = selection;
            }
            else if (Math.Abs(down.X - p.X) >= 6 && Math.Abs(down.Y - p.Y) >= 6)
            {
                drags++;
                pendingUntil = Clock.Elapsed.TotalMilliseconds + 350;
            }
        }

        internal void Update(double ms)
        {
            NextUpdate = ms + 80;
            var area = Scene.CameraArea;
            if (area.Size != camera.Size) zooms++;
            else if (area.Location != camera.Location) cameraMoves++;
            camera = area;
            ulong[] current = Selection();
            if (!selection.SequenceEqual(current)) changes++;
            selection = current;
            if (pendingUntil >= ms && units != 0 && !beforeDrag.SequenceEqual(current))
            {
                successfulDrags++;
                pendingUntil = -1;
            }
            if (ms - lastStatus < 750) return;
            Status = $"只读 · {(Draws - lastDraws) * 1000 / (ms - lastStatus):0} FPS · 0 TPS · 选兵 {units} · Ctrl+Shift+Q 完成";
            lastStatus = ms;
            lastDraws = Draws;
        }

        internal string Report() => Stats.Report() +
            $" cameraMoves={cameraMoves} zooms={zooms} selectionChanges={changes} drags={drags} " +
            $"armyDrags={successfulDrags} maxArmy={mostUnits} heldOrders={HeldOrders}";
    }
}
