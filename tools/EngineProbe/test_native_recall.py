"""Exercise the two-process recall handoff without a Windows profile."""

from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless
import shutil
import subprocess
import xml.etree.ElementTree as ET

HERE = Path(__file__).resolve().parent


class NativeRecallTests(TestCase):
    def test_desktop_entry_points(self):
        launch = (HERE / 'JoinRoom.cs').read_text()
        host = (HERE / 'CloudHost.cs').read_text()
        project = ET.parse(HERE / 'JoinRoom.csproj')
        self.assertIsNotNone(project.find('.//Compile[@Include="NativeRecall.cs"]'))
        self.assertIsNotNone(project.find('.//Reference[@Include="System.Security"]'))
        self.assertIn('options.ContainsKey("--rejoin-last")', launch)
        self.assertIn('Text = "重返上局"', launch)
        self.assertIn('rejoin.Visible = CanRecover(hostRoom);', launch)
        self.assertIn('CanRecover(request.HostRoom, returning ? null : root)', launch)
        self.assertIn('房间仍在等待入场或对局仍在运行', launch)
        self.assertNotIn('如果本局已开局且仍在运行', launch)
        self.assertIn('NativeRecall.AvailableFor(module, hostId, attempt)', launch)
        self.assertIn('Activated += delegate { if (fields.Enabled) RefreshReturn(); };', launch)
        self.assertIn('join.Text = returning || recallOnly ? "重返房间" : "加入房间";', host)
        self.assertIn('bool OpenLobby => phase == Phase.Lobby && !recallOnly;', host)
        self.assertIn('await guest.EnterHost(', host)
        self.assertIn('HostRoom = id', launch)
        self.assertIn('TABMP_CLOUD_REJOIN', launch)
        self.assertIn('TABMP_CLOUD_ROOM_ID', launch)
        self.assertIn('cloud-host-v4411j.sh', host)
        self.assertNotIn('cloud-host-v395.sh', host)
        self.assertIn('if (request.Rejoin) return Return(', launch)
        self.assertIn('if (previous != null) throw new InvalidDataException', launch)
        self.assertIn('info.EnvironmentVariables["TABMP_NATIVE_ROOM"] = NativeRecall.Enabled ? "1" : "0"', launch)
        self.assertIn('NativeRecall.Acquire(directory)', (HERE / 'SeatConnection.cs').read_text())
        method = launch[launch.index('static int Return('):launch.index('static int Run(')]
        self.assertIn('RoomProbe.Check(', method)
        self.assertIn('PublicRoom.Parse(previous.Gateway)', method)
        self.assertNotIn('RoomPassword.Bind', method)
        self.assertNotIn('SeatDownload.', method)
        self.assertNotIn('RoomInvite', method)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_credential_handoff(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            for name in ('RoomProbe.cs', 'NativeRecall.cs'):
                shutil.copyfile(HERE / name, root / name)
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using TABMP.MP;

namespace TABMP.MP
{
    static class Environment
    {
        public enum SpecialFolder { LocalApplicationData }
        public static string GetFolderPath(SpecialFolder _) => Directory.GetCurrentDirectory();
        public static string GetEnvironmentVariable(string k) => k == "TABMP_RECALL_STAGE" ? "1" : null;
    }

    // A test-only profile store exchanging opaque handles for byte arrays.
    // The real desktop build references Windows DPAPI from System.Security.
    enum DataProtectionScope { CurrentUser }
    static class ProtectedData
    {
        static readonly Dictionary<Guid, byte[]> records = new();
        public static bool Available = true;
        public static byte[] Protect(byte[] plain, byte[] context, DataProtectionScope scope)
        {
            if (!Available) throw new PlatformNotSupportedException();
            Guid key = Guid.NewGuid();
            records.Add(key, (byte[])plain.Clone());
            return key.ToByteArray();
        }
        public static byte[] Unprotect(byte[] token, byte[] context, DataProtectionScope scope) =>
            (byte[])records[new Guid(token)].Clone();
    }
}

class Program
{
    static void Check(bool ok) { if (!ok) throw new Exception("Recall assertion failed"); }
    static void Reject(Action f)
    {
        try { f(); } catch (InvalidDataException) { return; }
        throw new Exception("Accepted invalid recall data");
    }
    static string NewStart() => Directory.CreateDirectory(
        Path.Combine("TABMP", "probe", Guid.NewGuid().ToString("N"), "start")).FullName;
    static void Main()
    {
        Exercise(false);
        Exercise(true);
    }
    static void Exercise(bool distributed)
    {
        string start = NewStart();
        string host = Guid.NewGuid().ToString("N");
        Guid module = typeof(NativeRecall).Module.ModuleVersionId;
        Guid ticket = Guid.NewGuid(), key = Guid.NewGuid();
        byte[] Seat(Guid id) => Encoding.ASCII.GetBytes($"TABMP-SEAT-1\n1\n3\n0\n1111\n{id:D}\n");
        string description = "TABMP-PUBLIC-1\n8.8.8.8\n25565\n"
            + new string('A',64) + "\n" + Convert.ToBase64String(new byte[32]) + "\n";
        if (distributed) description = description.Replace("PUBLIC-1", "PUBLIC-2")
            + "1.1.1.1\n100.64.0.1\n25565\n" + new string('B', 64) + "\n"
            + Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray()) + "\n";
        byte[] gateway = Encoding.ASCII.GetBytes(description);
        Check((gateway.Length > 255) == distributed);
        string[] names = { "header.txt", "session.zxsav", "session.zxcheck", "start.bin", "grid.bin" };
        foreach (string name in names) File.WriteAllText(Path.Combine(start, name), name);
        bool Stage(string path, NativeRecall previous = null) =>
            NativeRecall.StageGame(path, module, previous?.Ticket ?? Seat(ticket), gateway,
                    IPAddress.Parse("8.8.8.8"), 25565, null, host, previous);
        Check(!NativeRecall.Available);
        ProtectedData.Available = false;
        Check(!Stage(start) && !File.Exists(Path.Combine(start, "entry.bin")));
        ProtectedData.Available = true;
        Check(Stage(start));
        Check(NativeRecall.Acquire(start).Ticket.SequenceEqual(Seat(ticket)) && !NativeRecall.IsReturn);
        Check(!File.Exists(Path.Combine(start, "entry.bin")) && !NativeRecall.Available);
        Check(NativeRecall.Remember(start, key) && NativeRecall.Available);
        string run = Directory.GetParent(start).FullName;
        Check(NativeRecall.AvailableFor(module, null));
        Check(NativeRecall.AvailableFor(module, host, run));
        Check(!NativeRecall.AvailableFor(module, host, NewStart()));
        Check(!NativeRecall.AvailableFor(Guid.NewGuid(), host));
        Check(!NativeRecall.AvailableFor(module, Guid.NewGuid().ToString("N")));
        string marker = Path.Combine(start, "verified.txt");
        File.WriteAllText(marker, "450");
        Check(!NativeRecall.AvailableFor(module, host));
        Reject(() => NativeRecall.LastGame(module, host));
        File.Delete(marker);
        string departure = Path.Combine(start, "left.txt");
        File.WriteAllText(departure, "kept");
        Check(NativeRecall.AvailableFor(module, host));
        File.WriteAllText(departure, "released");
        Check(!NativeRecall.AvailableFor(module, host));
        Reject(() => NativeRecall.LastGame(module, host));
        File.Delete(departure);
        string needed = Path.Combine(start, names[2]);
        File.Delete(needed);
        Check(NativeRecall.Available && !NativeRecall.AvailableFor(module, host));
        File.WriteAllText(needed, names[2]);
        Check(NativeRecall.AvailableFor(module, host, run));
        Reject(() => NativeRecall.LastGame(Guid.NewGuid(), host));
        Reject(() => NativeRecall.LastGame(module, Guid.NewGuid().ToString("N")));
        var first = NativeRecall.LastGame(module, host);
        Check(first.Ticket.SequenceEqual(Seat(key)) && first.Gateway.SequenceEqual(gateway));
        string wrong = Path.Combine(start, names[0]);
        File.AppendAllText(wrong, "bad");
        Reject(() => first.Restore(NewStart()));
        File.WriteAllText(wrong, names[0]);
        string next = NewStart();
        first.Restore(next);
        foreach (string name in names) Check(File.ReadAllText(Path.Combine(next, name)) == name);
        Check(Stage(next, first));
        Check(NativeRecall.Acquire(next).Ticket.SequenceEqual(Seat(key)) && NativeRecall.IsReturn);
        Check(!NativeRecall.Complete(next));
        Check(NativeRecall.Confirm(next));
        Check(!NativeRecall.AvailableFor(module, host, run));
        Check(NativeRecall.AvailableFor(module, host, Directory.GetParent(next).FullName));
        Check(!NativeRecall.Complete(start));
        File.Delete(wrong);
        NativeRecall.LastGame(module, host).Restore(NewStart());
        Check(NativeRecall.Complete(next) && !NativeRecall.Available);
        Reject(() => NativeRecall.LastGame(module));
    }
}
'''
