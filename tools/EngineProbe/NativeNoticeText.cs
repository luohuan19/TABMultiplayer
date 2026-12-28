using System;
using System.Collections.Generic;
using System.Reflection;
using TABMP.Game;

namespace TABMP.MP;

// Class39.smethod_24 reads the general strings table. Use the same in-memory
// rows on the seat, never entity/command definitions, names or user strings.
// The wire still carries the authority's text, including for older seats.
internal static class NativeNoticeText
{
    static FieldInfo tableField, languageField;
    static object table;
    static string language;
    static Dictionary<string, string> notices;
    static bool unavailable;

    static Dictionary<string, string> Index(object source, string target)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = source.GetType();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!(type.GetProperty("Cols", flags)?.GetValue(source) is IDictionary<string, int> cols) ||
            !(type.GetProperty("Rows", flags)?.GetValue(source) is IDictionary<string, string[]> rows) ||
            !cols.TryGetValue("Text_" + target, out int local)) return result;

        // The cloud runtime accepts EN and CHS. Match entire, unambiguous
        // entries only. Never interpolate text received from a room.
        foreach (string code in new[] { "EN", "CHS" })
        {
            if (code == target || !cols.TryGetValue("Text_" + code, out int remote)) continue;
            foreach (string[] row in rows.Values)
            {
                if (row == null || (uint)remote >= row.Length || (uint)local >= row.Length) continue;
                string from = row[remote], to = row[local];
                if (string.IsNullOrWhiteSpace(from) || from.Contains("{") || from.Contains("}")) continue;
                if (string.IsNullOrWhiteSpace(to) || to.Contains("{") || to.Contains("}")) to = null;
                if (result.TryGetValue(from, out string prior) && prior != to) to = null;
                result[from] = to;
            }
        }
        return result;
    }

    // Index during seat setup, outside the first battle. The language is
    // selected before the room loads. Recheck it on a later seat in the
    // same process and retry if the table was still loading at setup.
    internal static void Prepare()
    {
        if (unavailable) return;
        try
        {
            tableField ??= G.F("Class39::dxtable_0");
            languageField ??= G.F("Class39::dxlanguageType_0");
            object current = tableField.GetValue(null);
            string selected = languageField.GetValue(null)?.ToString();
            if (current == null || string.IsNullOrEmpty(selected))
            {
                table = notices = null;
                return;
            }
            if (!ReferenceEquals(current, table) || language != selected)
            {
                notices = Index(current, selected);
                table = current;
                language = selected;
                Log.Info($"NATIVE NOTICES language={language} entries={notices.Count}");
            }
        }
        catch (Exception e)
        {
            unavailable = true;
            table = notices = null;
            Log.Info("NATIVE NOTICES unavailable " + e.GetBaseException().GetType().Name);
        }
    }

    internal static string Local(string value)
    {
        if (unavailable || string.IsNullOrEmpty(value)) return value;
        if (notices == null) Prepare();
        return notices != null && notices.TryGetValue(value, out string text) && text != null ? text : value;
    }
}
