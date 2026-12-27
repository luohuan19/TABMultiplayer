"""Check the native power extension and its integration with NativeGrid."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_power
from test_native_grid import HARNESS as GRID


class NativePowerTests(TestCase):
    def test_prepare_hook_order(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        with TemporaryDirectory() as directory:
            lab = Path(directory)
            session = lab / 'TABMP.MP' / 'Session.cs'
            session.parent.mkdir()
            shutil.copyfile(mod / 'TABMP.MP' / 'Session.cs', session)
            original = session.read_text(encoding='utf-8')
            prepare_power.apply(lab)
            patched = session.read_text(encoding='utf-8')
            for hooks in [
                ('Cheat.ApplyAtStart();', 'byte[] array = StateSync.Capture();', 'Colonies.Write(binaryWriter);',
                 'NativePower.Write(binaryWriter, seed);', 'GridSync.Capture()', 'if (capturePower) Environment.Exit(3);'),
                ('Colonies.Read(binaryReader);', 'NativePower.Read(binaryReader,', 'StateSync.Apply(data,',
                 'GridSync.CompareAndApply(', 'initialPower?.Restore();', 'if (verifyPower) Environment.Exit(3);',
                 'BeginLockstep(seed, nextId, delay, paused: false, replay: true);')
            ]:
                indices = [patched.index(hook) for hook in hooks]
                self.assertEqual(indices, sorted(indices))
            self.assertIn('if (Recording && !Coop && NativePower.Capturing)', patched)
            self.assertIn('NativePower.Key, NativePower.Version', patched)
            self.assertIn('!Coop && _restoring == null', patched)
            with self.assertRaises(ValueError):
                prepare_power.apply(lab)
            for anchor in ['Colonies.Write(binaryWriter);', 'Colonies.Read(binaryReader);',
                           'Log.Info("World grid vs the recording: " + text4);']:
                changed = original.replace(anchor, '')
                session.write_text(changed, encoding='utf-8')
                with self.assertRaises(ValueError):
                    prepare_power.apply(lab)
                self.assertEqual(session.read_text(encoding='utf-8'), changed)
        continuation = Path(__file__).with_name('Continuation.cs').read_text(encoding='utf-8')
        self.assertIn('if (Get(NativePower.Key) == NativePower.Version)', continuation)
        self.assertIn('NativePower.Write(w, SimContext.SessionSeed);', continuation)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_power_grid_roundtrip(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            for name in ('NativePower.cs', 'NativeGrid.cs'):
                shutil.copyfile(Path(__file__).with_name(name), root / name)
            (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<AllowUnsafeBlocks>true</AllowUnsafeBlocks><OutputType>Exe</OutputType>'
                '<NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


# Use the same field names and live array identities as the display codec.
HARNESS = GRID.split('class Tests {', 1)[0] + r'''
class Tests
{
    const ulong Seed = 0xFEDCBA9876543210;
    const string SeedText = "FEDCBA9876543210";
    const int Prefix = 5;
    static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception(reason);
    }
    static void Reject(Action callback)
    {
        try { callback(); }
        catch (InvalidDataException) { return; }
        throw new Exception("accepted invalid native power");
    }
    static byte[] Write()
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write((byte)0x65);
        w.Write(0x12345678);
        NativePower.Write(w, Seed);
        var data = ms.ToArray();
        Check(data[0] == 0x65 && BitConverter.ToInt32(data,1) == 0x12345678, "prefix overwritten");
        return data;
    }
    static NativePower Read(byte[] data, string version = "NPG1", string seed = SeedText)
    {
        using var ms = new MemoryStream(data, false) { Position = Prefix };
        using var r = new BinaryReader(ms);
        var value = NativePower.Read(r, version, seed);
        Check(ms.Position == ms.Length, "unconsumed suffix");
        return value;
    }
    static byte[] WithField(byte[] data, int offset, uint value)
    {
        byte[] modified = (byte[])data.Clone();
        BitConverter.GetBytes(value).CopyTo(modified, Prefix + offset);
        System.Security.Cryptography.SHA256.HashData(modified.AsSpan(Prefix, modified.Length-Prefix-32))
            .CopyTo(modified, modified.Length-32);
        return modified;
    }
    static void StartModes()
    {
        Environment.SetEnvironmentVariable("TABMP_ENGINE_PROBE", "headless-record");
        foreach (var phase in new string[] { "prepare", "new", "convert", null })
        {
            Environment.SetEnvironmentVariable("TABMP_CLOUD_IMPORT", phase);
            Check(NativePower.Capturing == (phase != "convert"), "wrong capture phase");
        }
        Environment.SetEnvironmentVariable("TABMP_ENGINE_PROBE", null);
        Check(!NativePower.Capturing, "LAN recording changed");
        Check(Read(new byte[Prefix], null) == null, "unsupported legacy start");
        Reject(() => Read(new byte[Prefix]));
        Reject(() => Read(new byte[Prefix], ""));
    }
    static void Integrity()
    {
        var source = new Map(15) { uint_0 = new uint[3,5], uint_1 = uint.MaxValue };
        for (int x=0; x<3; ++x) for (int y=0; y<5; ++y) source.uint_0[x,y]=(uint)(x*10+y);
        source.uint_0[2,4] = 1024*1024;
        var data = Write();
        Check(data.Length == Prefix + 64 + 60 && data.SequenceEqual(Write()), "unstable output");
        Check(BitConverter.ToUInt32(data,Prefix)==0x3147504e && BitConverter.ToInt32(data,Prefix+4)==3 &&
            BitConverter.ToInt32(data,Prefix+8)==5 && BitConverter.ToUInt32(data,Prefix+12)==uint.MaxValue &&
            BitConverter.ToUInt64(data,Prefix+16)==Seed && BitConverter.ToUInt64(data,Prefix+24)==42,
            "power header changed");
        Check(BitConverter.ToUInt32(data,Prefix + 32 + 4*7)==12, "cell axes swapped");
        var target = new Map(15) { uint_0 = new uint[3,5], uint_1 = 99, bool_0 = true };
        var pathfinder = target.uint_0;
        pathfinder[0,4] = 87;
        void Untouched()
        {
            Check(target.uint_1==99 && ReferenceEquals(target.uint_0, pathfinder) &&
                pathfinder[0,4]==87 && pathfinder.Cast<uint>().Sum(v=>(long)v)==87, "partial application");
        }
        for (int n=Prefix; n<data.Length; ++n) Reject(() => Read(data[..n]));
        for (int i=Prefix; i<data.Length; ++i)
        {
            var damaged = (byte[])data.Clone();
            damaged[i] ^= 1;
            Reject(() => Read(damaged));
        }
        Reject(() => Read(data.Append((byte)0).ToArray()));
        Reject(() => Read(data, null));
        Reject(() => Read(data, "NPG2"));
        Reject(() => Read(data, "NPG1", "0"));
        Reject(() => Read(data, "NPG1", "wrong seed"));
        Reject(() => Read(WithField(data, 0, 1)));
        Reject(() => Read(WithField(data, 4, uint.MaxValue)));
        Reject(() => Read(WithField(data, 8, 0)));
        Reject(() => Read(WithField(data, 32, 1024*1024+1)));
        Reject(() => Read(WithField(data, 24, 999)).Restore());
        Untouched();
        var staged = Read(data);
        Untouched();
        target.uint_0 = new uint[5,3];
        Reject(() => Read(data));
        Reject(() => staged.Restore());
        target.uint_0 = pathfinder;
        source.Select();
        Reject(() => staged.Restore());
        target.Select();
        Untouched();
        Array.Clear(data);
        staged.Restore();
        Check(ReferenceEquals(target.uint_0, pathfinder) && target.uint_1==uint.MaxValue &&
            pathfinder.Cast<uint>().SequenceEqual(source.uint_0.Cast<uint>()), "inexact coverage");
        Check(target.bool_0 && !target.bool_3 && target.Mask[0,13]==0xf0, "unrelated state changed");
        pathfinder[0,1] = uint.MaxValue;
        Reject(() => Write());
        target.uint_0 = new uint[0,5];
        Reject(() => Write());
        target.uint_0 = new uint[1024,1025];
        Reject(() => Write());
        target.uint_0 = new uint[1024,1024];
        Check(Write().Length == Prefix + 64 + 4*1024*1024, "max-size map");
    }
    static void Worlds()
    {
        const int size=4097;
        var recorded = new Map(size) { uint_1=2 };
        recorded.uint_0[0,0]=2;
        recorded.uint_0[0,512]=3;
        recorded.uint_0[0,size-1]=1;
        var data=Write();
        NativeGrid Load(Map map, int index)
        {
            map.Select();
            map.uint_0[0,index] = 17; // a different local terrain during scene load
            var bound=map.uint_0;
            Read(data).Restore();
            Check(bound[0,index]==0 && bound[0,512]==3 && map.uint_1==2 && ReferenceEquals(bound,map.uint_0),
                "mismatched grid before first tick");
            return new NativeGrid();
        }
        var a=new Map(size); var server=Load(a,11);
        var b=new Map(size); var rerun=Load(b,19);
        var c=new Map(size); var seat=Load(c,23);
        var d=new Map(size); NativeGrid rejoin=null;
        byte[] Publish(Map sender,NativeGrid grid,int tick,bool full=false)
        {
            sender.Select();
            using var ms=new MemoryStream();
            using var w=new BinaryWriter(ms);
            if(full) grid.WriteFull(w,tick); else grid.Write(w,tick);
            return ms.ToArray();
        }
        void Apply(Map receiver,NativeGrid grid,byte[] packet,int tick)
        {
            receiver.Select();
            using var r=new BinaryReader(new MemoryStream(packet));
            grid.Read(r,tick);
            Check(r.BaseStream.Position==packet.Length && grid.Digest==server.Digest &&
                  receiver.uint_1==a.uint_1 && receiver.uint_0[0,512]==a.uint_0[0,512], "incorrect live grid");
        }
        for(int tick=0;tick<360;tick++)
        {
            if (tick%37==12) { a.uint_0[0,512]++; b.uint_0[0,512]++; a.uint_1++; b.uint_1++; }
            var packet=Publish(a,server,tick);
            Check(packet.SequenceEqual(Publish(b,rerun,tick)) && server.Digest==rerun.Digest, "cross-run divergence");
            Apply(c,seat,packet,tick);
            if(tick==180)
            {
                rejoin=Load(d,5);
                Apply(d,rejoin,Publish(a,server,tick,true),tick);
            }
            else if(rejoin!=null) Apply(d,rejoin,packet,tick);
        }
    }
    static void Main() { StartModes(); Integrity(); Worlds(); }
}
'''
