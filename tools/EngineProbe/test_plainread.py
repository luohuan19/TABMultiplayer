"""Exercise the emitted field reader in the real short-classifier test fixture."""

import os
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_checksum
import prepare_plainread
import test_checksumperf


class PlainRead(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.lab = Path(temp.name)
        self.base = test_checksumperf.program(self.lab)
        self.driver = self.lab / 'TABMP.Sim/Driver.cs'
        self.engine = self.lab / 'TABMP.Game/Engine.cs'

    def test_only_short_worker_uses_read_delegate(self):
        ordinary = prepare_checksum._job(self.driver.read_text(), '_classify')
        original = self.engine.read_text().split('internal static unsafe bool SamePlainHeight')[1]
        prepare_plainread.apply(self.lab)
        self.assertEqual(ordinary, prepare_checksum._job(self.driver.read_text(), '_classify'))
        self.assertEqual(original, self.engine.read_text().split('internal static unsafe bool SamePlainHeight')[1])
        self.assertIn('var plainRead = readPlain ? Engine.PlainRead : null;', self.driver.read_text())

    def test_reject_drift_before_writing(self):
        self.driver.write_text(self.driver.read_text().replace('Engine.SamePlainHeight', 'Engine.Moved'))
        original = self.driver.read_bytes(), self.engine.read_bytes()
        with self.assertRaises(ValueError):
            prepare_plainread.apply(self.lab)
        self.assertEqual(original, (self.driver.read_bytes(), self.engine.read_bytes()))

    def program(self):
        def reader():
            return test_checksumperf.part(self.engine.read_text(), 'public static bool TryPlainUpdate',
                                          "/// <summary>One entity's update")

        def classify():
            return prepare_checksum._job(self.driver.read_text(), '_shortClassify')

        old_reader, old_job = reader(), classify()
        prepare_plainread.apply(self.lab)
        setup = test_checksumperf.part(self.engine.read_text(), 'public static void FastTick',
                                       'if (_handlers.Count') + '}'
        program = self.base.replace(old_job, classify()).replace(old_reader, reader() + setup)
        return ('using System.Reflection;\nusing System.Reflection.Emit;\n' + program
                .replace('static class Engine {', 'static class Log { public static void Info(string s) {} }\n'
                         'static class Engine {')
                .replace('public float LastH { get; set; }', GETTER)
                .replace('static void Main() {', CHECKS + '\n    static void Main() { CheckReader();'))

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_bit_patterns_event_order_virtual_fallback_and_checksum(self):
        program = self.program()
        test = self.lab / 'test'
        test.mkdir()
        (test / 'Tests.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<AllowUnsafeBlocks>true</AllowUnsafeBlocks><OutputType>Exe</OutputType>'
            '<NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        for flag, virtual in [('1', False), ('0', False), ('1', True)]:
            text = program.replace('public float LastH', 'public virtual float LastH') if virtual else program
            (test / 'Program.cs').write_text(text)
            env = dict(os.environ, TABMP_PROBE_SHORT_CHECK='1', TABMP_PROBE_PLAIN_READ=flag)
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=test, env=env,
                           check=True, timeout=90)


GETTER = '''
    public Action OnRead;
    private float _recorded;
    public float LastH {
        get { OnRead?.Invoke(); return _recorded; }
        set { _recorded = value; }
    }
'''


CHECKS = r'''
    static void CheckReader() {
        Engine.FastTick(0, 0);
        Check(Engine.PlainRead == null);
        ReplayClock.Optimize = true;
        Engine.FastTick(1, 0);
        bool enabled = Environment.GetEnvironmentVariable("TABMP_PROBE_PLAIN_READ") == "1" &&
            !typeof(DXEntity).GetProperty("LastH").GetMethod.IsVirtual;
        Check((Engine.PlainRead != null) == enabled);
        var read = Engine.PlainRead ?? Engine.SamePlainHeight;
        var item = new DXEntity();
        uint[] bits = { 0u, 0x80000000, 0x7fc00001, 0x7fc00002, 0xffc00001, 0x7f800000, 0xff800000, 1 };
        foreach (uint a in bits)
        foreach (uint b in bits) {
            item._H = BitConverter.UInt32BitsToSingle(a);
            item.LastH = BitConverter.UInt32BitsToSingle(b);
            Check(read(item) == (a == b));
        }
        int reads = 0;
        item.OnRead = () => { reads++; item._H = 5; };
        item._H = item.LastH = 9;
        item.EventOnUpdate = () => throw new Exception("invoked an event while classifying");
        Check(!read(item) && reads == 0);
        item.EventOnUpdate = null;
        Check(read(item) && reads == 1 && item._H == 5);
        item.OnRead = () => { reads++; throw new InvalidOperationException("read"); };
        try { read(item); throw new Exception("getter exception swallowed"); }
        catch (InvalidOperationException e) when (e.Message == "read") {}
        Check(reads == 2);
        ReplayClock.Optimize = false;
    }
'''
