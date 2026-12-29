"""Compare the production route frontier with the original swap-based heap."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class RouteHeapTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_frontier_matches_original_heap(self):
        source = Path(__file__).with_name('RouteHeap.cs').read_text(encoding='utf-8')
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / 'RouteHeap.cs').write_text(source, encoding='utf-8')
            (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<AllowUnsafeBlocks>true</AllowUnsafeBlocks><OutputType>Exe</OutputType>'
                '<NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq;
using System.Drawing;
using Algorithms;
using HarmonyLib;
using TABMP.Sim;

namespace TABMP.Game
{
    static class Log { public static void Info(string msg) {} public static void Warn(string msg) {} }
    static class ModInfo
    {
        public record Version(string Id, string Md5);
        public const string ExpectedExeMd5 = "123";
        public static Version Build = new("gog", ExpectedExeMd5);
    }
}
namespace TABMP.Sim
{
    static class Paths
    {
        public static PathFinderFast Worker;
        internal static bool IsRouteWorker(PathFinderFast pf) => ReferenceEquals(pf, Worker);
    }
}
namespace HarmonyLib
{
    public record HarmonyMethod(Type Type, string Name);
    public class Harmony {
        public bool Fail;
        public void Patch(MethodInfo method, HarmonyMethod transpiler) {
            if (Fail) throw new InvalidOperationException("Patch failed");
        }
    }
    static class AccessTools
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        public static MethodInfo Method(Type type, string name, Type[] args = null) =>
            args == null ? type.GetMethod(name, flags) : type.GetMethod(name, flags, null, args, null);
        public static FieldInfo Field(Type type, string name) => type.GetField(name, flags);
    }
    class CodeInstruction
    {
        public OpCode opcode;
        public object operand;
        public List<Label> labels = new();
        public List<int> blocks = new();
        public CodeInstruction(OpCode op, object arg = null) { opcode = op; operand = arg; }
    }
}
namespace Algorithms
{
    public class PriorityQueueB<T>
    {
        public IComparer<T> mComparer;
        readonly Stack<T> items = new();
        public int Calls;
        public void Clear() => items.Clear();
        public int Push(T v) { Calls++; items.Push(v); return items.Count - 1; }
        public T Pop() { Calls++; return items.Pop(); }
        public int Count { get { Calls++; return items.Count; } }
    }

    public enum HeuristicFormula { Fast, Other }
    public class PathFinderFast
    {
        public bool DebugProgress, DebugFoundPath, mPunishChangeDirection, Diagonals, ModeAvailableCellsAreZero;
        public bool PunishChangeDirection => mPunishChangeDirection;
        public int dx, dy, mNewLocation, mNewG;
        public byte mOpenNodeValue, mCloseNodeValue;
        public ushort mNewLocationX, mNewLocationY, mGridYLog2;
        public uint[,] mGrid;
        public sbyte[,] mDirection;
        public bool mHeavyDiagonals;
        public PathFinderNodeFast[] mCalcGrid;
        public PathFinderNodeFast mCalcGrid_mNewLocation;
        public HeuristicFormula Formula;
        public PriorityQueueB<int> mOpen = new();
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack=1)]
        public struct PathFinderNodeFast { public int F, G; public ushort PX, PY; public byte Status; }
        public class ComparePFNodeMatrix : IComparer<int>
        {
            public PathFinderNodeFast[] mMatrix = new PathFinderNodeFast[4096];
            public int Compare(int a, int b) => unchecked(mMatrix[a].F - mMatrix[b].F);
        }
        public void FindPath(System.Drawing.Point a, System.Drawing.Point b, uint mask) {}
    }

    class ChangedCompare
    {
        public struct PathFinderNodeFast { public int F, G; }
        public class ComparePFNodeMatrix : IComparer<int>
        {
            public PathFinderNodeFast[] mMatrix;
            public int Compare(int a, int b) => unchecked(mMatrix[b].F - mMatrix[a].F);
        }
    }

    class ChangedLayout
    {
        public struct PathFinderNodeFast { public int G, F; }
        public class ComparePFNodeMatrix : IComparer<int>
        {
            public PathFinderNodeFast[] mMatrix;
            public int Compare(int a, int b) => unchecked(mMatrix[a].F - mMatrix[b].F);
        }
    }
}
class Tests
{
    // Compare the exact heap layout through insertion positions and pop order.
    // Sorting would hide tie breaks and implicitly repair changed priorities.
    static readonly List<int> nodes = new();
    static RouteHeap actual = new();
    static Func<int, int> push = actual.Push;
    static Func<int> pop = actual.Pop;
    static IComparer<int> order;
    static int step;

    static void Check(int got, int expected, string op)
    {
        step++;
        if (got != expected || actual.Count != nodes.Count)
            throw new Exception($"Step {step} {op}: got {got}, expected {expected}, " +
                                $"count {actual.Count}, expected {nodes.Count}");
    }

    static void Reset(IComparer<int> comparer)
    {
        nodes.Clear();
        order = comparer;
        actual.Reset(comparer);
        Check(actual.Count, 0, "Reset");
    }

    static void Swap(int a, int b)
    {
        int temp = nodes[a];
        nodes[a] = nodes[b];
        nodes[b] = temp;
    }

    static void Push(int value)
    {
        int i = nodes.Count;
        nodes.Add(value);
        while (i > 0)
        {
            int parent = (i - 1) / 2;
            if (order.Compare(nodes[i], nodes[parent]) >= 0) break;
            Swap(i, parent);
            i = parent;
        }
        Check(push(value), i, "Push");
    }

    static void Pop()
    {
        int first = nodes[0];
        nodes[0] = nodes[nodes.Count - 1];
        nodes.RemoveAt(nodes.Count - 1);
        int i = 0;
        while (i * 2 + 1 < nodes.Count)
        {
            int left = i * 2 + 1, right = left + 1, best = i;
            // Preserve operand order even when unchecked subtraction overflows.
            if (order.Compare(nodes[best], nodes[left]) > 0) best = left;
            if (right < nodes.Count && order.Compare(nodes[best], nodes[right]) > 0) best = right;
            if (best == i) break;
            Swap(i, best);
            i = best;
        }
        Check(pop(), first, "Pop");
    }

    static void Drain()
    {
        while (nodes.Count > 0) Pop();
    }

    // Apply the real transpiler to the five known queue operations. Invoke
    // its selected methods with the heap and comparer supplied by Begin.
    static Func<int> count;
    static void Bind(PriorityQueueB<int> queue, bool specialize, bool audit = false, bool worker = false)
    {
        Environment.SetEnvironmentVariable("TABMP_PROBE_ROUTE_HEAP", "1");
        Environment.SetEnvironmentVariable("TABMP_PROBE_ROUTE_COMPARE", specialize ? "1" : "0");
        Environment.SetEnvironmentVariable("TABMP_PROBE_BATCH_ROUTES", audit ? "audit" : "1");
        RouteHeap.Install(new Harmony());
        var test = new DynamicMethod("test", typeof(int), new[] { typeof(PathFinderFast) }, typeof(RouteHeap), true);
        var generator = test.GetILGenerator();
        var code = new List<CodeInstruction>();
        foreach (var op in new[] { "Clear", "Push", "Pop", "Push", "get_Count" })
        {
            code.Add(new(OpCodes.Ldarg_0));
            code.Add(new(OpCodes.Ldfld, typeof(PathFinderFast).GetField("mOpen")));
            if (op == "Push") code.Add(new(OpCodes.Ldc_I4_1));
            code.Add(new(OpCodes.Callvirt, queue.GetType().GetMethod(op)));
            if (op == "Push" || op == "Pop") code.Add(new(OpCodes.Pop));
        }
        code.Add(new(OpCodes.Ret));
        var replace = AccessTools.Method(typeof(RouteHeap), "Replace");
        var patched = (IEnumerable<CodeInstruction>)replace.Invoke(null, new object[] { code, generator });
        var methods = patched.Where(i => i.opcode == OpCodes.Call).Select(i => (MethodInfo)i.operand).ToArray();
        if (methods.Length != 5 || methods[0].Name != (audit ? "BeginAudit" : "Begin") ||
            methods[4].Name != (audit ? "CountAudit" : "get_Count") ||
            methods[1].IsGenericMethod != (specialize || audit) || methods[2].IsGenericMethod != (specialize || audit) ||
            methods[1] != methods[3]) throw new Exception("Wrong heap substitution");
        // Execute the transformed IL, including Clear, Dup and the extra
        // finder receiver in audit mode, to check the evaluation stack.
        foreach (var ins in patched)
        {
            if (ins.operand is LocalBuilder local) generator.Emit(ins.opcode, local);
            else if (ins.operand is FieldInfo field) generator.Emit(ins.opcode, field);
            else if (ins.operand is MethodInfo method) generator.Emit(ins.opcode, method);
            else generator.Emit(ins.opcode);
        }
        var run = (Func<PathFinderFast, int>)test.CreateDelegate(typeof(Func<PathFinderFast, int>));
        var probe = new PathFinderFast();
        probe.mOpen.mComparer = queue.mComparer;
        Paths.Worker = worker ? probe : null;
        if (run(probe) != 1 || run(probe) != 1 || probe.mOpen.Calls != (audit && !worker ? 8 : 0))
            throw new Exception("Invalid transpiled finder");
        var finder = new PathFinderFast { mOpen = queue };
        Paths.Worker = worker ? finder : new PathFinderFast();
        queue.Clear();
        actual = (RouteHeap)methods[0].Invoke(null, audit ? new object[] { queue, finder } : new object[] { queue });
        push = (Func<int,int>)methods[1].CreateDelegate(typeof(Func<int,int>), actual);
        pop = (Func<int>)methods[2].CreateDelegate(typeof(Func<int>), actual);
        count = (Func<int>)methods[4].CreateDelegate(typeof(Func<int>), actual);
        order = queue.mComparer;
        nodes.Clear();
        Check(actual.Count, 0, "Begin");
    }

    static void CheckLiveScores(Random random)
    {
        var bind = AccessTools.Method(typeof(RouteHeap), "BindScores");
        foreach (var malformed in new[] { typeof(ChangedCompare), typeof(ChangedLayout), typeof(object) })
            if (bind.Invoke(null, new object[] { malformed }) != null)
                throw new Exception("Unrecognized engine accepted");
        var queue = new PriorityQueueB<int>();
        var engine = new PathFinderFast.ComparePFNodeMatrix();
        queue.mComparer = engine;
        foreach (bool enabled in new[] { false, true, false })
        {
            // The finder can replace its array between searches.
            engine.mMatrix = new PathFinderFast.PathFinderNodeFast[4096];
            Bind(queue, enabled);
            int[] values = { int.MinValue, int.MaxValue, -1, 0, 0, 0, 2, 3 };
            for (int i = 0; i < 25000; i++)
            {
                int id = random.Next(4096);
                engine.mMatrix[id].F = values[random.Next(values.Length)];
                if (nodes.Count != 0)
                    engine.mMatrix[nodes[random.Next(nodes.Count)]].F = values[random.Next(values.Length)];
                if (nodes.Count == 0 || random.Next(100) < 60) Push(id);
                else Pop();
            }
            Drain();
        }
        // The first insert and last pop perform no comparisons. Once a
        // comparison is due, both operands must retain managed bounds
        // checks, even when the optimized key reader pins a packed array.
        foreach (int invalid in new[] { -1, engine.mMatrix.Length, int.MaxValue, int.MinValue })
        {
            Bind(queue, true);
            Push(invalid);
            Pop();
            foreach (bool invalidParent in new[] { false, true })
            {
                Bind(queue, true);
                push(invalidParent ? invalid : 0);
                try
                {
                    push(invalidParent ? 0 : invalid);
                    throw new Exception("Read an invalid score");
                }
                catch (IndexOutOfRangeException) { }
            }
            // Simulate a corrupt index in the left, right or replacement
            // slot. Pop may not dereference any of them without a check.
            for (int bad = 1; bad <= 3; bad++)
            {
                Bind(queue, true);
                for (int id = 0; id < 4; id++) push(id);
                var backing = (int[])AccessTools.Field(typeof(RouteHeap), "nodes").GetValue(actual);
                backing[bad] = invalid;
                try { pop(); throw new Exception("Pop read an invalid score"); }
                catch (IndexOutOfRangeException) { }
            }
        }
        // Deliberately move the last key between Push and Pop. It must
        // be reread, and a right child tie must still favor the left.
        Bind(queue, true);
        foreach (int id in new[] { 0, 1, 2, 3, 4, 5, 6 })
        {
            engine.mMatrix[id].F = (id + 1) / 2;
            Push(id);
        }
        engine.mMatrix[6].F = -20;
        Pop();
        engine.mMatrix[6].F = 20;
        Drain();
        // A different runtime comparer still runs through the original API,
        // including when the transpiler selected generic methods.
        queue.mComparer = Comparer<int>.Create((a, b) => b.CompareTo(a));
        Bind(queue, true);
        foreach (int id in new[] { 4, 1, 8192, 7, 0 }) Push(id);
        Drain();
        if (queue.Calls != 0) throw new Exception("Normal mode called the original queue");

        // The stub engine is deliberately LIFO, making the two paths
        // distinguishable even if a worker runs on the coordinator.
        queue.mComparer = engine;
        engine.mMatrix[1].F = 3;
        engine.mMatrix[2].F = 4;
        foreach (bool specialize in new[] { false, true })
        foreach (bool worker in new[] { false, true, false })
        {
            int calls = queue.Calls;
            Bind(queue, specialize, audit: true, worker: worker);
            push(1); push(2);
            if (count() != 2 || pop() != (worker ? 1 : 2) || pop() != (worker ? 2 : 1) ||
                count() != 0 || queue.Calls - calls != (worker ? 0 : 6))
                throw new Exception("Audit failed to isolate the engine and candidate queues");
        }
    }

    // A small synthetic neighbour loop. Emit a distinct return value on
    // rejection and use the scratch fields to detect the fast path.
    static Func<PathFinderFast, Point, Point, int> VisitLoop(bool optimize)
    {
        var type = typeof(PathFinderFast);
        var node = typeof(PathFinderFast.PathFinderNodeFast);
        var test = new DynamicMethod("visit", typeof(int), new[] { type, typeof(Point), typeof(Point) },
            typeof(RouteHeap), true);
        var gen = test.GetILGenerator();
        for (int i = 0; i < 4; i++) gen.DeclareLocal(typeof(int));
        var code = new List<CodeInstruction>();
        void Emit(OpCode op, object operand = null) => code.Add(new(op, operand));
        void Mark(Label label) => code[code.Count - 1].labels.Add(label);
        void Load(string name) { Emit(OpCodes.Ldarg_0); Emit(OpCodes.Ldfld, type.GetField(name)); }
        void Store(string name) => Emit(OpCodes.Stfld, type.GetField(name));
        void Scratch(string name)
        {
            Emit(OpCodes.Ldarg_0);
            Emit(OpCodes.Ldflda, type.GetField("mCalcGrid_mNewLocation"));
            Emit(OpCodes.Ldfld, node.GetField(name));
        }
        Label visit = gen.DefineLabel(), noPenalty = gen.DefineLabel(), cost = gen.DefineLabel(),
            accept = gen.DefineLabel(), skip = gen.DefineLabel();
        Emit(OpCodes.Ldarg_0); Load("mNewG"); Store("mNewG");
        foreach (string axis in new[] { "X", "Y" })
        {
            Emit(OpCodes.Ldarg_0);
            if (axis == "X") Mark(visit);
            Load("mNewLocation" + axis);
            Emit(OpCodes.Ldarga_S, (byte)2);
            Emit(OpCodes.Call, typeof(Point).GetProperty(axis).GetGetMethod());
            Emit(OpCodes.Sub);
            Emit(OpCodes.Call, typeof(Math).GetMethod("Abs", new[] { typeof(int) }));
            Store(axis == "X" ? "dx" : "dy");
        }
        Load("mPunishChangeDirection"); Emit(OpCodes.Brfalse_S, noPenalty);
        Emit(OpCodes.Ldarg_0); Load("mNewG"); Emit(OpCodes.Ldc_I4_1); Emit(OpCodes.Add); Store("mNewG");
        Emit(OpCodes.Ldarg_0); Mark(noPenalty);
        Load("mCalcGrid"); Load("mNewLocation"); Emit(OpCodes.Ldelem, node); Store("mCalcGrid_mNewLocation");
        Scratch("Status"); Load("mOpenNodeValue"); Emit(OpCodes.Beq_S, cost);
        Scratch("Status"); Load("mCloseNodeValue"); Emit(OpCodes.Bne_Un_S, accept);
        int compare = code.Count;
        Scratch("G"); code[compare].labels.Add(cost);
        Load("mNewG"); Emit(OpCodes.Ble, skip);
        Emit(OpCodes.Ldc_I4_1); Mark(accept); Emit(OpCodes.Ret);
        Emit(OpCodes.Ldloc_3); Mark(skip);
        Emit(OpCodes.Ldc_I4_1); Emit(OpCodes.Add); Emit(OpCodes.Stloc_3);
        Emit(OpCodes.Ldc_I4_0); Emit(OpCodes.Ret);
        if (optimize)
        {
            var add = AccessTools.Method(typeof(RouteHeap), "AddVisitedGuard");
            bool Try() => (bool)add.Invoke(null, new object[]{code, gen});
            int count = code.Count;
            var branch = code.Single(i => i.opcode == OpCodes.Ble);
            branch.opcode = OpCodes.Blt;
            if (Try() || code.Count != count) throw new Exception("Changed cost comparison");
            branch.opcode = OpCodes.Ble;
            branch.blocks.Add(1);
            if (Try() || code.Count != count) throw new Exception("Unexpected exception boundary");
            branch.blocks.Clear();
            if (!Try() || code.Single(i => i.labels.Contains(visit)).opcode != OpCodes.Ldloc)
                throw new Exception("Missing visited check");
        }
        foreach (var ins in code)
        {
            foreach (var label in ins.labels) gen.MarkLabel(label);
            if (ins.operand is LocalBuilder local) gen.Emit(ins.opcode, local);
            else if (ins.operand is FieldInfo field) gen.Emit(ins.opcode, field);
            else if (ins.operand is MethodInfo method) gen.Emit(ins.opcode, method);
            else if (ins.operand is Type t) gen.Emit(ins.opcode, t);
            else if (ins.operand is Label target) gen.Emit(ins.opcode, target);
            else if (ins.operand is byte b) gen.Emit(ins.opcode, b);
            else gen.Emit(ins.opcode);
        }
        return (Func<PathFinderFast, Point, Point, int>)test.CreateDelegate(
            typeof(Func<PathFinderFast, Point, Point, int>));
    }

    static void CheckVisited()
    {
        var original = VisitLoop(false);
        var guarded = VisitLoop(true);
        var pf = new PathFinderFast { mOpenNodeValue=253, mCloseNodeValue=254, mNewLocationX=17,
                                      mNewLocationY=19, mCalcGrid=new PathFinderFast.PathFinderNodeFast[1] };
        foreach (int mode in Enumerable.Range(0, 8))
        foreach (byte status in new byte[] {0, 1, 253, 254, 255})
        foreach (int cost in new[] {int.MinValue, 2, 3, 4, int.MaxValue})
        {
            Paths.Worker = mode == 1 ? new PathFinderFast() : pf;
            pf.DebugProgress = mode == 2;
            pf.DebugFoundPath = mode == 3;
            pf.mPunishChangeDirection = mode == 4;
            pf.Formula = mode == 5 ? HeuristicFormula.Other : HeuristicFormula.Fast;
            var end = new Point(mode == 6 ? -1 : 27, mode == 7 ? 65536 : 19);
            pf.mCalcGrid[0].Status = status;
            pf.mCalcGrid[0].G = cost;
            pf.mNewG = 3;
            int expected = original(pf, default, end);
            pf.dx = pf.dy = -1;
            pf.mNewG = 3;
            int actual = guarded(pf, default, end);
            if (actual != expected || (pf.dx == -1) != (mode == 0 && actual == 0))
                throw new Exception("Visited guard changed result or ran outside a private finder");
        }
        pf.mNewLocation = -1;
        pf.mNewLocationX = 0;
        foreach (var run in new[] {original, guarded})
        {
            try { run(pf, default, new Point(int.MinValue,0)); throw new Exception("Lost arithmetic error"); }
            catch (OverflowException) { }
            try { run(pf, default, default); throw new Exception("Lost bounds check"); }
            catch (IndexOutOfRangeException) { }
        }
        Paths.Worker = null;
    }

    // Exercise the matcher only. Leave unrelated slots empty, and give
    // every incoming branch its own label even when destinations coincide.
    static void CheckStepBranches()
    {
        var gen = new DynamicMethod("steps", typeof(void), Type.EmptyTypes).GetILGenerator();
        const int start = 4, pass = start + 117, skip = pass + 2;
        var code = Enumerable.Range(0, skip + 2).Select(_ => new CodeInstruction(OpCodes.Nop)).ToList();
        Label Target(int i)
        {
            var label = gen.DefineLabel();
            code[i].labels.Add(label);
            return label;
        }
        void Set(int i, OpCode op, object arg = null) { code[i].opcode = op; code[i].operand = arg; }
        void Load(int i, string name) => Set(i, OpCodes.Ldfld, typeof(PathFinderFast).GetField(name));
        void Mask(int i)
        {
            Set(i, OpCodes.Call, typeof(uint[,]).GetMethod("Get"));
            Set(i + 1, OpCodes.Ldarg_3); Set(i + 2, OpCodes.And);
        }
        Set(0, OpCodes.Bge, Target(skip));
        Set(1, OpCodes.Ldarg_0); Load(2, "ModeAvailableCellsAreZero");
        var entry = Target(start);
        Set(3, OpCodes.Brfalse, entry);
        Set(start, OpCodes.Ldarg_0); Load(start + 1, "mGrid"); Mask(start + 6);
        Set(start + 9, OpCodes.Brtrue, Target(skip));
        Set(start + 12, OpCodes.Brfalse, Target(pass));
        Set(start + 13, OpCodes.Ldloc_3); Set(start + 14, OpCodes.Ldc_I4_4); Set(start + 15, OpCodes.Sub);
        var cases = new Label[4];
        Set(start + 16, OpCodes.Switch, cases); Set(start + 17, OpCodes.Br, Target(pass));
        for (int n = 0; n < cases.Length; ++n)
        {
            int i = start + 18 + n * 25;
            cases[n] = Target(i);
            Load(i + 1, "mGrid"); Load(i + 13, "mGrid");
            Set(i + 7, n == 0 || n == 3 ? OpCodes.Add : OpCodes.Sub);
            Set(i + 17, n < 2 ? OpCodes.Sub : OpCodes.Add);
            Mask(i + 8); Mask(i + 20);
            Set(i + 11, OpCodes.Brtrue, Target(skip));
            if (n == 3) Set(i + 23, OpCodes.Brtrue, Target(skip));
            else
            {
                Set(i + 23, n == 2 ? OpCodes.Brfalse_S : OpCodes.Brfalse, Target(pass));
                Set(i + 24, OpCodes.Br, Target(skip));
            }
        }
        Set(pass, OpCodes.Ldarg_0); Load(pass + 1, "mHeavyDiagonals");
        var add = AccessTools.Method(typeof(RouteHeap), "AddStepsGuard");
        bool Try() => (bool)add.Invoke(null, new object[] { code, gen });
        var wrong = Target(skip + 1);
        foreach (var branch in code.Where(c => c.operand is Label))
        {
            var saved = branch.operand;
            branch.operand = wrong;
            if (Try() || code.Count != skip + 2) throw new Exception("Accepted a moved step branch");
            branch.operand = saved;
        }
        var first = cases[0];
        cases[0] = cases[1];
        if (Try()) throw new Exception("Accepted a moved diagonal");
        cases[0] = first;
        if (!Try() || code.Single(c => c.labels.Contains(entry)).opcode != OpCodes.Ldloc)
            throw new Exception("Failed to guard branches sharing a destination");
    }

    static void CheckSteps()
    {
        var finder = new PathFinderFast { Diagonals = true, Formula = HeuristicFormula.Fast };
        sbyte[,] directions = { {0,-1}, {1,0}, {0,1}, {-1,0}, {1,-1}, {1,1}, {-1,1}, {-1,-1} };
        var method = AccessTools.Method(typeof(RouteHeap), "GetSteps");
        var enabled = AccessTools.Field(typeof(RouteHeap), "steps");
        var cells = new uint[512,512];
        var rand = new Random(827);
        byte[] Fetch(uint mask, int shift = 9, Point origin = default) =>
            (byte[])method.Invoke(null, new object[] { finder, origin, mask, cells, directions, shift });
        void NoSteps(uint mask) { if (Fetch(mask) != null) throw new Exception("Unexpected steps"); }
        enabled.SetValue(null, true);
        long entries = 0;
        foreach (uint filter in new uint[]{ 0, 1, 4, 0x10000008, 0x80000000, uint.MaxValue })
        {
            for (int i=0; i<512; ++i) for (int j=0;j<512;++j)
                cells[i,j]=(uint)rand.Next() ^ (uint)rand.Next() << 1;
            RouteHeap.PrepareSteps(cells,filter);
            Paths.Worker = null;
            NoSteps(filter);
            Paths.Worker = finder;
            NoSteps(~filter);
            if (Fetch(filter,8) != null) throw new Exception("Bad shift");
            foreach (var origin in new[] { new Point(-1,0), new Point(0,-1), new Point(512,0), new Point(0,512) })
                if (Fetch(filter, origin: origin) != null) throw new Exception("Invalid origin");
            if (Fetch(filter, origin: new Point(511,511)) == null) throw new Exception("Valid corner rejected");
            finder.ModeAvailableCellsAreZero=true;
            NoSteps(filter);
            finder.ModeAvailableCellsAreZero=false;
            finder.DebugFoundPath=true;
            NoSteps(filter);
            finder.DebugFoundPath=false;
            finder.mPunishChangeDirection=true;
            NoSteps(filter);
            finder.mPunishChangeDirection=false;
            finder.Formula=HeuristicFormula.Other;
            NoSteps(filter);
            finder.Formula=HeuristicFormula.Fast;
            finder.DebugProgress=true;
            NoSteps(filter);
            finder.DebugProgress=false;
            finder.Diagonals=false;
            NoSteps(filter);
            finder.Diagonals=true;
            directions[7,0]=1;
            NoSteps(filter);
            directions[7,0]=-1;
            var swappedCells=cells;
            cells=(uint[,])cells.Clone();
            NoSteps(filter);
            cells=swappedCells;
            var table=Fetch(filter);
            for (int x=0;x<512;++x) for (int y=0;y<512;++y) for (int d=0;d<8;++d)
            {
                int u=x+directions[d,0], v=y+directions[d,1];
                if ((uint)u>=512 || (uint)v>=512) continue;
                bool expected=(cells[u,v]&filter)==0 && (d<4 ||
                    ((cells[x,v]&filter)==0 && (cells[u,y]&filter)==0));
                if (expected!=((table[(v<<9)+u] & (1<<d))!=0))
                    throw new Exception("Invalid corner");
                ++entries;
            }
            RouteHeap.EndSteps();
            NoSteps(filter);
        }
        Console.WriteLine("RouteSteps matched " + entries + " steps");
        Paths.Worker=null;
        enabled.SetValue(null,false);
    }
    static void Main()
    {
        CheckStepBranches();
        CheckSteps();
        Environment.SetEnvironmentVariable("TABMP_PROBE_ROUTE_VISITED", null);
        CheckVisited();
        var failing = new Harmony { Fail = true };
        Environment.SetEnvironmentVariable("TABMP_PROBE_ROUTE_HEAP", "1");
        Environment.SetEnvironmentVariable("TABMP_PROBE_BATCH_ROUTES", "1");
        RouteHeap.Install(failing);
        Environment.SetEnvironmentVariable("TABMP_PROBE_BATCH_ROUTES", "audit");
        try { RouteHeap.Install(failing); throw new Exception("audit accepted missing patch"); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("unavailable for audit")) {}
        var weights = new int[4096];
        var cheap = Comparer<int>.Create((a, b) => 17 * weights[a].CompareTo(weights[b]));
        var expensive = Comparer<int>.Create((a, b) => cheap.Compare(b, a));
        Reset(cheap);
        Push(0);
        Pop();
        foreach (int id in new[] { 6, 1, 7, 4, 2, 4, 6, 0, 0 }) Push(id);
        Drain();

        // Equal left/right children beat the replacement. Left must win.
        weights[0] = -1;
        weights[3] = 4;
        foreach (int id in new[] { 0, 1, 2, 3 }) Push(id);
        Drain();
        foreach (int id in new[] { 0, 1, 2, 3 }) Push(id);
        weights[2] = -5; // No rebuild. The current root still pops first.
        Drain();

        Reset(Comparer<int>.Default);
        for (int i = 65536; i >= 0; i--) Push(i);
        Drain();
        for (int i = 0; i < 4096; i++) Push(i);
        Reset(expensive); // Discard an unfinished search and reuse storage.
        Push(2);
        Push(3);
        Drain();

        var random = new Random(71307);
        for (int batch = 0; batch < 100; batch++)
        {
            Reset((batch & 1) == 0 ? cheap : expensive);
            for (int i = 0; i < 2000; i++)
            {
                if (nodes.Count > 0 && random.Next(5) == 0)
                    weights[nodes[random.Next(nodes.Count)]] = random.Next(-4, 5);
                if (nodes.Count == 0 || random.Next(100) < 57) Push(random.Next(256));
                else Pop();
            }
            if (batch % 3 != 0) Drain();
        }
        CheckLiveScores(random);
        Console.WriteLine($"RouteHeap matched {step} operations");
    }
}
'''
