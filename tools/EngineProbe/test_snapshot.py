"""Opening capture must keep the ordinary writer's exact field bytes."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_snapshot


def section(source, start, end):
    return source[source.index(start):source.index(end, source.index(start))]


class SnapshotHooks(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.lab = Path(temp.name)
        root = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP.Sim'
        sim = self.lab / 'TABMP.Sim'
        sim.mkdir()
        self.sync = sim / 'StateSync.cs'
        self.deep = sim / 'DeepState.cs'
        for path in (self.sync, self.deep):
            shutil.copyfile(root / path.name, path)
        self.before = self.sync.read_text()
        self.metadata = self.deep.read_text()

    def test_only_plain_field_encoding_changes(self):
        prepare_snapshot.apply(self.lab)
        after = self.sync.read_text()
        start, end = 'using (MemoryStream valueStream', 'bw.Flush();'
        self.assertEqual(self.before.split(start)[0], after.split('long lengthAt =')[0])
        self.assertEqual(self.before.split(end, 1)[1], after.split(end, 1)[1])
        self.assertNotIn('valueStream', after)
        self.assertIn('memoryStream2.Position = valueEnd;', after)
        self.assertIn('bw.Write(memoryStream2.GetBuffer(), 0, checked((int)memoryStream2.Length));', after)
        self.assertEqual(self.metadata.split('FieldInfo[] BehaviourFields(Type t)')[1],
                         self.deep.read_text().split('FieldInfo[] SelectBehaviourFields(Type t)')[1])

    def test_unrecognized_layout_leaves_sources_untouched(self):
        self.deep.write_text(self.metadata.replace('BehaviourFields(Type t)', 'Changed(Type t)'))
        with self.assertRaises(ValueError):
            prepare_snapshot.apply(self.lab)
        self.assertEqual(self.sync.read_text(), self.before)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_field_bytes_and_concurrent_layout(self):
        prepare_snapshot.apply(self.lab)
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        body = HARNESS.replace('// TYPES', section(self.before, 'private static readonly System.Collections.',
                                                  'private static readonly Type _native'))
        body = body.replace('// FIELDS', section(self.before, 'internal static FieldInfo[] StructFields',
                                                 '/// <summary>Plain data'))
        body = body.replace('// WRITE', section(self.before, 'private static bool Supported(',
                                                'private static object Read('))
        body = body.replace('// FILTER', section(self.before, 'private static bool Skip(',
                                                 '/// <summary>Every field'))
        body = body.replace('// BEHAVIOUR', section(self.deep.read_text(), 'private static FieldInfo[] FieldsOf(',
                                                   '/// <summary>DXEntityRef'))
        for marker, source in (('// BEFORE', self.before), ('// AFTER', self.sync.read_text())):
            body = body.replace(marker, section(source, 'using MemoryStream memoryStream2', 'bw.Flush();'))
        (project / 'Test.cs').write_text(body)
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=project, check=True, timeout=90)


HARNESS = r'''
using System;
using System.IO;
using System.Reflection;
using System.Linq;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading.Tasks;
class Test {
    class DXBehaviourData { public int OpenNodes = 1, Keep = 2; }
    class Behaviour : DXBehaviourData { public int FixedNodes = 3; }
    struct Nested { public char Symbol; public int? Number; }
    class Record {
        public int _ID = 100;
        public Nested Pair = new Nested { Symbol = '汉', Number = -10 };
        public double Real = double.NaN;
        public float Signed = -0.0f;
        public long? Empty = null;
        public DayOfWeek Day = DayOfWeek.Tuesday;
        public string Deep = "ignored";
    }
    static readonly ConcurrentDictionary<Type, FieldInfo[]> _fields = new();
    // TYPES
    // FIELDS
    // WRITE
    // FILTER
    // BEHAVIOUR
    static byte[] Encode(List<(object, FieldInfo, string)> list2, bool original) {
        using var output = new MemoryStream();
        using var bw = new BinaryWriter(output);
        if (original) {
            // BEFORE
        } else {
            // AFTER
        }
        bw.Flush();
        return output.ToArray();
    }
    static void Main() {
        Parallel.For(0, 32, i => {
            var f = BehaviourFields(typeof(Behaviour));
            if (!ReferenceEquals(f, BehaviourFields(typeof(Behaviour))) ||
                !f.Select(x => x.Name).SequenceEqual(new[] {"FixedNodes", "Keep"}))
                throw new Exception("Behaviour field order changed");
            var fields = new List<(object, FieldInfo, string)>();
            for (int n = 0; n < i; n++)
                foreach (var field in typeof(Record).GetFields())
                    fields.Add((new Record(), field, field.Name));
            if (!Encode(fields, true).SequenceEqual(Encode(fields, false)))
                throw new Exception($"Snapshot byte mismatch for {fields.Count} fields");
        });
    }
}
'''
