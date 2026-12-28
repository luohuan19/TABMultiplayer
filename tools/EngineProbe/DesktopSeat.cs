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
    FrozenStats nativeFrames;
    Form nativeFocusWindow;
    int nativeFocusLost, sampledRecoveries;
    long nextFrameReport;
    long pendingTick = -1, checkedTick = -1;
    ulong pendingHash;
    bool testOrders;
    readonly SeatPacing displayClock = new SeatPacing();
    internal readonly SeatFrameStats SeatStats = new SeatFrameStats();
    double sampleAt = -1;
    long sampleTick, sampleSmooth;
    int sampleRender, sampleQueue;
    string displayStatus, catchUpStatus;

    string DisplayLine => ReplayClock.NativeSeat && nativeCatchUp.Backlogged && displayStatus != null
        ? (catchUpStatus ??= displayStatus.Replace("模拟 ", "追帧 ")) : displayStatus;

    internal static void InstallSeat(Harmony h, Config cfg)
    {
        if (!cfg.SaveFilter || !SaveFilter.Installed)
            throw new InvalidOperationException("Seat requires the save filter");
        if (!SeatCancelInstalled || !SeatRepairInstalled)
            throw new InvalidOperationException("Seat requires both queue cancellation and repair-all hooks");
        UiText.Chinese = true;
        if (ReplayClock.NativeSeat && !ReplayClock.TestSeat) NativePreferences.Apply(cfg);
        cfg.Smooth = ReplayClock.SmoothSeat && !ReplayClock.PerformanceSeat && !ReplayClock.NativeSeat;
        if (ReplayClock.SmoothSeat) cfg.EvenPhysics = true;
        if (!ReplayClock.TestSeat)
        {
            fpsLimit = (Environment.GetEnvironmentVariable("TABMP_SEAT_FPS") ?? "0") switch
            {
                "0" => 0, "60" => 60, "80" => 80, "90" => 90, "120" => 120,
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

    internal string SeatStatus => ReplayClock.Display ? FrozenStatus :
        seat?.Reconnecting == true ? "正在恢复连接，请稍候…" :
        Mayors.RoomRound > 0 && seat != null
        ? "执政官投票 · " + (seat.PendingMayorRound == Mayors.RoomRound ? "已投票，等待队友" : "请选择一位候选人") +
            "  " + seat.MayorProgress(Mayors.RoomRound)
        : seat?.HostPaused == true ? (ReplayClock.NativeSeat && seat.CanQueueOrders
            ? seat.InFlight + seat.Unsent == 0 ? "对局已暂停 · 指令将在继续后执行"
                : $"暂停 · 本机待发 {seat.Unsent} · 云端待确认 {seat.InFlight}"
            : "对局已暂停")
        : DisplayLine ?? (ticket == null ? "TABMP 云端房间 · 正在载入" :
        $"TABMP 云端房间 · 席位 {ticket.Slot}/{ticket.Players} · " +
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
        bool enabled = ReplayClock.NativeSeat ? nativeSmooth = !nativeSmooth : (Cfg.Smooth = !Cfg.Smooth);
        Log.Info($"SEAT interpolation={enabled} tick={checkedTick}");
        ShowNotice((ReplayClock.NativeSeat ? "单位和镜头平滑" : "单位插值") + (enabled ? "已开启" : "已关闭"), 2000);
        // Start a fresh measurement window to keep the two modes comparable.
        sampleAt = -1;
    }

    // Check before joining the current logic task. Its duration isn't known
    // yet, so use the last completed tick as the estimate for another join.
    internal bool AllowSeatExtra(int started) =>
        SeatPacing.AllowExtra(started, seat.Buffered, SeatStats.Elapsed(Driver.WallMs), Driver.LastTickMs);

    void WatchNativeFocus()
    {
        if (nativeFocusWindow != null || !ReplayClock.NativeSeat || ReplayClock.TestSeat) return;
        try
        {
            var window = seatWindow ?? Control.FromHandle(DXPlatform.Current.WindowHandle) as Form;
            if (window == null || window.IsDisposed) return;
            window.Deactivate += NativeDeactivated;
            nativeFocusWindow = window;
        }
        catch (Exception error) { Log.Warn("Native focus tracking unavailable: " + error.GetType().Name); }
    }

    void NativeDeactivated(object sender, EventArgs args) =>
        System.Threading.Interlocked.Exchange(ref nativeFocusLost, 1);

    void StopNativeFocus()
    {
        if (nativeFocusWindow == null) return;
        try { nativeFocusWindow.Deactivate -= NativeDeactivated; }
        catch (Exception error) { Log.Warn("Native focus cleanup unavailable: " + error.GetType().Name); }
        nativeFocusWindow = null;
    }

    bool NativePlaying() => DXGame.Current.Focused && !seat.HostPaused && !seat.Saving && !seat.Voting &&
                            !seat.Reconnecting && Mayors.RoomRound == 0;

    // An inactive window may not repaint at all until after the next
    // sample boundary. Preserve the flag for the actual draw counter too.
    bool NativeInterrupted() => System.Threading.Volatile.Read(ref nativeFocusLost) != 0 ||
                                sampledRecoveries != seat.Recoveries || !NativePlaying();

    internal void NativeDrawn(DXScene scene)
    {
        if (checkedTick < 0 || !ReferenceEquals(scene, DXScene.Current) || seat == null) return;
        // Count actual, focused renders only. A catch-up batch, display
        // callbacks while joining and a long pause must not skew the result.
        int recoveries = seat.Recoveries;
        bool interrupted = System.Threading.Interlocked.Exchange(ref nativeFocusLost, 0) != 0 || recoveries != sampledRecoveries;
        if (interrupted) nativeFrames?.Interrupt();
        sampledRecoveries = recoveries;
        bool playing = NativePlaying();
        SeatStats.NativeDrawn(playing, interrupted);
        (nativeFrames ??= new FrozenStats()).Frame(seatClock.Elapsed.TotalMilliseconds, playing);
    }

    void MeasureDisplay(int buffered)
    {
        double now = Driver.WallMs;
        SeatStats.Begin(now, Lock.NextTick, buffered);
        sampleQueue = Math.Max(sampleQueue, buffered);
        // Use the same scene counter as Diag. A catch-up pass is not a render.
        if (sampleAt >= 0 && now - sampleAt < 2000.0) return;
        int render = DXScene.Current.Render_Iteration;
        // Read the display value before clearing the peak. An echo racing
        // this boundary must not show a value above the recorded maximum.
        double rtt = seat.RttMs;
        double receiveGap = seat.TakeReceiveGap();
        // A display-mode change restarts the FPS window. Still remember
        // a latency spike from that partial window for the session report.
        string network = ReplayClock.NativeSeat
            ? SeatStats.NetworkWindow(seat.TakeRttPeak(), receiveGap, sampleQueue) : "";
        if (sampleAt >= 0 && render >= sampleRender)
        {
            double seconds = (now - sampleAt) / 1000.0;
            double fps = (render - sampleRender) / seconds;
            double tps = (checkedTick - sampleTick) / seconds;
            string latency = rtt < 0 ? "测量中" : $"{rtt:F0} ms";
            string cap = fpsLimit == 0 ? "" : $"  ·  上限 {fpsLimit} FPS";
            // Put() rebuilds the text image on the game thread whenever a
            // character changes. Keep the frequent update short and reusable.
            catchUpStatus = null;
            displayStatus = ReplayClock.SmoothSeat || ReplayClock.NativeSeat
                ? $"{fps:F0} FPS   ·   模拟 {tps:F1} TPS   ·   延迟 {latency}"
                : $"TABMP 云端房间 · 席位 {ticket.Slot}/{ticket.Players} · 已校验 {checkedTick + 1}{(ticket.Ticks == 0 ? "" : "/" + ticket.Ticks)} 帧{cap}\n" +
                  $"画面 {fps:F0} FPS  ·  模拟 {tps:F1} 帧/秒  ·  主机延迟 {latency}";
            var peak = SeatStats.Peak;
            Log.Info($"SEAT DISPLAY fps={fps:F1} tps={tps:F1} smoothFrames={Smooth.Frames - sampleSmooth} " +
                $"maxQueue={sampleQueue} maxFrameMs={peak.Gap:F1} over50ms={SeatStats.Over50} " +
                $"maxReceiveGapMs={receiveGap:F1} rttMs={rtt:F1} fpsLimit={fpsLimit} interpolation={(ReplayClock.NativeSeat ? nativeSmooth : Cfg.Smooth)} posePeriodMs={(nativeWorld?.PeriodMs ?? displayClock.PosePeriodMs):F1} " +
                $"seatInputs={submitted} paintRequests={paintRequests} paintsServiced={paintsServiced} verified={checkedTick + 1}/{ticket.Ticks} " +
                SeatStats.ViewAverages() + network +
                (ReplayClock.NativeSeat ? SeatStats.NativeWindow(fps, tps, rtt, fpsLimit, nativeSmooth) + seat.OrderReport() : "") +
                (peak.Gap > 33 ? " " + peak.Detail() : ""));
            if (nativeFrames != null && seatClock.ElapsedMilliseconds >= nextFrameReport)
            {
                Log.Info($"NATIVE RENDER players={ticket.Players} through={checkedTick} " + nativeFrames.Report());
                nextFrameReport = seatClock.ElapsedMilliseconds + 15000;
            }
        }
        sampleAt = now;
        sampleTick = checkedTick;
        sampleRender = render;
        sampleSmooth = Smooth.Frames;
        sampleQueue = buffered;
        submitted = paintRequests = paintsServiced = 0;
        SeatStats.ResetWindow();
    }

    bool SeatRunning => State == SessionState.Running && Lock != null && ProbeSubmit != null &&
        seat != null && seat.Failure == null && checkedTick >= 0 && !seat.Reconnecting &&
        seat.EndedAt == 0 && checkedTick < _lastTick && !EndGame.Active;
    bool AcceptSeatOrders => SeatRunning && (ReplayClock.NativeSeat ? seat.CanQueueOrders : !seat.HostPaused);

    internal void NativeOrderHeld()
    {
        RejectedSeatOrder(seat?.Reconnecting == true ? "正在恢复连接，本次指令未提交。" :
            seat?.Failure != null ? "连接已中断，本次指令未提交。请重返房间。" :
            seat == null || checkedTick < 0 ? "对局尚未开始，本次指令未提交。请等待全部玩家入场。" :
            seat.EndedAt > 0 || checkedTick >= _lastTick ? "对局已结束，本次指令未提交。" :
            Mayors.RoomRound > 0 || seat.Voting ? "执政官投票中，本次指令未提交。请完成投票后重试。" :
            seat.Saving ? "云端正在保存，本次指令未提交。请保存完成后重试。" :
            seat.HostPaused && !seat.CanQueueOrders ? "云端正在自动等待，本次指令未提交。请稍后重试。" :
            seat.QueueFull && seat.PauseBacklog ? "暂停指令队列已满，本次未提交。请继续游戏，等待前面的指令执行。" :
            seat.QueueFull ? $"已有 {AuthorityWire.PendingLimit} 条指令在途，本次未提交。请稍后重试。" :
            "当前暂不能下达指令，本次未提交。请稍后重试。");
    }

    internal bool SubmitNativeHud(CmdKind kind, object hud, object command, HudSnapshot input, byte[] data = null)
    {
        if (!ReplayClock.NativeSeat) throw new InvalidOperationException("Expected a native seat");
        data ??= input.Serialize();
        if (kind == CmdKind.HudExecute && !NativeSlot.Bind(command, input, ref data))
        {
            RejectedSeatOrder(NativeDispatch.SlotChanged);
            return false;
        }
        return SubmitSeatOrder(kind, data, () => kind == CmdKind.HudRightClick
            ? Feedback.OnRightClick(hud, input) : Feedback.OnCommand(hud, command, input));
    }

    void RejectedSeatOrder(string text)
    {
        // A held placement is retried every render. Keep the previous
        // notice visible without writing one log entry per render.
        if (!ReplayClock.NativeSeat || Notice != text || DateTime.UtcNow >= NoticeUntil)
            ShowNotice(text, ReplayClock.NativeSeat ? 3000 : 3500);
    }

    bool SubmitSeatOrder(CmdKind kind, byte[] data, Func<bool> feedback = null)
    {
        bool open = AcceptSeatOrders;
        if (!open || !seat.Submit(kind, data, feedback))
        {
            if (ReplayClock.NativeSeat && (!open || !seat.CanQueueOrders || seat.QueueFull)) NativeOrderHeld();
            else RejectedSeatOrder(kind == CmdKind.CancelOrder ? "取消生产未提交，请检查队列后重试。" :
                kind == CmdKind.RepairAll ? "全部维修未提交，请稍后重试。" :
                ReplayClock.NativeSeat ? $"指令未提交，请检查连接或暂停状态。单次最多选中 {AuthorityWire.NativeSelectionLimit} 个单位。" :
                "指令未提交。请稍后重试，单次最多选中 128 个单位。");
            return false;
        }
        if (ReplayClock.NativeSeat && seat.HostPaused && seat.Unsent + seat.InFlight == 1)
            ShowNotice("已排队。继续游戏后按顺序执行，未执行的指令不会写入存档。", 4000);
        if (ReplayClock.SmoothSeat) submitted++;
        else Log.Info($"SEAT INPUT slot={ticket.Slot} seen={checkedTick} kind={kind}");
        return true;
    }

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
        if (ReplayClock.NativeSeat && NativeColony.RestoreOpening(_recDir))
        {
            File.WriteAllBytes(Path.Combine(_runDir, "probe-loaded-local.bin"), Checksum.Serialize(loaded));
            ulong local = loaded.Hash;
            loaded = Checksum.Take(-1);
            Log.Info($"SEAT OPENING local={local:X16} restored={loaded.Hash:X16}");
        }
        File.WriteAllBytes(Path.Combine(_runDir, "probe-loaded.bin"), Checksum.Serialize(loaded));
        Action<long, byte[], int, bool> prefetch = null;
        if (ReplayClock.NativeSeat)
        {
            nativeWorld = new NativeWorld(DXGame.Current, loaded, false);
            if (Environment.GetEnvironmentVariable("TABMP_NATIVE_PREFETCH") != "0")
                prefetch = nativeWorld.StartPrefetch();
            if (ReplayClock.MeasureNative) frozen = new FrozenWorld(DXGame.Current, loaded);
            nativeSmooth = ReplayClock.SmoothSeat && !ReplayClock.PerformanceSeat;
        }
        seat = new SeatConnection(ticket, SimContext.SessionSeed, StartingWorld(loaded), recover: true,
            native: ReplayClock.NativeSeat, rejoin: ReplayClock.NativeSeat && NativeRecall.IsReturn,
            retain: ReplayClock.NativeSeat ? key => NativeRecall.Remember(_recDir, key) : (Action<Guid>)null,
            prefetch: prefetch);
        ProbeSubmit = (kind, data) => SubmitSeatOrder(kind, data);
        seatClock.Start();
        WatchNativeFocus();
        // The server paces us. Drain a small backlog without monopolising a
        // render frame, and never speculate when the queue is empty.
        Cfg.Fast = true;
        Log.Info($"SEAT READY slot={ticket.Slot} players={ticket.Players} start={loaded.Hash:X16}");
        ShowNotice(NativeRecall.IsReturn ? "席位已载入，正在同步当前进度。" : "已载入开局，等待所有席位完成校验。", 5000);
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
        StopNativeFocus();
        seatWindow = null;
        limiter?.Dispose();
        limiter = null;
        SeatStats.Stop();
        nativeWorld?.StopPrefetch();
        if (seat == null) return;
        if (ReplayClock.NativeSeat && seat.Unsent + seat.InFlight != 0)
            Log.Warn($"NATIVE ORDERS closing unsent={seat.Unsent} inFlight={seat.InFlight}");
        if (nativeFrames != null)
            Log.Info($"NATIVE RENDER players={ticket.Players} through={checkedTick} " + nativeFrames.Report());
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
