"""Music state must survive loading, frame boundaries and returning seats."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


@skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
class NativeScoreTests(TestCase):
    @classmethod
    def setUpClass(cls):
        temp = TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.root = Path(temp.name)
        shutil.copyfile(Path(__file__).with_name('NativeScore.cs'), cls.root / 'NativeScore.cs')
        (cls.root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
        (cls.root / 'Tests.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        subprocess.run(['dotnet', 'build', '-c', 'Release', '-v', 'q'], cwd=cls.root, check=True, timeout=90)

    def run_check(self, name):
        subprocess.run(['dotnet', 'bin/Release/net8.0/Tests.dll', name], cwd=self.root, check=True, timeout=30)

    def test_startup_countdown_battle_ending_and_repeated_requests(self):
        self.run_check('sequence')

    def test_checkpoint_only_contains_published_persistent_state(self):
        self.run_check('checkpoint')

    def test_byte_codes_and_truncation(self):
        self.run_check('format')


HARNESS = r'''
using System;
using System.IO;
using TABMP.MP;
using static TABMP.MP.MusicCue;

class Check
{
    static void Require(bool value)
    {
        if (!value) throw new Exception("Unexpected music state");
    }

    static byte Publish(NativeScore source, bool checkpoint = false)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        if (checkpoint) source.WriteCheckpoint(writer);
        else source.Write(writer);
        Require(stream.Length == 1);
        return stream.ToArray()[0];
    }

    static void Receive(NativeScore seat, byte value, bool returning)
    {
        using var reader = new BinaryReader(new MemoryStream(new byte[] { value, 217 }));
        seat.Read(reader, returning);
        Require(reader.ReadByte() == 217 && (byte)seat.Cue == value);
    }

    static void Main(string[] args)
    {
        var seat = new NativeScore();
        if (args[0] == "sequence")
        {
            NativeScore.Observe(Countdown2);
            var host = new NativeScore();
            void Frame(MusicCue expected)
            {
                Receive(seat, Publish(host), false);
                Require(seat.Cue == expected);
            }
            Frame(Countdown2);
            NativeScore.Observe(Countdown2);
            Frame(Countdown2);
            NativeScore.Observe(End2);
            Frame(Countdown2);
            NativeScore.Observe(End3);
            Frame(Countdown2);
            NativeScore.Observe(Ambient);
            Frame(Ambient);
            NativeScore.Observe(Battle2);
            Frame(Battle2);
            NativeScore.Observe(End1);
            NativeScore.Observe(End2);
            Frame(End1);
            NativeScore.Observe(EndFinal);
            Frame(End1);
            NativeScore.Observe(CountdownFinal);
            Frame(CountdownFinal);
            NativeScore.Observe(BattleFinal);
            Frame(BattleFinal);
            NativeScore.Reset();
            Frame(Ambient);
        }
        else if (args[0] == "checkpoint")
        {
            var host = new NativeScore();
            try { Publish(host, true); throw new Exception("Checkpoint before first frame"); }
            catch (InvalidOperationException) {}
            NativeScore.Observe(Battle3);
            Require(Publish(host) == (byte)Battle3);
            NativeScore.Observe(End3);
            // A failed write must not advance the checkpoint cursor.
            var closed = new BinaryWriter(new MemoryStream());
            closed.Dispose();
            try { host.Write(closed); throw new Exception("Closed writer accepted"); }
            catch (ObjectDisposedException) {}
            Receive(seat, Publish(host, true), true);
            Require(seat.Cue == Battle3);
            Require(Publish(host) == (byte)End3);
            for (int i = 0; i < 5; i++)
                Require(Publish(host, true) == (byte)Ambient);
            Require(Publish(host) == (byte)End3);
            NativeScore.Observe(Countdown1);
            Require(Publish(host, true) == (byte)Ambient);
            Require(Publish(host) == (byte)Countdown1);
            NativeScore.Reset();
            Require(Publish(host, true) == (byte)Countdown1);
            Require(Publish(host) == (byte)Ambient);
        }
        else if (args[0] == "format")
        {
            MusicCue[] known = { Ambient, Countdown1, Countdown2, Countdown3, CountdownFinal,
                Battle1, Battle2, Battle3, BattleFinal, End1, End2, End3, EndFinal };
            for (int i = 0; i < known.Length; i++) Require((byte)known[i] == i);
            foreach (bool returning in new[] { false, true })
            {
                for (int i = 0; i <= byte.MaxValue; i++)
                {
                    if (i < (returning ? 9 : known.Length)) Receive(seat, (byte)i, returning);
                    else
                    {
                        var last = seat.Cue;
                        try { Receive(seat, (byte)i, returning); throw new Exception("Invalid code accepted"); }
                        catch (InvalidDataException) {}
                        Require(seat.Cue == last);
                    }
                }
                using var empty = new BinaryReader(new MemoryStream());
                var before = seat.Cue;
                try { seat.Read(empty, returning); throw new Exception("Empty frame accepted"); }
                catch (EndOfStreamException) {}
                Require(seat.Cue == before);
            }
        }
        else throw new ArgumentException();
    }
}
'''
