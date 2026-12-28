using System;
using System.Collections.Generic;
using System.IO;
using DXVision;
using TABMP.Net;

namespace TABMP.MP;

// A receipt describes an observed refusal in the synchronous replay path.
// No refusal is *not* a success: queued work, confirmations and placement
// retries may still be pending. Never run CanExecute or dispatch a second time.
internal static class NativeDispatch
{
    internal const string SlotChanged = "奖励、驻军或雇佣兵已变化，请重新选择。";

    internal enum Reason : byte
    {
        None, Selection, Target, Occupied, Duplicate, UnknownCommand, Exception,
        Refused, Placement, NoQueue, OrderChanged, NoHud, Defeated, OwnerGone, SlotChanged
    }

    // NativePacket already protects this suffix, its tick and the ordered
    // command list together. Use one tagged byte per order, including mayors.
    const int Tag = 0xD0;
    sealed class Batch
    {
        internal readonly long Tick;
        internal readonly NetCommand[] Orders;
        internal readonly byte[] Results;
        internal Batch(long tick, List<NetCommand> orders)
        {
            Tick = tick;
            Orders = orders.ToArray();
            Results = new byte[Orders.Length];
        }
    }

    // Lockstep.Preload and Take copy the list, but retain each command
    // object. Bind by identity even when two commands have identical data
    // or the driver runs them in a different order. Only the dispatch thread
    // can attribute an observation; unrelated worker sounds are ignored.
    static volatile Batch active;
    [ThreadStatic] static Scope current;

    sealed class Scope : IDisposable
    {
        readonly Scope previous;
        internal readonly Batch Owner;
        internal readonly int Index;
        internal bool Invoking;
        internal Scope(Batch owner, int index)
        {
            previous = current;
            Owner = owner;
            Index = index;
            current = this;
        }
        public void Dispose() => current = previous;
    }

    static int Count(List<NetCommand> orders)
    {
        if (orders == null || orders.Count > NativePacket.OrderLimit)
            throw new InvalidDataException("Invalid native order count");
        for (int i = 0; i < orders.Count; i++)
            if (orders[i] == null) throw new InvalidDataException("Missing native order");
        return orders.Count;
    }

    // The next published view includes all changes from this boundary,
    // including natural promotions on ticks with no player input.
    internal static long Boundary { get; private set; } = -1;

    internal static void Begin(long tick, List<NetCommand> orders)
    {
        if (tick < 0 || active != null) throw new InvalidDataException("Invalid native dispatch boundary");
        if (Count(orders) > 0) active = new Batch(tick, orders);
        Boundary = tick;
    }

    internal static IDisposable Observe(NetCommand order)
    {
        var batch = active;
        if (batch == null) return null;
        for (int i = 0; i < batch.Orders.Length; i++)
            if (ReferenceEquals(batch.Orders[i], order)) return new Scope(batch, i);
        // Mask an enclosing replay if an unrelated order is run recursively.
        return current == null ? null : new Scope(null, -1);
    }

    internal readonly struct CallWindow : IDisposable
    {
        readonly bool previous;
        internal CallWindow(bool previous) => this.previous = previous;
        public void Dispose()
        {
            if (current != null) current.Invoking = previous;
        }
    }

    internal static CallWindow Invoking()
    {
        var window = new CallWindow(current?.Invoking == true);
        if (current != null) current.Invoking = true;
        return window;
    }

    internal static void GameError()
    {
        // Error sounds during diagnostic probes, or outside replay, are
        // not evidence about this order. Placements use the outer result.
        if (current?.Invoking == true) Reject(Reason.Refused);
    }

    internal static void InspectTarget(DXGame game, ulong id)
    {
        if (current?.Owner == null || id == 0) return;
        try
        {
            var target = game.GetEntityByID(id);
            if (target == null || target.Disposed) Reject(Reason.Target);
        }
        catch (Exception) { } // A failed observation cannot change the replay.
    }

    internal static void Reject(Reason reason)
    {
        var scope = current;
        var batch = scope?.Owner;
        if (batch == null || batch != active || reason == Reason.None) return;
        int index = scope.Index;
        var kind = (CmdKind)batch.Orders[index].Kind;
        if (!Allowed(kind, reason)) return;
        var prior = (Reason)batch.Results[index];
        // Preserve precise skip causes over the generic error sound. A
        // missing target is advisory: the HUD may fall back to a point.
        if (prior == Reason.None || prior == Reason.Refused ||
            (prior == Reason.Target && reason != Reason.Refused) ||
            (reason == Reason.Exception && prior != Reason.UnknownCommand))
            batch.Results[index] = (byte)reason;
    }

    static bool Allowed(CmdKind kind, Reason reason)
    {
        bool hud = kind == CmdKind.HudExecute || kind == CmdKind.HudRightClick;
        switch (reason)
        {
            case Reason.None: return true;
            case Reason.Target:
            case Reason.Selection: return hud;
            case Reason.Occupied:
            case Reason.Duplicate:
            case Reason.Placement:
            case Reason.SlotChanged:
            case Reason.UnknownCommand: return kind == CmdKind.HudExecute;
            case Reason.NoQueue:
            case Reason.OrderChanged:
            case Reason.OwnerGone: return kind == CmdKind.CancelOrder;
            case Reason.NoHud: return hud || kind == CmdKind.RepairAll;
            case Reason.Exception:
            case Reason.Refused:
            case Reason.Defeated: return hud || kind == CmdKind.RepairAll || kind == CmdKind.CancelOrder;
            default: return false;
        }
    }

    // Stamp the completed batch in place. Each Begin owns a different array,
    // and no asynchronous sender ever sees the mutable dispatch state.
    internal static byte[] Receipts(long tick, List<NetCommand> orders)
    {
        var batch = active;
        int count = Count(orders);
        if (count == 0 && batch == null) return null;
        if (batch == null || batch.Tick != tick || count != batch.Orders.Length)
            throw new InvalidDataException("Mismatched native dispatch frame");
        for (int i = 0; i < count; i++)
            if (!ReferenceEquals(orders[i], batch.Orders[i]))
                throw new InvalidDataException("Changed native dispatch order");
        active = null;
        for (int i = 0; i < count; i++) batch.Results[i] |= Tag;
        return batch.Results;
    }

    // The validated prefix is read through a bounded stream. Keep the
    // original frame intact, including its already-verified receipt bytes.
    internal static string[] Unpack(List<NetCommand> orders, byte[] frame, out int length)
        => Unpack(orders, frame, out length, out _);

    // Slots can repeat. Track each refusal by its command's position,
    // independently of the translated display text.
    internal static string[] Unpack(List<NetCommand> orders, byte[] frame, out int length, out int refusals)
    {
        refusals = 0;
        int count = Count(orders);
        length = frame?.Length ?? 0;
        if (count == 0) return null;
        if (length <= count)
            throw new InvalidDataException("Missing native dispatch receipts");
        length -= count;
        var messages = new string[count];
        for (int i = 0; i < count; i++)
        {
            int code = frame[length + i];
            var reason = (Reason)(code & 15);
            var kind = (CmdKind)orders[i].Kind;
            if ((code & 0xF0) != Tag || !Allowed(kind, reason))
                throw new InvalidDataException("Invalid native dispatch receipt");
            // During placement Builds records the game's error sound in
            // _failed and reports Placement after the call returns. A cell
            // conflict detected by our own overlap check stays silent.
            if (reason == Reason.Refused || reason == Reason.Placement) refusals |= 1 << i;
            messages[i] = Message(kind, reason);
        }
        return messages;
    }

    // The HUD has a single notice line. Keep the first two distinct
    // reasons in click order and retain the full per-order list for logs.
    internal struct Notice
    {
        string first, second;
        bool more;
        internal int Count { get; private set; }
        internal bool Sound { get; private set; }

        internal void Add(string message, bool sound)
        {
            Count++;
            Sound |= sound;
            if (first == null) first = message;
            else if (first != message)
            {
                if (second == null) second = message;
                else if (second != message) more = true;
            }
        }

        internal string Text => Count < 2 ? first :
            $"{Count} 条操作有提示。{first}{second}" + (more ? "…" : "");
    }

    static string Message(CmdKind kind, Reason reason)
    {
        switch (reason)
        {
            case Reason.None: return null;
            case Reason.Selection: return "未找到所选单位或建筑，请重新选择。";
            case Reason.Target: return "原目标已失效，请检查单位当前的行动。";
            case Reason.Occupied: return "建造位置已被占用，请更换位置。";
            case Reason.Duplicate: return "同一位置的重复建造指令已忽略。";
            case Reason.UnknownCommand: return "当前选择没有这项指令，请重新选择。";
            case Reason.Placement: return "游戏拒绝了建造请求，请检查选址和建造条件。";
            case Reason.NoQueue: return "找不到可取消的生产队列。";
            case Reason.OrderChanged: return "生产队列已变化，未取消原订单。";
            case Reason.OwnerGone: return "生产单位或建筑已不存在，无法取消订单。";
            case Reason.SlotChanged: return SlotChanged;
            case Reason.NoHud: return "主机操作界面尚未就绪，请稍后重试。";
            case Reason.Defeated: return "基地已经陷落，无法继续下达指令。";
            case Reason.Refused:
                if (kind == CmdKind.RepairAll) return "游戏拒绝了维修操作，请检查建筑状态。";
                if (kind == CmdKind.CancelOrder) return "游戏拒绝了取消请求，请检查生产队列。";
                return "游戏拒绝了这项操作，请检查执行条件。";
            case Reason.Exception:
                if (kind == CmdKind.RepairAll) return "全部维修时出现异常，请检查建筑状态。";
                if (kind == CmdKind.CancelOrder) return "取消订单时出现异常，请检查生产队列。";
                return "主机执行指令时出现异常，请检查当前状态。";
            default: throw new InvalidDataException("Unknown native dispatch reason");
        }
    }
}
