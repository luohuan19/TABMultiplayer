"""Run the actual authority loop against a deterministic fake game and transport."""

import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class TimerTest(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_live_timer_election_final_ack_and_natural_end(self):
        src = (HERE / 'AuthorityProbe.cs').read_text(encoding='utf-8')
        serve = src[src.index('    static int CloudTimer('):src.index('    void Follow(')]
        wire = (HERE / 'AuthorityWire.cs').read_text(encoding='utf-8')
        window = '\n'.join(line for line in wire.splitlines() if
                           'const int NativeWindow =' in line or 'const int NativeIdleMs =' in line)
        with TemporaryDirectory() as directory:
            root = Path(directory)
            (root / 'Program.cs').write_text(
                HARNESS.replace('// SERVE', serve).replace('// WINDOW', window), encoding='utf-8')
            (root / 'Test.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], check=True, timeout=60, cwd=root,
                           env=dict(os.environ, TABMP_CLOUD_DELAY='0', TABMP_PROBE_PLAY='0'))


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

class Session {
    class Stopwatch {
        public static long Time;
        public const long Frequency = 1000;
        readonly long start = Time;
        public static Stopwatch StartNew() => new Stopwatch();
        public long ElapsedMilliseconds => Time - start;
        public long ElapsedTicks => ElapsedMilliseconds;
        public TimeSpan Elapsed => TimeSpan.FromMilliseconds(ElapsedMilliseconds);
        public void Start() {}
        public void Stop() {}
    }
    class DXGame {}
    class NetCommand {
        public uint IssueTime, Seq;
        public int Player = 1, Kind = 3;
        public static void WriteList(BinaryWriter writer, List<NetCommand> cmds) {}
    }
    class NativePlayTest {
        public string Summary = "";
        public NetCommand Next(long tick, int player) => throw new Exception();
    }
    class NativeSocial { public NativeSocial(AuthorityWire.Peer[] peers) {} public void Pump() {} }
    class Returns { public void StopReturns() {} }
    class World {
        public string Result, Summary = "";
        public byte[] Write(long tick, ulong hash, byte[] packet, int receipts) {
            Stopwatch.Time += 4;
            return packet;
        }
    }
    static class NativeDispatch {
        public static void Begin(long t, List<NetCommand> commands) {}
        public static int Receipts(long t, List<NetCommand> commands) => 0;
    }
    class AuthorityPacing {
        public string Report = "";
        public void Observe(long tick, bool physics, bool orders, double duration) {}
    }
    static class Paths { public static void ReportRoutes() {} }
    static class AuthorityBenchmark { public static int Workers => 1; public static bool Smooth => false; }
    static class Driver { public static bool AuthorityPhysicsDue(long tick) => false; }
    static class EndGame { public static bool Active => false; }
    static class Log {
        public static readonly List<string> Timings = new();
        public static void Info(string line) {
            if (line.StartsWith("AUTH TIMING ")) Timings.Add(line);
        }
    }
    static class Mayors { public static int RoomRound; public static byte[] RoomChoice(int i) => new byte[1]; }
    static class AuthorityWire {
        // WINDOW
        public static long Bound(long n) => n == 0 ? long.MaxValue : n;
        public static byte[] Complete(long t, ulong h, List<NetCommand> orders, byte[] offer) => offer;
        public static void CollectNative(Peer[] peers, long tick, int delay, List<NetCommand> orders) {
            Check(!legacy && Mayors.RoomRound == 0 && orders.Count == 0 && tick < timerTicks);
            if (tick == 1 || tick == 2) {
                // Local request IDs and estimated times must be replaced by
                // one global sequence, including across boundary changes.
                uint id = 30 + (uint)tick * 2;
                orders.Add(new NetCommand { Kind = 9, Seq = id, IssueTime = 80 });
                orders.Add(new NetCommand { Kind = 7, Seq = id + 1, IssueTime = 80 });
            }
            // Preserve the same measured cost as one poll of the fake peer.
            Stopwatch.Time++;
        }
        public class Peer {
            public string Failure;
            public bool FinishReceived;
            public long VerifiedTick = -1;
            public int Recoveries, Duplicates;
            public void Publish(long t, ulong h, byte[] offer) {
                Check(t == VerifiedTick + 1 && (offer != null) == (Mayors.RoomRound > 0));
                Stopwatch.Time += 2;
                VerifiedTick = t;
                if (t == 1 && repeatDisconnect) Failure = "gone";
            }
            public NetCommand Take(long tick, int delay) {
                Check(legacy && tick < timerTicks && Failure == null);
                Stopwatch.Time++;
                return null;
            }
            public void Finish(long next) {
                Check(!FinishReceived && next == VerifiedTick + 1 && (saved == next || next == winAt));
                if (offline) Failure = "gone";
                else if (stall) { slow = this; VerifiedTick--; }
                else FinishReceived = !loseAck;
            }
            public void ExpireFinish() { Failure = "expired"; }
            public void Dispose() {}
        }
    }
    const bool PlayerRoom = true;
    bool closedEmpty;
    const string _runDir = ".", CloudDirectory = ".";
    readonly Returns nativeReturns = new Returns();
    readonly World nativeWorld = legacy ? null : new World();
    NativeSocial nativeSocial;
    uint lastSequence, receivedSequence;
    static int elections, votes, winAt, timerTicks;
    static long saved;
    static bool loseAck, hostStop, saveFailure;
    static bool repeatDisconnect, closeEmpty;
    static bool stall, offline, legacy;
    static AuthorityWire.Peer slow;
    static int waits;
    static void Check(bool ok) { if (!ok) throw new Exception("Unexpected room state"); }
    IDisposable Lobby(string room, AuthorityWire.Peer[] peers, byte[] initial, long limit) {
        Check(limit == 0);
        peers[0] = new AuthorityWire.Peer();
        return null;
    }
    void VerifyRoomStart(AuthorityWire.Peer[] peers, ulong hash) { Stopwatch.Time += 200; }
    void Mark(string path, string value) {}
    void ApplyReturns() {}
    void PaceAuthority(Stopwatch c, ref double due, AuthorityPacing p, long t, bool f) { Stopwatch.Time += 100; }
    void ReportElapsed(Stopwatch c, long ticks) {}
    bool ReadSeatPause(AuthorityWire.Peer[] peers, bool discard) => false;
    bool WaitEmptyRoom(DXGame g, long t, AuthorityWire.Peer[] peers, Stopwatch c) {
        Check(repeatDisconnect && t == 2 && peers[0].Failure != null && ++waits <= 2);
        if (waits == 1) {
            // A return was verified, then the last seat left during
            // ControlBoundary's manual pause, before it could resume.
            peers[0].Failure = "lost again";
            return false;
        }
        if (closeEmpty) return closedEmpty = SaveCloudBoundary(g, t, true, peers, c);
        peers[0].Failure = null;
        return false;
    }
    void WaitFor(Func<bool> ready, int timeout) {
        Check(timeout == (legacy ? 15000 : 90000));
        if (offline) { Check(ready()); return; }
        if (stall) {
            // A live display can still be loading its last frame when the
            // host closes the room. The simulation is already complete.
            Check(!ready());
            Stopwatch.Time += 64999;
            Check(!ready() && slow.Failure == null);
            if (loseAck) {
                Stopwatch.Time++;
                Check(ready() && slow.Failure == "expired");
            } else {
                slow.VerifiedTick++;
                slow.FinishReceived = true;
                Check(ready() && slow.Failure == null);
            }
            return;
        }
        if (!ready()) throw new TimeoutException();
    }
    bool ControlBoundary(DXGame g, long next, AuthorityWire.Peer[] peers, Stopwatch c) =>
        hostStop && SaveCloudBoundary(g, next, true, peers, c);
    bool SaveCloudBoundary(DXGame g, long n, bool final, AuthorityWire.Peer[] peers = null, Stopwatch c = null,
                           bool timed = false) {
        Check(saved == 0 && final && Mayors.RoomRound == 0 && nativeWorld?.Result == null);
        Check(peers != null && peers[0].VerifiedTick == n - 1 && !peers[0].FinishReceived);
        Check(timed == (n >= timerTicks));
        if (saveFailure) return false;
        saved = n;
        return true;
    }
    NetCommand WaitMayor(AuthorityWire.Peer[] peers, long tick) {
        Check(tick == timerTicks + votes && Mayors.RoomRound > 0 && !peers[0].FinishReceived);
        votes++;
        return new NetCommand();
    }
    ulong AuthorityStep(DXGame g, long tick, List<NetCommand> orders) {
        bool burst = !legacy && (tick == 1 || tick == 2);
        Check(orders.Count == (Mayors.RoomRound > 0 ? 1 : burst ? 2 : 0) && tick <= timerTicks + 1);
        if (burst) Check(orders[0].Kind == 9 && orders[1].Kind == 7);
        foreach (var cmd in orders) Check(cmd.Seq == ++receivedSequence && cmd.IssueTime == cmd.Seq);
        Mayors.RoomRound = tick >= timerTicks - 1 && votes < elections ? votes + 1 : 0;
        if (tick + 1 == winAt) nativeWorld.Result = "Won";
        long first = roomTiming.Now;
        int logic = tick < 300 ? 7 : 9;
        Stopwatch.Time += logic + 3 + (tick == 3 ? 300 : 0);
        long second = roomTiming.Now;
        Stopwatch.Time += 2;
        roomTiming.Frame(first, second, logic);
        return 42;
    }
    // SERVE
    static void Run(int rounds, int win = 0, bool lost = false, bool stop = false, string timer = "240") {
        Environment.SetEnvironmentVariable("TABMP_CLOUD_TIMER", timer);
        saved = votes = Mayors.RoomRound = 0;
        winAt = win; elections = rounds; loseAck = lost; hostStop = stop;
        timerTicks = int.Parse(timer ?? "240");
        int expected = stop ? 6 : timerTicks + rounds;
        try {
            long actual = new Session().Serve(new DXGame(), "", 1, null, 0);
            Check(!lost && actual == expected);
        } catch (IOException ex) when (lost && ex.Message == "No participant verified the final tick") {}
        Check(votes == rounds && saved == (win == 0 ? expected : 0));
    }
    static void CheckTimingWindows() {
        // Exclude 100 ms of pacing per tick and 200 ms of admission.
        // Include the single 300 ms stall only in the first window.
        Run(0, timer:"600");
        Check(Log.Timings.SequenceEqual(new[] {
            "AUTH TIMING ticks=300 logicUs=7000 physicsOrdersUs=4000 deferredUs=2000 publishUs=6000 otherUs=1000 totalUs=20000 maxUs=319000",
            "AUTH TIMING ticks=600 logicUs=9000 physicsOrdersUs=3000 deferredUs=2000 publishUs=6000 otherUs=1000 totalUs=21000 maxUs=21000"
        }));
    }
    public static void Main() {
        CheckTimingWindows();
        Run(0); Run(1); Run(2); Run(0, lost:true); Run(1, lost:true);
        saveFailure = true;
        try { Run(1); throw new Exception("Failed timed checkpoint passed"); }
        catch (IOException ex) when (ex.Message == "Cloud timer save failed") {
            Check(saved == 0 && votes == 1);
        }
        saveFailure = false;
        Run(0, win:240); Run(1, win:241); Run(0, stop:true); Run(0, stop:true, timer:null);
        stall = true;
        Run(0, stop:true); Run(0, win:240); Run(0, lost:true);
        stall = false;
        offline = true;
        Run(0, lost:true, stop:true);
        offline = false;
        legacy = true;
        Run(0);
        legacy = false;
        repeatDisconnect = true;
        Run(0);
        Check(waits == 2);
        waits = 0; saved = 0; closeEmpty = true;
        Check(new Session().Serve(new DXGame(), "", 1, null, 0) == 2 && waits == 2 && saved == 2);
        foreach (string timer in new[] { "0", "239", "100001", "abc", "0240" }) {
            Environment.SetEnvironmentVariable("TABMP_CLOUD_TIMER", timer);
            try { CloudTimer(0); throw new Exception("Invalid timer accepted"); }
            catch (InvalidDataException) {}
        }
    }
}
'''
