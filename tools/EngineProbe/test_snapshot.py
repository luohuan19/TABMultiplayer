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

    def test_only_capture_field_encoding_changes(self):
        prepare_snapshot.apply(self.lab)
        after = self.sync.read_text()
        hook = 'array = CloudSnapshot.Field(fieldInfo.GetValue(obj));'
        self.assertEqual(after.count(hook), 1)
        self.assertIn(hook, section(after, 'private static void WriteDeep(', 'private static List<(int, byte[])> ReadDeepBlobs'))
        after = after.replace(hook, 'array = DeepState.Bytes(fieldInfo.GetValue(obj));')
        start, end = 'using (MemoryStream valueStream', 'bw.Flush();'
        self.assertEqual(self.before.split(start)[0], after.split('long lengthAt =')[0])
        self.assertEqual(self.before.split(end, 1)[1], after.split(end, 1)[1])
        self.assertNotIn('valueStream', after)
        self.assertIn('memoryStream2.Position = valueEnd;', after)
        self.assertIn('bw.Write(memoryStream2.GetBuffer(), 0, checked((int)memoryStream2.Length));', after)
        self.assertEqual(self.metadata.split('FieldInfo[] BehaviourFields(Type t)')[1],
                         self.deep.read_text().split('FieldInfo[] SelectBehaviourFields(Type t)')[1])

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_atlas_rejection_uses_actual_leaf_marker(self):
        # Exercise the real writer's arrays, dictionaries, lists and sets.
        # Only the two atlas leaf encodings are stand-ins for the engine.
        containers = section(self.metadata, 'else if (v is Array', 'else if (v is DXBehaviourData')
        project = self.lab / 'atlas'
        project.mkdir()
        (project / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (project / 'Test.cs').write_text(ATLAS.replace('// CONTAINERS', containers))
        shutil.copyfile(Path(__file__).with_name('CloudSnapshot.cs'), project / 'CloudSnapshot.cs')
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=project, check=True, timeout=90)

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


ATLAS = r'''
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Collections;
using System.Collections.Generic;
using DXVision;
using TABMP.Sim;
using Atlas = System.Collections.Generic.Dictionary<int, System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<DXVision.DXAtlasImageInfo>>>;
using Angles = System.Collections.Generic.Dictionary<int, System.Collections.Generic.List<DXVision.DXAtlasImageInfo>>;

namespace DXVision
{
    public sealed class DXAtlasImageInfo
    {
        public int Id;
    }
}
namespace TABMP.Sim
{
    static class DeepState
    {
        [ThreadStatic] internal static int visited;
        static bool IsSet(Type t) => t.IsGenericType && t.GetGenericTypeDefinition()==typeof(HashSet<>);
        static void WriteType(BinaryWriter w, Type t) => w.Write(t.FullName);
        internal static byte[] Bytes(object v, int depth=0)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            Write(writer,v,depth);
            return buffer.ToArray();
        }
        static void Write(BinaryWriter w, object v, int depth)
        {
            Type type = v?.GetType();
            if (v == null) w.Write((byte)0);
            else if (v is int n) { w.Write((byte)1); w.Write(n); }
            else if (v is DXAtlasImageInfo atlas)
            {
                visited++;
                if (depth == 3 && atlas.Id < 0) w.Write((byte)9);
                else { w.Write((byte)1); w.Write(atlas.Id); }
            }
            // CONTAINERS
            else throw new Exception(type.FullName);
        }
    }
}
class Test
{
    class Derived<T> : List<T> {}
    static void Same(object value, int visits = -1)
    {
        var before = DeepState.Bytes(value);
        DeepState.visited = 0;
        var after = CloudSnapshot.Field(value);
        if (!before.SequenceEqual(after)) throw new Exception("Snapshot bytes changed");
        if (visits >= 0 && visits != DeepState.visited) throw new Exception("Unexpected atlas traversal");
    }
    static void Main()
    {
        Same(null); Same(42);
        Same(new Atlas());
        Same(new Atlas { [0]=null, [1]=new Angles { [0]=new(), [1]=null, [2]=new(){null,null} } });
        var frame = new DXAtlasImageInfo { Id = -1 };
        var list = Enumerable.Repeat(frame,1732).ToList();
        var map = new Atlas { [1] = null, [2] = new Angles { [0]=null, [1]=new(), [2]=list } };
        Same(map, 1);
        frame.Id = 123;
        Same(map);
        frame.Id = -1;
        Same(map, 1); // Recheck after mutation. Never reuse an earlier field's classification.
        Same(new Atlas { [0]=new Angles { [0]=new Derived<DXAtlasImageInfo> { frame, frame } } }, 2);
        Same(new Angles { [2]=list }); // A different nesting depth has different leaf rules.
        Parallel.For(0,128,i => Same(new Atlas { [3]=new Angles { [1]=new(){
            null, new DXAtlasImageInfo { Id = i % 3 - 1 }, frame } } }));
    }
}
'''
