using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq.Expressions;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// Accept the server cursor for the existing HUD. Never commit a local
// simulation frame and never claim that a local simulation hash was taken.
public sealed partial class Lockstep
{
    internal void Present(long tick, bool returning)
    {
        lock (_lock)
        {
            if (!ReplayClock.NativeSeat || !ReplayMode || tick < 0 || CanRun(tick) ||
                (returning ? NextTick != 0 : tick != NextTick))
                throw new InvalidDataException("Invalid display cursor");
            NextTick = checked(tick + 1);
        }
    }
}

public sealed partial class Session
{
    readonly NativeMusic nativeMusic = new NativeMusic();

    void PresentMusic()
    {
        string result = nativeWorld.Result;
        nativeMusic.Update(result == "Lost" ? MusicCue.Ambient : nativeWorld.Score,
            Driver.WallMs, result: result != null);
    }

    NativeWorld nativeWorld;
    readonly NativeCatchUp nativeCatchUp = new NativeCatchUp();
    bool nativeSmooth;
    bool showingResult;
    internal bool SmoothPan => nativeSmooth && SeatRunning && !NativeInterrupted();
    static readonly bool testBallotOnly = Environment.GetEnvironmentVariable("TABMP_SEAT_BALLOT_ONLY") == "1";

    // Hud.CommandFromId tries the selected owners in order, then the global
    // table. Stop doing scene lookups as soon as an owner supplies the slot.
    static IEnumerable<DXEntity> NativeOwners(DXGame game, ulong[] ids, int next, DXEntity first)
    {
        yield return first;
        for (int i = next; i < ids.Length; i++)
        {
            var e = game.GetEntityByID(ids[i]);
            if (e != null && !e.Disposed) yield return e;
        }
    }

    void NativeFeedback(NetCommand order, DXGame game)
    {
        if (order.Player == ticket.Slot) return;
        var kind = (CmdKind)order.Kind;
        if (kind != CmdKind.HudExecute && kind != CmdKind.HudRightClick) return;
        // A right click only has a move marker. For HudExecute, retain the
        // original placement/target check whenever either category is on.
        if (!Cfg.OrderMarkers || !Cfg.ShowMoveMarkers &&
            (kind == CmdKind.HudRightClick || !Cfg.ShowBuildMarkers)) return;
        var input = HudSnapshot.Deserialize(order.Data);
        if (kind == CmdKind.HudRightClick)
        {
            OrderMarkers.OnRightClick(order.Player - 1, input, game);
            return;
        }
        // A completely stale selection must never reach the global fallback.
        var ids = input.Selection;
        for (int i = 0; i < ids.Length; i++)
        {
            var e = game.GetEntityByID(ids[i]);
            if (e == null || e.Disposed) continue;
            object command = Hud.CommandFromId(input.CommandId, NativeOwners(game, ids, i + 1, e));
            if (command != null) OrderMarkers.OnCommand(order.Player - 1, command, input, game);
            return;
        }
    }

    int markerFailures;
    void NativeOrderFrame(long tick, List<NetCommand> orders, string[] errors, int refusals, DXGame game)
    {
        NativeDispatch.Notice notice = default;
        for (int i = 0; i < orders.Count; i++)
        {
            var order = orders[i];
            if (order.Kind == (ushort)CmdKind.ChooseMayor)
            {
                if (orders.Count != 1 || Mayors.RoomRound < 1)
                    throw new InvalidDataException("Unexpected native election result");
                // The authority owns the reward. The mirror closes the game
                // dialog when the same frame confirms the selected mayor.
                ShowNotice("新任执政官为 " + Mayors.NativeDecision(order.Data, tick), 6000);
            }
            else if (errors[i] != null)
            {
                if (order.Player == ticket.Slot)
                    notice.Add(errors[i], (refusals & (1 << i)) != 0);
            }
            else
            {
                // A target can disappear while the command is in flight.
                // Failure to draw a teammate's marker cannot invalidate a frame.
                try { NativeFeedback(order, game); }
                catch (Exception error)
                {
                    if (++markerFailures <= 3)
                        Log.Warn($"Native order marker skipped at tick {tick}: {error.GetType().Name}");
                }
            }
        }
        if (notice.Count == 0) return;
        if (notice.Count > 1)
            for (int i = 0; i < orders.Count; i++)
                if (orders[i].Player == ticket.Slot && errors[i] != null)
                    Log.Info($"NATIVE ORDER tick={tick} seq={orders[i].Seq} {errors[i]}");
        ShowNotice(notice.Text, notice.Count > 1 ? 5000 : 3500);
        if (notice.Sound && !ReplayClock.TestSeat) NativeEvents.OrderRefused();
    }

    void NativeOffer(long tick)
    {
        if (seat.OfferAt != tick) return;
        if (Mayors.RoomRound != 0 || !AuthorityWire.ValidMayor(SeatOffer, out int round))
            throw new InvalidDataException("Invalid native election");
        G.M("Class39::method_31").Invoke(G.M("Class39::smethod_2").Invoke(null, null), null);
        if (Mayors.RoomRound != round)
            throw new InvalidDataException("Could not show the server's candidates");
        if (testOrders) SubmitMayorVote(round, Mayors.RoomChoice(ticket.Slot % 2), "test");
    }

    bool leaveKey;
    double confirmLeaveUntil = -1, leaveDeadline;

    // Require two distinct presses in the focused game. Closing the window,
    // losing the network or killing the process must never surrender a seat.
    bool CheckNativeLeave(DXGame game)
    {
        if (seat.Leaving)
        {
            if (seat.Released) LeaveNative(true);
            else if (seat.Draining) return false; // The room ended first. Send the usual final ACK.
            else if (Driver.WallMs >= leaveDeadline)
                throw new IOException("暂未收到离席确认，请在启动器检查房间状态。");
            return true;
        }
        if (!game.Focused || System.Threading.Volatile.Read(ref nativeFocusLost) != 0 ||
            seat.Reconnecting || seat.Draining)
        {
            confirmLeaveUntil = -1;
            return false;
        }
        bool down = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) &&
            Replay.IsRealKeyDown(DXKeys.L);
        bool press = down && !leaveKey;
        leaveKey = down;
        if (!press) return false;
        double now = Driver.WallMs;
        if (now > confirmLeaveUntil)
        {
            confirmLeaveUntil = now + 5000;
            ShowNotice(seat.Releasable
                ? "5 秒内再按 Ctrl+Shift+L 退出并让出席位。重新加入需有空位。"
                : "5 秒内再按 Ctrl+Shift+L 退出游戏并保留席位。云端房间不会关闭。", 5000);
            return false;
        }
        confirmLeaveUntil = -1;
        if (!seat.Releasable)
        {
            LeaveNative(false);
            return true;
        }
        if (!seat.Leave())
        {
            ShowNotice("当前无法让出席位，请稍后重试。", 3000);
            return false;
        }
        leaveDeadline = now + 25000;
        ShowNotice("正在等待云端确认离席…", 25000);
        return true;
    }

    void LeaveNative(bool released)
    {
        CloseSeat();
        if (released) NativeRecall.Complete(_recDir);
        Log.Info($"NATIVE LEFT slot={ticket.Slot} tick={checkedTick} released={released}");
        // This is a local departure, never a verified room completion.
        File.WriteAllText(Path.Combine(_recDir, "left.txt"), released ? "released" : "kept");
        NativeWonder.Clear();
        End("native seat left");
        Diag.Shutdown("native seat left");
        Environment.Exit(0);
    }

    internal void NativeFrame(DXGame game)
    {
        try
        {
            if (showingResult)
            {
                PresentMusic();
                if (!NativeResult.Update()) ExitNative();
                return;
            }
            if (seat == null) JoinSeat();
            if (!ReplayClock.TestSeat && checkedTick >= 0 && (seat.Released || seat.Failure == null) &&
                CheckNativeLeave(game)) return;
            if (seat.Failure != null) throw new IOException(seat.Failure);
            if (Driver.TicksRun != 0 || Driver.InTick || SimContext.InSim || PhysicsStep.Pending ||
                !(Lock is Lockstep queue) || Lock.NextTick != checkedTick + 1 || Lock.CanRun(Lock.NextTick))
                throw new InvalidDataException("A native seat must never advance local simulation");
            if (checkedTick == _lastTick || (seat.EndedAt > 0 && checkedTick + 1 == seat.EndedAt))
            {
                if (seat.FinalAckSent) CompleteNative();
                return;
            }
            bool playing = false;
            if (!ReplayClock.TestSeat && checkedTick >= 0)
            {
                playing = !NativeInterrupted();
                if (!playing)
                {
                    SeatStats.InterruptNative();
                    seat.InterruptOrders();
                }
                MeasureDisplay(seat.Buffered);
                if (ReplayClock.SmoothSeat) CheckInterpolationKey();
            }
            double start = Driver.WallMs;
            int buffered = seat.Buffered;
            bool paced = false;
            bool smooth = nativeSmooth && !seat.HostPaused && Mayors.RoomRound == 0 && seat.EndedAt == 0;
            int budget = ReplayClock.TestSeat ? nativeWorld.DrawBudget(buffered, start, false) :
                nativeWorld.DesktopBudget(buffered, start, smooth, nativeCatchUp, playing, out paced, seat.Draining);
            for (int i = 0; i < budget; i++)
            {
                if (i > 0 && (ReplayClock.TestSeat
                    ? seat.Buffered < NativePacing.Recovery && Driver.WallMs - start >= 3
                    : !nativeCatchUp.AllowExtra(i, Driver.WallMs - start))) break;
                // Only a display-less test process may wait on the first
                // packet. Never put the desktop's camera/input loop to sleep.
                int wait = ReplayClock.TestSeat && i == 0 ? 25 : 0;
                if (!nativeWorld.DecodeReady(wait, catchUp: i > 0)) break;
                if (!seat.TryReceive(out long tick, out ulong hash, out var orders, out byte[] data, wait)) break;
                bool returning = tick == seat.RejoinTick;
                if (returning ? checkedTick != -1 || (!NativeRecall.IsReturn && !seat.LateJoin) || orders.Count != 0 :
                    tick != checkedTick + 1 || tick != Lock.NextTick)
                    throw new InvalidDataException("Unexpected native sequence");
                int worldBytes;
                using (SeatStats.Measure(SeatFrameStats.Part.Orders))
                {
                    var errors = NativeDispatch.Unpack(orders, data, out worldBytes, out int refusals);
                    NativeOrderFrame(tick, orders, errors, refusals, game);
                }
                // Check the completed pose immediately before it is replaced.
                // Distribute scene lookups across desktop frames. Full checks
                // still run at startup, on return, on exit and in every test tick.
                if (!returning && !ReplayClock.TestSeat && tick > 0)
                    using (SeatStats.Measure(SeatFrameStats.Part.NativeCheck))
                        nativeWorld.CheckDisplayed(slice: true);
                long poses = nativeWorld.ReadPoseTicks, models = nativeWorld.ReadModelTicks, map = nativeWorld.ReadWorldTicks;
                int changed = nativeWorld.ChangedActors;
                using (SeatStats.Measure(SeatFrameStats.Part.NativeRead))
                    nativeWorld.Read(tick, data, paced && !returning, returning, worldBytes,
                        more: i + 1 < budget && i + 1 < buffered);
                SeatStats.NativeApplied(nativeWorld.ReadPoseTicks - poses, nativeWorld.ReadModelTicks - models,
                    nativeWorld.ReadWorldTicks - map, unchecked(nativeWorld.ChangedActors - changed), nativeWorld.MovingActors);
                queue.Present(tick, returning);
                if (returning || tick == 0 || ReplayClock.TestSeat) nativeWorld.CheckDisplayed();
                SeatStats.Took(orders.Count);
                if (!seat.Ack(tick, hash)) throw new IOException(seat.Failure ?? "Native receipt failed");
                checkedTick = tick;
                if (returning || tick == 0) StartNativeParticipants();
                if (returning && seat.LateJoin)
                {
                    Log.Info($"NATIVE LATE JOIN slot={ticket.Slot} tick={tick} localTicks={Driver.TicksRun}");
                    ShowNotice("已加入进行中的房间，当前进度已同步。", 4500);
                }
                else if (returning)
                {
                    bool stored = NativeRecall.Confirm(_recDir);
                    Log.Info($"NATIVE RETURN slot={ticket.Slot} tick={tick} localTicks={Driver.TicksRun} retained={stored}");
                    ShowNotice("已回到原席位。请核对队列，退出前未发出的指令需要重新下达。", 6500);
                }
                else if (tick == 0)
                {
                    if (NativeRecall.IsReturn)
                        Log.Info($"NATIVE LOBBY RETURN slot={ticket.Slot} retained={NativeRecall.Confirm(_recDir)}");
                    Log.Info($"NATIVE READY authorityTick=0 authorityHash={hash:X16} localTicks={Driver.TicksRun}");
                    ShowNotice("云端已开始模拟。", 2500);
                }
                NativeOffer(tick);
                if (testOrders && !testBallotOnly && tick % 90 == 10 * ticket.Slot && tick < _lastTick - 60)
                    Bot.ProbeOrder(this, (int)(tick / 90 % 3));
                if (testOrders && !testBallotOnly && tick == 35 && ticket.Slot == 1 && AcceptSeatOrders) Bot.ProbeSharedActions();
                if (checkedTick == _lastTick) break;
            }
            if (budget > 1) nativeWorld.EndDecodeBatch();
            if (!ReplayClock.TestSeat) nativeCatchUp.End(Driver.WallMs);
            bool paused = seat.HostPaused || Mayors.RoomRound > 0;
            if (checkedTick >= 0 && game.Paused != paused) SetLocalPaused(paused);
            if (!ReplayClock.TestSeat)
                using (SeatStats.Measure(SeatFrameStats.Part.NativePresent))
                    nativeWorld.Draw(paused || !paced || checkedTick == _lastTick,
                        allowCorrection: playing && smooth && !paused && checkedTick != _lastTick && !seat.Draining);
            using (SeatStats.Measure(SeatFrameStats.Part.NativeHud))
            {
                // Apply only the last complete frame, including during catch-up.
                if (!ReplayClock.TestSeat && checkedTick >= 0)
                {
                    PresentMusic();
                    if (!paused) NativeNotices.Update();
                }
                NativeWonder.Update(game);
                if (checkedTick >= 0) NativeParticipantsFrame();
                OrderMarkers.Frame();
            }
            if (ReplayClock.MeasureNative && checkedTick >= 0)
            {
                double elapsed = frozen.Clock.Elapsed.TotalMilliseconds;
                if (elapsed >= frozen.NextUpdate) frozen.Update(elapsed);
                if (elapsed >= frozen.NextReport)
                {
                    Log.Info("NATIVE DISPLAY " + frozen.Report());
                    frozen.NextReport = elapsed + 5000;
                }
            }
        }
        catch (Exception ex) { FailSeat(ex); }
    }

    void CompleteNative()
    {
        nativeWorld.CheckDisplayed();
        if (ReplayClock.MeasureNative) Log.Info("NATIVE VIEW " + frozen.Report());
        string text = $"NATIVE COMPLETE slot={ticket.Slot} localTicks={Driver.TicksRun} " + nativeWorld.Summary;
        Log.Info(text);
        File.WriteAllText(Path.Combine(_runDir, "native.txt"), text);
        CloseSeat();
        File.WriteAllText(Path.Combine(_recDir, "verified.txt"), (checkedTick + 1).ToString(CultureInfo.InvariantCulture));
        NativeRecall.Complete(_recDir);
        NativeWonder.Clear();
        // Release the server seat before the player reads the final panel.
        // Keep the display loop alive, without opening a new connection or
        // letting a click fall through to local command execution.
        if (nativeWorld.Result != null && !ReplayClock.TestSeat)
        {
            ProbeSubmit = (kind, data) => { };
            showingResult = NativeResult.TryShow(nativeWorld.Result);
            if (showingResult) return;
        }
        NativeEnd.Show(nativeWorld.Result);
        ExitNative();
    }

    void ExitNative()
    {
        End("native display complete");
        Diag.Shutdown("native display complete");
        Environment.Exit(0);
    }
}

// Class54 nudges the top-left message queue when a notice arrives, but
// normally EventOnUpdate keeps moving the rows apart between arrivals.
// Mirrors skip that simulation event. Pump just the HUD queue once per
// display frame. Its own game clock still gates admission and animation.
internal static class NativeNotices
{
    static Action update;
    static int failures;

    static Action Bind()
    {
        // Resolve the live HUD and queue each frame without holding either
        // across a scene change or doing reflection on the display path.
        var field = G.F("Class54::omessageQueue_0");
        var hud = Expression.Variable(field.DeclaringType);
        var queue = Expression.Variable(field.FieldType);
        var current = Expression.Call(G.M("Class54::smethod_1"));
        var advance = Expression.Call(queue, G.M("ZX.GUI.OMessageQueue::method_1"));
        return Expression.Lambda<Action>(Expression.Block(new[] { hud, queue },
            Expression.IfThen(Expression.AndAlso(
                Expression.ReferenceNotEqual(Expression.Assign(hud, current), Expression.Constant(null)),
                Expression.ReferenceNotEqual(Expression.Assign(queue, Expression.Field(hud, field)), Expression.Constant(null))),
                advance))).Compile();
    }

    internal static void Update()
    {
        if (failures >= 3) return;
        try
        {
            (update ??= Bind())();
            failures = 0;
        }
        catch (Exception error)
        {
            // A visual callback must never disconnect a player.
            if (++failures == 1) Log.Warn("NATIVE NOTICE layout skipped: " + error.GetType().Name);
        }
    }
}
