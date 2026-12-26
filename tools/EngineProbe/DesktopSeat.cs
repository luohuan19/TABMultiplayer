using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// The network threads see serialized orders and completed ticks only. All
// engine calls, including checking a deferred result, stay on the game thread.
public sealed partial class Session
{
    internal static bool SeatCancelInstalled, SeatRepairInstalled;
    static string seatSaves;
    static int fpsLimit;
    SeatFrameLimiter limiter;
    Form seatWindow;
    SeatPaintPacing paintClock;
    System.Windows.Forms.MethodInvoker servicePaint;
    int paintRequests, paintsServiced, submitted;
    bool servicingPaint;
    bool interpolationKey;
    SeatConnection seat;
    SeatTicket ticket;
    readonly Stopwatch seatClock = new Stopwatch();
    long pendingTick = -1, checkedTick = -1;
    ulong pendingHash;
    bool testOrders;
    readonly SeatPacing displayClock = new SeatPacing();
    internal readonly SeatFrameStats SeatStats = new SeatFrameStats();
    double sampleAt = -1;
    long sampleTick, sampleSmooth;
    int sampleRender, sampleQueue;
    string displayStatus;

    internal static void InstallSeat(Harmony h, Config cfg)
    {
        if (!cfg.SaveFilter || !SaveFilter.Installed)
            throw new InvalidOperationException("Seat requires the save filter");
        if (!SeatCancelInstalled || !SeatRepairInstalled)
            throw new InvalidOperationException("Seat requires both queue cancellation and repair-all hooks");
        UiText.Chinese = true;
        cfg.Smooth = ReplayClock.SmoothSeat && !ReplayClock.PerformanceSeat;
        if (ReplayClock.SmoothSeat) cfg.EvenPhysics = true;
        if (!ReplayClock.TestSeat)
        {
            fpsLimit = (Environment.GetEnvironmentVariable("TABMP_SEAT_FPS") ?? "0") switch
            {
                "0" => 0, "60" => 60, "90" => 90, "120" => 120,
                _ => throw new InvalidDataException("Invalid desktop frame limit")
            };
            SceneDrawProbe.InstallDesktop(h);
        }
        // TABMP_Rec is a fixed name inside the game's save pair. Redirect
        // the actual game loader too, not just the Mod's File.Copy calls.
        seatSaves = Directory.CreateDirectory(Path.Combine(cfg.ModDir, "saves-" +
            Guid.NewGuid().ToString("N"))).FullName + Path.DirectorySeparatorChar;
        h.Patch(G.M("Class39::smethod_13"),
            prefix: new HarmonyMethod(typeof(Session), nameof(SeatSaveDirectory)));
        CheckSeatSaveDirectory(SaveDir());
        Log.Info($"SEAT installed headless={ReplayClock.TestSeat} smooth={cfg.Smooth} fpsLimit={fpsLimit} performance={ReplayClock.PerformanceSeat} threads={cfg.Parallel} saves={seatSaves}");
    }

    static bool SeatSaveDirectory(ref string __result)
    {
        __result = seatSaves;
        return false;
    }

    static void CheckSeatSaveDirectory(string path)
    {
        if (path != seatSaves || !Directory.Exists(path))
            throw new IOException("The game did not select the private save directory");
    }

    internal string SeatStatus => seat?.Reconnecting == true ? "正在恢复连接，请稍候…" :
        seat?.HostPaused == true ? "房主已暂停对局" : Mayors.RoomRound > 0 && seat != null
        ? "执政官投票 · " + (seat.PendingMayorRound == Mayors.RoomRound ? "已投票，等待队友" : "请选择一位候选人") +
            "  " + seat.MayorProgress(Mayors.RoomRound)
        : displayStatus ?? (ticket == null ? "TABMP 云端测试 · 正在载入" :
        $"TABMP 云端测试 · 席位 {ticket.Slot}/{ticket.Players} · " +
        (checkedTick < 0 ? "等待开局校验" : "开局校验通过"));

    // Network slots are 1..6. Only command feedback uses this number.
    // Lockstep itself remains a solo replay with its original internal slot.
    internal int DispatchPlayer => ticket?.Slot ?? Me;
    internal double SeatVisualStart(double nowMs) =>
        displayClock.StartPose(nowMs, checkedTick < 1 || seat.Buffered >= 2);
    internal double SeatPoseElapsed(double elapsedMs) => displayClock.PoseElapsed(elapsedMs);

    internal void SeatRenderFinished()
    {
        if (seatWindow != null) paintClock.RenderFinished(Driver.WallMs);
    }

    internal void PaceSeat()
    {
        if (limiter != null && sampleAt >= 0) SeatStats.Limited(limiter.Wait());
        if (seatWindow != null)
        {
            paintClock.RenderStarted(Driver.WallMs);
            if (servicingPaint) paintsServiced++;
        }
    }

    internal void SeatInputProcessed()
    {
        if (seatWindow == null || servicingPaint || checkedTick < 0 ||
            !paintClock.Input(Driver.WallMs)) return;
        try
        {
            // Do not draw inside a mouse/key handler, replace any events, or
            // dispatch a tick ourselves. Post at most one UI callback.
            seatWindow.BeginInvoke(servicePaint);
            paintRequests++;
        }
        catch (InvalidOperationException)
        {
            // The handle can go away during a display change or shutdown.
            seatWindow = null;
        }
    }

    void ServicePaint()
    {
        var window = seatWindow;
        if (!paintClock.Take(Driver.WallMs) || !SeatFrameStats.BetweenRenders ||
            !LockstepRunning || window == null || window.IsDisposed || window.Disposing ||
            !window.IsHandleCreated || !window.Visible || !window.ContainsFocus ||
            window.WindowState == FormWindowState.Minimized || DXGame.Current?.Focused != true ||
            !ReferenceEquals(window, Control.FromHandle(DXPlatform.Current.WindowHandle))) return;
        // A paint delivered by Windows before this callback makes it stale.
        // Use the original window Paint handler and keep its entire lifecycle.
        servicingPaint = true;
        try
        {
            window.Invalidate(false);
            window.Update();
        }
        finally { servicingPaint = false; }
    }

    // Called exactly once per outer frame, including when no tick can run.
    internal int SeatFrameBudget()
    {
        int buffered = seat?.Buffered ?? 0;
        if (!ReplayClock.TestSeat && checkedTick >= 0) MeasureDisplay(buffered);
        if (ReplayClock.SmoothSeat && checkedTick >= 0) CheckInterpolationKey();
        return ReplayClock.SmoothSeat ? displayClock.FrameBudget(buffered, Driver.WallMs) : buffered > 6 ? 8 : 3;
    }

    // Smooth.End has restored every temporary position before Driver.OnFrame.
    // Only change the next draw. Keep the physics, input and tick clocks intact.
    void CheckInterpolationKey()
    {
        bool down = DXGame.Current.Focused && Replay.IsRealKeyDown(DXKeys.ControlKey) &&
            Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.J);
        bool toggle = down && !interpolationKey;
        interpolationKey = down;
        if (!toggle) return;
        Cfg.Smooth = !Cfg.Smooth;
        Log.Info($"SEAT interpolation={Cfg.Smooth} tick={checkedTick}");
        ShowNotice(Cfg.Smooth ? "单位插值已开启" : "单位插值已关闭", 2000);
        // Start a fresh measurement window to keep the two modes comparable.
        sampleAt = -1;
    }

    // Check before joining the current logic task. Its duration isn't known
    // yet, so use the last completed tick as the estimate for another join.
    internal bool AllowSeatExtra(int started) =>
        SeatPacing.AllowExtra(started, seat.Buffered, SeatStats.Elapsed(Driver.WallMs), Driver.LastTickMs);

    void MeasureDisplay(int buffered)
    {
        double now = Driver.WallMs;
        SeatStats.Begin(now, Lock.NextTick, buffered);
        sampleQueue = Math.Max(sampleQueue, buffered);
        // Use the same scene counter as Diag. A catch-up pass is not a render.
        if (sampleAt >= 0 && now - sampleAt < 2000.0) return;
        int render = DXScene.Current.Render_Iteration;
        if (sampleAt >= 0 && render >= sampleRender)
        {
            double seconds = (now - sampleAt) / 1000.0;
            double fps = (render - sampleRender) / seconds;
            double tps = (checkedTick - sampleTick) / seconds;
            double rtt = seat.RttMs;
            string latency = rtt < 0 ? "测量中" : $"{rtt:F0} ms";
            string cap = fpsLimit == 0 ? "" : $"  ·  上限 {fpsLimit} FPS";
            // Put() rebuilds the text image on the game thread whenever a
            // character changes. Keep the frequent update short and reusable.
            displayStatus = ReplayClock.SmoothSeat
                ? $"{fps:F0} FPS   ·   模拟 {tps:F1} TPS   ·   延迟 {latency}"
                : $"TABMP 云端测试 · 席位 {ticket.Slot}/{ticket.Players} · 已校验 {checkedTick + 1}{(ticket.Ticks == 0 ? "" : "/" + ticket.Ticks)} 帧{cap}\n" +
                  $"画面 {fps:F0} FPS  ·  模拟 {tps:F1} 帧/秒  ·  主机延迟 {latency}";
            var peak = SeatStats.Peak;
            Log.Info($"SEAT DISPLAY fps={fps:F1} tps={tps:F1} smoothFrames={Smooth.Frames - sampleSmooth} " +
                $"maxQueue={sampleQueue} maxFrameMs={peak.Gap:F1} over50ms={SeatStats.Over50} " +
                $"maxReceiveGapMs={seat.TakeReceiveGap():F1} rttMs={rtt:F1} fpsLimit={fpsLimit} interpolation={Cfg.Smooth} posePeriodMs={displayClock.PosePeriodMs:F1} " +
                $"seatInputs={submitted} paintRequests={paintRequests} paintsServiced={paintsServiced} verified={checkedTick + 1}/{ticket.Ticks} " +
                SeatStats.ViewAverages() + (peak.Gap > 33 ? " " + peak.Detail() : ""));
        }
        else seat.TakeReceiveGap();
        sampleAt = now;
        sampleTick = checkedTick;
        sampleRender = render;
        sampleSmooth = Smooth.Frames;
        sampleQueue = buffered;
        submitted = paintRequests = paintsServiced = 0;
        SeatStats.ResetWindow();
    }

    bool AcceptSeatOrders => State == SessionState.Running && Lock != null && ProbeSubmit != null &&
        seat != null && seat.Failure == null && checkedTick >= 0 && !seat.HostPaused && !seat.Reconnecting &&
        seat.EndedAt == 0 && checkedTick < _lastTick && !EndGame.Active;

    void JoinSeat()
    {
        ticket = SeatTicket.Read(_recDir);
        if (!Replaying || Coop || Colonies.On || Lock.NextTick != 0 || Driver.TicksRun != 0 || Lock.CanRun(0) ||
            _refCmds.Count != 0 || _refHashes.Count != 0 || _lastTick != AuthorityWire.Bound(ticket.Ticks) - 1 || EndGame.Active)
            throw new InvalidDataException("Expected a fresh, locked seat at tick zero");
        testOrders = ReplayClock.TestSeat && Environment.GetEnvironmentVariable("TABMP_SEAT_ORDERS") == "1";
        ReplayClock.PrepareDesktop();
        if (ReplayClock.SmoothSeat)
        {
            paintClock = new SeatPaintPacing(fpsLimit);
            seatWindow = Control.FromHandle(DXPlatform.Current.WindowHandle) as Form;
            servicePaint = ServicePaint;
            Log.Info($"SEAT paint scheduling enabled={seatWindow != null}");
        }
        if (fpsLimit != 0) limiter = new SeatFrameLimiter(fpsLimit);
        var loaded = Checksum.Take(-1);
        File.WriteAllBytes(Path.Combine(_runDir, "probe-loaded.bin"), Checksum.Serialize(loaded));
        seat = new SeatConnection(ticket, SimContext.SessionSeed, StartingWorld(loaded), recover: true);
        ProbeSubmit = (kind, data) =>
        {
            if (!AcceptSeatOrders || !seat.Submit(kind, data))
            {
                ShowNotice(kind == CmdKind.CancelOrder ? "取消生产未提交，请检查队列后重试。" :
                    kind == CmdKind.RepairAll ? "全部维修未提交，请稍后重试。" :
                    "指令未提交。请稍后重试，单次最多选中 128 个单位。", 3500);
                return;
            }
            if (ReplayClock.SmoothSeat) submitted++;
            else Log.Info($"SEAT INPUT slot={ticket.Slot} seen={checkedTick} kind={kind}");
        };
        seatClock.Start();
        // The server paces us. Drain a small backlog without monopolising a
        // render frame, and never speculate when the queue is empty.
        Cfg.Fast = true;
        Log.Info($"SEAT READY slot={ticket.Slot} players={ticket.Players} start={loaded.Hash:X16}");
        ShowNotice("已载入开局，等待所有席位完成校验。", 5000);
    }

    // Called after Deferred.RunDue, even on a frame on which the next tick
    // cannot run. This also delivers the last checksum without an extra tick.
    internal bool SeatBoundary(long next)
    {
        try
        {
            if (seat == null) JoinSeat();
            if (seat.Failure != null) throw new IOException(seat.Failure);
            if (EndGame.Active || Lock.NextTick != next || Driver.TicksRun != next || _compared != next)
                throw new InvalidDataException($"Incomplete seat boundary at {next}");
            if (pendingTick >= 0)
            {
                if (pendingTick == next) return true; // still paused before dispatch
                long tick = pendingTick;
                var actual = Checksum.Get(tick);
                if (tick != next - 1 || tick != checkedTick + 1 || actual == null || actual.Hash != pendingHash)
                    throw new InvalidDataException($"Authority mismatch at tick {tick}, expected {pendingHash:X16}, local {actual?.Hash:X16}");
                if (!seat.Ack(tick, actual.Hash)) throw new IOException(seat.Failure ?? "ACK failed");
                checkedTick = tick;
                pendingTick = -1;
                if (tick == 0)
                {
                    File.WriteAllBytes(Path.Combine(_runDir, "probe-start.bin"), Checksum.Serialize(actual));
                    Log.Info($"SEAT VERIFIED tick=0 hash={actual.Hash:X16}");
                    ShowNotice("开局校验通过。指令由服务器确认后执行。", 3200);
                }
                if (testOrders && tick % 90 == 10 * ticket.Slot && tick < _lastTick - 60)
                    Bot.ProbeOrder(this, (int)(tick / 90 % 3));
                if (testOrders && tick == 35 && ticket.Slot == 1 && AcceptSeatOrders)
                    Bot.ProbeSharedActions();
            }
            if (checkedTick == _lastTick || (seat.EndedAt > 0 && checkedTick + 1 == seat.EndedAt))
            {
                if (seat.FinalAckSent) CompleteSeat();
                return false;
            }
            // Always finish verification and queue the ACK before checking
            // display pacing. Empty polls never move the presentation clock.
            double now = Driver.WallMs;
            if (ReplayClock.SmoothSeat && !displayClock.Ready(next, now, seat.Buffered)) return false;
            if (!seat.TryReceive(out long frame, out ulong hash, out var orders))
            {
                // Only a due tick can run out of data. Skip both start barriers.
                if (ReplayClock.SmoothSeat && next >= 2) SeatStats.Missed();
                return false;
            }
            if (frame != next || next != checkedTick + 1 || Lock.CanRun(next))
                throw new InvalidDataException($"Unexpected seat frame {frame}");
            if (ReplayClock.SmoothSeat) displayClock.Took(frame, now);
            SeatStats.Took(orders.Count);
            pendingHash = hash;
            pendingTick = frame;
            Lock.Preload(new Dictionary<long, List<NetCommand>> { [frame] = orders }, frame);
            return true;
        }
        catch (Exception ex)
        {
            FailSeat(ex);
            return false;
        }
    }

    void CloseSeat()
    {
        ProbeSubmit = null;
        seatWindow = null;
        limiter?.Dispose();
        limiter = null;
        SeatStats.Stop();
        if (seat == null) return;
        Log.Info($"SEAT RECONNECT restored={seat.Recoveries}");
        seat.Dispose();
        seat = null;
        if (SeatStats.Count > 0) Log.Info(SeatStats.Summary());
    }

    void CompleteSeat()
    {
        ProbeRecording.Replayed(this);
        _w.Flush();
        if (seat.Outstanding > 0) Log.Warn($"SEAT unconfirmed orders={seat.Outstanding} at the time limit");
        CloseSeat();
        End("authority seat complete");
        Log.Info($"SEAT COMPLETE slot={ticket.Slot} ticks={checkedTick + 1} elapsedMs={seatClock.ElapsedMilliseconds}");
        Diag.Shutdown("authority seat complete");
        File.WriteAllText(Path.Combine(_recDir, "verified.txt"), (checkedTick + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Environment.Exit(0);
    }

    void FailSeat(Exception ex)
    {
        CloseSeat();
        Log.Error("SEAT stopped", ex);
        Diag.Shutdown("seat failure");
        Environment.Exit(3);
    }
}
