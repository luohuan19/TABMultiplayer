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
    election = (HERE / 'RoomMayors.cs').read_text(encoding='utf-8')
    election = election[election.index('    NetCommand WaitMayor('):election.index('    internal void RoomBetweenTicks(')]
    return (HARNESS.replace('// SAVE_PAIR', extensions + '\n' + source[start:end])
            .replace('// WAIT_MAYOR', election)
            .replace('// CHECKSUM', scan))


@skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
class CloudSaveTest(TestCase):
    def test_failure_keeps_original_and_previous_revisions(self):
        self.run_fixture()

    def test_five_seat_ballot_rejoin_save_and_empty_finish(self):
        self.run_fixture('lifecycle')

    def test_empty_ballot_close_requires_published_acknowledgement(self):
        self.run_fixture('abandon')

    def run_fixture(self, *args):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            cloud = root / 'cloud'
            cloud.mkdir()
            for name in ('CloudSave.cs', 'ViewDelta.cs', 'NativeRecovery.cs', 'MayorBallot.cs'):
                shutil.copyfile(HERE / name, root / name)
            (root / 'Program.cs').write_text(harness(), encoding='utf-8')
            (root / 'Test.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release', '--', *args], check=True, timeout=90, cwd=root,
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
using TABMP.Net;
using Peer = TABMP.MP.AuthorityWire.Peer;

namespace TABMP.Net {
    class NetCommand { public int Player; public ushort Kind; public uint Seq; public byte[] Data; }
}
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
        public static long TicksRun = 42;
        public static long DeferredRanFor => TicksRun;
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
    enum CmdKind { ChooseMayor = 3 }
    static class AuthorityWire {
        public const int Window = 90, RoomMs = 600000, MaxPlayers = 6;
        public static bool ValidMayor(byte[] data, out int round) {
            round = 1;
            return data.Length == 1 && data[0] <= 1;
        }
        public class Peer {
            public static int Pulses;
            public static Action OnPause;
            public bool? TakePause() => null;
            public string Failure;
            public bool Reconnecting;
            public long VerifiedTick = 41;
            public bool WaitingForDisplay;
            public NetCommand Vote;
            public int Active, Voted;
            public NetCommand TakeVote() { var next = Vote; Vote = null; return next; }
            public void RejectMayorVote() => throw new Exception("unexpected vote rejection");
            public void VoteHeartbeat(int round, int voted, int active) { Active = active; Voted = voted; }
            public void SaveHeartbeat(bool paused=false, bool manual=false, bool waitingForDisplay=false) {
                if (Failure != null) return;
                WaitingForDisplay = waitingForDisplay;
                Interlocked.Increment(ref Pulses);
                if (paused) OnPause?.Invoke();
            }
        }
    }
    class Social { public Action Next; public void Pump() => Next?.Invoke(); }
    class World {
        public long PublishedTick => Driver.TicksRun - 1;
        public ulong PublishedHash => 42;
        public byte[] Checkpoint() => new byte[] { 1 };
    }
    class NativeReturns {
        public bool Pending, Closing, Closed;
        public string LastFailure => null;
        public Action<bool, byte[], int> Returned;
        public int Apply(long tick, ulong hash, uint seq, Func<byte[]> checkpoint, bool paused, byte[] candidates, int voted) {
            Pending = false;
            Returned(paused, candidates, voted);
            return 1;
        }
        public void SetLobbyExpired(bool expired) {}
        public bool TryCloseEmpty() => Closed = true;
        public bool TryBeginEmptySave() => !Pending && !Closed && !Closing && (Closing = true);
        public void EndEmptySave(bool saved) { Closed = saved; Closing = false; }
    }
    static class Ownership { public static bool On => false; public static ulong Hash => 0; }
    static class Colonies { public static bool On => false; public static ulong ExtraHash() => 0; }
    static class ReplayClock { public static bool Native => true; }
    static class NativeEvents {
        public static (int, int) Counts;
        public static void ElectionResult(int first, int second) => Counts = (first, second);
    }
    static class Mayors {
        public static int RoomRound;
        public static bool CanCheckpoint => RoomRound == 0;
        public static byte[] RoomChoice(int i) => new[] { (byte)i };
        public static MayorBallot OpenBallot() => new MayorBallot(RoomChoice(0), RoomChoice(1));
    }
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
        readonly Social nativeSocial = new();
        readonly World nativeWorld = new();
        class VoteAbandoned : OperationCanceledException {}
        // WAIT_MAYOR
        static class Lock {
            public static long NextTick => Driver.TicksRun;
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
        static void Main(string[] args) {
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
            if (args.Contains("lifecycle") || args.Contains("abandon")) {
                string Marker(string name) => Path.Combine(root, name);
                string Read(string name) => File.ReadAllText(Marker(name));
                bool Exists(string name) => File.Exists(Marker(name));
                var seats = Enumerable.Range(0, 5).Select(i => new Peer()).ToArray();
                var returns = session.nativeReturns = new NativeReturns();
                var clock = Stopwatch.StartNew();
                void Disconnect() { foreach (var p in seats) p.Failure = "gone"; }
                void Vote(int index, int choice) => seats[index].Vote = new NetCommand {
                    Player = index + 1, Kind = (ushort)CmdKind.ChooseMayor, Data = Mayors.RoomChoice(choice)
                };
                // A save racing the ballot must fail without replacing the last good pair.
                Mayors.RoomRound = 1;
                string race = Request();
                G.Writing = () => throw new Exception("native save during vote");
                Vote(0, 1); Vote(4, 0);
                int step = 0, attempts = 0;
                string first = null;
                returns.Returned = (held, offer, mask) => {
                    Check(!held && offer[0] == 0 && mask == 17, "lost the vote offer or retained choices");
                    seats[0] = new Peer { VerifiedTick = -1 };
                    if (++attempts == 2) {
                        seats[1] = new Peer(); seats[2] = new Peer();
                        Vote(0, 0); Vote(1, 0); Vote(2, 1);
                    }
                };
                if (args.Contains("abandon")) {
                    Directory.CreateDirectory(Marker("abandoned.tmp"));
                    session.nativeSocial.Next = () => {
                        switch (++step) {
                            case 1: Disconnect(); break;
                            case 2:
                                File.WriteAllText(Marker("abandon.request"), Read("voting.empty"));
                                break;
                            case 3:
                                Check(!returns.Closing && !returns.Closed && !Exists("abandoned") &&
                                      !Exists("abandon.request"), "lost room on failed discard confirmation");
                                Directory.Delete(Marker("abandoned.tmp"));
                                File.WriteAllText(Marker("abandon.request"), Read("voting.empty"));
                                break;
                            default: throw new Exception("discard not acknowledged");
                        }
                    };
                    try { session.WaitMayor(seats, 42); throw new Exception("forced a mayor choice"); }
                    catch (VoteAbandoned) {}
                    Check(step == 3 && returns.Closed && !returns.Closing && Read("abandoned") == "1" &&
                          !Exists("voting") && !Exists("voting.empty") && !Exists("finished") &&
                          Read("latest") == old && File.ReadAllText(Pair(old)) == "previous", "unsafe discard");
                    Original();
                    return;
                }
                // Drive the real election loop deterministically between polls.
                Directory.CreateDirectory(Marker("voting.tmp"));
                session.nativeSocial.Next = () => {
                    Check(Read("save.failed") == race && Read("latest") == old &&
                          !Exists("save.request"), "incorrect ballot save policy");
                    switch (++step) {
                        case 1:
                            Directory.Delete(Marker("voting.tmp"));
                            break;
                        case 2:
                            Check(seats[0].Voted == 17 && seats[0].Active == 31, "missing first votes");
                            Disconnect();
                            Directory.CreateDirectory(Marker("voting.empty.tmp"));
                            break;
                        case 3:
                            // A transient marker error must not end a live election.
                            Directory.Delete(Marker("voting.empty.tmp"));
                            break;
                        case 4:
                            if ((!Exists("voting") || !Exists("voting.empty")) && clock.ElapsedMilliseconds < 5000)
                            { step--; break; }
                            Check(Read("voting") == "1", "lost ballot marker");
                            first = Read("voting.empty");
                            returns.Pending = true;
                            break;
                        case 5: break;
                        case 6:
                            Check(!Exists("voting.empty") && seats[0].Voted == 1 &&
                                  seats[0].VerifiedTick < 0, "unverified seat resumed or lost vote");
                            Disconnect();
                            break;
                        case 7:
                            Check(Read("voting.empty") != first, "reused earlier vacancy");
                            File.WriteAllText(Marker("abandon.request"), first);
                            break;
                        case 8:
                            Check(!returns.Closed && !Exists("abandon.request"), "stale abandonment");
                            returns.Pending = true;
                            break;
                        case 9: seats[0].VerifiedTick = 41; break;
                        default: throw new Exception("election stuck");
                    }
                };
                var choice = session.WaitMayor(seats, 42);
                Check(step == 9 && choice.Data[0] == 1 && NativeEvents.Counts == (1, 2) &&
                      !Exists("voting") && !Exists("voting.empty") && !Exists("abandoned"), "wrong election");
                session.nativeSocial.Next = null;
                Mayors.RoomRound = 0;
                Driver.TicksRun++;
                Disconnect();
                // Save while empty, then return to the original manual pause.
                File.WriteAllText(Marker("pause.request"), "1");
                string live = Request();
                G.Writing = () => {
                    Check(Exists("waiting.empty") && !clock.IsRunning, "advanced an empty room");
                    Output("mid", true);
                    returns.Pending = true;
                };
                returns.Returned = (held, offer, mask) => {
                    Check(held && offer == null && mask == 0 && Read("latest") == live, "stale return metadata");
                    seats[0] = new Peer { VerifiedTick = 42 };
                };
                Peer.OnPause = () => {
                    Check(Exists("paused") && !Exists("waiting.empty"), "lost manual pause");
                    File.Delete(Marker("pause.request"));
                };
                Check(!session.WaitEmptyRoom(session.game, 43, seats, clock) && clock.IsRunning &&
                      !Exists("paused") && !Exists("finished"), "forced finish on live save");
                Original();
                // Host closes from outside the game after all five leave again.
                Disconnect();
                File.WriteAllText(Marker("finish.request"), "1");
                G.Writing = () => { Check(returns.Closing, "unreserved close"); Output("end", true); };
                Check(session.WaitEmptyRoom(session.game, 43, seats, clock) && session.closedEmpty &&
                      returns.Closed && clock.IsRunning && !Exists("waiting.empty") &&
                      Read("latest") == Read("finished") && File.ReadAllText(Pair(Read("finished"))) == "end" &&
                      File.ReadAllText(Pair(live)) == "mid" && File.ReadAllText(Pair(old)) == "previous",
                      "final save overwrote a previous revision");
                Original();
                Console.WriteLine("Five-seat ballot, empty return, save and finish passed");
                return;
            }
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
            session.nativeReturns = new NativeReturns();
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
