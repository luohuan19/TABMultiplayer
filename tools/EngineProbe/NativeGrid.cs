using System;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// The game and mod target x64. Compare contiguous 32-bit cells in groups
// of 32, then return the exact first change, including odd tails. No
// temporary copies, managed per-cell callbacks or retained pinned handles.
internal static class NativeCells
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe ulong Difference(ulong* x, ulong* y) =>
        (x[0] ^ y[0]) | (x[1] ^ y[1]) | (x[2] ^ y[2]) | (x[3] ^ y[3]);

    internal static unsafe int FirstChange(uint* a, uint* b, int start, int end)
    {
        int i = start;
        // A dense edit can restart this search on every cell.
        if (i < end && a[i] != b[i]) return i;
        for (; i <= end - 32; i += 32)
        {
            ulong* x = (ulong*)(a + i);
            ulong* y = (ulong*)(b + i);
            ulong d0 = Difference(x, y), d1 = Difference(x + 4, y + 4);
            ulong d2 = Difference(x + 8, y + 8), d3 = Difference(x + 12, y + 12);
            if ((d0 | d1 | d2 | d3) == 0) continue;
            i += d0 != 0 ? 0 : d1 != 0 ? 8 : d2 != 0 ? 16 : 24;
            while (i < end && a[i] == b[i]) i++;
            return i;
        }
        for (; i <= end - 8; i += 8)
        {
            if (Difference((ulong*)(a + i), (ulong*)(b + i)) != 0) break;
        }
        while (i < end && a[i] == b[i]) i++;
        return i;
    }

    internal static unsafe int FirstChange(int[] a, int[] b, int start)
    {
        if (a.Length != b.Length || (uint)start > (uint)a.Length)
            throw new InvalidDataException("Native plane size mismatch");
        fixed (int* x = a, y = b)
            return FirstChange((uint*)x, (uint*)y, start, a.Length);
    }

    // A single moving minimap pixel or newly visible cell need not force a
    // full-grid hash. Every changed block is still read in full. Recompute
    // the root in order so a fresh snapshot and a long delta run agree.
    // Candidate hashes are private until the complete packet is accepted.
    internal sealed class Blocks
    {
        const int Shift = 9, Size = 1 << Shift;
        const ulong Basis = 1469598103934665603UL, Factor = 1099511628211UL;
        readonly bool[] dirty;
        ulong[] committed, candidate;

        internal Blocks(int length)
        {
            int n = (length + Size - 1) >> Shift;
            dirty = new bool[n];
            committed = new ulong[n];
            candidate = new ulong[n];
        }

        internal void Begin() => Array.Clear(dirty, 0, dirty.Length);

        internal void Change(int start, int count)
        {
            int end = (start + count - 1) >> Shift;
            for (int i = start >> Shift; i <= end; i++) dirty[i] = true;
        }

        internal unsafe ulong Hash(int[] values)
        {
            fixed (int* data = values) return Calculate((uint*)data, values.Length, uint.MaxValue);
        }

        internal unsafe ulong Hash(uint[] values, uint maximum)
        {
            fixed (uint* data = values) return Calculate(data, values.Length, maximum);
        }

        unsafe ulong Calculate(uint* data, int length, uint maximum)
        {
            ulong root = Basis;
            for (int i = 0; i < dirty.Length; i++)
            {
                ulong hash = committed[i];
                if (dirty[i])
                {
                    hash = Basis;
                    int start = i << Shift, end = Math.Min(start + Size, length);
                    for (int j = start; j < end; j++)
                    {
                        uint value = data[j];
                        if (value > maximum) throw new InvalidDataException("Invalid native power count");
                        hash = unchecked((hash ^ value) * Factor);
                    }
                }
                candidate[i] = hash;
                root = unchecked((root ^ hash) * Factor);
            }
            return root;
        }

        internal void Commit()
        {
            var tmp = committed;
            committed = candidate;
            candidate = tmp;
        }
    }
}

// Construct at the common tick -1 boundary, after GridSync.CompareAndApply.
// The original build cursor reads Class53 terrain, DXWorldGrid.Grid placement
// masks and Class52 power. ColonyPower continues to overlay the preview on
// its own display copy. Never run a power sweep or a placement command here.
internal sealed class NativeGrid
{
    const int MaxCells = 1024 * 1024;
    const ulong Basis = 1469598103934665603UL;
    static ulong Mix(ulong h, ulong v) => unchecked((h ^ v) * 1099511628211UL);

    static void Check(bool valid, string reason)
    {
        if (!valid) throw new InvalidDataException("Native grid: " + reason);
    }

    // Sparse updates carry indices in CLR rectangular-array order. A dense
    // change uses the native frame's existing bounded compression. The size
    // always comes from the local grid, never from a count on the wire.
    sealed class Plane
    {
        Array cells;
        readonly bool power;
        readonly int[] indices;
        readonly NativeCells.Blocks blocks;
        uint[] prior, pending;
        byte[] full;
        ulong baseline;
        int staged;
        bool mirrored;
        internal ulong Hash { get; private set; }
        internal bool Changed => staged != 0;

        internal Plane(Array data, bool energy, bool common = false)
        {
            Check((data is uint[,] || data is int[]) && data.Length > 0 && data.Length <= MaxCells &&
                data.GetLowerBound(0) == 0 && (data.Rank == 1 || data.GetLowerBound(1) == 0), "invalid plane");
            cells = data;
            power = energy;
            prior = new uint[data.Length];
            pending = new uint[data.Length];
            indices = new int[Math.Min(4096, data.Length / 2)];
            blocks = new NativeCells.Blocks(data.Length);
            // grid.bin supplies placement to both peers. Energy and minimap
            // colors have no common baseline and start relative to zero.
            if (common) Buffer.BlockCopy(cells, 0, prior, 0, prior.Length * 4);
            mirrored = !common;
            Hash = baseline = Digest(prior, -1);
            blocks.Commit();
        }

        ulong Digest(uint[] values, int count)
        {
            ulong hash = Mix(Mix(Basis, (uint)cells.GetLength(0)), cells.Rank == 1 ? 1u : (uint)cells.GetLength(1));
            blocks.Begin();
            if (count < 0) blocks.Change(0, values.Length);
            else for (int n = 0; n < count; n++) blocks.Change(indices[n], 1);
            // Power cells count overlapping energy transferers. Placement
            // masks and minimap pixels use the full 32-bit range.
            return Mix(hash, blocks.Hash(values, power ? MaxCells : uint.MaxValue));
        }

        internal bool Bound(object grid) => ReferenceEquals(cells, grid);

        // Class52.method_21 swaps the front bitmap with a work buffer.
        internal void Front(int[] colors)
        {
            Check(colors != null && colors.Length == prior.Length, "minimap size changed");
            cells = colors;
        }

        void Dense(BinaryWriter writer, uint[] values)
        {
            full ??= new byte[values.Length * 4];
            Buffer.BlockCopy(values, 0, full, 0, full.Length);
            writer.Write(full);
        }

        internal void WriteFull(BinaryWriter writer)
        {
            writer.Write(-1);
            Dense(writer, prior);
        }

        unsafe int Differences(bool firstOnly)
        {
            // There is a single matching type and both layouts are
            // contiguous from offset zero, checked on construction.
            fixed (uint* original = prior)
            fixed (uint* masks = cells as uint[,])
            fixed (int* colors = cells as int[])
            {
                uint* current = masks != null ? masks : (uint*)colors;
                int count = 0, i = 0, length = prior.Length;
                if (firstOnly) return NativeCells.FirstChange(original, current, 0, length);
                while ((i = NativeCells.FirstChange(original, current, i, length)) < length)
                {
                    if (count == indices.Length) return -1;
                    indices[count++] = i++;
                }
                return count;
            }
        }

        // On a sparse commit keep the two private images identical. A single
        // moving marker then costs only its changed slots, not a second copy
        // of the whole plane. This threshold affects storage only, never the
        // sparse/dense decision on the wire or the set of blocks hashed.
        bool Stage(int count)
        {
            staged = count > prior.Length / 64 ? -1 : count;
            if (count == 0) return false;
            bool reuse = mirrored && staged > 0;
            // A truncated packet, digest failure or write error can abandon
            // this update. A retry must start from the last committed image.
            mirrored = false;
            return reuse;
        }

        unsafe void Gather(int count)
        {
            fixed (uint* masks = cells as uint[,])
            fixed (int* colors = cells as int[])
            {
                uint* current = masks != null ? masks : (uint*)colors;
                for (int n = 0; n < count; n++)
                {
                    int i = indices[n];
                    pending[i] = current[i];
                }
            }
        }

        internal void Write(BinaryWriter writer, bool force)
        {
            int count = force ? -1 : Differences(false);
            if (Stage(count)) Gather(count);
            else if (Changed) Buffer.BlockCopy(cells, 0, pending, 0, pending.Length * 4);
            Hash = Changed ? Digest(pending, count) : baseline;
            writer.Write(count);
            if (count < 0) Dense(writer, pending);
            for (int n = 0; n < count; n++)
            {
                int index = indices[n];
                writer.Write(index);
                writer.Write(pending[index]);
            }
        }

        internal void Read(BinaryReader reader, bool force)
        {
            int count = reader.ReadInt32();
            Check(count == -1 || (!force && count >= 0 && count <= indices.Length), "invalid change count");
            bool reuse = Stage(count);
            if (count < 0)
            {
                full ??= new byte[pending.Length * 4];
                for (int offset = 0; offset < full.Length;)
                {
                    int n = reader.Read(full, offset, full.Length - offset);
                    if (n == 0) throw new EndOfStreamException();
                    offset += n;
                }
                Buffer.BlockCopy(full, 0, pending, 0, full.Length);
            }
            else if (count > 0)
            {
                if (!reuse) Array.Copy(prior, pending, pending.Length);
                int previous = -1;
                for (int n = 0; n < count; n++)
                {
                    int index = reader.ReadInt32();
                    Check(index > previous && index < pending.Length, "invalid cell index");
                    indices[n] = index;
                    pending[index] = reader.ReadUInt32();
                    previous = index;
                }
            }
            Hash = Changed ? Digest(pending, count) : baseline;
        }

        internal bool Commit(bool display)
        {
            if (Changed)
            {
                if (staged > 0)
                {
                    for (int n = 0; n < staged; n++)
                    {
                        int i = indices[n];
                        prior[i] = pending[i];
                    }
                    mirrored = true;
                }
                else
                {
                    var tmp = prior;
                    prior = pending;
                    pending = tmp;
                }
                blocks.Commit();
                baseline = Hash;
            }
            if (!display) return false;
            // Keep the same array references used by the native path finder,
            // minimap and preview. A local spawn/retirement can also touch
            // masks even when the authoritative plane has not changed.
            // If the wire is quiet the scan has already verified the prefix.
            // Restore the entire remaining suffix, including unrelated edits.
            int first = Changed ? 0 : Differences(true);
            if (first == prior.Length) return false;
            Buffer.BlockCopy(prior, first * 4, cells, first * 4, (prior.Length - first) * 4);
            return true;
        }
    }

    readonly FieldInfo energySystem = G.F("Class52::class52_0");
    readonly FieldInfo colors = G.F("Class52::int_3");
    readonly FieldInfo redrawMarkers = G.F("Class52::bool_0");
    readonly FieldInfo energy = G.F("Class52::uint_0");
    readonly FieldInfo revision = G.F("Class52::uint_1");
    readonly FieldInfo redraw = G.F("Class52::bool_3");
    readonly FieldInfo resources = G.F("Class53::class53_0");
    readonly FieldInfo terrain = G.F("Class53::zxterrainResourceType_0");
    readonly PropertyInfo placement = typeof(DXWorldGrid).GetProperty("Grid",
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
    readonly object system, resourceSystem;
    readonly Array tiles;
    readonly Plane power, occupied, markers;
    readonly ulong terrainHash;
    readonly Func<uint> readRevision;
    readonly Action<uint> writeRevision;
    static readonly object Dirty = true;
    readonly Func<object, bool> consumeMarkers;
    long last = -1, acknowledged = -1;
    uint lastNumber;
    int colorSwaps, colorChanges, colorUploads, powerChanges, occupancyChanges;
    bool reading;
    internal ulong Digest { get; private set; }

    internal NativeGrid()
    {
        Check(energySystem?.IsStatic == true && resources?.IsStatic == true &&
            colors?.FieldType == typeof(int[]) && !colors.IsStatic &&
            redrawMarkers?.FieldType == typeof(bool) && !redrawMarkers.IsStatic &&
            energy?.FieldType == typeof(uint[,]) && revision?.FieldType == typeof(uint) &&
            redraw?.FieldType == typeof(bool) && !energy.IsStatic && !revision.IsStatic && !redraw.IsStatic &&
            placement?.PropertyType == typeof(uint[,]) && terrain != null && !terrain.IsStatic &&
            terrain.FieldType == G.T("ZX.ZXTerrainResourceType").MakeArrayType(2), "unsupported grid layout");
        system = energySystem.GetValue(null);
        resourceSystem = resources.GetValue(null);
        Check(system != null && resourceSystem != null && GridSync.ResourcesFrozen, "missing common grid.bin");
        // Compare against the live revision even on a quiet frame. A cached
        // value would miss local changes, while GetValue boxes every tick.
        var field = Expression.Field(Expression.Constant(system), revision);
        readRevision = Expression.Lambda<Func<uint>>(field).Compile();
        var value = Expression.Parameter(typeof(uint));
        writeRevision = revision.IsInitOnly ? n => revision.SetValue(system, n) :
            Expression.Lambda<Action<uint>>(Expression.Assign(field, value), value).Compile();
        tiles = (Array)terrain.GetValue(resourceSystem);
        Check(tiles != null && tiles.Length > 0 && tiles.Length <= MaxCells, "missing terrain");
        // Resource writes from visuals are already suppressed by GridSync.
        // Hash the shared terrain once instead of enumerating boxed enums
        // on every frame. A resync or new level needs a fresh instance.
        terrainHash = Mix(Mix(GridSync.ResourceHash(), (uint)tiles.GetLength(0)), (uint)tiles.GetLength(1));
        power = new Plane((uint[,])energy.GetValue(system), true);
        occupied = new Plane((uint[,])placement.GetValue(null), false, true);
        markers = new Plane((int[])colors.GetValue(system), false);
        if (ReplayClock.Native && !ReplayClock.NativeSeat &&
            Environment.GetEnvironmentVariable("TABMP_NATIVE_MINIMAP") != "0")
            consumeMarkers = MarkerConsumer();
        Digest = State(0);
    }

    // The original OMiniMap clears this UI flag after uploading int_3.
    // Without a renderer the producer waits indefinitely to swap again.
    // Preserve its scheduling and visibility tests. Never invoke the map
    // producer here or change either bitmap, fog flags or simulation state.
    static Func<object, bool> MarkerConsumer()
    {
        var arg = Expression.Parameter(typeof(object));
        var map = Expression.Convert(arg, G.T("Class52"));
        var dirty = Expression.Call(map, G.M("Class52::get_LayerEntitiesUpdated"));
        var clear = Expression.Call(map, G.M("Class52::set_LayerEntitiesUpdated"), Expression.Constant(false));
        var consume = Expression.Condition(dirty, Expression.Block(clear, Expression.Constant(true)), Expression.Constant(false));
        return Expression.Lambda<Func<object, bool>>(consume, arg).Compile();
    }

    internal void Published(long tick)
    {
        Check(!reading && tick >= 0 && tick == last, "unknown publication");
        if (acknowledged == tick) return;
        acknowledged = tick;
        if (consumeMarkers != null && consumeMarkers(system)) colorUploads++;
    }

    ulong State(uint number) => Mix(Mix(Mix(Mix(terrainHash, power.Hash), occupied.Hash), markers.Hash), number);

    void Begin(long tick, bool display)
    {
        Check(tick >= 0 && (last == -1 || tick == last + 1 && reading == display), "missing or reordered tick");
        Check(GridSync.ResourcesFrozen && ReferenceEquals(system, energySystem.GetValue(null)) &&
            ReferenceEquals(resourceSystem, resources.GetValue(null)) && ReferenceEquals(tiles, terrain.GetValue(resourceSystem)) &&
            power.Bound(energy.GetValue(system)) && occupied.Bound(placement.GetValue(null)), "grid changed within level");
        int[] front = (int[])colors.GetValue(system);
        if (!display && !markers.Bound(front)) colorSwaps++;
        markers.Front(front);
        reading = display;
    }

    // EventOnUpdate is intentionally not pumped on a replica. Only call
    // the two display methods that read the shadow map and set scene-object
    // opacity / visibility. Preserve the native per-entity IA staggering.
    static class Visibility
    {
        const string Name = "ZX.Components.CInvisibleWhenNotWatched";
        static readonly Type component = G.T(Name);
        static readonly Action<DXComponent> Init = Bind("method_0"), Fade = Bind("method_1");
        static readonly Func<bool> HideWhileUnwatched = Policy();

        static Func<bool> Policy()
        {
            const string extension = "ZX.GameSystems.ZXLevelExtension::";
            var level = Expression.Call(G.M(extension + "smethod_0"));
            var policy = Expression.Call(level, G.M(extension + "get_HideEnemiesIfNotWatched"));
            return Expression.Lambda<Func<bool>>(policy).Compile();
        }

        static Action<DXComponent> Bind(string method)
        {
            var item = Expression.Parameter(typeof(DXComponent));
            var call = Expression.Call(Expression.Convert(item, component), G.M(Name + "::" + method));
            return Expression.Lambda<Action<DXComponent>>(call, item).Compile();
        }

        internal static void Refresh(bool first)
        {
            // On maps without this rule OnSceneAdded schedules component
            // removal. Never run Fade while that callback is still pending.
            if (!HideWhileUnwatched()) return;
            var items = DXGame.Current.ComponentsOfType(component);
            // When the engine returns its live per-type HashSet, use the
            // struct enumerator in the original order. Never cache membership
            // or bypass a custom enumerable's implementation.
            if (items.GetType() == typeof(HashSet<DXComponent>))
            {
                foreach (var item in (HashSet<DXComponent>)items) RefreshItem(item, first);
            }
            else foreach (DXComponent item in items) RefreshItem(item, first);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void RefreshItem(DXComponent item, bool first)
        {
            var entity = item?.Entity;
            if (entity == null || entity.Disposed || entity.SceneObject == null) return;
            if (first) Init(item);
            Fade(item);
        }
    }

    void Commit(long tick, uint number)
    {
        bool changed = power.Commit(reading);
        occupied.Commit(reading);
        bool repaint = markers.Commit(reading);
        if (reading)
        {
            bool newer = readRevision() != number;
            if (newer) writeRevision(number);
            if (changed || newer) redraw.SetValue(system, Dirty);
            if (repaint) redrawMarkers.SetValue(system, Dirty);
            Visibility.Refresh(last < 0);
        }
        else
        {
            if (power.Changed) powerChanges++;
            if (occupied.Changed) occupancyChanges++;
            if (markers.Changed) colorChanges++;
            if (tick == 120 || tick == 900)
                Log.Info($"NATIVE GRID tick={tick} markerSwaps={colorSwaps} markerChanges={colorChanges} " +
                    $"markerDirty={redrawMarkers.GetValue(system)} markerConsumed={colorUploads} " +
                    $"markerConsumer={consumeMarkers != null} energyChanges={powerChanges} occupancyChanges={occupancyChanges}");
        }
        Digest = State(number);
        lastNumber = number;
        last = tick;
    }

    internal void Write(BinaryWriter writer, long tick)
    {
        Begin(tick, false);
        uint number = readRevision();
        bool full = last < 0 && tick > 0;
        writer.Write(full ? ~tick : tick);
        writer.Write(full ? terrainHash : Digest);
        writer.Write(number);
        power.Write(writer, full);
        occupied.Write(writer, full);
        markers.Write(writer, full);
        writer.Write(State(number));
        Commit(tick, number);
    }

    // A new receiver knows the common terrain, but not the current masks.
    // Use the last committed image only. No reads of live engine arrays,
    // cursor movement or replacement of the running stream's delta base.
    internal void WriteFull(BinaryWriter writer, long tick)
    {
        Check(!reading && tick >= 0 && tick == last, "no committed grid for this tick");
        writer.Write(~tick);
        writer.Write(terrainHash);
        writer.Write(lastNumber);
        power.WriteFull(writer);
        occupied.WriteFull(writer);
        markers.WriteFull(writer);
        writer.Write(Digest);
    }

    internal void Read(BinaryReader reader, long tick)
    {
        Begin(tick, true);
        long stamp = reader.ReadInt64();
        bool full = stamp < 0;
        Check((full ? last < 0 && stamp == ~tick : stamp == tick) &&
            reader.ReadUInt64() == (full ? terrainHash : Digest), "wrong tick or base terrain");
        uint number = reader.ReadUInt32();
        power.Read(reader, full);
        occupied.Read(reader, full);
        markers.Read(reader, full);
        Check(reader.ReadUInt64() == State(number), "grid digest mismatch");
        Commit(tick, number);
    }
}
