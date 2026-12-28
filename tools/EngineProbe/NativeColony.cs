using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

// Per stream, on the engine thread after the authority tick or before the
// private view's HUD update. No entity logic, command callbacks or save code.
internal sealed class NativeColony
{
    const int MaxCells = 1024 * 1024, MaxResearch = 4096;
    const int MaxTemplates = 1024;
    const byte Version = 7;
    const ulong Basis = 1469598103934665603UL;
    static ulong Mix(ulong hash, int n) => unchecked((hash ^ (uint)n) * 1099511628211UL);

    [StructLayout(LayoutKind.Explicit)]
    struct Income
    {
        [FieldOffset(0)] public float Value;
        [FieldOffset(0)] public int Bits;
    }

    static void Check(bool valid, string reason)
    {
        if (!valid) throw new InvalidDataException("Native colony: " + reason);
    }

    // The writable ZXLevelState economy values. The wire contains a bit mask,
    // never a field name or type. Deliberately omit int_40 (Steam), int_45
    // (local pause time), camera, selection and all mode flags.
    static FieldInfo[] ColonyFields()
    {
        int[] indices = {
            2, 3, 4, 5, 6,                          // stocks
            7, 8, 10, 11, 12, 13, 14, 15,          // population, capacity, supply, consumption
            16, 17, 18, 19,                        // command center income and bonuses
            20, 21, 22, 23, 24, 25, 26,            // reservations
            27, 28, 29, 30, 31, 32, 33,            // deficits, costs, markets
            34, 35, 36, 37, 38,                    // production
            39, 41, 42, 43, 44                     // deaths, infections, peak population
        };
        var fields = new FieldInfo[indices.Length + 1];
        for (int i = 0; i < fields.Length; i++)
        {
            bool income = i == indices.Length;
            string field = income ? "float_0" : "int_" + indices[i];
            var f = G.F("ZX.ZXLevelState::" + field);
            Check(f != null && !f.IsStatic && !f.IsInitOnly && f.DeclaringType == Hud.LevelStateType &&
                f.FieldType == (income ? typeof(float) : typeof(int)), "unsupported economy field " + field);
            fields[i] = f;
        }
        return fields;
    }

    // The outer frame supplies DXGame.GameTime before Read. Verify the
    // actual derived HUD clock on both engines, without setting any timers.
    static MethodInfo[] ClockFields()
    {
        string[] names = { "GameTimeInt", "GameTimeInSeconds", "ColonyDays", "ColonyHours", "ColonyMinutes", "ColonyHourOfDay" };
        var getters = new MethodInfo[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            var getter = G.M("ZX.ZXLevelState::get_" + names[i]);
            Check(getter != null && getter.ReturnType == typeof(int) && getter.GetParameters().Length == 0,
                "unsupported clock " + names[i]);
            getters[i] = getter;
        }
        return getters;
    }

    static readonly FieldInfo[] fields = ColonyFields();
    static readonly MethodInfo[] clocks = ClockFields();
    static readonly object BoxedTrue = true;
    static readonly Action<object, int[]> CaptureValues = BuildCapture();
    static readonly Action<object, int[], int[]> ApplyValues = BuildApply();

    // Scene loading computes these three totals from the machine's temporary
    // terrain. StateSync and GridSync then restore the shared buildings and
    // cells, but the level totals stay stale until the first simulation tick.
    // A seat never simulates that tick. Seed its caches before showing the HUD
    // without calling method_53, changing stocks, or writing to a game save.
    static class Opening
    {
        internal const string Key = "nativeopening";
        internal const int MaxBytes = 1024 * 1024;
        internal static readonly FieldInfo[] Totals = {
            Total("int_10"), // food supply before consumption (method_21)
            Total("int_33"), // MaxGoldByExportingExcedents
            Total("int_34")  // WoodProduction
        };

        static FieldInfo Total(string name)
        {
            var field = G.F("ZX.ZXLevelState::" + name);
            Check(field?.FieldType == typeof(int) && Array.IndexOf(fields, field) >= 0,
                "unsupported opening total " + name);
            return field;
        }

        internal static List<string> Header(string path, out int index)
        {
            var file = new FileInfo(path);
            Check(file.Length > 0 && file.Length <= MaxBytes &&
                (file.Attributes & FileAttributes.ReparsePoint) == 0, "invalid opening header");
            var lines = new List<string>(File.ReadAllLines(path));
            index = -1;
            for (int i = 0; i < lines.Count; ++i)
            {
                int equal = lines[i].IndexOf('=');
                string key = equal < 0 ? lines[i] : lines[i].Substring(0, equal);
                if (!string.Equals(key.Trim(), Key, StringComparison.OrdinalIgnoreCase)) continue;
                Check(index < 0 && equal >= 0 && key == Key, "invalid or duplicate opening totals");
                index = i;
            }
            return lines;
        }
    }

    // room.py copies the input into world-0 before starting the engine. Only
    // that private copy goes into StartingWorld and all subsequent seat ZIPs.
    internal static void PublishOpening(string directory)
    {
        Check(new DirectoryInfo(directory).Name == "world-0", "expected a private authority world");
        string path = Path.Combine(directory, "header.txt");
        var lines = Opening.Header(path, out int index);
        object state = Hud.LevelState();
        Check(state != null, "missing opening level");
        string line = Opening.Key + "=1";
        foreach (var field in Opening.Totals)
            line += "," + ((int)field.GetValue(state)).ToString(CultureInfo.InvariantCulture);
        if (index < 0) lines.Add(line);
        else lines[index] = line; // A copied prior run can carry its own, now stale totals.
        string text = string.Join("\r\n", lines) + "\r\n";
        Check(System.Text.Encoding.UTF8.GetByteCount(text) <= Opening.MaxBytes, "opening header too large");
        File.WriteAllText(path, text);
    }

    internal static bool RestoreOpening(string directory)
    {
        var lines = Opening.Header(Path.Combine(directory, "header.txt"), out int index);
        if (index < 0) return false; // Older rooms still receive a complete tick-zero packet.
        string[] parts = lines[index].Substring(Opening.Key.Length + 1).Split(',');
        var values = new int[Opening.Totals.Length];
        Check(parts.Length == values.Length + 1 && parts[0] == "1", "unsupported opening totals");
        for (int i = 0; i < values.Length; ++i)
            Check(int.TryParse(parts[i + 1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                    out values[i]) && values[i].ToString(CultureInfo.InvariantCulture) == parts[i + 1],
                "malformed opening total");
        object state = Hud.LevelState();
        Check(state != null, "missing opening level");
        for (int i = 0; i < values.Length; ++i) Opening.Totals[i].SetValue(state, values[i]);
        return true;
    }

    // The Silent Beholder and scripted map events can reveal the world
    // without changing a single cell. Preserve the three original switches
    // independently, including a partially built wonder and its cancellation.
    const byte FullMap = 1, Shadows = 2, Fog = 4;
    static readonly FieldInfo showMap = G.F("ZX.ZXLevelState::bool_3"),
        shadowEnabled = G.F("Class52::bool_4"), fogEnabled = G.F("Class52::bool_5");
    static readonly Func<object, object, byte> CaptureView = BuildView();

    static Func<object, object, byte> BuildView()
    {
        var state = Expression.Parameter(typeof(object));
        var map = Expression.Parameter(typeof(object));
        Expression Bit(Expression target, Type type, FieldInfo field, int bit)
        {
            Check(field?.DeclaringType == type && !field.IsStatic && !field.IsInitOnly &&
                field.FieldType == typeof(bool), "unsupported visibility switch");
            return Expression.Condition(Expression.Field(Expression.Convert(target, type), field),
                Expression.Constant(bit), Expression.Constant(0));
        }
        var system = G.T("Class52");
        var flags = Expression.Or(Bit(state, Hud.LevelStateType, showMap, FullMap),
            Expression.Or(Bit(map, system, shadowEnabled, Shadows), Bit(map, system, fogEnabled, Fog)));
        return Expression.Lambda<Func<object, object, byte>>(Expression.Convert(flags, typeof(byte)), state, map).Compile();
    }

    // The same whitelisted readers run on every authority and seat tick.
    // Compile once to avoid reflection boxing each scalar and clock on the
    // game thread. Keep the clock values after the wire mask's scalars.
    static Action<object, int[]> BuildCapture()
    {
        var source = Expression.Parameter(typeof(object));
        var dest = Expression.Parameter(typeof(int[]));
        var state = Expression.Convert(source, Hud.LevelStateType);
        var lines = new Expression[fields.Length + clocks.Length];
        for (int i = 0; i < lines.Length; i++)
        {
            Expression value;
            if (i >= fields.Length) value = Expression.Call(state, clocks[i - fields.Length]);
            else
            {
                value = Expression.Field(state, fields[i]);
                if (i == fields.Length - 1)
                    value = Expression.Call(typeof(NativeColony).GetMethod(nameof(IncomeBits),
                        BindingFlags.Static | BindingFlags.NonPublic), value);
            }
            lines[i] = Expression.Assign(Expression.ArrayAccess(dest, Expression.Constant(i)), value);
        }
        return Expression.Lambda<Action<object, int[]>>(Expression.Block(lines), source, dest).Compile();
    }

    static int IncomeBits(float value) => new Income { Value = value }.Bits;
    static float IncomeValue(int bits) => new Income { Bits = bits }.Value;

    // Match the HUD's live values, including the exact bits of the float.
    // Only update fields in the same ordered whitelist as the reader.
    static Action<object, int[], int[]> BuildApply()
    {
        var dest = Expression.Parameter(typeof(object));
        var before = Expression.Parameter(typeof(int[]));
        var after = Expression.Parameter(typeof(int[]));
        var state = Expression.Convert(dest, Hud.LevelStateType);
        var lines = new Expression[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            var index = Expression.Constant(i);
            Expression bits = Expression.ArrayIndex(after, index);
            Expression value = bits;
            if (i == fields.Length - 1)
                value = Expression.Call(typeof(NativeColony).GetMethod(nameof(IncomeValue),
                    BindingFlags.Static | BindingFlags.NonPublic), bits);
            lines[i] = Expression.IfThen(Expression.NotEqual(Expression.ArrayIndex(before, index), bits),
                Expression.Assign(Expression.Field(state, fields[i]), value));
        }
        return Expression.Lambda<Action<object, int[], int[]>>(Expression.Block(lines), dest, before, after).Compile();
    }

    readonly FieldInfo research = G.F("ZX.ZXLevelState::dictionary_2");
    readonly FieldInfo produced = G.F("ZX.ZXLevelState::dictionary_7");
    readonly FieldInfo fogSystem = G.F("Class52::class52_0");
    readonly FieldInfo visible = G.F("Class52::int_4"), explored = G.F("Class52::int_5");
    readonly FieldInfo savedFog = G.F("ZX.ZXLevelState::int_0");
    readonly FieldInfo dirtyShadow = G.F("Class52::bool_1"), dirtyFog = G.F("Class52::bool_2");
    // The section size excludes its leading int. An alternating layer is
    // the worst case: one zero skip, one unit run and one int per cell.
    // Longer varints always consume enough cells to pay for their bytes,
    // including a trailing skip. Both layers can be dense on a late return.
    // At MaxCells this is just over 12 MiB. NativeWorld still bounds the
    // entire raw world and its compressed live or checkpoint packet.
    static int SectionLimit(int cells) =>
        sizeof(byte) + sizeof(int) + sizeof(float) + // optional final score
        3 * sizeof(byte) + 4 * sizeof(long) + sizeof(int) + fields.Length * sizeof(int) +
        2 * sizeof(ushort) + MaxResearch * (2 * sizeof(int)) + MaxTemplates * (sizeof(ulong) + sizeof(int)) +
        2 * cells * (2 * sizeof(byte) + sizeof(int));

    readonly MemoryStream packet;
    readonly BinaryReader input;
    readonly BinaryWriter output;
    readonly int[] actual;
    object level, system;
    int[] sight, history;
    Dictionary<int, int> completed;
    Dictionary<ulong, int> created;
    State last, next;
    Layer currentView, exploration;
    int sightChanges, explorationChanges;
    long previousTick = -1;
    bool reading;
    internal ulong Digest { get; private set; }
    internal string Result { get; private set; }

    internal NativeColony()
    {
        actual = new int[fields.Length + clocks.Length];
        // Retain the high-water buffer, without reserving a dense map on
        // every new stream. Sparse frames reuse the same storage.
        packet = new MemoryStream(16 * 1024);
        input = new BinaryReader(packet);
        output = new BinaryWriter(packet);
        Check(research?.FieldType == typeof(Dictionary<int, int>) && !research.IsStatic &&
            produced?.FieldType == typeof(Dictionary<ulong, int>) && !produced.IsStatic &&
            fogSystem != null && fogSystem.IsStatic && visible?.FieldType == typeof(int[]) &&
            explored?.FieldType == typeof(int[]) && savedFog?.FieldType == typeof(int[]) &&
            !visible.IsStatic && !explored.IsStatic && !savedFog.IsStatic &&
            dirtyShadow?.FieldType == typeof(bool) && dirtyFog?.FieldType == typeof(bool) &&
            !dirtyShadow.IsStatic && !dirtyFog.IsStatic, "unsupported visibility or research layout");
    }

    sealed class State
    {
        internal readonly int[] Values;
        internal byte Outcome, View;
        internal int? Score;
        internal float? Factor;
        internal int[] Research; // sorted (command ID, completion count) pairs, immutable between changes
        internal KeyValuePair<ulong, int>[] Created;
        internal State(int n) { Values = new int[n]; }
    }

    // Reuse the immutable baseline and digest on ticks without a visibility
    // update. A malformed packet can only modify Pending, never Prior.
    sealed class Layer
    {
        internal int[] Prior, Pending;
        internal bool Changed;
        internal int[] Current => Changed ? Pending : Prior;
        readonly NativeCells.Blocks blocks;
        ulong baseline, candidate;
        struct CellRange { internal int Start, End; }
        readonly CellRange[] spans = new CellRange[1024];
        int used, covered;
        bool mirrored = true;

        internal Layer(int cells)
        {
            Prior = new int[cells];
            Pending = new int[cells];
            blocks = new NativeCells.Blocks(cells);
        }

        // A sparse commit leaves the two private arrays identical, so both
        // sender and receiver can reuse unchanged cells in the next Pending.
        internal bool Begin()
        {
            Changed = false;
            used = covered = 0;
            return mirrored;
        }

        internal void Change(int start, int count)
        {
            if (!Changed)
            {
                blocks.Begin();
                Changed = true;
                // A failed read or write may leave only part of a frame in
                // Pending. Until commit, a retry must rebuild unchanged cells.
                mirrored = false;
            }
            blocks.Change(start, count);
            // Track runs only for copying. Keep the original run boundaries
            // on the wire and in the hash. Dense changes use the normal swap.
            if (used < 0) return;
            int end = start + count;
            if (used > 0 && start <= spans[used - 1].End + 16)
            {
                covered += end - spans[used - 1].End;
                spans[used - 1].End = end;
            }
            else
            {
                if (used == spans.Length) { used = -1; return; }
                spans[used++] = new CellRange { Start = start, End = end };
                covered += count;
            }
            if (covered > Prior.Length / 8) used = -1;
        }

        void CopySpans(int[] source, int[] dest)
        {
            for (int i = 0; i < used; i++)
            {
                int start = spans[i].Start, count = spans[i].End - start;
                if (count == 1) dest[start] = source[start];
                else Array.Copy(source, start, dest, start, count);
            }
        }

        internal void Capture(int[] data, bool reuse)
        {
            if (!Changed) return;
            if (reuse && used > 0) CopySpans(data, Pending);
            else Array.Copy(data, Pending, data.Length);
        }

        internal ulong Include(ulong hash)
        {
            candidate = Changed ? blocks.Hash(Pending) : baseline;
            return unchecked((hash ^ candidate) * 1099511628211UL);
        }

        internal void Commit()
        {
            if (!Changed) return;
            baseline = candidate;
            blocks.Commit();
            if (used > 0)
            {
                CopySpans(Pending, Prior);
                mirrored = true;
                return;
            }
            var temp = Prior;
            Prior = Pending;
            Pending = temp;
        }
    }

    bool First => previousTick < 0;

    void Bind(long tick, bool read)
    {
        Check(Result == null && tick >= 0 && (First || tick == previousTick + 1 && read == reading),
            "missing, reordered or post-game tick");
        object state = Hud.LevelState(), fog = fogSystem.GetValue(null);
        Check(state != null && fog != null, "missing level or fog system");
        // OnFinishUpdate swaps int_4 with the working buffer. Never cache
        // the authority's front buffer across ticks or touch its back buffer.
        sight = (int[])visible.GetValue(fog);
        history = (int[])explored.GetValue(fog);
        completed = (Dictionary<int, int>)research.GetValue(state);
        created = (Dictionary<ulong, int>)produced.GetValue(state);
        Check(sight != null && history != null && sight.Length > 0 && sight.Length <= MaxCells &&
            sight.Length == history.Length && !ReferenceEquals(sight, history), "invalid visibility layers");
        Check(completed != null && completed.Count <= MaxResearch, "invalid research collection");
        Check(created == null || created.Count <= MaxTemplates, "invalid production statistics");
        if (last == null)
        {
            level = state;
            system = fog;
            reading = read;
            last = new State(fields.Length);
            next = new State(fields.Length);
            currentView = new Layer(sight.Length);
            exploration = new Layer(sight.Length);
            Log.Info($"NATIVE COLONY cells={sight.Length} sight={Range(sight)} explored={Range(history)} " +
                $"sharedFog={ReferenceEquals(savedFog.GetValue(state), history)} research={completed.Count}");
        }
        Check(ReferenceEquals(level, state) && ReferenceEquals(system, fog) && reading == read &&
            currentView.Prior.Length == sight.Length, "level changed within stream");
    }

    static string Range(int[] data)
    {
        int min = data[0], max = min;
        foreach (int value in data) { min = Math.Min(min, value); max = Math.Max(max, value); }
        return $"{min:X8}..{max:X8}";
    }

    static void Validate(int[] values)
    {
        for (int i = 0; i < values.Length - 1; i++)
            Check(values[i] >= -1000000000 && values[i] <= 1000000000, "economy value out of range");
        float income = new Income { Bits = values[values.Length - 1] }.Value;
        Check(income >= -1000000000f && income <= 1000000000f, "invalid income");
    }

    bool SameResearch(int[] pairs)
    {
        if (pairs == null || completed.Count * 2 != pairs.Length) return false;
        for (int i = 0; i < pairs.Length; i += 2)
            if (!completed.TryGetValue(pairs[i], out int n) || n != pairs[i + 1]) return false;
        return true;
    }

    static void CheckResearch(int id, int count)
    {
        Check(count > 0 && count <= MaxCells, "invalid completion count");
        object command = Hud.CommandFromId(id);
        Check(command != null && (int)Hud.Cmd_ID.GetValue(command) == id, "unknown command ID");
    }

    void WriteResearch()
    {
        if (!First && SameResearch(last.Research))
        {
            next.Research = last.Research;
            output.Write(ushort.MaxValue);
            return;
        }
        int n = completed.Count;
        output.Write((ushort)n);
        int[] keys = new int[n];
        completed.Keys.CopyTo(keys, 0);
        Array.Sort(keys);
        next.Research = new int[n * 2];
        for (int i = 0; i < n; i++)
        {
            int id = keys[i], count = completed[id];
            CheckResearch(id, count);
            output.Write(next.Research[2 * i] = id);
            output.Write(next.Research[2 * i + 1] = count);
        }
    }

    void ReadResearch()
    {
        int n = input.ReadUInt16();
        if (n == ushort.MaxValue && !First) { next.Research = last.Research; return; }
        Check(n <= MaxResearch, "invalid research size");
        next.Research = new int[2 * n];
        for (int i = 0; i < n; i++)
        {
            int id = input.ReadInt32(), count = input.ReadInt32();
            Check(i == 0 || id > next.Research[2 * i - 2], "duplicate or unsorted research");
            CheckResearch(id, count);
            next.Research[2 * i] = id;
            next.Research[2 * i + 1] = count;
        }
    }

    // The native statistics panel counts created templates separately
    // from the live set. A destroyed building or fallen soldier still
    // counts. Never invoke an entity factory or replay a completion.
    bool SameCreated(KeyValuePair<ulong, int>[] values)
    {
        if (values == null || values.Length != (created?.Count ?? 0)) return false;
        foreach (var pair in values)
            if (!created.TryGetValue(pair.Key, out int count) || count != pair.Value) return false;
        return true;
    }

    static KeyValuePair<ulong, int> Production(ulong id, int count)
    {
        Check(count >= 0 && count <= 1000000000 && DXProject.Current.EntityTemplates.TryGetValue(id, out var template) &&
            template != null && template.ID == id, "invalid production template");
        return new KeyValuePair<ulong, int>(id, count);
    }

    void WriteCreated()
    {
        if (!First && SameCreated(last.Created))
        {
            next.Created = last.Created;
            output.Write(ushort.MaxValue);
            return;
        }
        int count = created?.Count ?? 0;
        output.Write((ushort)count);
        next.Created = new KeyValuePair<ulong, int>[count];
        if (count == 0) return;
        var keys = new ulong[count];
        created.Keys.CopyTo(keys, 0);
        Array.Sort(keys);
        for (int i = 0; i < count; i++)
        {
            var pair = Production(keys[i], created[keys[i]]);
            output.Write(pair.Key);
            output.Write(pair.Value);
            next.Created[i] = pair;
        }
    }

    void ReadCreated()
    {
        int count = input.ReadUInt16();
        if (count == ushort.MaxValue && !First) next.Created = last.Created;
        else
        {
            Check(count <= MaxTemplates, "invalid production statistics length");
            next.Created = new KeyValuePair<ulong, int>[count];
            for (int i = 0; i < count; i++)
            {
                ulong id = input.ReadUInt64();
                Check(i == 0 || id > next.Created[i - 1].Key, "duplicate or unsorted production template");
                next.Created[i] = Production(id, input.ReadInt32());
            }
        }
        Check(created != null || next.Created.Length == 0, "missing production statistics");
    }

    void WriteNumber(int n)
    {
        while (n >= 128)
        {
            output.Write((byte)((n & 127) | 128));
            n >>= 7;
        }
        output.Write((byte)n);
    }

    int ReadNumber(int limit)
    {
        int n = 0;
        for (int shift = 0; shift <= 14; shift += 7)
        {
            int b = input.ReadByte();
            n |= (b & 127) << shift;
            if (b < 128)
            {
                Check(n <= limit && (shift == 0 || b != 0), "invalid visibility span");
                return n;
            }
        }
        throw new InvalidDataException("Native colony: oversized visibility span");
    }

    // Count unchanged cells, then a run of identical changed cells. The
    // first packet covers every cell even when the initial save differs.
    void WriteLayer(int[] data, Layer layer)
    {
        int[] prior = layer.Prior;
        bool first = First;
        bool reuse = layer.Begin();
        int i = 0;
        while (i < data.Length)
        {
            int begin = i;
            if (!first) i = NativeCells.FirstChange(prior, data, i);
            WriteNumber(i - begin);
            if (i == data.Length) break;
            begin = i;
            int value = data[i++];
            while (i < data.Length && data[i] == value && (first || prior[i] != value)) i++;
            layer.Change(begin, i - begin);
            WriteNumber(i - begin);
            output.Write(value);
        }
        layer.Capture(data, reuse);
    }

    void ReadLayer(Layer layer)
    {
        int[] target = layer.Pending;
        bool reuse = layer.Begin();
        int i = 0;
        while (i < target.Length)
        {
            int skip = ReadNumber(First ? 0 : target.Length - i);
            if (skip == target.Length) return;
            if (skip > 0)
            {
                if (!reuse) Array.Copy(layer.Prior, i, target, i, skip);
                i += skip;
            }
            if (i == target.Length) break;
            int run = ReadNumber(target.Length - i);
            Check(run > 0, "empty visibility run");
            layer.Change(i, run);
            int value = input.ReadInt32();
            for (int end = i + run; i < end; i++) target[i] = value;
        }
    }

    ulong StateDigest()
    {
        ulong hash = Basis;
        hash = Mix(hash, next.Outcome);
        if (next.Outcome != 0)
        {
            hash = Mix(hash, next.Score.HasValue ? 1 : 0);
            if (next.Score.HasValue)
            {
                hash = Mix(hash, next.Score.Value);
                hash = Mix(hash, new Income { Value = next.Factor.Value }.Bits);
            }
        }
        hash = Mix(hash, next.View);
        for (int i = fields.Length; i < actual.Length; i++) hash = Mix(hash, actual[i]);
        foreach (int value in next.Values) hash = Mix(hash, value);
        hash = Mix(hash, next.Research.Length);
        foreach (int value in next.Research) hash = Mix(hash, value);
        hash = Mix(hash, next.Created.Length);
        foreach (var pair in next.Created)
        {
            hash = Mix(hash, unchecked((int)pair.Key));
            hash = Mix(hash, unchecked((int)(pair.Key >> 32)));
            hash = Mix(hash, pair.Value);
        }
        hash = Mix(hash, sight.Length);
        return exploration.Include(currentView.Include(hash));
    }

    void Advance(long tick, ulong hash)
    {
        Result = NativeEnd.Result(next.Outcome);
        if (reading && (First || Result != null)) NativeEnd.Remember(Result, level, next.Score, next.Factor);
        if (!reading)
        {
            if (currentView.Changed) sightChanges++;
            if (exploration.Changed) explorationChanges++;
            if (tick == 120 || tick == 900)
                Log.Info($"NATIVE VISIBILITY tick={tick} sightChanges={sightChanges} explorationChanges={explorationChanges}");
        }
        previousTick = tick;
        Digest = hash;
        currentView.Commit();
        exploration.Commit();
        State prior = last;
        last = next;
        next = prior;
    }

    internal void Write(BinaryWriter writer, long tick)
    {
        Bind(tick, false);
        packet.Position = 0;
        CaptureValues(level, actual);
        Array.Copy(actual, next.Values, fields.Length);
        Validate(next.Values);
        output.Write(Version);
        output.Write(tick);
        output.Write(Digest);
        next.Outcome = NativeEnd.Capture(level);
        output.Write(next.Outcome);
        if (next.Outcome != 0)
        {
            (next.Score, next.Factor) = NativeEnd.Score(level, next.Outcome == 1);
            output.Write(next.Score.HasValue);
            if (next.Score.HasValue)
            {
                output.Write(next.Score.Value);
                output.Write(next.Factor.Value);
            }
        }
        next.View = CaptureView(level, system);
        output.Write(next.View);
        ulong mask = 0;
        for (int i = 0; i < fields.Length; i++)
            if (First || next.Values[i] != last.Values[i]) mask |= 1UL << i;
        output.Write(mask);
        for (int i = 0; i < fields.Length; i++)
            if ((mask & (1UL << i)) != 0) output.Write(next.Values[i]);
        WriteResearch();
        WriteCreated();
        output.Write(sight.Length);
        try
        {
            WriteLayer(sight, currentView);
            WriteLayer(history, exploration);
            ulong hash = StateDigest();
            output.Write(hash);
            int count = (int)packet.Position;
            Check(count <= SectionLimit(sight.Length), "invalid section size");
            writer.Write(count);
            writer.Write(packet.GetBuffer(), 0, count);
            Advance(tick, hash);
        }
        catch (NotSupportedException error)
        {
            throw new InvalidDataException("Native colony: cannot write colony section", error);
        }
    }

    static bool ApplyLayer(int[] data, int[] source)
    {
        int i = NativeCells.FirstChange(data, source, 0);
        if (i == data.Length) return false;
        Array.Copy(source, i, data, i, data.Length - i);
        return true;
    }

    void ApplyCounters(State snapshot)
    {
        // Compare with the private mirror, not just the prior wire frame.
        // A local HUD refresh must not become a second source of truth.
        ApplyValues(level, actual, snapshot.Values);
        if (!SameResearch(snapshot.Research))
        {
            completed.Clear();
            for (int i = 0; i < snapshot.Research.Length; i += 2)
                completed.Add(snapshot.Research[i], snapshot.Research[i + 1]);
        }
        if (!SameCreated(snapshot.Created))
        {
            Check(created != null, "missing production statistics");
            created.Clear();
            foreach (var pair in snapshot.Created) created.Add(pair.Key, pair.Value);
        }
    }

    // OnSceneRemoved can decrement already researched upgrades. The
    // snapshot already accounts for destruction on the authority. Reconcile
    // the private replica before the HUD or picking code can read it.
    internal void AfterSceneChanges()
    {
        Check(reading && !First && ReferenceEquals(level, Hud.LevelState()), "invalid scene update");
        CaptureValues(level, actual);
        completed = (Dictionary<int, int>)research.GetValue(level);
        created = (Dictionary<ulong, int>)produced.GetValue(level);
        Check(completed != null, "missing research statistics");
        ApplyCounters(last);
        // Building.OnSceneAdded can set ShowFullMap on its own. Restore
        // the confirmed switches before local picking or the next draw.
        ApplyView(last.View, false);
    }

    void ApplyView(byte desired, bool changed)
    {
        int difference = desired ^ CaptureView(level, system);
        if ((difference & FullMap) != 0) showMap.SetValue(level, (desired & FullMap) != 0);
        if ((difference & Shadows) != 0) shadowEnabled.SetValue(system, (desired & Shadows) != 0);
        if ((difference & Fog) != 0) fogEnabled.SetValue(system, (desired & Fog) != 0);
        if (changed || difference != 0)
        {
            dirtyShadow.SetValue(system, BoxedTrue);
            dirtyFog.SetValue(system, BoxedTrue);
        }
    }

    void Apply()
    {
        ApplyCounters(next);
        bool changed = ApplyLayer(sight, currentView.Current);
        changed |= ApplyLayer(history, exploration.Current);
        ApplyView(next.View, changed);
    }

    internal void Read(BinaryReader reader, long tick)
    {
        Bind(tick, true);
        int count = reader.ReadInt32();
        Check(count > 0 && count <= SectionLimit(sight.Length), "invalid section size");
        if (reader.BaseStream is MemoryStream world && count > world.Length - world.Position)
            throw new EndOfStreamException();
        packet.Position = 0;
        packet.SetLength(count);
        byte[] bytes = packet.GetBuffer();
        for (int offset = 0; offset < count;)
        {
            int got = reader.Read(bytes, offset, count - offset);
            if (got == 0) throw new EndOfStreamException();
            offset += got;
        }
        Check(input.ReadByte() == Version && input.ReadInt64() == tick && input.ReadUInt64() == Digest,
            "wrong version, tick or baseline");
        next.Outcome = input.ReadByte();
        NativeEnd.Result(next.Outcome);
        next.Score = null;
        next.Factor = null;
        if (next.Outcome != 0)
        {
            byte scored = input.ReadByte();
            Check(scored <= 1, "invalid survival score flag");
            if (scored == 1)
            {
                next.Score = input.ReadInt32();
                float factor = input.ReadSingle();
                Check(factor >= 0 && factor <= float.MaxValue, "invalid survival score factor");
                next.Factor = factor;
            }
        }
        next.View = input.ReadByte();
        Check((next.View & ~(FullMap | Shadows | Fog)) == 0, "invalid visibility switches");
        ulong mask = input.ReadUInt64(), all = (1UL << fields.Length) - 1;
        Check(First ? mask == all : (mask & ~all) == 0, "invalid economy mask");
        for (int i = 0; i < fields.Length; i++)
            next.Values[i] = (mask & (1UL << i)) == 0 ? last.Values[i] : input.ReadInt32();
        Validate(next.Values);
        ReadResearch();
        ReadCreated();
        Check(input.ReadInt32() == sight.Length, "visibility size mismatch");
        ReadLayer(currentView);
        ReadLayer(exploration);
        CaptureValues(level, actual);
        ulong expected = input.ReadUInt64();
        Check(packet.Position == count && StateDigest() == expected, "clock or state digest mismatch");
        Apply();
        Advance(tick, expected);
    }
}
