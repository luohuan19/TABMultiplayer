using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// The authenticated room owns one publisher. Each desktop owns a disposable
// native scene, seeded with the exact same five files. No save can be created
// from the scene. The separate browser reader never receives this stream.
internal sealed partial class NativeWorld
{
    internal const string CloudBuild = "4.4.11";
    internal const int Version = 0x49564154; // TAV revision 18, persistent music phase
    const int Lifetime = 1, Shape = 2, Appearance = 4, Queue = 8;
    const int MaxRaw = 16 * 1024 * 1024;
    const int MaxRetainedRaw = NativePacket.MaxPacketBytes;
    // Six maximum-sized orders and receipts share this budget. Each extra
    // receipt in a burst reduces the available prefix by at least one byte.
    const int MaxWire = NativePacket.MaxPacketBytes - NativePacket.MaxStandard - 8 - AuthorityWire.MaxPlayers;
    static readonly ConcurrentQueue<ulong> attached = new();
    static volatile bool tracking;
    readonly HashSet<ulong> spawned = new();
    readonly DXGame game;
    readonly DXScene scene;
    readonly bool source;
    readonly NativeColony colony = new NativeColony();
    readonly NativeGrid grid = new NativeGrid();
    readonly NativeMayors mayors = new NativeMayors();
    readonly NativeSelection selection = new NativeSelection();
    readonly NativeWarnings warnings = new NativeWarnings();
    readonly NativeScore score = new NativeScore();
    internal MusicCue Score => score.Cue;
    readonly NativeSupply supply = new NativeSupply();
    readonly NativeGarrison garrison = new NativeGarrison();
    readonly NativeEvents events;
    readonly NativeEffects effects;
    partial void WallChanged(DXEntity entity, bool retired);
    partial void DrawWalls();
    partial void TrackZombie(DXEntity entity, bool retired);
    partial void PlayZombies(int iteration, int time, bool returning);

    readonly HashSet<NativeVisual> infected = new();
    readonly ViewDelta.MotionHistory motion = new ViewDelta.MotionHistory();
    byte[] unpackBuffer = Array.Empty<byte>();
    readonly MemoryStream output = new MemoryStream(65536);
    MemoryStream packedScratch;
    // Encode once per tick, before fanout. The existing receiver understands
    // the same length-prefixed Deflate payload at any decoded size.
    readonly bool compactDeltas = Environment.GetEnvironmentVariable("TABMP_PROBE_COMPACT_DELTAS") == "1";
    readonly BinaryWriter frameWriter;
    readonly Dictionary<Type, int> tags = new();
    readonly List<Actor> moving = new();
    readonly List<int> retired = new();
    Checksum.Snapshot projected;
    Checksum.Row[] scratch = Array.Empty<Checksum.Row>();
    int retiredAtBoundary;
    static readonly Type buildable = G.T("ZX.Components.CBuildable");
    static readonly Type human = G.T("ZX.Entities.Human");
    static readonly MethodInfo veteran = G.M("ZX.Entities.Human::set_IsVeteran");
    Actor[] active = Array.Empty<Actor>(), next = Array.Empty<Actor>();
    int count, changed, created, removed, maxSize;
    long last = -1, totalBytes, work, interpolations;
    long poseWork, modelWork, mapWork, packWork, mergeWork, captureWork, emitWork;
    long stableFrames, reusedPoses;
    SpawnTimings spawnTimings;
    long rowBytes, colonyBytes, modelBytes, gridBytes;
    static readonly bool serialCapture = Environment.GetEnvironmentVariable("TABMP_PROBE_MODEL_SERIAL") == "1";
    internal long PublishedTick => last;
    internal ulong PublishedHash { get; private set; }
    // The desktop samples differences across Read. Reuse existing counters
    // without timing individual actors or scanning either collection again.
    internal long ReadPoseTicks => poseWork;
    internal long ReadModelTicks => modelWork;
    internal long ReadWorldTicks => mapWork;
    internal int ChangedActors => changed;
    internal int MovingActors => moving.Count;
    static double Millis(long t) => t * 1000.0 / Stopwatch.Frequency;
    ulong digest;
    readonly NativePacing pacing = new NativePacing();
    long physics;
    bool finishedPose = true;
    // Recovery can apply several updates without a paint between them.
    // Only the last confirmed step is eligible for a short visual blend.
    const double CorrectionMs = 1000.0 / 30;
    const float MaxCorrection = 0.25f;
    long correctionFromTick = long.MaxValue;
    double lastDrawAt = double.NegativeInfinity, correctionStart = double.NegativeInfinity;
    // Reuse the simulator's idle workers only at a completed, immutable
    // tick boundary. No model construction, command inspection, ID assignment
    // or stream writes happen on those workers.
    const int Block = 256;
    readonly Action<int> captureBlock;
    readonly Action captureOwner;
    readonly MemoryStream staged;
    readonly BinaryWriter stageWriter;
    Checksum.Snapshot captureState;
    long ownerWork, ownerFrames;
    readonly bool sparse = Environment.GetEnvironmentVariable("TABMP_PROBE_SPARSE_CAPTURE") != "0";
    int[] candidates = Array.Empty<int>(), candidateEnds = Array.Empty<int>();
    Actor[] sampleActors;
    int sampleCount;
    long sampleTick;
    void CaptureBlock(int block)
    {
        int start = block * Block, end = Math.Min(start + Block, sampleCount);
        int cursor = start;
        for (int i = start; i < end; i++)
        {
            var actor = sampleActors[i];
            bool born = actor.BornAt == sampleTick;
            bool visual = actor.Visual.Capture(sampleTick == 0 || born);
            // Workers publish disjoint, sorted runs. A queue or supply owner
            // always returns to the coordinator even if its artwork is idle.
            // Complement the index to carry the appearance bit, including
            // for row zero. Avoid writing a flag to every actor each tick.
            if (!sparse || visual || born || actor.Observe || actor.Size != actor.Entity.Size)
                candidates[cursor++] = visual ? ~i : i;
        }
        candidateEnds[block] = cursor;
    }

    internal static void Install(Harmony h)
    {
        NativeWarnings.Install(h);
        if (ReplayClock.NativeSeat)
        {
            if ((!EngineHooks.Active && (!Session.FrozenLogicInstalled || !Session.FrozenPhysicsInstalled)) ||
                !Session.FrozenExecuteInstalled || !Session.FrozenRightInstalled)
                throw new InvalidOperationException("Native seat needs the input and simulation hooks");
            NativeVisual.EnsureComponents = Components;
            NativeGarrison.Install(h);
            NativeAnimation.Prepare();
            // During its scene update the game normally overwrites Position
            // from the native physics body. No physics body steps on a mirror.
            h.Patch(AccessTools.PropertyGetter(typeof(DXPhysicBody), "InterpolatedPosition"),
                prefix: new HarmonyMethod(typeof(NativeWorld), nameof(UseDisplayPosition)));
        }
        else
        {
            NativeSelection.Install(h);
            h.Patch(AccessTools.Method(typeof(DXGame), "AddEntityToList"),
                    postfix: new HarmonyMethod(typeof(NativeWorld), nameof(Attached)));
        }
    }

    // Patching the getter keeps the engine's nested exception handlers and
    // rendering callbacks intact. Leave auxiliary bodies and map loading alone.
    static bool UseDisplayPosition(DXPhysicBody __instance, ref PointF __result)
    {
        if (!Session.LockstepRunning || !ReplayClock.NativeSeat) return true;
        var e = __instance.GameEntity;
        if (e == null || !ReferenceEquals(e.Body, __instance)) return true;
        __result = e.Position;
        return false;
    }

    // Record additions, including pool reuse where the reference itself
    // and ID can survive a remove/add cycle inside one simulation step.
    static void Attached(DXEntity entity)
    {
        if (tracking && entity != null && Hud.ZXEntityType.IsInstanceOfType(entity)) attached.Enqueue(entity.ID);
    }

    static void Components(DXEntity e, bool needsBuilder, bool isVeteran)
    {
        DXComponent builder = null;
        foreach (var component in e.Components)
            if (buildable.IsInstanceOfType(component)) { builder = component; break; }
        if (needsBuilder && builder == null) e.AddComponent((DXComponent)Activator.CreateInstance(buildable));
        if (!needsBuilder && builder != null) e.RemoveComponent(builder);
        if (human.IsInstanceOfType(e)) veteran.Invoke(e, new object[] { isVeteran });
    }

    sealed class Actor
    {
        internal readonly DXEntity Entity;
        internal readonly NativeVisual Visual;
        internal readonly NativeOrders Orders;
        internal readonly NativeSupply.Slot Supply;
        internal readonly DXComponent Holder;
        internal readonly bool Observe;
        internal readonly ulong Id;
        internal readonly int Tag;
        internal SizeF Size;
        internal long BornAt = -1;
        internal PointF From, To;
        internal Actor(DXEntity e, int tag)
        {
            Entity = e;
            Id = e.ID;
            Tag = tag;
            Size = e.Size;
            From = To = e.Position;
            Visual = new NativeVisual(e);
            Orders = new NativeOrders(e);
            Supply = NativeSupply.Track(e);
            Holder = NativeGarrison.Track(e);
            Observe = Orders.Tracked || Supply != null || Holder != null;
        }
    }

    internal NativeWorld(DXGame game, Checksum.Snapshot initial, bool source)
    {
        captureBlock = CaptureBlock;
        this.game = game;
        this.source = source;
        if (source) frameWriter = new BinaryWriter(output, Encoding.UTF8, true);
        if (source && Environment.GetEnvironmentVariable("TABMP_PROBE_CAPTURE_OVERLAP") == "1")
        {
            captureOwner = WriteDuringCapture;
            staged = new MemoryStream(8192);
            stageWriter = new BinaryWriter(staged, Encoding.UTF8, true);
        }
        scene = DXScene.Current;
        physics = DXPhysicWorld.Iteration;
        if (source == ReplayClock.NativeSeat || !ReplayClock.Native || !Session.LockstepRunning ||
            initial.Tick != -1 || initial.Count == 0 || initial.Count > ViewDelta.MaxRows ||
            ViewDelta.Hash(initial.Buf, initial.Count) != initial.EntityHash || Colonies.On || Ownership.On)
            throw new InvalidDataException("Expected matching single-colony native start");
        count = initial.Count;
        active = new Actor[count + 256];
        next = new Actor[active.Length];
        for (int i = 0; i < count; i++)
        {
            ref var row = ref initial.Buf[i];
            active[i] = Bind(game.GetEntityByID(row.Id), row.Id, row.Type);
            if (active[i].Holder != null) garrison.Observe(active[i].Entity, active[i].Holder);
        }
        garrison.Commit();
        events = new NativeEvents(source);
        effects = new NativeEffects(source);
        if (source) tracking = true;
        Log.Info($"NATIVE BEGIN source={source} count={count} rows={initial.EntityHash:X16}");
    }

    int TypeTag(Type type)
    {
        if (!tags.TryGetValue(type, out int tag))
        {
            if (!Hud.ZXEntityType.IsAssignableFrom(type)) throw new InvalidDataException("Unknown display class");
            tags.Add(type, tag = Checksum.StableHash(G.NeutralTypeName(type)));
        }
        return tag;
    }

    Actor Bind(DXEntity e, ulong id, int tag)
    {
        if (e == null || e.Disposed || e.ID != id || TypeTag(e.GetType()) != tag)
            throw new InvalidDataException($"Cannot bind actor {id:X} tag={tag:X8} type={e?.GetType().Name}");
        if (!source) TrackZombie(e, false);
        return new Actor(e, tag);
    }

    // The driver takes the simulation checksum before running the deferred
    // queue. For example, a ranger can collect a resource during that queue.
    // Resolve membership at the same boundary as the colony and grid. Never
    // edit, rehash or replace the simulator's pooled rows or its ACK.
    Checksum.Snapshot Resolve(Checksum.Snapshot state, out Actor[] roster)
    {
        spawned.Clear();
        ulong first = ulong.MaxValue, lastId = 0;
        while (attached.TryDequeue(out ulong id))
        {
            spawned.Add(id);
            if (id < first) first = id;
            if (id > lastId) lastId = id;
        }
        retired.Clear();
        // Most frames keep the same membership or only append new IDs.
        // Verify each surviving binding before copying the prefix in bulk.
        // A reattached pooled object can match even by reference, so never
        // reuse an ID recorded by the hook, regardless of its sort position.
        int old = 0, limit = Math.Min(count, state.Count);
        while (old < limit)
        {
            ref var row = ref state.Buf[old];
            var a = active[old];
            if (a.Id != row.Id || a.Tag != row.Type || a.Entity.Disposed || a.Entity.ID != row.Id ||
                (row.Id >= first && row.Id <= lastId && spawned.Contains(row.Id))) break;
            old++;
        }
        // The whole roster survived, including all pooled-object checks.
        // Keep the same array for both worker capture and ordered emission.
        // Positions, appearance and commands are still sampled this tick.
        if (old == count && old == state.Count)
        {
            roster = active;
            return state;
        }
        roster = next;
        if (old > 0) Array.Copy(active, next, old);
        int live = old;
        for (int i = old; i < state.Count; i++)
        {
            ref var row = ref state.Buf[i];
            while (old < count && active[old].Id < row.Id) { old++; removed++; }
            var a = old < count && active[old].Id == row.Id ? active[old++] : null;
            bool born = a == null || row.Type != a.Tag || a.Entity.Disposed || a.Entity.ID != row.Id ||
                        (row.Id >= first && row.Id <= lastId && spawned.Contains(row.Id));
            if (born)
            {
                if (a != null) removed++;
                var entity = game.GetEntityByID(row.Id);
                if (entity == null || entity.Disposed)
                {
                    // A live object missing only from the lookup table is a
                    // different error. Do not silently discard it.
                    if (a == null || !a.Entity.Disposed)
                        foreach (var item in Engine.Entities(game))
                            if (item != null && !item.Disposed && item.ID == row.Id && item.InScene)
                                throw new InvalidDataException($"Live actor missing from index {row.Id:X}");
                    retired.Add(i);
                    if (++retiredAtBoundary <= 5)
                        Log.Info($"NATIVE RETIRE tick={state.Tick} id={row.Id:X} tag={row.Type:X8} afterChecksum=True");
                    continue;
                }
                a = Bind(entity, row.Id, row.Type);
                a.BornAt = state.Tick;
                created++;
            }
            next[live++] = a;
        }
        removed += count - old;
        if (retired.Count == 0) return state;
        if (scratch.Length < live) scratch = new Checksum.Row[live + 256];
        int from = 0, to = 0;
        foreach (int i in retired)
        {
            Array.Copy(state.Buf, from, scratch, to, i - from);
            to += i - from;
            from = i + 1;
        }
        Array.Copy(state.Buf, from, scratch, to, state.Count - from);
        return new Checksum.Snapshot { Tick = state.Tick, Hash = state.Hash, Buf = scratch,
            Count = live, EntityHash = ViewDelta.Hash(scratch, live) };
    }

    internal double PeriodMs => pacing.PeriodMs;
    internal string Result => colony.Result;
    internal string Summary => $"ticks={last+1} rows={count} hash={digest:X16} colony={colony.Digest:X16} grid={grid.Digest:X16} " +
        $"updates={changed} created={created} removed={removed} poses={interpolations} bytes={totalBytes} " +
        $"maxBytes={maxSize} workMs={Millis(work):F1} positionsMs={Millis(poseWork):F1} " +
        $"modelsMs={Millis(modelWork):F1} worldMs={Millis(mapWork):F1} packMs={Millis(packWork):F1}" +
        (source ? $" mergeMs={Millis(mergeWork):F1} captureMs={Millis(captureWork):F1} emitMs={Millis(emitWork):F1}" : "") +
        $" rowBytes={rowBytes} colonyBytes={colonyBytes} modelBytes={modelBytes} gridBytes={gridBytes}" +
        (captureOwner != null ? $" captureOwnerFrames={ownerFrames} captureOwnerMs={Millis(ownerWork):F1}" : "") +
        (source ? "" : $" stableFrames={stableFrames} reusedPoses={reusedPoses}") + ahead?.Stats;

    // Measure the four uncompressed sections, including the clock in rows.
    // A peer that starts with a return checkpoint has its own byte baseline.
    void Sections(long rows, long world, long actors, long end)
    {
        rowBytes += rows;
        colonyBytes += world - rows;
        modelBytes += actors - world;
        gridBytes += end - actors;
    }

    void Begin(long tick, int size, bool publishing, bool returning = false)
    {
        if (source != publishing || (returning ? last != -1 || tick < 0 || source : tick != last + 1) || size < 0 || size > ViewDelta.MaxRows ||
            !ReferenceEquals(game, DXGame.Current) || !ReferenceEquals(scene, DXScene.Current))
            throw new InvalidDataException("Native frame out of order or changed scene");
        if (next.Length < size) Array.Resize(ref next, size + 256);
    }

    void Finish(long tick, int size, ulong hash, int bytes, long since, bool inPlace = false)
    {
        if (inPlace) stableFrames++;
        else
        {
            Array.Clear(active, 0, count);
            var old = active;
            active = next;
            next = old;
        }
        count = size;
        last = tick;
        digest = hash;
        totalBytes += bytes;
        maxSize = Math.Max(maxSize, bytes);
        work += Stopwatch.GetTimestamp() - since;
        if (tick == 0 || tick % 300 == 299)
        {
            Log.Info("NATIVE " + (source ? "PUBLISH " : "MIRROR ") + Summary);
            if (!source) spawnTimings.Report();
        }
    }

    // A change record is addressed by the number of unchanged rows since
    // the previous change. The four low bits specify the values present.
    static void Change(BinaryWriter w, int skip, int flags)
    {
        uint n = (uint)(skip * 16 + flags);
        while (n >= 128) { w.Write((byte)(n | 128)); n >>= 7; }
        w.Write((byte)n);
    }

    static int Change(BinaryReader r, ref int index)
    {
        int n = 0;
        for (int shift = 0; shift <= 21; shift += 7)
        {
            int b = r.ReadByte();
            n |= (b & 127) << shift;
            if (b >= 128) continue;
            if (n == 0 && shift == 0) { index = int.MaxValue; return 0; }
            if ((n & 15) == 0 || (shift != 0 && b == 0) || (n >> 4) > ViewDelta.MaxRows)
                throw new InvalidDataException("Invalid native change record");
            index = checked(index + 1 + (n >> 4));
            return n & 15;
        }
        throw new InvalidDataException("Oversized native change record");
    }

    // Live frames and returns are serialized on the same authority thread.
    // Pack hands out independent bytes, so a return can reuse the initial
    // full frame's allocation even while an older packet is in flight.
    BinaryWriter BeginPacket()
    {
        output.Position = 0;
        output.SetLength(0);
        return frameWriter;
    }

    // Runs only on the publishing thread, after all world callbacks and
    // before the worker fence. Motion reads pooled rows, never actors.
    // Grid samples the three live planes into its private deltas. Its only
    // engine write (acknowledging minimap upload) stays after publication.
    void WriteDuringCapture()
    {
        long start = Stopwatch.GetTimestamp();
        motion.WriteFramed(frameWriter, projected ?? Checksum.Get(sampleTick - 1), captureState);
        long rows = Stopwatch.GetTimestamp();
        grid.Write(stageWriter, sampleTick);
        long end = Stopwatch.GetTimestamp();
        poseWork += rows - start;
        mapWork += end - rows;
        ownerWork += end - start;
        ownerFrames++;
    }

    internal byte[] Write(long tick, ulong hash, byte[] standard = null, byte[] receipts = null)
    {
        if (standard == null && receipts != null) throw new InvalidDataException("Missing native frame prefix");
        long since = Stopwatch.GetTimestamp();
        var simulation = Checksum.Get(tick);
        if (simulation == null || simulation.Hash != hash) throw new InvalidDataException("Missing authoritative snapshot");
        Begin(tick, simulation.Count, true);
        var state = Resolve(simulation, out sampleActors);
        long merged = Stopwatch.GetTimestamp();
        mergeWork += merged - since;
        var writer = BeginPacket();
        writer.Write(Version);
        writer.Write(game.GameTime);
        writer.Write(game.IAIteration);
        writer.Write(SimContext.NextId);
        bool parallel = state.Count >= 2048 && TilePhase.Threads > 1 && tick != 0 && !serialCapture;
        bool overlap = parallel && captureOwner != null;
        if (overlap) staged.SetLength(0);
        else motion.WriteFramed(writer, tick == 0 ? null : projected ?? Checksum.Get(tick - 1), state);
        long rowEnd = output.Position, afterRows = Stopwatch.GetTimestamp();
        poseWork += afterRows - merged;
        // Keep callbacks ahead of visual reads, even on a terminal tick.
        // In overlap mode stage the colony and grid in one reusable stream,
        // then splice them around the ordered models in the original format.
        var world = overlap ? stageWriter : writer;
        colony.Write(world, tick);
        mayors.Write(world, tick);
        effects.Write(world, tick);
        selection.Write(world, tick);
        warnings.Write(world, tick);
        long colonyEnd = output.Position, afterWorld = Stopwatch.GetTimestamp();
        mapWork += afterWorld - afterRows;
        sampleCount = state.Count;
        sampleTick = tick;
        int blocks = (sampleCount + Block - 1) / Block;
        if (blocks > candidateEnds.Length)
        {
            candidates = new int[(blocks + 1) * Block];
            candidateEnds = new int[blocks + 1];
        }
        int prefix = 0;
        long ownerBefore = ownerWork;
        if (overlap)
        {
            prefix = checked((int)staged.Position);
            captureState = state;
            try
            {
                TilePhase.ParallelFor(blocks, captureBlock, TilePhase.Threads, TilePhase.WaitPhase.Capture,
                    captureOwner: captureOwner);
            }
            finally { captureState = null; }
            rowEnd = output.Position;
            writer.Write(staged.GetBuffer(), 0, prefix);
            colonyEnd = output.Position;
        }
        else if (parallel)
            TilePhase.ParallelFor(blocks, captureBlock, TilePhase.Threads, TilePhase.WaitPhase.Capture);
        else
            for (int b = 0; b < blocks; b++) CaptureBlock(b);

        // A projected baseline must survive both the next delta and any
        // rejoin in between. Recycle only our own buffer, after encoding.
        var prior = projected;
        projected = ReferenceEquals(state, simulation) ? null : state;
        if (projected != null) scratch = prior?.Buf ?? Array.Empty<Checksum.Row>();
        else if (prior != null && prior.Buf.Length > scratch.Length) scratch = prior.Buf;
        long afterCapture = Stopwatch.GetTimestamp();
        // Count only exposed capture time. Owner work is already charged
        // to positions and world, even when workers finish before the owner.
        long exposed = afterCapture - afterWorld - (ownerWork - ownerBefore);
        captureWork += exposed;
        int priorRow = -1;
        // Gaps are measured against the last *transmitted* row, including
        // empty runs and candidates whose command queue did not change.
        for (int block = 0; block < blocks; block++)
        for (int j = block * Block, end = candidateEnds[block]; j < end; j++)
        {
            int code = candidates[j];
            bool visual = code < 0;
            int i = visual ? ~code : code;
            var a = sampleActors[i];
            bool born = a.BornAt == tick;
            var e = a.Entity;
            bool orders = a.Orders.Capture(tick == 0 || born);
            int flags = (born ? Lifetime : 0) | (a.Size != e.Size || born ? Shape : 0) |
                        (visual ? Appearance : 0) | (orders ? Queue : 0);
            if (a.Supply != null) supply.Observe(a.Supply);
            if (a.Holder != null) garrison.Observe(e, a.Holder);
            if (flags == 0) continue;
            changed++;
            Change(writer, i - priorRow - 1, flags);
            priorRow = i;
            if (born) writer.Write(e.Template?.ID ?? throw new InvalidDataException("Missing native template"));
            if ((flags & Shape) != 0)
            {
                a.Size = e.Size;
                writer.Write(a.Size.Width);
                writer.Write(a.Size.Height);
            }
            if (visual) a.Visual.Write(writer);
            if (orders) a.Orders.Write(writer);
        }
        writer.Write((byte)0);
        long modelEnd = output.Position, afterModels = Stopwatch.GetTimestamp();
        modelWork += (merged - since) + exposed + (afterModels - afterCapture);
        emitWork += afterModels - afterCapture;
        if (overlap) writer.Write(staged.GetBuffer(), prefix, checked((int)staged.Position) - prefix);
        else grid.Write(writer, tick);
        supply.Write(writer, tick);
        garrison.Write(writer);
        score.Write(writer);
        events.Write(writer, tick);
        Sections(rowEnd, colonyEnd, modelEnd, output.Position);
        long afterGrid = Stopwatch.GetTimestamp();
        mapWork += afterGrid - afterModels;
        byte[] packet = Pack(output, tick == 0, out int worldBytes, standard, tick, hash, receipts);
        packWork += Stopwatch.GetTimestamp() - afterGrid;
        PublishedHash = hash;
        Finish(tick, state.Count, state.EntityHash, worldBytes, since, ReferenceEquals(sampleActors, active));
        grid.Published(tick);
        return packet;
    }

    // The original five files seed a fresh process. Preserve survivors of
    // that generation, and replace anything newly attached (including a
    // pooled object reusing the original ID). Never replay old events or
    // advance the live publisher's delta cursors for a returning player.
    internal byte[] Checkpoint()
    {
        if (!source || last < 0 || Result != null) throw new InvalidOperationException("No complete world to return to");
        var state = projected ?? Checksum.Get(last);
        if (state == null || state.Hash != PublishedHash || state.EntityHash != digest || state.Count != count)
            throw new InvalidDataException("Native checkpoint expired");
        var w = BeginPacket();
        w.Write(Version);
        w.Write(game.GameTime);
        w.Write(game.IAIteration);
        w.Write(SimContext.NextId);
        w.Write(Mayors.RoundForCheckpoint - (Mayors.RoomRound == 0 ? 0 : 1));
        motion.WriteFramed(w, null, state);
        var full = new NativeColony();
        full.Write(w, last);
        if (full.Digest != colony.Digest) throw new InvalidDataException("Unstable colony checkpoint");
        new NativeMayors().Write(w, last);
        effects.WriteCheckpoint(w, last);
        NativeSelection.WriteEmpty(w);
        warnings.WriteCheckpoint(w, last);
        for (int i = 0; i < count; i++)
        {
            var a = active[i];
            var e = a.Entity;
            if (a.Id != state.Buf[i].Id || a.Id != e.ID || e.Disposed)
                throw new InvalidDataException("Unstable actor in checkpoint");
            // Use this lifetime's last published data. Never sample, allocate
            // new trackers or move the live delta cursor while serving a return.
            bool orders = a.Orders.HasBaseline;
            Change(w, 0, Shape | Appearance | (a.BornAt < 0 ? 0 : Lifetime) | (orders ? Queue : 0));
            if (a.BornAt >= 0) w.Write(e.Template?.ID ?? throw new InvalidDataException("Missing checkpoint template"));
            w.Write(a.Size.Width);
            w.Write(a.Size.Height);
            a.Visual.WriteCheckpoint(w);
            if (orders) a.Orders.WriteCheckpoint(w);
        }
        w.Write((byte)0);
        grid.WriteFull(w, last);
        supply.WriteCheckpoint(w, last);
        garrison.WriteCheckpoint(w);
        score.WriteCheckpoint(w);
        NativeEvents.WriteEmpty(w, last);
        var bytes = Pack(output, true, out _);
        Log.Info($"NATIVE CHECKPOINT tick={last} rows={count} bytes={bytes.Length}");
        return bytes;
    }

    // A direct room sends a copy per seat. At six seats and 30 TPS, 8 KiB
    // already costs 11.8 Mbit/s before headers. Keep small updates raw.
    byte[] Pack(MemoryStream plain, bool full, out int worldBytes, byte[] standard = null,
                       long tick = 0, ulong hash = 0, byte[] receipts = null)
    {
        if (plain.Length > MaxRaw) throw new InvalidDataException("Native frame exceeds raw budget");
        var encoded = plain;
        bool required = plain.Length > 128 * 1024;
        if (required || (compactDeltas && !full && plain.Length > 8 * 1024))
        {
            // A burst of large deltas used to regrow the deflate output
            // buffer for each tick. Borrow it only on the authority thread.
            // Keep one bounded buffer, never a checkpoint or failed frame.
            var compressed = full ? new MemoryStream() : packedScratch ?? new MemoryStream();
            if (!full) packedScratch = null;
            compressed.SetLength(0);
            compressed.Position = 0;
            using (var w = new BinaryWriter(compressed, Encoding.UTF8, true)) w.Write(-(int)plain.Length);
            using (var zip = new DeflateStream(compressed, CompressionLevel.Fastest, true))
                zip.Write(plain.GetBuffer(), 0, (int)plain.Length);
            if (compressed.Length > (full ? NativePacket.MaxCheckpointBytes : MaxWire))
                throw new InvalidDataException($"Native frame exceeds packet budget ({compressed.Length})");
            if (required || compressed.Length < plain.Length) encoded = compressed;
            if (!full && compressed.Capacity <= MaxRetainedRaw) packedScratch = compressed;
        }
        worldBytes = (int)encoded.Length;
        // A checkpoint owns its standalone bytes. For live frames, copy only
        // the used portion directly into the final immutable transport packet.
        return standard == null ? encoded.ToArray() :
            NativePacket.Append(standard, tick, hash, encoded.GetBuffer(), worldBytes, receipts);
    }

    // Read consumes the borrowed bytes synchronously on this mirror. Keep
    // scratch space for recurring waves, but let oversized starts and return
    // checkpoints go after the frame. Only the declared prefix is readable.
    byte[] Unpack(byte[] payload, ref int length)
    {
        if (payload == null || length < 4 || length > payload.Length || length > NativePacket.MaxCheckpointBytes)
            throw new InvalidDataException("Native payload size");
        int n = BitConverter.ToInt32(payload, 0);
        if (n == Version) return payload;
        if (n >= 0 || n < -MaxRaw) throw new InvalidDataException("Unknown native compression");
        int size = -n;
        byte[] data;
        if (size > MaxRetainedRaw) data = new byte[size];
        else
        {
            if (unpackBuffer.Length < size)
                unpackBuffer = new byte[Math.Min(MaxRetainedRaw, Math.Max(size, unpackBuffer.Length * 2))];
            data = unpackBuffer;
        }
        using var stream = new MemoryStream(payload, 4, length - 4, false);
        using var zip = new DeflateStream(stream, CompressionMode.Decompress);
        for (int done = 0; done < size;)
        {
            int read = zip.Read(data, done, size - done);
            if (read == 0) throw new InvalidDataException("Incomplete native payload");
            done += read;
        }
        if (zip.ReadByte() != -1) throw new InvalidDataException("Extra decompressed bytes");
        length = size;
        return data;
    }

    static unsafe float Float(uint value) => *(float*)&value;

    static PointF Target(in Checksum.Row row)
    {
        var point = new PointF(Float(row.X), Float(row.Y));
        if (!(Math.Abs(point.X) < 1e6f && Math.Abs(point.Y) < 1e6f))
            throw new InvalidDataException("Display position outside world range");
        return point;
    }

    // Only time births, never the full actor scan. Keep one slowest sample
    // per summary window and format it outside the scene mutation path.
    struct SpawnTimings
    {
        int count;
        long total, peak, tick, create, attach, bind;
        Type type;

        internal void Sample(Type model, long start, long createdAt, long attachedAt, long end)
        {
            count++;
            total += end - start;
            if (count > 1 && end - start <= peak) return;
            peak = end - start;
            tick = SimContext.Tick;
            type = model;
            create = createdAt - start;
            attach = attachedAt - createdAt;
            bind = end - attachedAt;
        }

        internal void Report()
        {
            if (count == 0) return;
            Log.Info($"NATIVE SPAWN count={count} totalMs={Millis(total):F2} peakMs={Millis(peak):F2} " +
                $"tick={tick} model={G.NeutralTypeName(type)} createMs={Millis(create):F2} " +
                $"attachMs={Millis(attach):F2} bindMs={Millis(bind):F2}");
            this = default;
        }
    }

    Actor Spawn(in Checksum.Row row, ulong templateId, PointF position, SizeF size)
    {
        // A template is resolved only in the local, installed game. A remote
        // packet cannot specify an assembly, method, class name or file path.
        if (row.Id == 0 || !DXProject.Current.EntityTemplates.TryGetValue(templateId, out var model) ||
            model == null || TypeTag(model.ClassType) != row.Type)
            throw new InvalidDataException($"Unsupported native model {templateId:X} for {row.Id:X}");
        var occupant = game.GetEntityByID(row.Id);
        if (occupant != null)
            throw new InvalidDataException($"Native actor {row.Id:X} still occupied by {occupant.GetType().Name}");
        long start = Stopwatch.GetTimestamp();
        DXEntity e = model.CreateInstance();
        long createdAt = Stopwatch.GetTimestamp();
        e.ID = row.Id;
        e.Size = size;
        e.Position = position;
        e.AddToScene();
        long attachedAt = Stopwatch.GetTimestamp();
        if (!ReferenceEquals(game.GetEntityByID(row.Id), e))
            throw new InvalidDataException("Scene refused native identity");
        created++;
        var actor = Bind(e, row.Id, row.Type);
        spawnTimings.Sample(e.GetType(), start, createdAt, attachedAt, Stopwatch.GetTimestamp());
        return actor;
    }

    void Retire(Actor actor)
    {
        var entity = actor.Entity;
        if (entity.ID != actor.Id) throw new InvalidDataException("Unannounced display identity change");
        selection.Retire(entity);
        if (actor.Visual.InfectedView) infected.Remove(actor.Visual);
        WallChanged(entity, true);
        TrackZombie(entity, true);
        actor.Visual.Retire();
        if (actor.Holder != null) NativeGarrison.Retire(actor.Holder);
        if (entity.InScene) entity.RemoveFromScene();
        if (!entity.Disposed) entity.Dispose();
        removed++;
    }

    static SizeF Size(BinaryReader r)
    {
        var size = new SizeF(r.ReadSingle(), r.ReadSingle());
        if (!(size.Width >= 0 && size.Height >= 0 && size.Width < 65536 && size.Height < 65536))
            throw new InvalidDataException("Invalid native size");
        return size;
    }

    internal void Read(long tick, byte[] payload, bool smooth, bool returning = false, int? worldBytes = null,
                       bool more = false)
    {
        long since = Stopwatch.GetTimestamp();
        if (source || (returning ? last != -1 || tick < 0 : tick != last + 1) || PhysicsStep.Pending || Driver.TicksRun != 0 ||
            DXPhysicWorld.Iteration != physics || SimContext.InSim)
            throw new InvalidDataException("Local simulation or discontinuous native data");
        int encodedLength = worldBytes ?? payload?.Length ?? 0;
        var input = new Input(tick, payload, encodedLength, returning);
        var frame = ahead == null ? Decode(input) : ahead.Get(input);
        using var stream = new MemoryStream(frame.Plain, 0, frame.Length, false);
        using var r = new BinaryReader(stream);
        stream.Position = frame.Offset;
        if (returning) Mayors.RestoreRound(frame.Rounds);
        double time = frame.Time;
        long ia = frame.IA, nextId = frame.NextId;
        Begin(tick, reader.Count, false, returning);
        long rowEnd = stream.Position, afterRows = Stopwatch.GetTimestamp();
        poseWork += afterRows - since;
        if (!finishedPose) Present(1);
        moving.Clear();
        game.GameTime = time;
        DXGame.LastGameTimeIAUpdate = time;
        game.IAIteration = ia;
        game.IAIterationInt = checked((int)ia);
        SimContext.Tick = tick;
        SimContext.NextId = nextId;
        colony.Read(r, tick);
        mayors.Read(r, tick);
        effects.Read(r, tick);
        selection.Read(r, tick);
        warnings.Read(r, tick);
        int births = created, deaths = removed;
        long colonyEnd = stream.Position, afterWorld = Stopwatch.GetTimestamp();
        mapWork += afterWorld - afterRows;
        bool correcting = !smooth && !returning && tick >= correctionFromTick;
        // Only a verified motion delta without insertions or removals
        // preserves every slot. A recycled lifetime may still replace one
        // binding, so always process the separate appearance/order stream.
        bool inPlace = reader.SameRoster && reader.Count == count && last >= 0;
        int changeAt = -1, flags = Change(r, ref changeAt), old = inPlace ? count : 0;
        int reused = 0;
        var rows = reader.Rows;
        for (int i = 0; i < reader.Count; i++)
        {
            ref var row = ref rows[i];
            Actor a;
            if (inPlace)
            {
                a = active[i];
                ref var previous = ref displayed[i];
                if (changeAt != i && row.X == previous.X && row.Y == previous.Y)
                {
                    // The last confirmed target is already range-checked.
                    // Local drifts and invalid bindings still need handling
                    // even on a frame with zero changes from the server.
                    var e = a.Entity;
                    if (e.Disposed || e.ID != row.Id || a.Id != row.Id || a.Tag != row.Type)
                        throw new InvalidDataException($"Invalid unchanged display actor at tick={tick} id={row.Id:X}");
                    if (a.Supply != null) supply.Observe(a.Supply);
                    if (e.Position != a.To) e.Position = a.To;
                    reused++;
                    continue;
                }
            }
            else
            {
                while (old < count && active[old].Id < row.Id) Retire(active[old++]);
                a = old < count && active[old].Id == row.Id ? active[old++] : null;
            }
            var position = Target(row);
            int update = changeAt == i ? flags : 0;
            bool born = (update & Lifetime) != 0;
            if (born)
            {
                if ((update & ~Queue) != (Lifetime | Shape | Appearance))
                    throw new InvalidDataException("Incomplete native actor");
                if (a != null) Retire(a);
                a = Spawn(row, r.ReadUInt64(), position, Size(r));
                a.BornAt = tick;
            }
            else if (a == null || a.Tag != row.Type || a.Entity.Disposed || a.Id != a.Entity.ID)
                throw new InvalidDataException($"Missing display actor at tick={tick} id={row.Id:X} tag={row.Type:X8}");
            else if ((update & Shape) != 0)
            {
                a.Size = Size(r);
                a.Entity.Size = a.Size;
            }
            if ((tick == 0 || returning) && (update & Appearance) == 0)
                throw new InvalidDataException("Missing initial native appearance");
            if ((update & Appearance) != 0)
            {
                var view = a.Visual;
                bool was = view.InfectedView;
                view.Read(r);
                WallChanged(a.Entity, false);
                if (was != view.InfectedView)
                {
                    if (was) infected.Remove(view);
                    else infected.Add(view);
                }
            }
            if ((update & Queue) != 0)
            {
                try { a.Orders.Read(r); }
                catch (InvalidDataException error)
                {
                    throw new InvalidDataException($"Order update failed tick={tick} id={a.Id:X} " +
                        $"model={G.NeutralTypeName(a.Entity.GetType())} new={born} flags={update}", error);
                }
            }
            if (update != 0)
            {
                changed++;
                flags = Change(r, ref changeAt);
            }
            if (a.Supply != null) supply.Observe(a.Supply);
            if (!inPlace) next[i] = a;
            else if (born) active[i] = a;
            a.From = a.To;
            a.To = position;
            if (smooth && !born && tick > 0 && a.From != a.To &&
                Math.Abs(position.X - a.From.X) < 128 && Math.Abs(position.Y - a.From.Y) < 128)
                moving.Add(a);
            else
            {
                if (a.Entity.Position != position) a.Entity.Position = position;
                // Apply the exact pose before selection, grid and ACK. Keep
                // only visible survivors from before this batch. A later
                // Read in this draw replaces the list, never replays it.
                if (correcting && a.From != a.To && a.BornAt < correctionFromTick - 1 &&
                    a.Entity.PhysicalType == DXBodyType.Dynamic && a.Entity.SceneObject?.Visible == true)
                {
                    float dx = position.X - a.From.X, dy = position.Y - a.From.Y;
                    if (dx * dx + dy * dy <= MaxCorrection * MaxCorrection) moving.Add(a);
                }
            }
        }
        while (old < count) Retire(active[old++]);
        if (flags != 0 || changeAt != int.MaxValue)
            throw new InvalidDataException("Trailing native actor data");
        if (created != births || removed != deaths) colony.AfterSceneChanges();
        if (created != births) effects.ActorsReady();
        selection.Apply(game, tick);
        long modelEnd = stream.Position, afterModels = Stopwatch.GetTimestamp();
        modelWork += afterModels - afterWorld;
        grid.Read(r, tick);
        supply.Read(r, tick);
        garrison.Read(r, returning, created != births || removed != deaths);
        score.Read(r, returning);
        events.Read(r, tick);
        PlayZombies(game.IAIterationInt, game.GameTimeInt, returning);
        if (stream.Position != stream.Length) throw new InvalidDataException("Trailing native data");
        Sections(rowEnd, colonyEnd, modelEnd, stream.Position);
        mapWork += Stopwatch.GetTimestamp() - afterModels;
        pacing.Applied(tick, Driver.WallMs, smooth && !returning);
        finishedPose = !smooth || (moving.Count == 0 && !effects.Moving);
        displayed = reader.Rows;
        reusedPoses += reused;
        Finish(tick, reader.Count, reader.EntityHash, encodedLength, since, inPlace);
        ahead?.Release(more);
    }

    // The disposable scene drives both picking and drawing. Sample only
    // between confirmed positions, never predict an unseen target or event.
    void Present(float t)
    {
        foreach (var a in moving)
        {
            a.Entity.Position = t >= 1 ? a.To : new PointF(a.From.X + (a.To.X - a.From.X) * t,
                                                          a.From.Y + (a.To.Y - a.From.Y) * t);
        }
        // A correction is confined to units. Do not rewind projectiles,
        // particles or event clocks that have already reached this tick.
        if (double.IsNegativeInfinity(correctionStart)) effects.Present(t);
        else if (t >= 1) correctionStart = double.NegativeInfinity;
        finishedPose = t >= 1;
        interpolations++;
    }

    internal int DrawBudget(int buffered, double now, bool smooth) =>
        pacing.Budget(last, buffered, now, smooth);

    internal int DesktopBudget(int buffered, double now, bool smooth, NativeCatchUp service,
                               bool playing, out bool paced, bool draining)
    {
        int budget = pacing.DesktopBudget(last, buffered, now, smooth, service, playing, out paced, draining);
        correctionFromTick = long.MaxValue;
        if (!paced && smooth && playing && !draining && last > 0 && now - lastDrawAt < CorrectionMs)
        {
            if (pacing.BlendingBurst) correctionFromTick = last + 1;
            else if (budget >= 2 && buffered <= NativePacing.MaxBatch) correctionFromTick = last + 2;
        }
        return budget;
    }

    internal void Draw(bool snap, bool allowCorrection = false)
    {
        if (source || last < 0) return;
        // Keep time even while every unit is idle. Only Present changes the
        // visible pose. Effects and events are consumed once by Read.
        double now = Driver.WallMs;
        float progress = pacing.Sample(now, snap, DXScene.VSyncEnabled);
        if (allowCorrection && snap && last >= correctionFromTick && moving.Count > 0)
        {
            correctionStart = lastDrawAt;
            finishedPose = false;
        }
        correctionFromTick = long.MaxValue;
        lastDrawAt = now;
        if (!double.IsNegativeInfinity(correctionStart))
        {
            // Count decode time as elapsed. A slow draw, pause, vote,
            // disconnect or next packet finishes the pose immediately.
            double elapsed = now - correctionStart;
            progress = allowCorrection && elapsed > 0 && elapsed < CorrectionMs
                ? (float)(elapsed / CorrectionMs) : 1;
        }
        if (!finishedPose) Present(progress);
        effects.Draw();
        DrawWalls();
        // The server only sends changes to a building. A local scene may
        // attach its art later, even for cured smoke borrowed from the save.
        foreach (var view in infected) view.DrawInfection();
        // Supported builds already sample each visible sprite in the
        // original camera pass. Older layouts keep the explicit fallback.
        if (NativeAnimation.EngineSamplesSprites) return;
        int time = game.GameTimeInt;
        for (int i = 0; i < count; i++)
            if (active[i].Entity.SceneObject?.Visible == true) active[i].Visual.Interpolate(time);
    }

    ulong? checkedThrough;

    internal void CheckDisplayed(bool slice = false)
    {
        if (source || last < 0 || PhysicsStep.Pending || Driver.TicksRun != 0 ||
            DXPhysicWorld.Iteration != physics) throw new InvalidDataException("Local simulation advanced");
        if (!finishedPose) Present(1);
        int start = 0, end = count;
        if (slice && count > 0)
        {
            // Use the monotonic IDs in the confirmed pose, not a saved index.
            // Deaths and spawns may have shifted every row since the last call.
            if (checkedThrough is ulong previous)
            {
                int hi = count;
                while (start < hi)
                {
                    int mid = (start + hi) >> 1;
                    if (displayed[mid].Id <= previous) start = mid + 1;
                    else hi = mid;
                }
                if (start == count) start = 0;
            }
            end = Math.Min(count, start + (count + 239) / 240);
        }
        for (int i = start; i < end; i++)
        {
            var a = active[i];
            if (a.Entity.Disposed || a.Entity.ID != a.Id || !ReferenceEquals(game.GetEntityByID(a.Id), a.Entity) ||
                a.Entity.Position != a.To || a.To != Target(displayed[i]))
                throw new InvalidDataException($"Display mismatch tick={last} id={a.Id:X} type={a.Entity.GetType().Name}");
        }
        checkedThrough = end == count ? null : (ulong?)displayed[end - 1].Id;
    }
}
