using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

public sealed partial class Session
{
    // Last view actually applied to this HUD, including a return checkpoint.
    internal long NativeCancelView => checkedTick;
}

public static partial class Queue
{
    // ZXOrder is a value type. Repeated training jobs can have identical
    // command instances, targets and even identical positions in successive
    // views. Use the existing identity string to identify the view clicked.
    // No extra bytes on ordinary frames, no changes to saves or LAN orders.
    static string Stamp(long view, string identity) =>
        "N" + view.ToString("X16", CultureInfo.InvariantCulture) + identity;

    static void ExecuteBound(object controller, int index, string stamp)
    {
        if (stamp.Length <= 17 || stamp[0] != 'N' ||
            !long.TryParse(stamp.Substring(1, 16), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long view) ||
            view < 0 || view >= NativeDispatch.Boundary ||
            !bindings.TryGetValue(controller, out var binding) ||
            !binding.Find(controller, view, index, out int live) ||
            stamp != Stamp(view, Identity(live < 0 ? SafeCurrent(controller) : OrderCommand(controller, live))))
        {
            NativeDispatch.Reject(NativeDispatch.Reason.OrderChanged);
            return;
        }
        if (live < 0) _cancelCurrent.Invoke(controller, null);
        else _cancelQueued.Invoke(controller, new object[] { live });
    }

    // One record per live order. Indexes only decrease, finally becoming
    // -1 (started), so even an indefinitely paused room retains at most
    // one interval per position per live order. A removed job has no owner.
    sealed class Position
    {
        readonly long since;
        readonly int index;
        readonly Position previous;

        internal Position(int index, Position old = null)
        {
            since = NativeDispatch.Boundary;
            this.index = index;
            previous = old?.since == since ? old.previous : old;
        }

        internal bool Was(long view, int slot)
        {
            for (var p = this; p != null; p = p.previous)
                if (p.since <= view) return p.index == slot;
            return false;
        }
    }

    sealed class Binding
    {
        internal object Current;
        internal Position Running;
        internal uint Starts;
        internal IList List;
        internal int Version;
        internal readonly List<Position> Waiting = new();

        internal bool Matches(IList list) =>
            ReferenceEquals(List, list) && (list == null || Version == version(list) && Waiting.Count == list.Count);

        internal void Publish(object current, IList list)
        {
            if (!ReferenceEquals(current, Current) || Running == null)
            {
                Current = current;
                Running = current == null ? null : new Position(-1);
            }
            if (Matches(list)) return;
            // An unobserved edit (including replacement by equal values)
            // cannot certify continuity. Start fresh at the next publication.
            List = list;
            Version = list == null ? 0 : version(list);
            Waiting.Clear();
            if (list != null)
                for (int i = 0; i < list.Count; ++i) Waiting.Add(new Position(i));
        }

        internal bool Find(object owner, long view, int index, out int live)
        {
            live = -1;
            if (Running?.Was(view, index) == true)
                return Current != null && ReferenceEquals(Current, SafeCurrent(owner));
            if (index < 0 || !Matches(Orders(owner))) return false;
            for (int i = 0; i < Waiting.Count; ++i)
                if (Waiting[i].Was(view, index)) { live = i; return true; }
            return false;
        }

        internal bool OneEdit(IList list, int delta) =>
            list != null && ReferenceEquals(list, List) && list.Count == Waiting.Count + delta &&
            version(list) == unchecked(Version + 1);

        internal void Remove(int slot)
        {
            Version = unchecked(Version + 1);
            Waiting.RemoveAt(slot);
            for (int i = slot; i < Waiting.Count; ++i)
                Waiting[i] = new Position(i, Waiting[i]);
        }
    }

    static readonly ConditionalWeakTable<object, Binding> bindings = new();
    static Func<IList, int> version;

    // Called at the existing NativeOrders sampling point. A second sample
    // for a newly joined seat is idempotent. All callbacks observe the
    // controller on its game thread, never the socket or drawing thread.
    internal static void PublishOrders(object controller, object command, IList orders)
    {
        if (version == null || NativeDispatch.Boundary < 0) return;
        if (!bindings.TryGetValue(controller, out var binding))
        {
            if (command == null && (orders == null || orders.Count == 0)) return;
            binding = new Binding();
            bindings.Add(controller, binding);
        }
        binding.Publish(command, orders);
    }

    // CCommandable.method_1 is the current-command setter. Even assigning
    // the very same singleton again ends the previous job's lifetime.
    static void BeforeAssignment(object __instance, object __0)
    {
        if (!bindings.TryGetValue(__instance, out var b)) return;
        b.Running = null;
        b.Current = null;
        if (__0 != null) b.Starts = unchecked(b.Starts + 1);
    }

    static void BeforeReset(object __instance) => bindings.Remove(__instance);

    static void BeforeEdit(object __instance, out Binding __state)
    {
        __state = bindings.TryGetValue(__instance, out var b) && b.Matches(Orders(__instance)) ? b : null;
    }

    static void AfterAppend(object __instance, Binding __state)
    {
        var b = __state;
        if (b == null || !b.OneEdit(Orders(__instance), 1)) return;
        b.Version = unchecked(b.Version + 1);
        b.Waiting.Add(new Position(b.Waiting.Count));
    }

    static void AfterRemoval(object __instance, int __0, Binding __state)
    {
        var b = __state;
        if (b != null && __0 >= 0 && __0 < b.Waiting.Count &&
            b.OneEdit(Orders(__instance), -1)) b.Remove(__0);
    }

    struct Promotion
    {
        internal Binding Binding;
        internal object Command;
        internal uint Starts;
        internal int Version;
    }

    // method_2 is the only handoff from queue head to running command.
    // Require one verified removal and one corresponding start. No
    // matching by type when an earlier order vanished or was replaced.
    static void BeforeAdvance(object __instance, out Promotion __state)
    {
        __state = default;
        if (!bindings.TryGetValue(__instance, out var b)) return;
        b.Running = null;
        b.Current = null;
        if (b.Waiting.Count == 0 || !b.Matches(Orders(__instance))) return;
        __state = new Promotion { Binding = b, Command = OrderCommand(__instance, 0),
            Starts = b.Starts, Version = b.Version };
    }

    static void AfterAdvance(object __instance, Promotion __state)
    {
        var b = __state.Binding;
        if (b == null || b.Version != __state.Version || !b.OneEdit(Orders(__instance), -1)) return;
        if (__state.Command != null && b.Starts == unchecked(__state.Starts + 1) &&
            ReferenceEquals(SafeCurrent(__instance), __state.Command))
        {
            b.Current = __state.Command;
            b.Running = new Position(-1, b.Waiting[0]);
        }
        b.Remove(0);
    }

    internal static void InstallOrderBindings(Harmony h)
    {
        const string owner = "ZX.Components.CCommandable::";
        var list = Expression.Parameter(typeof(IList));
        var field = _orders.PropertyType.GetField("_version", BindingFlags.Instance | BindingFlags.NonPublic);
        version = Expression.Lambda<Func<IList, int>>(
            Expression.Field(Expression.Convert(list, _orders.PropertyType), field), list).Compile();
        HarmonyMethod Hook(string name) => new(typeof(Queue), name);
        h.Patch(G.M(owner + "OnReset"), Hook(nameof(BeforeReset)));
        h.Patch(G.M(owner + "method_1"), Hook(nameof(BeforeAssignment)));
        h.Patch(G.M(owner + "method_2"), Hook(nameof(BeforeAdvance)), Hook(nameof(AfterAdvance)));
        h.Patch(G.M(owner + "method_3"), Hook(nameof(BeforeEdit)), Hook(nameof(AfterAppend)));
        h.Patch(_cancelQueued, Hook(nameof(BeforeEdit)), Hook(nameof(AfterRemoval)));
    }
}
