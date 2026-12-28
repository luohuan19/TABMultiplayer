"""Exercise the authority election loop and real ballot with a deterministic seat clock."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


def harness():
    source = (HERE / 'RoomMayors.cs').read_text(encoding='utf-8')
    loop = source[source.index('    NetCommand CollectMayor('):source.index('    internal void RoomBetweenTicks(')]
    return HARNESS.replace('// COLLECT', loop)


class MayorElectionTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_verified_voter_recovery_and_return(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(HERE / 'MayorBallot.cs', root / 'MayorBallot.cs')
            (root / 'Program.cs').write_text(harness(), encoding='utf-8')
            (root / 'Test.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'NuGet.Config').write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=root, check=True, timeout=60)


HARNESS = r'''
using System;
using System.IO;
using System.Linq;
using TABMP.Net;
using Peer = TABMP.MP.AuthorityWire.Peer;

namespace TABMP.Net {
    class NetCommand { public int Player; public ushort Kind; public uint Seq; public byte[] Data; }
}
namespace TABMP.MP {
    enum CmdKind { ChooseMayor = 3 }
    static class AuthorityWire {
        public const int MaxPlayers = 6;
        public static bool ValidMayor(byte[] data, out int round) {
            round = 1;
            return data.Length == 1 && data[0] <= 1;
        }
        public class Peer {
            public string Failure;
            public long VerifiedTick = 41;
            public bool Reconnecting;
            public int Pulses, Active, Voted;
            public NetCommand Vote;
            public NetCommand TakeVote() { var vote = Vote; Vote = null; return vote; }
            public void RejectMayorVote() => throw new Exception("Unexpected rejection");
            public void VoteHeartbeat(int round, int voted, int active) {
                Pulses++;
                Active = active;
                Voted = voted;
            }
        }
    }
    static class Mayors {
        public static byte[] RoomChoice(int i) => new[] { (byte)i };
        public static MayorBallot OpenBallot() => new MayorBallot(RoomChoice(0), RoomChoice(1));
    }
    static class ReplayClock { public static bool Native => true; }
    static class NativeEvents {
        public static (int, int) Counts;
        public static void ElectionResult(int first, int second) => Counts = (first, second);
    }
    static class Log {
        public static void Info(string line) {}
        public static void Warn(string line) => throw new Exception(line);
    }
    class Session {
        class Stopwatch {
            public static Stopwatch StartNew() => new Stopwatch();
            public long ElapsedMilliseconds => Thread.Step * 2100L;
        }
        static class Thread {
            public static int Step;
            public static Action<int> Advance;
            public static void Sleep(int ms) => Advance(++Step);
        }
        class Social { public void Pump() {} }
        class Returns { public bool Pending; }
        readonly Returns nativeReturns = new();
        readonly Social nativeSocial = new();
        const string CloudDirectory = "managed";
        const long EmptyGraceMs = 600000;
        readonly Peer[] peers;
        int empty, cleared;
        Session(int count) {
            Thread.Step = 0;
            Thread.Advance = _ => throw new Exception("Unexpected wait");
            peers = Enumerable.Range(0, count).Select(_ => new Peer()).ToArray();
        }
        void RejectVoteSave() {}
        void ReadSeatPause(Peer[] seats, bool discard) {}
        void EmptyBallot(ref string interval) { interval = "empty"; empty++; }
        void ClearEmptyBallot() => cleared++;
        void ApplyReturns(bool paused, byte[] offer, int voted) {
            Check(!paused && voted == 1 && offer[0] == 0);
            nativeReturns.Pending = false;
            peers[0] = new Peer { VerifiedTick = -1 };
        }
        // COLLECT
        static void Check(bool ok) { if (!ok) throw new Exception("Election state at step " + Thread.Step); }
        void Vote(int i, int choice) => peers[i].Vote = new NetCommand {
            Player = i + 1, Kind = (ushort)CmdKind.ChooseMayor, Data = Mayors.RoomChoice(choice)
        };
        void AllVoted() {
            for (int i = 0; i < 6; i++) Vote(i, i < 4 ? 0 : 1);
            Check(CollectMayor(peers, 42).Data[0] == 0 && NativeEvents.Counts == (4, 2));
        }
        void Grace(bool teammate) {
            Vote(0, 1);
            Thread.Advance = step => {
                if (step == 1) {
                    foreach (var p in peers.Skip(teammate ? 2 : 1)) p.Failure = "gone";
                    peers[0].Reconnecting = true;
                    if (teammate) Vote(1, 1);
                } else {
                    Check(!teammate && step == 2 && peers[0].Pulses == 2 && peers[0].Voted == 1);
                    peers[0].Reconnecting = false;
                }
            };
            // A verified teammate can finish a fully voted round during
            // socket recovery. Both votes must still count exactly once.
            Check(CollectMayor(peers, 42).Player == 1 && Thread.Step == (teammate ? 1 : 2) &&
                  NativeEvents.Counts == (0, teammate ? 2 : 1));
        }
        void Return(bool expires) {
            Vote(0, 1);
            Thread.Advance = step => {
                switch (step) {
                    case 1:
                        Check(peers[0].Active == 31 && peers[0].Voted == 1);
                        foreach (var p in peers) p.Failure = "gone";
                        break;
                    case 2:
                        Check(empty == 1);
                        nativeReturns.Pending = true;
                        break;
                    case 3: case 4:
                        Check(cleared == 1 && peers[0].VerifiedTick < 0 && peers[0].Pulses == step - 2 &&
                              peers[0].Active == 1 && peers[0].Voted == 1);
                        if (step == 3) break;
                        if (!expires) peers[0].VerifiedTick = 41;
                        else {
                            peers[0].Failure = "checkpoint timeout";
                            peers[4] = new Peer();
                            Vote(4, 0);
                        }
                        break;
                    default: throw new Exception("Stuck election");
                }
            };
            var result = CollectMayor(peers, 42);
            Check(Thread.Step == 4 && result.Player == (expires ? 5 : 1) &&
                  NativeEvents.Counts == (expires ? (1, 0) : (0, 1)));
        }
        public static void Main() {
            new Session(6).AllVoted();
            new Session(5).Grace(false);
            new Session(5).Grace(true);
            new Session(5).Return(false);
            new Session(5).Return(true);
        }
    }
}
'''
