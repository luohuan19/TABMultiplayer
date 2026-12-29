using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

    // Use value-type adapters for both specializations so that resolving
    // the generic receiver adds no indirection to the fallback loop.
    readonly struct EngineOrder : IComparer<int>
    {
        readonly IComparer<int> order;
        internal EngineOrder(IComparer<int> order) => this.order = order;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(int a, int b) => order.Compare(a, b);
    }

    internal int Push(int v) => PushCore(v, new EngineOrder(comparer));

    int PushCore<TOrder>(int v, TOrder order) where TOrder : struct, IComparer<int>
    {
        int i = Count;
        if (i == nodes.Length) Array.Resize(ref nodes, nodes.Length * 2);
        Count++;
        var a = nodes;
        while (i > 0)
        {
            int parent = (i - 1) >> 1;
            int other = a[parent];
            if (order.Compare(v, other) >= 0) break;
            a[i] = other;
            i = parent;
        }
        a[i] = v;
        return i;
    }

    internal int Pop() => PopCore(new EngineOrder(comparer));

    int PopCore<TOrder>(TOrder order) where TOrder : struct, IComparer<int>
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
            int child = order.Compare(v, a[left]) > 0 ? left : i;
            if (right < length && order.Compare(child == i ? v : a[left], a[right]) > 0) child = right;
            if (child == i) break;
            a[i] = a[child];
            i = child;
        }
        a[i] = v;
        return first;
    }

    // Specialize only the comparer. Both routes execute the same heap
    // operations, including repeated indices whose scores have since changed.
    Array matrix;
    readonly struct Scores<T> : IComparer<int> where T : unmanaged
    {
        readonly T[] rows;
        internal Scores(T[] rows) => this.rows = rows;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        unsafe int Read(int index)
        {
            // Binding checks the first field is Int32 at offset zero. Read
            // a fresh node each time without pinning the array.
            T node = rows[index];
            return *(int*)&node;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(int a, int b) => unchecked(Read(a) - Read(b));
    }

    int PushLive<T>(int v) where T : unmanaged =>
        matrix is T[] rows ? PushCore(v, new Scores<T>(rows)) : Push(v);

    int PopLive<T>() where T : unmanaged =>
        matrix is T[] rows ? PopCore(new Scores<T>(rows)) : Pop();

    // Engine binding. Limit this substitution to the five queue operations
    // of the known finder. The engine owns the lock, nodes, costs, neighbours,
    // limits and path reconstruction. Each private worker has its own finder.
    static readonly ConditionalWeakTable<object, RouteHeap> heaps = new();
    static readonly ConditionalWeakTable<object, RouteHeap>.CreateValueCallback factory = _ => new RouteHeap();
    static FieldInfo open, orderField, matrixField;
    static bool audit;

    static FieldInfo BindScores(Type finder)
    {
        // Accept only this exact comparer body. A signed compare, different
        // field or extra tie break must continue through the engine comparer.
        const BindingFlags binding = BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags instance = binding | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        var type = finder.GetNestedType("ComparePFNodeMatrix", binding);
        var node = finder.GetNestedType("PathFinderNodeFast", binding);
        if (type == null || !typeof(IComparer<int>).IsAssignableFrom(type) ||
            node == null || !node.IsValueType || !node.IsLayoutSequential) return null;
        var matrix = type.GetField("mMatrix", instance);
        var score = node.GetField("F", instance);
        if (matrix?.FieldType != node.MakeArrayType() || score?.FieldType != typeof(int) ||
            Marshal.OffsetOf(node, "F") != IntPtr.Zero) return null;
        foreach (var field in node.GetFields(instance))
            if (!field.FieldType.IsPrimitive) return null;
        var methods = type.GetInterfaceMap(typeof(IComparer<int>)).TargetMethods;
        if (methods.Length != 1 || methods[0].DeclaringType != type) return null;
        byte[] il = methods[0].GetMethodBody()?.GetILAsByteArray();
        if (il == null || il.Length != 36) return null;
        int pos = 0;
        bool Next(OpCode op) => il[pos++] == op.Value;
        bool Operand(OpCode op, MemberInfo member)
        {
            if (!Next(op) || BitConverter.ToInt32(il, pos) != member.MetadataToken) return false;
            pos += 4;
            return true;
        }
        bool Read(OpCode arg) => Next(OpCodes.Ldarg_0) && Operand(OpCodes.Ldfld, matrix) &&
            Next(arg) && Operand(OpCodes.Ldelema, node) && Operand(OpCodes.Ldfld, score);
        return Read(OpCodes.Ldarg_1) && Read(OpCodes.Ldarg_2) && Next(OpCodes.Sub) && Next(OpCodes.Ret)
            ? matrix : null;
    }

    static RouteHeap Begin(object queue)
    {
        var heap = heaps.GetValue(queue, factory);
        heap.Reset((IComparer<int>)orderField.GetValue(queue));
        heap.matrix = matrixField != null && heap.comparer?.GetType() == matrixField.DeclaringType
            ? matrixField.GetValue(heap.comparer) as Array : null;
        return heap;
    }

    // Audit alone routes live operations back to the original queue. The
    // original Clear is always emitted. Bind the remaining three operations
    // once per queue and leave the private workers on the candidate heap.
    sealed class EngineQueue
    {
        internal readonly Func<int, int> Push;
        internal readonly Func<int> Pop, Count;

        internal EngineQueue(object queue)
        {
            Push = (Func<int, int>)AccessTools.Method(open.FieldType, "Push", new[] { typeof(int) })
                .CreateDelegate(typeof(Func<int, int>), queue);
            Pop = (Func<int>)AccessTools.Method(open.FieldType, "Pop", Type.EmptyTypes)
                .CreateDelegate(typeof(Func<int>), queue);
            Count = (Func<int>)AccessTools.Method(open.FieldType, "get_Count", Type.EmptyTypes)
                .CreateDelegate(typeof(Func<int>), queue);
        }
    }

    EngineQueue engine;
    static RouteHeap BeginAudit(object queue, PathFinderFast finder)
    {
        var heap = Begin(queue);
        if (Paths.IsRouteWorker(finder)) heap.engine = null;
        else heap.engine ??= new EngineQueue(queue);
        return heap;
    }

    int PushAudit<T>(int v) where T : unmanaged => engine == null ? PushLive<T>(v) : engine.Push(v);
    int PopAudit<T>() where T : unmanaged => engine == null ? PopLive<T>() : engine.Pop();
    int CountAudit() => engine == null ? Count : engine.Count();

    internal static void Install(Harmony h)
    {
        if (Environment.GetEnvironmentVariable("TABMP_PROBE_ROUTE_HEAP") != "1") return;
        audit = Environment.GetEnvironmentVariable("TABMP_PROBE_BATCH_ROUTES") == "audit";
        bool scores = Environment.GetEnvironmentVariable("TABMP_PROBE_ROUTE_COMPARE") == "1";
        // A normal room can fall back. An explicit audit must actually
        // exercise the requested implementations on the two sides.
        if (!TryInstall(h, scores) && audit)
            throw new InvalidOperationException("Requested route heap unavailable for audit");
    }

    static bool TryInstall(Harmony h, bool scores)
    {
        if (ModInfo.Build?.Id != "gog" || ModInfo.Build.Md5 != ModInfo.ExpectedExeMd5) return false;
        try
        {
            var target = AccessTools.Method(typeof(PathFinderFast), nameof(PathFinderFast.FindPath),
                new[] { typeof(Point), typeof(Point), typeof(uint) });
            open = AccessTools.Field(typeof(PathFinderFast), "mOpen");
            if (target == null || open == null || open.IsStatic || open.FieldType.IsValueType ||
                !open.FieldType.IsGenericType || open.FieldType.GetGenericTypeDefinition().FullName != "Algorithms.PriorityQueueB`1" ||
                open.FieldType.GetGenericArguments()[0] != typeof(int)) return false;
            orderField = AccessTools.Field(open.FieldType, "mComparer");
            if (orderField == null || orderField.IsStatic || orderField.FieldType != typeof(IComparer<int>)) return false;
            matrixField = null;
            if (scores)
            {
                try { matrixField = BindScores(typeof(PathFinderFast)); }
                catch (Exception) { matrixField = null; }
                if (matrixField == null && audit) return false;
                if (matrixField == null) Log.Warn("NATIVE ROUTE COMPARE using engine comparer");
            }
            h.Patch(target, transpiler: new HarmonyMethod(typeof(RouteHeap), nameof(Replace)));
            Log.Info("NATIVE ROUTE HEAP installed");
            if (matrixField != null) Log.Info("NATIVE ROUTE COMPARE installed");
            if (audit) Log.Info("NATIVE ROUTE HEAP audit=engine");
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("NATIVE ROUTE HEAP using original queue: " + ex.GetType().Name);
            return false;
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
                if (audit) code.Insert(++i, new CodeInstruction(OpCodes.Ldarg_0));
                var begin = AccessTools.Method(typeof(RouteHeap), audit ? nameof(BeginAudit) : nameof(Begin));
                code.Insert(++i, new CodeInstruction(OpCodes.Call, begin));
                code.Insert(++i, new CodeInstruction(OpCodes.Stloc, heap));
            }
            else
            {
                var replacement = AccessTools.Method(typeof(RouteHeap), method.Name);
                if (method.Name == "get_Count")
                {
                    if (audit) replacement = AccessTools.Method(typeof(RouteHeap), nameof(CountAudit));
                }
                else if (audit || matrixField != null)
                    replacement = AccessTools.Method(typeof(RouteHeap), method.Name + (audit ? "Audit" : "Live"))
                        .MakeGenericMethod(matrixField?.FieldType.GetElementType() ?? typeof(int));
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
