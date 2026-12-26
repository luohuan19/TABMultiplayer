"""Compare the generated animation reader with the game's reflection path."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_animationperf


class AnimationHooks(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.lab = Path(tmp.name)
        name = 'TABMP.Sim/SpriteAnim.cs'
        self.sprite = self.lab / name
        self.sprite.parent.mkdir()
        shutil.copyfile(Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2' / name, self.sprite)

    def test_reader_initialization(self):
        prepare_animationperf.apply(self.lab)
        code = self.sprite.read_text()
        self.assertLess(code.index('_start = G.M('), code.index('_readAnimation = CompileAnimation();'))
        self.assertIn('private static Func<object, float> CompileAnimation()', code)
        self.assertIn('ReplayClock.Optimize || ReplayClock.SmoothSeat', code)
        self.assertIn('_eval.Invoke(value,', code)

    def test_unknown_reader_fails_without_partial_edits(self):
        broken = self.sprite.read_text().replace('Reads++;', 'Reads += 1;')
        self.sprite.write_text(broken)
        with self.assertRaises(ValueError):
            prepare_animationperf.apply(self.lab)
        self.assertEqual(self.sprite.read_text(), broken)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_compiled_and_reflection_progress(self):
        prepare_animationperf.apply(self.lab)
        code = self.sprite.read_text()
        fields = code[code.index('private static FieldInfo _progress'):code.index('private static IEnumerable<Type>')]
        generated = code[code.index('private static Func<object, float> _readAnimation;'):].rsplit('}', 1)[0]
        self.sprite.write_text(HARNESS.replace('// GENERATED', fields + generated))
        (self.lab / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=self.lab, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Reflection;
using System.Linq.Expressions;

static class Session { public static bool LockstepRunning; }
static class ReplayClock { public static bool Optimize, SmoothSeat; }
class DXGame {
    public static DXGame Current { get; } = new DXGame();
    public int GameTimeInt { get; set; }
}
class Animation {
    public float Scale;
    private float method_0(int elapsed) => elapsed * Scale / 7f;
    private double WrongReturn(int elapsed) => elapsed;
    private float WrongInput(long elapsed) => elapsed;
}
struct ValueAnimation {
    public float Scale;
    private float method_0(int elapsed) => elapsed * Scale++ / 7f;
}
class ValueSprite {
    private ValueAnimation spriteAnimation_0;
    public void Replace(float scale) { spriteAnimation_0.Scale = scale; }
    public float Scale => spriteAnimation_0.Scale;
    private int TimeAnimationStart => 3;
}
class Sprite {
    private float float_0 = -0.875f;
    private Animation spriteAnimation_0;
    public void Replace(Animation value) { spriteAnimation_0 = value; }
    public int Start;
    private int TimeAnimationStart => spriteAnimation_0 != null ? Start : throw new Exception("no animation");
}
static class SpriteAnim {
    // GENERATED
    static void Check(bool ok) { if (!ok) throw new Exception("Animation reader mismatch"); }
    static void Same(float actual, float expected) {
        Check(BitConverter.SingleToInt32Bits(actual) == BitConverter.SingleToInt32Bits(expected));
    }
    static void Main() {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        _anim = typeof(Sprite).GetField("spriteAnimation_0", flags);
        _progress = typeof(Sprite).GetField("float_0", flags);
        _start = typeof(Sprite).GetMethod("get_TimeAnimationStart", flags);
        _eval = typeof(Animation).GetMethod("method_0", flags);
        _readAnimation = CompileAnimation();
        Check(_readAnimation != null);
        var compiled = _readAnimation;
        int calls = 0;
        _readAnimation = obj => { calls++; return compiled(obj); };
        var sprite = new Sprite { Start = 21 };
        ReplayClock.Optimize = true;
        Same(Progress(null), 0f);
        Same(Progress(sprite), -0.875f);
        Check(calls == 0 && Reads == 0);
        Session.LockstepRunning = true;
        Same(Progress(null), 0f);
        Same(Progress(sprite), 0f);
        Check(Reads == 1);

        foreach (var scale in new[] { 1.25f, -0.125f }) {
            sprite.Replace(new Animation { Scale = scale });
            sprite.Start += 5;
            foreach (int time in new[] { 0, sprite.Start, sprite.Start + 1, 16777219, int.MaxValue, int.MinValue }) {
                DXGame.Current.GameTimeInt = time;
                int before = calls;
                ReplayClock.Optimize = ReplayClock.SmoothSeat = false;
                float original = Progress(sprite);
                Check(calls == before);
                ReplayClock.Optimize = true;
                Same(Progress(sprite), original);
                ReplayClock.Optimize = false;
                ReplayClock.SmoothSeat = true;
                Same(Progress(sprite), original);
                Check(calls == before + 2);
            }
        }
        DXGame.Current.GameTimeInt = 42;
        _readAnimation = null;
        Same(Progress(sprite), (42 - sprite.Start) * -0.125f / 7f);
        foreach (string name in new[] { "WrongReturn", "WrongInput" }) {
            _eval = typeof(Animation).GetMethod(name, flags);
            Check(CompileAnimation() == null);
        }
        _anim = typeof(ValueSprite).GetField("spriteAnimation_0", flags);
        _start = typeof(ValueSprite).GetMethod("get_TimeAnimationStart", flags);
        _eval = typeof(ValueAnimation).GetMethod("method_0", flags);
        var copy = new ValueSprite();
        _readAnimation = CompileAnimation();
        Check(_readAnimation != null);
        foreach (float scale in new[] { 3.25f, -4.75f }) {
            copy.Replace(scale);
            ReplayClock.SmoothSeat = false;
            float value = Progress(copy);
            ReplayClock.Optimize = true;
            Same(Progress(copy), value);
            Same(copy.Scale, scale);
            ReplayClock.Optimize = false;
        }
    }
}
'''
