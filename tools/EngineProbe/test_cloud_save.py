"""Run the room save boundary and its real pair writer in a disposable directory."""

import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_checksum
from test_checksumperf import part, prepare


HERE = Path(__file__).resolve().parent


def harness():
    source = (HERE / 'ProbeRecording.cs').read_text(encoding='utf-8')
    start = source.index('    internal static void SavePair(')
    end = source.index('\n    }', start) + len('\n    }')
    extensions, = (line for line in source.splitlines() if 'string[] Extensions =' in line)
    # Use the prepared Take, serialization, cache and row pool. Repeated saves
    # between two real ticks must leave the native publisher's baseline intact.
    with TemporaryDirectory() as directory:
        lab = Path(directory)
        prepare(lab)
        prepare_checksum.apply(lab)
        checksum = (lab / 'TABMP.Sim/Checksum.cs').read_text(encoding='utf-8')
    scan = (part(checksum, 'public struct Row', 'private static readonly Dictionary<Type, int>') +
            part(checksum, 'public static Snapshot Take(long tick)', '/// <summary>\n\t/// The globals, in a fixed order') +
            part(checksum, 'public static Snapshot Get(long tick)', 'public static Snapshot Deserialize('))
    return (HARNESS.replace('// SAVE_PAIR', extensions + '\n' + source[start:end])
            .replace('// CHECKSUM', scan))


class CloudSaveTest(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_failure_keeps_original_and_previous_revisions(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            cloud = root / 'cloud'
            cloud.mkdir()
            shutil.copyfile(HERE / 'CloudSave.cs', root / 'CloudSave.cs')
            shutil.copyfile(HERE / 'ViewDelta.cs', root / 'ViewDelta.cs')
            (root / 'Program.cs').write_text(harness(), encoding='utf-8')
            (root / 'Test.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], check=True, timeout=90, cwd=root,
                           env=dict(os.environ, TABMP_CLOUD_STORAGE=str(cloud)))


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using DXVision;
using TABMP.Sim;

namespace DXVision {
    class DXGame { public static DXGame Current = new(); public bool Paused; }
    class DXEntity {
        public ulong ID => 1;
        public bool Disposed => false;
        public PointF Position => new PointF(Checksum.Value, 0);
    }
}
namespace TABMP.Sim {
    static class Engine {
        static readonly List<DXEntity> units = new() { new DXEntity() };
        public static List<DXEntity> Entities(DXGame game) => units;
    }
    static class Hud { public static Type ZXEntityType => typeof(DXEntity); }
    static class TilePhase { public static int Threads => 0; }
    static class Driver {
        public static bool InTick => false;
        public const long TicksRun = 42, DeferredRanFor = 42;
        public static void SettlePhysics() { }
    }
    static class Checksum {
        public static byte Value;
        public static int Pooled => _free.Count;
        const int HashedGlobals = 1;
        static long[] Globals() => new long[] { Value };
        static bool IsLocal(DXEntity e) => false;
        static int TypeHash(Type t) => 123;
        static uint Bits(float v) => BitConverter.SingleToUInt32Bits(v);
        static int FillParallel(List<DXEntity> list, ref Row[] buf, long tick) => throw new Exception();
        // CHECKSUM
    }
}
namespace TABMP.MP {
    static class AuthorityWire {
        public const int Window = 90;
        public class Peer {
            public static int Pulses;
            public static Action OnPause;
            public bool? TakePause() => null;
            public string Failure;
            public bool Reconnecting;
            public long VerifiedTick = 41;
            public bool WaitingForDisplay;
            public void SaveHeartbeat(bool paused=false, bool manual=false, bool waitingForDisplay=false) {
                if (Failure != null) return;
                WaitingForDisplay = waitingForDisplay;
                Interlocked.Increment(ref Pulses);
                if (paused) OnPause?.Invoke();
            }
        }
    }
    class Social { public void Pump() {} }
    static class Ownership { public static bool On => false; public static ulong Hash => 0; }
    static class Colonies { public static bool On => false; public static ulong ExtraHash() => 0; }
    static class Mayors { public static int RoomRound => 0; public static bool CanCheckpoint => true; }
    static class EndGame { public static bool Active => false; }
    static class Log {
        public static int Failures;
        public static Action Retrying;
        public static void Info(string s) {}
        public static void Warn(string s) { if (s.StartsWith("CLOUD TIMER save retry ")) Retrying?.Invoke(); }
        public static void Error(string s, Exception ex) { Failures++; }
    }
    static class CloudImport { public static bool Active => false; }
    static class CheckpointSave { public const int Limit = 1 << 20; }
    static class ProbeRecording {
        // SAVE_PAIR
    }
    class G {
        public static Action Writing;
        public static G M(string method) => method == "Class39::method_25" ? new G() : throw new Exception();
        public void Invoke(DXGame game, object[] args) { Writing(); }
    }
    public sealed partial class Session {
        bool PlayerRoom => true;
        bool Replaying => true;
        bool Coop => false;
        object nativeReturns;
        Social nativeSocial => null;
        string emptyMarker => null;
        void ApplyReturns(bool paused) {}
        void ClearEmptyMarker() {}
        static class Lock {
            public static long NextTick => 42;
            public static bool CanRun(long t) => false;
        }
        internal static string SaveDir() => Path.Combine(CloudDirectory, "input");
        internal const string RecSave = "original";
        readonly DXGame game = new();
        void SetLocalPaused(bool paused) => game.Paused = paused;
        bool Save(bool final, bool timed=false) {
            var clock = Stopwatch.StartNew();
            bool paused = game.Paused;
            try { return SaveCloudBoundary(game, 42, final, new[]{new AuthorityWire.Peer()}, clock, timed); }
            finally { Check(game.Paused == paused && clock.IsRunning, "lost pause or clock"); }
        }
        static void Check(bool ok, string name) { if (!ok) throw new Exception(name); }
        static void Main() {
            Check(!Directory.EnumerateFileSystemEntries(CloudDirectory).Any(), "expected isolated fixture");
            var session = new Session();
            Directory.CreateDirectory(SaveDir());
            string root = CloudDirectory, saves = Path.Combine(root, "saves");
            string slot = Path.Combine(SaveDir(), RecSave), request = Path.Combine(root, "save.request");
            string failed = Path.Combine(root, "save.failed"), latest = Path.Combine(root, "latest");
            File.WriteAllText(slot + ".zxsav", "old");
            File.WriteAllText(slot + ".zxcheck", "check");
            string Request() {
                string id = Guid.NewGuid().ToString("N");
                File.WriteAllText(request, id);
                return id;
            }
            void Original() {
                Check(File.ReadAllText(slot + ".zxsav") == "old" && File.ReadAllText(slot + ".zxcheck") == "check" &&
                      Directory.GetFiles(SaveDir()).Length == 2 && !File.Exists(request), "lost original slot");
            }
            string Pair(string id) => Path.Combine(saves,id,"checkpoint","session.zxsav");
            void Output(string text, bool complete) {
                Check(session.game.Paused, "game advanced during save");
                File.WriteAllText(slot + ".zxsav", text);
                File.WriteAllText(slot + ".zxcheck", complete ? "verified" : "");
            }
            string old = Request();
            G.Writing = () => Output("previous", true);
            Check(session.Save(false) && File.ReadAllText(Pair(old)) == "previous", "first save");
            Original();
            session.game.Paused = true;
            G.Writing = () => Output("partial", false);
            string next = Request();
            string stale = Path.Combine(saves, ".pending-" + next, "checkpoint");
            Directory.CreateDirectory(stale);
            File.WriteAllText(Path.Combine(stale, "session.zxsav"), "stale");
            for (int i=0; i<8; i++) {
                Check(!session.Save(i > 0), "accepted partial pair");
                Original();
                Check(File.ReadAllText(latest) == old && File.ReadAllText(failed) == next &&
                      File.ReadAllText(Pair(old)) == "previous" && File.ReadAllText(Pair(".pending-" + next)) == "stale" &&
                      Directory.GetDirectories(saves).Length == 2, "retry leaked or deleted a prior save");
            }
            // A completed private pair fails the simulation check. A broken
            // diagnostic marker must not hide the fatal integrity exception.
            Request();
            Directory.CreateDirectory(failed + ".tmp");
            G.Writing = () => { Output("changed",true); Checksum.Value++; };
            try { session.Save(false); throw new Exception("boundary change accepted"); }
            catch (InvalidDataException) {}
            Original();
            Directory.Delete(failed + ".tmp");
            Check(Directory.GetDirectories(saves).Length == 2, "unpublished checkpoint left behind");
            string Pending() => Directory.GetDirectories(saves, ".pending-*")
                .Single(d => d != Path.GetDirectoryName(stale));
            // A diagnostic is outside the cleanup allowlist.
            Request();
            G.Writing = () => {
                Output("partial",false);
                File.WriteAllText(Path.Combine(Pending(), "reason.log"), "keep");
            };
            Check(!session.Save(false) && File.ReadAllText(Path.Combine(Pending(), "reason.log")) == "keep" &&
                  !Directory.EnumerateDirectories(Pending()).Any(), "diagnostic removed");
            Original();
            // Once the pair has been renamed, failing to mark publication
            // cannot retract the version or change the older latest pointer.
            Directory.CreateDirectory(latest + ".tmp");
            string moved = Request();
            G.Writing = () => Output("moved",true);
            Check(!session.Save(false) && File.ReadAllText(failed) == moved && File.ReadAllText(Pair(moved)) == "moved"
                && File.ReadAllText(latest) == old, "removed renamed pair");
            Directory.Delete(latest + ".tmp");
            Original();
            File.WriteAllText(request, old);
            Check(!session.Save(false) && File.ReadAllText(Pair(old)) == "previous", "overwrote revision");
            string retry = Request();
            G.Writing = () => Output("retry", true);
            Check(session.Save(true) && File.ReadAllText(Pair(retry)) == "retry" &&
                File.ReadAllText(latest) == retry && File.ReadAllText(Path.Combine(root, "finished")) == retry &&
                File.ReadAllText(Pair(old)) == "previous" && File.ReadAllText(Pair(moved)) == "moved" &&
                Log.Failures == 12, "retry failed");
            Original();
            if (!OperatingSystem.IsWindows()) {
                // A changed path no longer proves ownership. Even with the
                // two expected names, leave both the link and target alone.
                string prior = Path.GetDirectoryName(Pair(old));
                string redirected = null;
                Request();
                G.Writing = () => {
                    redirected = Directory.GetDirectories(saves, ".pending-*")
                        .SelectMany(d => Directory.GetDirectories(d, "checkpoint.pending-*")).Single();
                    Directory.Delete(redirected, false);
                    Directory.CreateSymbolicLink(redirected, prior);
                    throw new IOException("unexpected staging directory");
                };
                Check(!session.Save(false) && new DirectoryInfo(redirected).LinkTarget == prior &&
                    File.ReadAllText(Pair(old)) == "previous" &&
                    File.ReadAllText(Path.Combine(prior,"session.zxcheck")) == "verified", "followed a link");
                Original();
            }
            string finish = Path.Combine(root, "finish.request"), finished = Path.Combine(root, "finished");
            string notice = Path.Combine(root, "finish.failed");
            File.Delete(finished);
            bool Control() => session.ControlBoundary(session.game, 42, new[]{new AuthorityWire.Peer()}, Stopwatch.StartNew());
            int writes = 0;
            // Failure notices and request deletion can fail independently.
            // The same command must not be re-applied on every control poll.
            Directory.CreateDirectory(notice + ".tmp");
            File.WriteAllText(finish, "1");
            G.Writing = () => { writes++; Output("bad", false); };
            Check(!Control() && writes == 1 && !File.Exists(finish) && !File.Exists(finished) &&
                  File.ReadAllText(latest) == retry, "advisory notice aborted the session");
            Directory.Delete(notice + ".tmp");
            File.WriteAllText(finish, "1");
            G.Writing = () => {
                writes++; Output("bad", false);
                File.Delete(finish);
                Directory.CreateDirectory(finish);
            };
            Check(!Control() && writes == 2 && File.Exists(notice), "delete error aborted the session");
            Directory.Delete(finish);
            File.WriteAllText(finish, "1");
            for (int i=0; i<5; i++) Check(!Control() && writes == 2, "stale finish replayed");

            // One native operation can outlast a heartbeat. Retries keep
            // the same request, restore the input pair and do not advance.
            string timed = Request();
            writes = AuthorityWire.Peer.Pulses = 0;
            G.Writing = () => {
                Check(File.ReadAllText(request) == timed && File.ReadAllText(latest) == retry, "premature publication");
                if (++writes == 1)
                    Check(SpinWait.SpinUntil(() => Volatile.Read(ref AuthorityWire.Peer.Pulses) > 1, 5000), "no heartbeat");
                Output("timed", writes == 3);
            };
            Check(session.Save(true,true) && writes == 3 && File.ReadAllText(finished) == timed &&
                  File.ReadAllText(latest) == timed && File.ReadAllText(Pair(timed)) == "timed", "timed retry failed");
            Check(!Control() && !File.Exists(finish) && writes == 3, "stale finish not retired");
            Original();
            File.Delete(finished);
            writes = 0;
            string bad = Request();
            var elapsed = Stopwatch.StartNew();
            G.Writing = () => {
                if (++writes == 1)
                    throw new System.Reflection.TargetInvocationException(new IOException("native write failed"));
                Output("bad", false);
            };
            Check(!session.Save(true,true) && writes == 3 && elapsed.ElapsedMilliseconds >= 650 &&
                  File.ReadAllText(failed) == bad &&
                  File.ReadAllText(latest) == timed && !File.Exists(finished), "unbounded or false success");
            Original();

            // A failed pointer update needs only a marker retry, not a
            // second native save or a new revision in the cloud archive.
            writes = 0;
            int retries = 0;
            string published = Request();
            Directory.CreateDirectory(finished + ".tmp");
            G.Writing = () => { writes++; Output("published", true); };
            Log.Retrying = () => { retries++; Directory.Delete(finished + ".tmp"); };
            Check(session.Save(true,true) && retries == 1 && writes == 1 && File.ReadAllText(finished) == published &&
                  File.ReadAllText(latest) == published && File.ReadAllText(Pair(timed)) == "timed", "repeated published write");
            Original();
            File.Delete(finished);
            Directory.CreateDirectory(latest + ".tmp");
            string unpublished = Request();
            writes = retries = 0;
            Log.Retrying = () => { retries++; };
            Check(!session.Save(true,true) && retries == 2 && writes == 1 && !File.Exists(finished) &&
                  File.ReadAllText(latest) == published && File.ReadAllText(Pair(unpublished)) == "published" &&
                  File.ReadAllText(failed) == unpublished, "persistent metadata error lost the published version");
            Directory.Delete(latest + ".tmp");
            writes = 0;
            G.Writing = () => { writes++; Output("changed",true); Checksum.Value++; };
            try { session.Save(true,true); throw new Exception("timed boundary change accepted"); }
            catch (InvalidDataException) {}
            Check(writes == 1 && retries == 2 && !File.Exists(finished), "retried invalid simulation");
            Log.Retrying = null;

            // A failed UI marker must not prevent the game from resuming.
            string pause = Path.Combine(root, "pause.request"), paused = Path.Combine(root, "paused");
            File.WriteAllText(pause, "1");
            Directory.CreateDirectory(paused + ".tmp");
            AuthorityWire.Peer.OnPause = () => File.Delete(pause);
            Check(!Control() && !File.Exists(paused) && !File.Exists(pause), "lost pause control");

            // A delayed seat may also be in a host-requested pause. Only
            // the automatic hold is subject to the presentation deadline.
            foreach (bool requested in new[]{false, true}) {
                var delayed = new AuthorityWire.Peer { VerifiedTick = 0 };
                if (requested) File.WriteAllText(pause, "1");
                AuthorityWire.Peer.OnPause = () => {
                    delayed.VerifiedTick = 100;
                    File.Delete(pause);
                };
                Check(!session.ControlBoundary(session.game, 101, new[]{delayed}, Stopwatch.StartNew()) &&
                    delayed.VerifiedTick == 100 && delayed.WaitingForDisplay == !requested,
                    "wrong display deadline during pause");
            }

            // The host can click finish during the last transport's recovery.
            // Expiry must keep the same request for the empty-room path.
            session.nativeReturns = new object();
            var disconnected = new AuthorityWire.Peer { Reconnecting = true };
            int holds = writes = 0;
            G.Writing = () => { writes++; Output("closing", true); };
            File.WriteAllText(finish, "1");
            var heldClock = Stopwatch.StartNew();
            AuthorityWire.Peer.OnPause = () => { ++holds; disconnected.Failure = "expired"; };
            Check(!session.ControlBoundary(session.game, 42, new[]{disconnected}, heldClock) &&
                holds == 1 && writes == 0 && File.Exists(finish) && !File.Exists(finished) &&
                heldClock.IsRunning, "finish lost or accepted without a live verifier");
            // A verified return can finish on the same tick without reissuing
            // the command. An unacknowledged checkpoint alone is insufficient.
            var returned = new AuthorityWire.Peer { VerifiedTick = -1 };
            AuthorityWire.Peer.OnPause = () => { ++holds; returned.VerifiedTick = 41; };
            Check(session.ControlBoundary(session.game, 42, new[]{disconnected, returned}, heldClock) &&
                holds == 2 && writes == 1 && File.Exists(finished) && heldClock.IsRunning,
                "finish failed to follow an acknowledged return");

            // A paused or empty room can save indefinitely without a new tick.
            // A returning peer needs the last frame, and all peers need the
            // next ordinary packet to be a delta based on that same frame.
            File.Delete(finish);
            File.Delete(finished);
            session.game.Paused = true;
            Checksum.Clear();
            var history = Enumerable.Range(30, 12).Select(t => Checksum.Take(t)).ToArray();
            var baseline = Checksum.Serialize(history.Last());
            G.Writing = () => Output("paused", true);
            for (int i = 1; i <= 7; i++) {
                Request();
                Check(session.Save(false), "paused save " + i);
                Check(Checksum.Get(41) == history.Last(), "lost return baseline after save " + i);
            }
            Check(history.All(s => Checksum.Get(s.Tick) == s) && Checksum.Get(-1) == null &&
                Checksum.Pooled == 1 && Checksum.Serialize(Checksum.Get(41)).SequenceEqual(baseline),
                "save touched tick history or leaked its row buffer");
            var mirror = new ViewDelta.Reader();
            void Apply(Checksum.Snapshot previous, Checksum.Snapshot current) {
                using var frame = new MemoryStream();
                using var writer = new BinaryWriter(frame);
                ViewDelta.WriteMotionFramed(writer, previous, current);
                mirror.ApplyMotion(frame.ToArray(), sizeof(int), (int)frame.Length - sizeof(int));
            }
            Apply(null, Checksum.Get(41));
            Check(mirror.IsKeyframe && mirror.Tick == 41, "invalid return checkpoint");
            Checksum.Value++;
            var nextTick = Checksum.Take(42);
            Apply(Checksum.Get(41), nextTick);
            Check(!mirror.IsKeyframe && mirror.Tick == 42 && mirror.EntityHash == nextTick.EntityHash &&
                Checksum.Get(30) == null && Checksum.Get(31) == history[1], "invalid resume delta or cache eviction");
            Console.WriteLine("CloudSave and ProbeRecording.SavePair rollback tests passed");
        }
    }
}
'''
