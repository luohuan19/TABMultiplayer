using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// Fire is a local-band DXEntity, but it can inflict damage. Its periodic AI
// test reads a hash derived from a presentation ID, which changes between
// processes. Journal that input once per flame. Never set IDs, alter the
// game clock, replace the AI test, or record/replay the damage itself.
internal static class FireClock
{
    const string FileName = "fire-clock.bin";
    const int Magic = 0x31434654, Header = 16, Row = 20, MaxRows = (8 * 1024 * 1024 - Header) / Row;
    static readonly Type Fire = G.T("ZX.Entities.Fire");
    static readonly System.Reflection.FieldInfo Start = G.F("ZX.Entities.Fire::int_0");
    static readonly List<(int Tick, int Born, float X, float Y, int Hash)> rows = new();
    static readonly Dictionary<ulong, (int Born, int Hash)> live = new();
    static Dictionary<(int, int, float, float), Queue<int>> expected;
    static string output, fault;
    static int consumed;
    static bool installed;

    internal static void Install(Harmony h)
    {
        h.Patch(AccessTools.Method(typeof(DXEntity), "IsIAFrameModule", new[] { typeof(int) }),
            transpiler: new HarmonyMethod(typeof(FireClock), nameof(TrackHash)));
        installed = true;
    }

    static IEnumerable<CodeInstruction> TrackHash(IEnumerable<CodeInstruction> code)
    {
        var getter = AccessTools.PropertyGetter(typeof(DXEntity), "HashCode");
        int found = 0;
        foreach (var op in code)
        {
            yield return op;
            if (getter == null || !op.Calls(getter)) continue;
            found++;
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(FireClock), nameof(Observe)));
        }
        if (found != 1 || getter.ReturnType != typeof(int))
            throw new InvalidOperationException("Unexpected fire clock source");
    }

    // Only native recording runs and offline benchmarks call Begin. The five
    // seats don't run this code. Read old recordings without inventing phases.
    internal static void Begin(string inputDir, string outputDir)
    {
        rows.Clear();
        live.Clear();
        expected = null;
        fault = null;
        consumed = 0;
        output = null;
        string source = inputDir == null ? null : Path.Combine(inputDir, FileName);
        if (source != null && File.Exists(source))
        {
            using var file = new BinaryReader(File.OpenRead(source));
            if (file.BaseStream.Length < Header || file.ReadInt32() != Magic)
                throw new InvalidDataException("Invalid fire clock header");
            int n = file.ReadInt32();
            if (n < 0 || n > MaxRows || file.BaseStream.Length != Header + Row * n)
                throw new InvalidDataException("Invalid fire clock length");
            expected = new();
            int previous = -1;
            for (int i = 0; i < n; i++)
            {
                int tick = file.ReadInt32(), born = file.ReadInt32();
                float x = file.ReadSingle(), y = file.ReadSingle();
                int hash = file.ReadInt32();
                if (tick < 0 || tick < previous || !Finite(x) || !Finite(y))
                    throw new InvalidDataException("Invalid fire clock sample");
                previous = tick;
                var key = (tick, born, x, y);
                if (!expected.TryGetValue(key, out var group)) expected.Add(key, group = new Queue<int>());
                group.Enqueue(hash);
            }
            if (file.ReadInt32() != n || file.ReadInt32() != Magic)
                throw new InvalidDataException("Incomplete fire clock");
        }
        output = Path.Combine(outputDir, FileName);
    }

    static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);

    static int Observe(int hash, DXEntity entity)
    {
        if (output == null || entity.GetType() != Fire || !SimContext.InSim || fault != null) return hash;
        lock (rows)
        {
            int born = (int)Start.GetValue(entity);
            if (live.TryGetValue(entity.ID, out var old) && old.Born == born) return old.Hash;
            if (rows.Count == MaxRows)
            {
                fault = "Fire clock limit exceeded";
                return hash;
            }
            int tick = checked((int)SimContext.Tick);
            var p = entity.Position;
            if (expected != null)
            {
                if (!expected.TryGetValue((tick, born, p.X, p.Y), out var group) || group.Count == 0)
                {
                    fault = "Unmatched fire clock at tick " + tick;
                    return hash;
                }
                hash = group.Dequeue();
                if (group.Count == 0) expected.Remove((tick, born, p.X, p.Y));
                consumed++;
            }
            live[entity.ID] = (born, hash);
            rows.Add((tick, born, p.X, p.Y, hash));
            return hash;
        }
    }

    internal static void Finish()
    {
        if (output == null) return;
        var path = output;
        output = null;
        if (!installed || fault != null || expected?.Count > 0)
            throw new InvalidDataException(fault ?? "Incomplete fire clock replay");
        using var file = new BinaryWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write));
        file.Write(Magic);
        file.Write(rows.Count);
        foreach (var row in rows)
        {
            file.Write(row.Tick);
            file.Write(row.Born);
            file.Write(row.X);
            file.Write(row.Y);
            file.Write(row.Hash);
        }
        file.Write(rows.Count);
        file.Write(Magic);
        Log.Info($"FIRE CLOCK entries={rows.Count} replayed={consumed} reference={expected != null}");
    }
}
