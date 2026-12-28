using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// The driver dispatches orders synchronously. Only attribute nested HUD calls
// made by the driver thread. Never write files in the measured part of a tick.
internal static class OrderTrace
{
    internal enum Part { Dispatch, Deferred, Lookup, Overlap, Diagnose, HudCall, Site, Refund }

    sealed class Row
    {
        internal long Tick;
        internal byte Player;
        internal ushort Kind;
        internal uint Sequence;
        internal int Active;
        internal readonly long[] Times = new long[8];
    }

    [ThreadStatic] static Row current;
    static List<Row> rows;

    internal static void Start() => rows = new List<Row>();

    internal static void Begin(long tick, NetCommand order)
    {
        if (rows == null) return;
        if (current != null) throw new InvalidOperationException("Nested order dispatch");
        current = new Row { Tick = tick, Player = order.Player, Kind = order.Kind, Sequence = order.Seq };
        rows.Add(current);
    }

    internal static void End() => current = null;

    internal readonly struct Span : IDisposable
    {
        readonly long start;
        readonly Part part;
        readonly Row row;

        internal Span(Part part)
        {
            this.part = part;
            row = current;
            row.Active |= 1 << (int)part;
            start = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            if (row == null) return;
            row.Times[(int)part] += Stopwatch.GetTimestamp() - start;
            row.Active &= ~(1 << (int)part);
        }
    }

    internal static Span Measure(Part part)
    {
        // Placements can recurse or retry in a later callback. Only attribute
        // the outermost call made inside this command's synchronous HUD call.
        if (current == null || (current.Active & (1 << (int)part)) != 0) return default;
        if ((part == Part.Site || part == Part.Refund) &&
            (current.Active & (1 << (int)Part.HudCall)) == 0) return default;
        return new Span(part);
    }

    internal static void Write(string directory)
    {
        using var file = new StreamWriter(Path.Combine(directory, "commands.csv"));
        file.WriteLine("tick,player,kind,seq,dispatch_us,deferred_us,lookup_us,overlap_us,diagnose_us,hud_us,site_us,refund_us");
        foreach (var row in rows)
        {
            file.Write($"{row.Tick},{row.Player},{row.Kind},{row.Sequence}");
            foreach (long value in row.Times) file.Write("," + (value * 1000000 / Stopwatch.Frequency));
            file.WriteLine();
        }
        rows = null;
    }
}

// Move compilation off the simulation clock. Do not call any game method,
// construct an order, select units, create templates or consume random numbers.
internal static class OrderWarmup
{
    internal static void Prepare(bool enabled)
    {
        if (!enabled)
        {
            Log.Info("ORDER PREP enabled=0 methods=0 elapsedUs=0");
            return;
        }
        long nextId = SimContext.NextId;
        var watch = Stopwatch.StartNew();
        int count = 0;
        void Compile(MethodInfo method)
        {
            if (method.IsAbstract || method.ContainsGenericParameters) return;
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
            count++;
        }
        void Include(Type type, params string[] names)
        {
            foreach (var method in type.GetMethods(G.All))
                if (Array.IndexOf(names, method.Name) >= 0) Compile(method);
        }
        Include(typeof(Replay), "Execute", "ExecuteAs", "ReplayHud", "Diagnose", "BuildsOnto");
        Include(typeof(HudSnapshot), "Deserialize", "ToString");
        Include(typeof(Hud), "MakeSelectionSet", "CommandFromId", "MakeTarget", "IsPlacement", "SlotOf");
        Include(typeof(Builds), "SiteHasPlayerStructure", "SiteCheck", "PlacePostfix", "SiteBlocker");
        Include(typeof(OrderMarkers), "OnCommand", "OnRightClick", "Add");
        // The first complete publication is on the critical path for every
        // player. Compile our hot paths before opening the lobby. Do not run
        // a dummy tick or warm the client-only loaders on the authority.
        if (ReplayClock.Native && ReplayClock.Optimize)
        {
            Include(typeof(Driver), "RunTick", "RunTickBody", "LocalPassParallel", "PhysicsBefore",
                "FinishPhysicsBefore", "BuildTiles", "InterpolatePositions", "InterpolateOne");
            Include(typeof(Engine), "Info", "Handlers", "BuildHandlers", "UpdateSharedTile",
                "UpdateKnownPlain", "EntityUpdateFast", "SpriteProgressZX", "FastTick",
                "DispatchUpdate", "UpdateAndResolve");
            Include(typeof(SimContext), "Reseed", "SeedUpdate", "InvokeSeededHandlers");
            Include(typeof(PhysicsStep), "Pre", "Native", "Post", "StartNative", "Join", "Finish");
            Include(typeof(TilePhase), "EnsureWorkers", "WorkerLoop", "RunTile", "ParallelFor");
            Include(typeof(Checksum), "Capture", "FillParallel", "Globals", "TypeHash", "StableHash");
            Include(typeof(NativeWorld), "Write", "Pack", "CaptureBlock", "BeginPacket", "Finish");
            Include(typeof(NativeVisual), "Capture", "CaptureSpecial", "WriteCore", "Validate");
            Include(typeof(NativeOrders), "Capture", "CaptureQueue", "WriteCore");
            Include(typeof(NativeColony), "Write", "WriteLayer", "WriteResearch", "WriteCreated", "StateDigest");
            Include(typeof(NativeGrid), "Begin", "Commit", "Write");
            Include(typeof(NativeEffects), "Write", "WriteFlights", "WriteFlashes");
            Include(typeof(NativeEvents), "Write");
            Include(typeof(NativeSupply), "Observe", "Finish", "Write");
            Include(typeof(NativePower), "Write");
            Include(typeof(NativeDispatch), "Begin", "Receipts");
            Include(typeof(ViewDelta), "WriteMotionFramed", "WriteFramed", "WriteMotion");
        }
        // Prepare drawing and input paths before the first real click. Compile
        // only, without mutating the selection or issuing a synthetic command.
        if (ReplayClock.SmoothSeat)
        {
            Include(typeof(HudSnapshot), "Capture", "Serialize");
            Include(typeof(Hud), "SelectedEntities");
            Include(typeof(Feedback), "OnCommand", "OnRightClick");
            Include(typeof(OrderMarkers), "Frame", "DrawOrder", "DrawBuilding");
            // The first native update, construction and event can all reach
            // code paths unused during loading. Compile their entry points
            // before admission. Never instantiate a template or play a cue.
            if (ReplayClock.NativeSeat)
            {
                Include(typeof(NativeWorld), "Read", "Unpack", "Spawn", "Retire", "CheckDisplayed", "Present", "Components");
                Include(typeof(NativeVisual), "Read");
                Include(typeof(NativeOrders), "Read");
                Include(typeof(NativeEvents), "Read", "Parse", "Play", "SubjectActor", "ShowWonder");
                Include(typeof(NativeEffects), "Read", "Parse", "Play", "Mirror", "Show");
                Include(typeof(NativeColony), "Read");
                Include(typeof(NativeGrid), "Read", "Commit");
                Include(typeof(NativeSupply), "Read");
                Include(typeof(NativeGarrison), "Read");
                Include(typeof(NativeMayors), "Read");
                Include(typeof(NativeWarnings), "Read");
                count += SpawnWarmup.Prepare();
            }
        }
        Include(typeof(ProbeRecording), "Dispatched");
        Compile(Hud.RightClick);
        Compile(Hud.ExecuteCommand);
        // Movement, action selection and placement helpers. Use only names
        // present in both game maps instead of compiling every game type.
        foreach (var name in new[] {
            "Class54::method_62", "Class54::method_64",
            "ZX.Commands.ZXCommandTarget::method_6",
            "ZX.Commands.ZXCommand::method_20", "ZX.Commands.ZXCommand::method_21",
            "ZX.Commands.ZXCommand::method_22", "ZX.Commands.ZXCommand::method_23",
            "ZX.Commands.ZXCommand::method_24", "ZX.Commands.ZXCommand::method_25",
            "ZX.Commands.ZXCommand::method_26", "ZX.Commands.ZXCommand::vmethod_17",
            "ZX.Components.CCommandable::method_1", "ZX.Components.CCommandable::smethod_2",
            "ZX.Commands.Travel::vmethod_14", "ZX.Commands.Travel::vmethod_18",
            "ZX.Commands.Travel::vmethod_13", "ZX.Commands.Travel::vmethod_17",
            "ZX.Commands.Build::vmethod_13", "ZX.Commands.Build::vmethod_17",
            "ZX.Commands.ZXCommand::method_19", "ZX.Commands.Build::smethod_6",
            "ZX.Components.CCommandable::method_3", "ZX.Entities.Structure::vmethod_7",
            "ZX.ZXLevelState::method_75" })
            Compile(G.M(name));
        Compile(G.M("ZX.ZXResourcesCost::smethod_2", typeof(Type)));
        watch.Stop();
        if (nextId != SimContext.NextId || Driver.TicksRun != 0)
            throw new InvalidOperationException("Unexpected state change during order preparation");
        Log.Info($"ORDER PREP enabled=1 methods={count} elapsedUs={watch.ElapsedTicks * 1000000 / Stopwatch.Frequency}");
    }
}

// A loaded colony may never have instantiated a particular building or troop.
// Compile only the local instance methods used when attaching its display.
// No template lookup, object creation, callbacks, static constructors or ticks.
internal static class SpawnWarmup
{
    internal static int Prepare(int budgetMs = 100)
    {
        if (Environment.GetEnvironmentVariable("TABMP_PROBE_SPAWN_PREP") == "0") return 0;
        var watch = Stopwatch.StartNew();
        const BindingFlags instance = G.All & ~BindingFlags.Static;
        int prepared = 0, skipped = 0;
        bool limited = false;

        // Bound the extra loading work between JIT requests. An individual
        // compilation cannot be interrupted. Allow a different game build
        // or runtime to fall back to the ordinary first-use JIT.
        bool Stop() => limited || (limited = watch.ElapsedMilliseconds >= budgetMs);
        void Compile(MethodBase method)
        {
            if (method == null || method.IsAbstract || method.ContainsGenericParameters) { skipped++; return; }
            if (Stop()) return;
            RuntimeHelpers.PrepareMethod(method.MethodHandle);
            prepared++;
        }
        void Warm(string name, params string[] callbacks)
        {
            if (Stop()) return;
            try
            {
                var type = G.T(name);
                Compile(type.GetConstructor(instance, null, Type.EmptyTypes, null));
                foreach (var callback in callbacks)
                {
                    if (Stop()) return;
                    Compile(type.GetMethod(G.OrigMethodName(name, callback), instance));
                }
            }
            catch (Exception e) when (e is MemberAccessException || e is AmbiguousMatchException ||
                e is TypeLoadException || e is NotSupportedException || e is InvalidProgramException ||
                e is ArgumentException)
            {
                skipped++;
            }
        }

        // The first fishing hut in the recorded opening exercises these
        // shared construction components. Prioritize them on slow machines.
        Warm("ZX.Components.CBuildable", "OnEntityAttached", "OnInitInstance", "OnSceneAdded");
        Warm("ZX.Entities.FishermanCottage", "OnCreateSceneObject");
        Warm("ZX.Entities.CottageHouse");
        Warm("ZX.Entities.Building", "OnSceneAdded");
        Warm("ZX.Entities.Structure", "OnCreateSceneObject", "get_DefaultComponents");
        Warm("ZX.Components.CResourceGenerator", "OnEntityAttached", "OnSceneAdded", "OnCreateSceneObject");
        Warm("ZX.Components.CFloorUndeBuilding", "OnEntityAttached", "OnSceneAdded", "OnCreateSceneObject");
        Warm("ZX.Entities.Unit", "OnCreateSceneObject", "get_DefaultComponents");
        Warm("ZX.Entities.Colonist", "OnSceneAdded", "get_DefaultComponents");
        Warm("ZX.Entities.Ranger");
        Warm("ZX.Entities.SoldierRegular");
        Warm("ZX.Entities.Sniper");
        Warm("ZX.Entities.Dwelling", "OnInitInstance");
        Warm("ZX.Entities.TentHouse");
        Warm("ZX.Entities.Wall", "OnSceneAdded");
        Warm("ZX.Components.CWall", "OnEntityAttached", "OnSceneAdded");
        Warm("ZX.Components.CEnergyTransferer", "OnEntityAttached", "OnSceneAdded", "OnCreateSceneObject");
        watch.Stop();
        Log.Info($"NATIVE SPAWN PREP methods={prepared} skipped={skipped} limited={limited} elapsedUs={watch.ElapsedTicks * 1000000 / Stopwatch.Frequency}");
        return prepared;
    }
}
