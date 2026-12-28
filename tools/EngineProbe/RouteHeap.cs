using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Algorithms;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.Sim;

// The finder compares live node costs, which can change while entries are
// still in the frontier. Keep only indices. A tie never displaces the parent
// and equally good children prefer the left one, as in the GOG finder.
internal sealed class RouteHeap
{
    int[] nodes = new int[256];
    IComparer<int> comparer;
    internal int Count { get; private set; }

    internal void Reset(IComparer<int> order)
    {
        comparer = order;
        Count = 0;
    }

    internal int Push(int v)
    {
        int i = Count;
        if (i == nodes.Length) Array.Resize(ref nodes, nodes.Length * 2);
        Count++;
        var a = nodes;
        while (i > 0)
        {
            int parent = (i - 1) >> 1;
            int other = a[parent];
            if (comparer.Compare(v, other) >= 0) break;
            a[i] = other;
            i = parent;
        }
        a[i] = v;
        return i;
    }

    internal int Pop()
    {
        var a = nodes;
        int first = a[0];
        int length = --Count;
        if (length == 0) return first;
        int v = a[length], i = 0;
        // Move the hole instead of swapping two list elements at every level.
        while (i < length / 2)
        {
            int left = i * 2 + 1, right = left + 1;
            int child = comparer.Compare(v, a[left]) > 0 ? left : i;
            if (right < length && comparer.Compare(child == i ? v : a[left], a[right]) > 0) child = right;
            if (child == i) break;
            a[i] = a[child];
            i = child;
        }
        a[i] = v;
        return first;
    }

    // Engine binding. Limit this substitution to the five queue operations
    // of the known finder. The engine owns the lock, nodes, costs, neighbours,
    // limits and path reconstruction. Each private worker has its own finder.
    static readonly ConditionalWeakTable<object, RouteHeap> heaps = new();
    static readonly ConditionalWeakTable<object, RouteHeap>.CreateValueCallback factory = _ => new RouteHeap();
    static FieldInfo open, orderField;

    static RouteHeap Begin(object queue)
    {
        var heap = heaps.GetValue(queue, factory);
        heap.Reset((IComparer<int>)orderField.GetValue(queue));
        return heap;
    }

    internal static void Install(Harmony h)
    {
        if (Environment.GetEnvironmentVariable("TABMP_PROBE_ROUTE_HEAP") != "1" ||
            ModInfo.Build?.Id != "gog" || ModInfo.Build.Md5 != ModInfo.ExpectedExeMd5) return;
        try
        {
            var target = AccessTools.Method(typeof(PathFinderFast), nameof(PathFinderFast.FindPath),
                new[] { typeof(Point), typeof(Point), typeof(uint) });
            open = AccessTools.Field(typeof(PathFinderFast), "mOpen");
            if (target == null || open == null || open.IsStatic || open.FieldType.IsValueType ||
                !open.FieldType.IsGenericType || open.FieldType.GetGenericTypeDefinition().FullName != "Algorithms.PriorityQueueB`1" ||
                open.FieldType.GetGenericArguments()[0] != typeof(int)) return;
            orderField = AccessTools.Field(open.FieldType, "mComparer");
            if (orderField == null || orderField.IsStatic || orderField.FieldType != typeof(IComparer<int>)) return;
            h.Patch(target, transpiler: new HarmonyMethod(typeof(RouteHeap), nameof(Replace)));
            Log.Info("NATIVE ROUTE HEAP installed");
        }
        catch (Exception ex)
        {
            Log.Warn("NATIVE ROUTE HEAP using original queue: " + ex.GetType().Name);
        }
    }

    static IEnumerable<CodeInstruction> Replace(IEnumerable<CodeInstruction> source, ILGenerator generator)
    {
        var code = new List<CodeInstruction>(source);
        var heap = generator.DeclareLocal(typeof(RouteHeap));
        string[] sequence = { "Clear", "Push", "Pop", "Push", "get_Count" };
        int loads = 0, calls = 0;
        for (int i = 0; i < code.Count; i++)
        {
            var ins = code[i];
            if (ins.opcode == OpCodes.Ldfld && Equals(ins.operand, open))
            {
                if (loads != calls || i < 1 || code[i - 1].opcode != OpCodes.Ldarg_0)
                    throw new InvalidOperationException("Unexpected finder receiver");
                if (++loads > 1)
                {
                    // The original load is always directly from this.mOpen.
                    // Retain instruction labels, including the loop entry.
                    code[i - 1].opcode = OpCodes.Ldloc;
                    code[i - 1].operand = heap;
                    ins.opcode = OpCodes.Nop;
                    ins.operand = null;
                }
                continue;
            }
            if (!(ins.operand is MethodInfo method) || method.DeclaringType != open.FieldType) continue;
            if (calls >= sequence.Length || calls + 1 != loads || method.Name != sequence[calls] ||
                ins.opcode != OpCodes.Callvirt)
                throw new InvalidOperationException("Unexpected finder operation");
            if (calls++ == 0)
            {
                if (method.ReturnType != typeof(void) || method.GetParameters().Length != 0 ||
                    ins.labels.Count != 0 || ins.blocks.Count != 0)
                    throw new InvalidOperationException("Unexpected queue initialization");
                // The original Clear remains, even when an earlier search
                // terminated with unvisited nodes in its queue.
                code.Insert(i++, new CodeInstruction(OpCodes.Dup));
                code.Insert(++i, new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RouteHeap), nameof(Begin))));
                code.Insert(++i, new CodeInstruction(OpCodes.Stloc, heap));
            }
            else
            {
                var replacement = AccessTools.Method(typeof(RouteHeap), method.Name);
                var args = method.GetParameters();
                if (method.ReturnType != typeof(int) || args.Length != replacement.GetParameters().Length ||
                    (args.Length == 1 && args[0].ParameterType != typeof(int)))
                    throw new InvalidOperationException("Unexpected queue signature");
                ins.opcode = OpCodes.Call;
                ins.operand = replacement;
            }
        }
        if (calls != sequence.Length || loads != calls) throw new InvalidOperationException("Incomplete finder");
        return code;
    }
}
