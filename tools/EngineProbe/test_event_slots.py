"""Compare the five event call sites to the original GOG update chain."""

import shutil
import subprocess
from unittest import TestCase, skipUnless

import prepare_event_slots
import prepare_sharedloop
import test_sharedloop


class EventSlotTests(TestCase):
    def setUp(self):
        self.fixture = test_sharedloop.SharedLoop()
        self.addCleanup(self.fixture.doCleanups)
        self.fixture.setUp()
        self.lab = self.fixture.lab
        self.context = self.fixture.context
        self.engine = self.fixture.engine

    def test_original_methods_and_packed_order(self):
        prepare_sharedloop.apply(self.lab)
        original = self.context.read_text()
        prepare_event_slots.apply(self.lab)
        patched = self.context.read_text()
        slots = test_sharedloop.part(patched, 'internal static void InvokeEventSlots(',
                                     'internal static void InvokeUnitHandlers(')
        self.assertEqual(patched.replace(slots, ''), original)
        self.assertEqual(slots.count('Engine.UpdateAndResolve('), 1)
        self.assertIn('if (entry is Engine.FiveEntry five)', slots)
        for i, name in enumerate('ABCDE'):
            block = (f'SeedUpdate(e.ID, keys[{i}], ref installed, ref context, ref stream);\n'
                     f'\t\t\tfive.{name}();')
            self.assertIn(block, slots)
            slots = slots.split(block, 1)[1]
        self.assertLess(slots.index('return;'), slots.index('var list = entry.List;'))
        self.assertIn('for (int i = 0; i < list.Length; i++)', slots)
        code = self.engine.read_text()
        self.assertIn('SharedLoop != null && Environment.GetEnvironmentVariable("TABMP_PROBE_EVENT_SLOTS") == "1"', code)
        self.assertEqual(code.count('SimContext.InvokeUnitHandlers('), 1)
        self.assertIn('_eventSlots && ReplayClock.Optimize && invocationList.Length == 5', code)
        self.assertIn('pack ? null : new Action[invocationList.Length]', code)
        self.assertIn('pack ? new FiveEntry(invocationList) : new HEntry(array)', code)
        for i, name in enumerate('ABCDE'):
            self.assertIn(f'{name} = (Action)items[{i}];', code)

    def test_unknown_call_or_reseed_leaves_both_files_unchanged(self):
        prepare_sharedloop.apply(self.lab)
        for path, marker in ((self.context, 'keys[i]'), (self.engine, 'SimContext.InvokeUnitHandlers('),
                             (self.engine, 'List = array,'), (self.engine, 'array[i] = (Action)invocationList[i];')):
            with self.subTest(path=path.name):
                original = path.read_text()
                path.write_text(original.replace(marker, 'unknown'))
                before = [p.read_bytes() for p in (self.context, self.engine)]
                with self.assertRaises(ValueError):
                    prepare_event_slots.apply(self.lab)
                self.assertEqual(before, [p.read_bytes() for p in (self.context, self.engine)])
                path.write_text(original)

    def program(self):
        # Use the same worker, nested draw and lifecycle checks as the existing
        # shared-loop test. Extract the generated cache, dispatcher and callbacks.
        source = self.fixture.program()
        before = self.engine.read_text()
        prepare_event_slots.apply(self.lab)
        for left, right in (('private sealed class RefEq', '/// <summary>DXGame._Entities'),
                            ('public static void FastTick', '/// <summary>A plain entity'),
                            ('internal static void UpdateSharedTile', '/// <summary>The same with timing')):
            old = test_sharedloop.part(before, left, right)
            self.assertIn(old, source)
            source = source.replace(old, test_sharedloop.part(self.engine.read_text(), left, right))
        source = source.replace('public static int LoopCalls, UnitTiles;', CACHE + 'public static int LoopCalls, UnitTiles;')
        unit = 'internal static void InvokeUnitHandlers('
        extra = test_sharedloop.part(self.context.read_text(), 'internal static void InvokeEventSlots(', unit)
        source = source.replace(unit, extra + unit)
        source = source.replace('public static void Info(string s) {}', '''
            public static int Activations;
            public static void Info(string s) { if (s == "EVENT SLOTS width=5") Activations++; }''')
        source = source.replace('Engine.Fast = fast;', 'Engine.Fast = fast; Log.Activations = 0;')
        source = source.replace('return output;', '''
            bool enabled = Environment.GetEnvironmentVariable("TABMP_PROBE_EVENT_SLOTS") == "1";
            Check(Log.Activations == (units && enabled ? 1 : 0));
            Engine.CheckEntries(units && enabled);
            return output;''')
        # Each thread exercises an event snapshot, including the exact
        # boundary, an early exit in slot four and a throw in the tail.
        event = 'entities[first+7].EventOnUpdate = () => Trace.Values.Add(17000);'
        self.assertIn(event, source)
        return source.replace(event, event + '''
                int extra = slot == 3 ? 15 : slot == 0 ? 4 : 3 + slot;
                for (int j = 0; j < extra; j++) {
                    int k = j;
                    entities[first+7].EventOnUpdate += () => {
                        var me = entities[first+7];
                        me.ID += 3;
                        me.EventOnUpdate = null;
                        SimContext.Observe();
                        Trace.Values.Add(31000UL + (ulong)k);
                        if (k == 12 || (slot == 0 && k == 2)) throw new InvalidOperationException();
                    };
                }''')

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_dynamic_id_snapshot_nested_streams_and_exceptions(self):
        import os
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Tests.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (project / 'Program.cs').write_text(self.program())
        subprocess.run(['dotnet', 'build', '-c', 'Release'], cwd=project, check=True, timeout=90)
        env = {k: v for k, v in os.environ.items() if not k.startswith('TABMP_PROBE_')}
        for value in (None, 'true', '1'):
            if value is not None:
                env['TABMP_PROBE_EVENT_SLOTS'] = value
            subprocess.run(['dotnet', project / 'bin/Release/net8.0/Tests.dll'], cwd=project,
                           env=env, check=True, timeout=90)


CACHE = r'''
    public static void CheckEntries(bool enabled) {
        void Require(bool b) { if (!b) throw new Exception("event cache mismatch"); }
        int result = 0;
        Action Record(int n) => () => result = 10 * result + n;
        Action first = Record(1), second = Record(2);
        Action sequence = first + second + first + Record(3) + Record(4);
        var owner = new DXEntity { ID = 400 };
        var collision = new DXEntity { ID = 401 + (1 << 17) };
        var a = Handlers(owner, sequence);
        Require((a is FiveEntry) == enabled && ReferenceEquals(Handlers(owner, sequence), a));
        var field = typeof(HEntry).GetField("_list", BindingFlags.Instance | BindingFlags.NonPublic);
        Require((field.GetValue(a) == null) == enabled);
        var b = Handlers(collision, sequence);
        Require((b is FiveEntry) == enabled && !ReferenceEquals(a, b));
        Require(ReferenceEquals(Handlers(owner, sequence), a));
        Require(ReferenceEquals(Handlers(collision, sequence), b));
        var changed = Handlers(owner, second + first + second + first + second);
        Require(!ReferenceEquals(changed, a));
        Require(!(Handlers(collision, first + second) is FiveEntry));
        foreach (var old in new[] { a, b, changed }) {
            result = 0;
            var actions = old.List;
            Require(ReferenceEquals(actions, old.List));
            foreach (var action in actions) action();
            Require(result == (old == changed ? 21212 : 12134));
        }
    }
'''
