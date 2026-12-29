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
        public List<int> labels = new(), blocks = new();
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

    public class PathFinderFast
    {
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

    static void Main()
    {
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
