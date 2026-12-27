using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

// Class54.method_37 counts the army on every HUD frame. It sorts the same
// list in place and compares only population. An unstable sort can therefore
// alternate equally sized groups even when no soldier has moved or died.
internal static class NativeArmyCounters
{
    internal static void Install(Harmony h)
    {
        try
        {
            h.Patch(G.M("Class54::method_37"),
                transpiler: new HarmonyMethod(typeof(NativeArmyCounters), nameof(ReplaceSort)));
        }
        catch (Exception e)
        {
            // An unfamiliar HUD may still be usable with its original sorting.
            Log.Warn("Native army sorting unavailable: " + e.GetType().Name);
        }
    }

    static IEnumerable<CodeInstruction> ReplaceSort(IEnumerable<CodeInstruction> instructions)
    {
        var body = new List<CodeInstruction>(instructions);
        var row = typeof(ValueTuple<,>).MakeGenericType(G.T("ZX.Entities.HumanArmyUnit"), typeof(int));
        var list = typeof(List<>).MakeGenericType(row);
        var sort = list.GetMethod("Sort", new[] { typeof(Comparison<>).MakeGenericType(row) });
        int index = sort == null ? -1 : body.FindIndex(op => op.Calls(sort));
        if (index < 0 || body.FindIndex(index + 1, op => op.Calls(sort)) >= 0)
        {
            Log.Warn("Native army sorting unavailable: unexpected counter layout");
            return body;
        }
        // Keep the existing labels, exception blocks, predicate and click
        // targets. The original loop reads image, number and Tag from one row.
        var stable = typeof(NativeArmyCounters).GetMethod(nameof(Sort), BindingFlags.NonPublic | BindingFlags.Static)
            .MakeGenericMethod(row);
        body[index].opcode = OpCodes.Call;
        body[index].operand = stable;
        Log.Info("Native army counters: stable population ordering");
        return body;
    }

    // A handful of templates, usually already sorted. Preserve the previous
    // order on ties and re-rank real population changes immediately.
    internal static void Sort<T>(List<T> rows, Comparison<T> comparison)
    {
        for (int i = 1; i < rows.Count; i++)
        {
            T row = rows[i];
            int j = i;
            while (j > 0 && comparison(rows[j - 1], row) > 0)
            {
                rows[j] = rows[j - 1];
                j--;
            }
            if (j != i) rows[j] = row;
        }
    }
}
