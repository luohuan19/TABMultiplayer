"""Exercise the prepared HUD capture code without loading the game."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_input


class InputHooks(TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.lab = Path(temp.name)
        root = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2'
        names = ('TABMP/Patches.cs', 'TABMP.MP/HudSnapshot.cs', 'TABMP.Game/Hud.cs')
        self.patches, self.snapshot, self.hud = [self.lab / name for name in names]
        self.before = {}
        for name in names:
            path = self.lab / name
            path.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(root / name, path)
            self.before[path] = path.read_text(encoding='utf-8')

    def test_validated_selection_and_feedback(self):
        prepare_input.apply(self.lab)
        patches = self.patches.read_text()
        capture = self.snapshot.read_text()
        self.assertEqual(patches.count('HudSnapshot.Capture(__instance, list)'), 2)
        for action, guard in [('HudExecute', 'NeedsConfirmation(value, list)'),
                              ('HudRightClick', 'if (list.Count == 0)')]:
            body = patches.split(f'private static bool {action}_Prefix(', 1)[1].split('\n\t}', 1)[0]
            self.assertLess(body.index('Hud.SelectedEntities()'), body.index(guard))
            self.assertLess(body.index(guard), body.index('HudSnapshot.Capture('))
            self.assertLess(body.index('hudSnapshot.Extra |= 256;'), body.index('QueueCommand('))
            self.assertEqual(body.count('QueueCommand('), 1)
        # The filter, field reads, modifier bits and wire field order stay intact.
        def assignments(code):
            return code.split('where !Ownership.On', 1)[1].split('public byte[] Serialize()', 1)[0]
        self.assertEqual(assignments(capture), assignments(self.before[self.snapshot]))
        hud = self.hud.read_text()
        self.assertIn('_selectionComponent ??= typeof(DXEntity).GetMethods(', hud)
        self.assertIn('_selectionAdd ??= SelectionSet.FieldType.GetMethod("Add")', hud)
        self.assertIn('object obj = Activator.CreateInstance(SelectionSet.FieldType);', hud)

    def test_partial_hook_failure_writes_nothing(self):
        self.hud.write_text(self.before[self.hud].replace('SelectableType = G.T(', 'SelectableType = Other('))
        with self.assertRaises(ValueError):
            prepare_input.apply(self.lab)
        for path in (self.patches, self.snapshot):
            self.assertEqual(path.read_text(), self.before[path])

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_serialized_bytes_and_held_orders(self):
        prepare_input.apply(self.lab)

        def part(source, start, stop):
            left = source.index(start)
            return source[left:source.index(stop, left)]

        def click(source):
            left = source.index('hudSnapshot.Flag = false;')
            right = source.index(';', source.index('QueueCommand(CmdKind.HudExecute,', left))
            return source[left:right + 1]

        def serialize(source):
            return part(source, 'public byte[] Serialize()', 'public static HudSnapshot Deserialize')

        original = self.before[self.snapshot]
        code = HARNESS.replace('/* fields */', part(original, 'public ulong[] Selection', '/// <summary>Takes'))
        for label, snapshot, patches in [('Before', original, self.before[self.patches]),
                                         ('After', self.snapshot.read_text(), self.patches.read_text())]:
            fragment = HARNESS_CLICK.replace('/* writer */', serialize(snapshot)).replace('/* click */', click(patches))
            code = code.replace('/* ' + label + ' */', fragment.replace('Harness', label))
        project = self.lab / 'test'
        project.mkdir()
        (project / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (project / 'Program.cs').write_text(code)
        subprocess.run(['dotnet', 'run', '-c', 'Release'], cwd=project, timeout=90, check=True)


HARNESS_CLICK = r'''
class Harness : Data {
    /* writer */
    byte[] _lastCapture;
    double _lastCaptureAt;
    public byte[] Click(double time) {
        var hudSnapshot = this;
        object __instance = null, value = null;
        Session.Instance.Now = time;
        Session.Instance.packet = null;
        bool Apply() {
            /* click */
            return false;
        }
        Apply();
        return Session.Instance.packet;
    }
}
'''

HARNESS = r'''
using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;

enum CmdKind { HudExecute }
class Session {
    public static Session Instance = new();
    public double Now;
    public byte[] packet;
    public void QueueCommand(CmdKind kind, byte[] data) { packet = data; }
}
class Hud {
    public struct Target { public ulong Entity; public PointF Pos, Origin; public SizeF Size; }
    public static bool building;
    public static bool IsPlacement(object value) => building;
}
class ReplayClock { public static bool SmoothSeat; }
class Feedback {
    public static bool enabled;
    public static bool OnCommand(object hud, object value, Data data) => enabled;
}
class Data {
    /* fields */
    protected static bool MouseHeld() => true;
    protected static void LocalCommandUiTail(object hud, object cmd) {}
    public void Init(int count) {
        Selection = Enumerable.Range(0, count).Select(i => ulong.MaxValue - (ulong)i).ToArray();
        CommandId = 75642; Extra = 5;
        MouseEntity = ulong.MaxValue; MousePoint = new PointF(-2.1f, 3);
        MouseCell = new Point(-4, 8);
        Target = new Hud.Target { Entity = 1234, Pos = new PointF(5, 6),
            Origin = new PointF(1, 2), Size = new SizeF(3, 4) };
    }
}
/* Before */
/* After */
class Test {
    static void Main() {
        foreach (int count in new[] {0, 1, 17, 128, 129})
        foreach (bool cloud in new[] {false, true})
        foreach (bool building in new[] {false, true})
        foreach (bool feedback in new[] {false, true}) {
            ReplayClock.SmoothSeat = cloud; Hud.building = building; Feedback.enabled = feedback;
            var old = new Before(); var current = new After();
            foreach (double time in new[] {0.0, 1, 999, 1001, 3000}) {
                old.Init(count); current.Init(count);
                var a = old.Click(time); var b = current.Click(time);
                if ((a == null) != (b == null) ||
                    (a != null && (b.Length != 69 + 8 * count || !a.SequenceEqual(b))))
                    throw new Exception("Capture changed packet or deduplication");
            }
        }
    }
}
'''
