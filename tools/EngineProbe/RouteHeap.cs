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

    // Read each candidate's live key once during a sift. The engine's
    // node array is private to the locked finder and may change between
    // operations, even for repeated indices already on the frontier.
    interface IOrder
    {
        int Key(int node);
        int Compare(int a, int b);
    }

    readonly struct EngineOrder : IOrder
    {
        readonly IComparer<int> order;
        internal EngineOrder(IComparer<int> order) => this.order = order;
        public int Key(int node) => node;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(int a, int b) => order.Compare(a, b);
    }

    internal int Push(int v) => PushCore(v, new EngineOrder(comparer));

    int PushCore<TOrder>(int v, TOrder order) where TOrder : struct, IOrder
    {
        int i = Count;
        if (i == nodes.Length) Array.Resize(ref nodes, nodes.Length * 2);
        Count++;
        var a = nodes;
        if (i > 0)
        {
            int key = order.Key(v);
            do
            {
                int parent = (i - 1) >> 1;
                int other = a[parent];
                if (order.Compare(key, order.Key(other)) >= 0) break;
                a[i] = other;
                i = parent;
            }
            while (i > 0);
        }
        a[i] = v;
        return i;
    }

    internal int Pop() => PopCore(new EngineOrder(comparer));

    int PopCore<TOrder>(TOrder order) where TOrder : struct, IOrder
    {
        var a = nodes;
        int first = a[0];
        int length = --Count;
        if (length == 0) return first;
        int v = a[length], i = 0;
        if (length >= 2)
        {
            int key = order.Key(v);
            do
            {
                int left = i * 2 + 1, right = left + 1;
                int leftKey = order.Key(a[left]);
                int child = order.Compare(key, leftKey) > 0 ? left : i;
                // Unchecked subtraction can overflow. Compare against
                // the parent first, then the current best against right.
                int best = child == i ? key : leftKey;
                if (right < length && order.Compare(best, order.Key(a[right])) > 0) child = right;
                if (child == i) break;
                a[i] = a[child];
                i = child;
            }
            while (i < length / 2);
        }
        a[i] = v;
        return first;
    }

    Array matrix;
    readonly unsafe struct Scores<T> : IOrder where T : unmanaged
    {
        readonly T* rows;
        readonly int length;

        internal Scores(T* rows, int length)
        {
            this.rows = rows;
            this.length = length;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Key(int index)
        {
            // BindScores checks that F is the first Int32 at offset 0.
            // Retain managed index checks before the one field load.
            if ((uint)index >= (uint)length) throw new IndexOutOfRangeException();
            return *(int*)(rows + index);
        }

        public int Compare(int a, int b) => unchecked(a - b);
    }

    unsafe int PushLive<T>(int v) where T : unmanaged
    {
        if (!(matrix is T[] rows)) return Push(v);
        fixed (T* data = rows)
            return PushCore(v, new Scores<T>(data, rows.Length));
    }

    unsafe int PopLive<T>() where T : unmanaged
    {
        if (!(matrix is T[] rows)) return Pop();
        fixed (T* data = rows)
            return PopCore(new Scores<T>(data, rows.Length));
    }

    // Engine binding. Limit this substitution to the five queue operations
    // of the known finder. The engine owns the lock, nodes, costs, neighbours,
    // limits and path reconstruction. Each private worker has its own finder.
    static readonly ConditionalWeakTable<object, RouteHeap> heaps = new();
    static readonly ConditionalWeakTable<object, RouteHeap>.CreateValueCallback factory = _ => new RouteHeap();
    static FieldInfo open, orderField, matrixField;
    static bool audit, visited;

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
        steps = Environment.GetEnvironmentVariable("TABMP_PROBE_ROUTE_STEPS") == "1";
        visited = Environment.GetEnvironmentVariable("TABMP_PROBE_ROUTE_VISITED") == "1";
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

    // Worker scratch belongs to a single locked finder. No other thread
    // can observe its previous neighbour, dx or dy. Both deltas are
    // overwritten before use. Restrict the arithmetic to coordinates
    // which cannot overflow the original Abs(Int32) calls.
    static bool CanSkipVisited(PathFinderFast finder, Point end) =>
        Paths.IsRouteWorker(finder) && !finder.DebugProgress && !finder.DebugFoundPath &&
        finder.Formula == HeuristicFormula.Fast && !finder.PunishChangeDirection &&
        end.X >= 0 && end.X <= ushort.MaxValue && end.Y >= 0 && end.Y <= ushort.MaxValue;

    static bool steps;
    static uint[,] stepGrid;
    static uint stepMask;
    static byte[] stepTable, openCells;
    static int stepHits;
    internal static int StepHits => stepHits;
    internal static bool StepsEnabled => steps;

    // Prepare once on the coordinator, between two worker barriers. Index by
    // destination using the finder's own mNewLocation. Bits 0..3 are cardinal
    // entries, 4..7 need both elbow cells clear too. No reuse across snapshots.
    internal static void PrepareSteps(uint[,] cells, uint mask)
    {
        stepGrid = null;
        const int size = 512, pitch = size + 2;
        if (!steps || cells == null || cells.GetLength(0) != size || cells.GetLength(1) != size ||
            cells.GetLowerBound(0) != 0 || cells.GetLowerBound(1) != 0) return;
        var pass = openCells ??= new byte[pitch * pitch];
        var table = stepTable ??= new byte[size * size];
        for (int x = 0; x < size; ++x)
            for (int y = 0, p = pitch + 1 + x; y < size; ++y, p += pitch)
                pass[p] = (byte)((cells[x, y] & mask) == 0 ? 1 : 0);
        int k = 0;
        for (int y = 0; y < size; ++y)
            for (int x = 0, p = (y + 1) * pitch + 1; x < size; ++x, ++p)
            {
                int left = pass[p - 1], right = pass[p + 1];
                int up = pass[p - pitch], down = pass[p + pitch];
                table[k++] = (byte)(pass[p] * (15 | ((left & down) << 4) | ((left & up) << 5) |
                    ((right & up) << 6) | ((right & down) << 7)));
            }
        stepMask = mask;
        stepGrid = cells;
    }
    internal static void EndSteps() => stepGrid = null;

    static byte[] GetSteps(PathFinderFast finder, Point origin, uint mask, uint[,] cells, sbyte[,] dir, int shift)
    {
        if (stepGrid == null || !Paths.IsRouteWorker(finder) || stepGrid != cells || mask != stepMask ||
            (uint)origin.X >= 512 || (uint)origin.Y >= 512 || shift != 9 || !finder.Diagonals || finder.ModeAvailableCellsAreZero ||
            finder.DebugProgress || finder.DebugFoundPath || finder.PunishChangeDirection ||
            finder.Formula != HeuristicFormula.Fast || dir == null || dir.GetLength(0) != 8 ||
            dir.GetLength(1) != 2 || dir.GetLowerBound(0) != 0 || dir.GetLowerBound(1) != 0 ||
            dir[4,0] != 1 || dir[4,1] != -1 || dir[5,0] != 1 || dir[5,1] != 1 ||
            dir[6,0] != -1 || dir[6,1] != 1 || dir[7,0] != -1 || dir[7,1] != -1) return null;
        System.Threading.Interlocked.Increment(ref stepHits);
        return stepTable;
    }

    static bool AddStepsGuard(List<CodeInstruction> code, ILGenerator generator)
    {
        var finder = typeof(PathFinderFast);
        FieldInfo Field(string name) => AccessTools.Field(finder, name);
        var grid = Field("mGrid");
        var dir = Field("mDirection");
        var shift = Field("mGridYLog2");
        var location = Field("mNewLocation");
        if (grid?.FieldType != typeof(uint[,]) || dir?.FieldType != typeof(sbyte[,]) ||
            shift?.FieldType != typeof(ushort) || location?.FieldType != typeof(int)) return false;
        int At(string name) => code.FindIndex(c => c.opcode == OpCodes.Ldfld && Equals(c.operand, Field(name)));
        int mode = At("ModeAvailableCellsAreZero"), pass = At("mHeavyDiagonals") - 1;
        if (mode < 2 || pass <= mode + 2 || code[pass].opcode != OpCodes.Ldarg_0 ||
            code[mode - 2].opcode != OpCodes.Bge || !(code[mode - 2].operand is Label skip) ||
            code[mode + 1].opcode != OpCodes.Brfalse || !(code[mode + 1].operand is Label nonzero)) return false;
        // Harmony may assign several labels to the same destination.
        // Compare the actual target instructions, not the labels.
        int next = code.FindIndex(c => c.labels.Contains(skip));
        bool To(int i, OpCode op, OpCode shortOp, int target) =>
            (code[i].opcode == op || code[i].opcode == shortOp) &&
            code[i].operand is Label label && code[target].labels.Contains(label);
        bool Mask(int i) => code[i].opcode == OpCodes.Call &&
            code[i].operand is MethodInfo method && method.DeclaringType == typeof(uint[,]) &&
            method.Name == "Get" && code[i + 1].opcode == OpCodes.Ldarg_3 && code[i + 2].opcode == OpCodes.And;
        int start = code.FindIndex(c => c.labels.Contains(nonzero));
        if (start <= mode || pass - start != 117 || code[start].opcode != OpCodes.Ldarg_0 ||
            next <= pass || !Equals(code[start + 1].operand, grid) || !Mask(start + 6) ||
            !To(start + 9, OpCodes.Brtrue, OpCodes.Brtrue_S, next) ||
            !To(start + 12, OpCodes.Brfalse, OpCodes.Brfalse_S, pass) ||
            code[start + 13].opcode != OpCodes.Ldloc_3 ||
            code[start + 14].opcode != OpCodes.Ldc_I4_4 || code[start + 15].opcode != OpCodes.Sub ||
            code[start + 16].opcode != OpCodes.Switch || !(code[start + 16].operand is Label[] cases) ||
            cases.Length != 4 || !(code[start + 17].operand is Label success) ||
            !code[pass].labels.Contains(success)) return false;
        for (int n = 0; n < 4; ++n)
        {
            int i = start + 18 + 25 * n;
            if (!code[i].labels.Contains(cases[n]) || !Equals(code[i + 1].operand, grid) ||
                !Equals(code[i + 13].operand, grid) ||
                code[i + 7].opcode != (n == 0 || n == 3 ? OpCodes.Add : OpCodes.Sub) ||
                code[i + 17].opcode != (n < 2 ? OpCodes.Sub : OpCodes.Add) ||
                !Mask(i + 8) || !Mask(i + 20) ||
                !To(i + 11, OpCodes.Brtrue, OpCodes.Brtrue_S, next)) return false;
            if (n == 3 ? !To(i + 23, OpCodes.Brtrue, OpCodes.Brtrue_S, next)
                       : !To(i + 23, OpCodes.Brfalse, OpCodes.Brfalse_S, pass) ||
                         !To(i + 24, OpCodes.Br, OpCodes.Br_S, next)) return false;
        }
        for (int i = start; i <= pass; ++i) if (code[i].blocks.Count != 0) return false;
        var table = generator.DeclareLocal(typeof(byte[]));
        var original = generator.DefineLabel();
        var guard = new List<CodeInstruction>();
        void Emit(OpCode op, object operand = null) => guard.Add(new CodeInstruction(op, operand));
        Emit(OpCodes.Ldloc, table);
        Emit(OpCodes.Brfalse, original);
        Emit(OpCodes.Ldloc, table);
        Emit(OpCodes.Ldarg_0); Emit(OpCodes.Ldfld, location);
        Emit(OpCodes.Ldelem_U1);
        Emit(OpCodes.Ldc_I4_1); Emit(OpCodes.Ldloc_3); Emit(OpCodes.Shl); Emit(OpCodes.And);
        Emit(OpCodes.Brfalse, skip); Emit(OpCodes.Br, success);
        guard[0].labels.AddRange(code[start].labels);
        code[start].labels.Clear();
        code[start].labels.Add(original);
        code.InsertRange(start, guard);
        code.InsertRange(0, new[] {
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_1), new CodeInstruction(OpCodes.Ldarg_3),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, grid),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, dir),
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldfld, shift),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RouteHeap), nameof(GetSteps))),
            new CodeInstruction(OpCodes.Stloc, table)
        });
        return true;
    }

    static bool AddVisitedGuard(List<CodeInstruction> code, ILGenerator generator)
    {
        // Locate and verify the original closed/open dominance test. If
        // the engine changes the test or jumps anywhere else, do nothing.
        var finder = typeof(PathFinderFast);
        bool Field(int i, OpCode op, Type type, string name) =>
            code[i].opcode == op && code[i].operand is FieldInfo f && f.DeclaringType == type && f.Name == name;
        bool Load(int i, string name) => Field(i, OpCodes.Ldfld, finder, name);
        bool Self(int i) => code[i].opcode == OpCodes.Ldarg_0;
        bool Branch(int i, OpCode op, OpCode shortOp, int target) =>
            (code[i].opcode == op || code[i].opcode == shortOp) && code[i].operand is Label label &&
            code[target].labels.Contains(label);
        bool Delta(int i, string axis)
        {
            var addr = code[i + 3];
            bool end = addr.operand is ParameterInfo p ? p.Position == 1 :
                addr.operand is int n ? n == 2 : addr.operand is byte b && b == 2;
            return Self(i) && Self(i + 1) && Load(i + 2, "mNewLocation" + axis) &&
                (addr.opcode == OpCodes.Ldarga_S || addr.opcode == OpCodes.Ldarga) && end &&
                code[i + 4].opcode == OpCodes.Call &&
                Equals(code[i + 4].operand, typeof(Point).GetProperty(axis).GetGetMethod()) &&
                code[i + 5].opcode == OpCodes.Sub && code[i + 6].opcode == OpCodes.Call &&
                Equals(code[i + 6].operand, typeof(Math).GetMethod("Abs", new[] { typeof(int) })) &&
                Field(i + 7, OpCodes.Stfld, finder, axis == "X" ? "dx" : "dy");
        }
        int start = code.FindIndex(ins => ins.opcode == OpCodes.Stfld &&
            ins.operand is FieldInfo f && f.DeclaringType == finder && f.Name == "dx") - 7;
        if (start < 1 || start + 18 >= code.Count || !Field(start - 1, OpCodes.Stfld, finder, "mNewG") ||
            !Delta(start, "X") || !Delta(start + 8, "Y") ||
            !Self(start + 16) || !Load(start + 17, "mPunishChangeDirection") ||
            !(code[start + 18].operand is Label noPenalty)) return false;
        int at = code.FindIndex(ins => ins.labels.Contains(noPenalty));
        if (at <= start + 18 || at + 26 >= code.Count || !Branch(start + 18, OpCodes.Brfalse, OpCodes.Brfalse_S, at) ||
            !Self(at) || !Self(at + 1) || !Load(at + 2, "mCalcGrid") ||
            !Self(at + 3) || !Load(at + 4, "mNewLocation") ||
            code[at + 5].opcode != OpCodes.Ldelem || !(code[at + 5].operand is Type node) ||
            !node.IsValueType || ((FieldInfo)code[at + 2].operand).FieldType != node.MakeArrayType() ||
            !Field(at + 6, OpCodes.Stfld, finder, "mCalcGrid_mNewLocation")) return false;

        bool Scratch(int i, string field) => Self(i) &&
            Field(i + 1, OpCodes.Ldflda, finder, "mCalcGrid_mNewLocation") &&
            Field(i + 2, OpCodes.Ldfld, node, field);
        if (!Scratch(at + 7, "Status") || !Self(at + 10) || !Load(at + 11, "mOpenNodeValue") ||
            !Branch(at + 12, OpCodes.Beq, OpCodes.Beq_S, at + 19) ||
            !Scratch(at + 13, "Status") || !Self(at + 16) || !Load(at + 17, "mCloseNodeValue") ||
            !Branch(at + 18, OpCodes.Bne_Un, OpCodes.Bne_Un_S, at + 25) ||
            !Scratch(at + 19, "G") || !Self(at + 22) || !Load(at + 23, "mNewG") ||
            !(code[at + 24].operand is Label skip)) return false;
        int next = code.FindIndex(ins => ins.labels.Contains(skip));
        if (next <= at + 25 || next + 3 >= code.Count ||
            !Branch(at + 24, OpCodes.Ble, OpCodes.Ble_S, next) ||
            code[next].opcode != OpCodes.Ldloc_3 || code[next + 1].opcode != OpCodes.Ldc_I4_1 ||
            code[next + 2].opcode != OpCodes.Add || code[next + 3].opcode != OpCodes.Stloc_3) return false;
        for (int i = start; i <= next; i++) if (code[i].blocks.Count != 0) return false;

        // Preserve the original body for every accepted node. A managed
        // element address keeps null and bounds checks, and never escapes.
        var enabled = generator.DeclareLocal(typeof(bool));
        var cell = generator.DeclareLocal(node.MakeByRefType());
        var original = generator.DefineLabel();
        var cost = generator.DefineLabel();
        var guard = new List<CodeInstruction>();
        void Emit(OpCode op, object operand = null) => guard.Add(new CodeInstruction(op, operand));
        void Read(int i) => Emit(OpCodes.Ldfld, code[at + i].operand);
        Emit(OpCodes.Ldloc, enabled);
        Emit(OpCodes.Brfalse, original);
        Emit(OpCodes.Ldarg_0); Read(2);
        Emit(OpCodes.Ldarg_0); Read(4);
        Emit(OpCodes.Ldelema, node);
        Emit(OpCodes.Stloc, cell);
        Emit(OpCodes.Ldloc, cell); Read(9);
        Emit(OpCodes.Ldarg_0); Read(11);
        Emit(OpCodes.Beq, cost);
        Emit(OpCodes.Ldloc, cell); Read(9);
        Emit(OpCodes.Ldarg_0); Read(17);
        Emit(OpCodes.Bne_Un, original);
        Emit(OpCodes.Ldloc, cell);
        guard[guard.Count - 1].labels.Add(cost);
        Read(21);
        Emit(OpCodes.Ldarg_0); Read(23);
        Emit(OpCodes.Ble, skip);
        guard[0].labels.AddRange(code[start].labels);
        code[start].labels.Clear();
        code[start].labels.Add(original);
        code.InsertRange(start, guard);
        code.InsertRange(0, new[] {
            new CodeInstruction(OpCodes.Ldarg_0), new CodeInstruction(OpCodes.Ldarg_2),
            new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(RouteHeap), nameof(CanSkipVisited))),
            new CodeInstruction(OpCodes.Stloc, enabled)
        });
        return true;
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
        if (steps)
        {
            if (AddStepsGuard(code, generator)) Log.Info("NATIVE ROUTE STEPS installed");
            else if (audit) throw new InvalidOperationException("Requested step table unavailable for audit");
            else { steps = false; Log.Warn("NATIVE ROUTE STEPS using engine checks"); }
        }
        if (visited)
        {
            if (AddVisitedGuard(code, generator)) Log.Info("NATIVE ROUTE VISITED installed");
            else if (audit) throw new InvalidOperationException("Requested visited guard unavailable for audit");
            else Log.Warn("NATIVE ROUTE VISITED using original check");
        }
        return code;
    }
}
