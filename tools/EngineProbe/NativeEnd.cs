using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Windows.Forms;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

// Read the authority's completed outcome. Class54.method_75 also executes
// scripts and can delete a save. The replica never sets EndStatus, runs the
// game's end sequence, switches campaign mode, or changes an achievement.
internal static class NativeEnd
{
    static readonly FieldInfo status = G.F("ZX.ZXLevelState::zxlevelEndStatusType_0");
    static readonly Type statusType = G.T("ZX.ZXLevelEndStatusType");
    static readonly string[] Names = { "Playing", "Won", "Lost" };
    static readonly object[] Values = Array.ConvertAll(Names, name => Enum.Parse(statusType, name));
    static string displayedResult, summary;
    static byte expected;

    internal static void Install(Harmony h)
    {
        var end = G.M("Class54::method_75");
        var parameters = end.GetParameters();
        if (end.IsStatic || end.ReturnType != typeof(void) || parameters.Length != 1 ||
            parameters[0].ParameterType != typeof(bool) ||
            Harmony.GetPatchInfo(end)?.Prefixes.Any(p => p.PatchMethod.DeclaringType == typeof(EndGame) &&
                p.PatchMethod.Name == "EndPrefix") != true)
            throw new InvalidOperationException("Missing native end decision guard");
        if (!ReplayClock.NativeSeat)
            h.Patch(end, transpiler: new HarmonyMethod(typeof(NativeEnd), nameof(AfterDecision)));
    }

    // Installed only on the disposable authority. Leave the original
    // checks, callbacks and the actual EndStatus setter intact. Stop
    // immediately after that setter, before save deletion, the campaign
    // transition, real-time delays or the local end animation can run.
    static IEnumerable<CodeInstruction> AfterDecision(IEnumerable<CodeInstruction> instructions, ILGenerator generator)
    {
        var setter = G.M("ZX.ZXLevelState::set_EndStatus");
        var done = generator.DefineLabel();
        int depth = 0, writes = 0, guarded = 0;
        foreach (var op in instructions)
        {
            depth += op.blocks.Count(b => b.blockType == ExceptionBlockType.BeginExceptionBlock);
            int ends = op.blocks.Count(b => b.blockType == ExceptionBlockType.EndExceptionBlock);
            if (op.Calls(setter))
            {
                // Different branches can assign Won and Lost separately.
                // Leave the protected region through its original finally
                // clauses before reporting the result or returning.
                writes++;
                if (depth > 0) guarded++;
                var leave = new CodeInstruction(depth > 0 ? OpCodes.Leave : OpCodes.Br, done);
                if (ends != 0)
                {
                    leave.blocks.AddRange(op.blocks.Where(b => b.blockType == ExceptionBlockType.EndExceptionBlock));
                    op.blocks.RemoveAll(b => b.blockType == ExceptionBlockType.EndExceptionBlock);
                }
                yield return op;
                yield return leave;
            }
            else yield return op;
            depth -= ends;
        }
        if (writes == 0 || depth != 0) throw new InvalidOperationException("Missing or unbalanced native end decision");
        Log.Info($"NATIVE ENDPOINT setters={writes} protected={guarded}");
        var terminal = new CodeInstruction(OpCodes.Ldarg_1);
        terminal.labels.Add(done);
        yield return terminal;
        yield return new CodeInstruction(OpCodes.Call,
            typeof(NativeEnd).GetMethod(nameof(Confirm), BindingFlags.Static | BindingFlags.NonPublic));
        yield return new CodeInstruction(OpCodes.Ret);
    }

    internal static void Reset() => expected = 0;

    static void Confirm(bool won)
    {
        expected = won ? (byte)1 : (byte)2;
        EndGame.Active = true;
    }

    internal static byte Capture(object level)
    {
        if (status == null || status.IsStatic || status.FieldType != statusType || !statusType.IsEnum)
            throw new InvalidDataException("Unknown native result type");
        object current = status.GetValue(level);
        for (byte code = 0; code < Values.Length; code++)
            if (Values[code].Equals(current))
            {
                if (expected != 0 && expected != code)
                    throw new InvalidDataException("Native end decision disagrees with level status");
                return code;
            }
        throw new InvalidDataException("Unknown game result");
    }

    internal static string Result(byte code)
    {
        if (code >= Names.Length) throw new InvalidDataException("Unknown authority result");
        return code == 0 ? null : Names[code];
    }

    // Collect only confirmed UI values while the scene still exists. The
    // modal runs after releasing the seat, so reading it cannot hold peers.
    internal static void Remember(string result, object level)
    {
        summary = null;
        displayedResult = result;
        if (result == null) return;
        int Read(string name) => (int)G.M("ZX.ZXLevelState::" + name).Invoke(level, null);
        summary = $"存续时间    {Read("get_ColonyDays")} 天 {Read("get_ColonyHourOfDay")} 小时\r\n" +
            $"当前人口    {Read("method_23"):N0}    最高人口    {Read("get_MaxColonists"):N0}\r\n" +
            $"消灭感染者    {Read("get_NZombiesDead"):N0}\r\n" +
            $"士兵阵亡    {Read("get_NSoldiersDead"):N0}    居民死亡    {Read("get_NColonistsDead"):N0}\r\n" +
            $"居民感染    {Read("get_NColonistsInfected"):N0}";
    }

    internal static void Show(string result)
    {
        if (result == null || ReplayClock.TestSeat || summary == null) return;
        if (result != displayedResult || (result != "Won" && result != "Lost"))
            throw new InvalidDataException("Mismatched result summary");
        string text = summary;
        summary = null;
        MessageBox.Show((result == "Won" ? "基地守住了！" : "基地失守。") + "\r\n\r\n" +
            text + "\r\n\r\n本局已结束。点击确定关闭游戏。", result == "Won" ? "TABMP · 胜利" : "TABMP · 失败",
            MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
