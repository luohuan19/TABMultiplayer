"""Exercise the opt-in diagnostic recorder without game files."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class SnapshotTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_bounded_capture_and_managed_room_guard(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name('ProbeSnapshots.cs'), root / 'ProbeSnapshots.cs')
            (root / 'Test.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
            subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=root, check=True, timeout=90)
            for name, ticks in [('pair', [155, 156]), ('zero', [0]), ('all', [0, 1, 2])]:
                self.assertEqual({p.name: p.read_bytes() for p in (root / name).iterdir()},
                                 {f'probe-tick-{i}.bin': bytes([i]) for i in ticks})


HARNESS = r'''
using System;
using System.IO;
using TABMP.MP;

namespace TABMP.Sim
{
    static class Checksum
    {
        public static byte[] Get(long tick) => new byte[]{checked((byte)tick)};
        public static byte[] Serialize(byte[] row) => row;
    }
}

static class Test
{
    static ProbeSnapshots Open(string value, long ticks = 450)
    {
        Environment.SetEnvironmentVariable("TABMP_PROBE_SNAPSHOT_TICK", value);
        return ProbeSnapshots.Open(ticks);
    }

    static void Main()
    {
        Environment.SetEnvironmentVariable("TABMP_CLOUD_STORAGE", "managed");
        if (Open("all") != null || Open("156") != null) throw new Exception("managed");
        Environment.SetEnvironmentVariable("TABMP_CLOUD_STORAGE", null);
        if (Open(null) != null || Open("all", 0) != null) throw new Exception("default");
        foreach (var option in new []{"all", "601", "-1", " 1", "1.5", "../file"})
        {
            try { Open(option, 601); throw new Exception("accepted " + option); }
            catch (InvalidDataException) {}
        }
        foreach (var name in new []{"zero", "pair", "all"}) Directory.CreateDirectory(name);
        Open("0").Capture("zero", 0);
        var pair = Open("156");
        pair.Capture("pair", 155);
        if (Directory.GetFiles("pair").Length != 0) throw new Exception("early I/O");
        pair.Capture("pair", 156);
        pair.Capture("pair", 157);
        var all = Open("all", 600);
        for (int i = 0; i < 3; i++) all.Capture("all", i);
        try { all.Capture("all", 2); throw new Exception("overwrote snapshot"); }
        catch (IOException) {}
    }
}
'''
