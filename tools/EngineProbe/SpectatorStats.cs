using System;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

// Shared-colony observer only. Resolve the mapped members once and read them
// at a completed tick, before handing any data to the network worker.
internal static class SpectatorStats
{
    const string Level = "ZX.ZXLevelState";
    const string Script = "ZX.Editor.ZXCodeVariablesAndFunctions";
    static readonly PropertyInfo[] Stocks =
    {
        Number(Level, "Gold"), Number(Level, "Wood"), Number(Level, "Stone"),
        Number(Level, "Iron"), Number(Level, "Oil")
    };
    // Reserved capacity and production are different from available supply.
    static readonly PropertyInfo Food = Number(Script, "FoodAvailable", true);
    static readonly PropertyInfo Energy = Number(Script, "EnergyAvailable", true);
    static readonly FieldInfo LifeComponent = EntityField("clife_0");
    static readonly PropertyInfo Life = Number("ZX.Components.CLife", "Life");
    static readonly FieldInfo Parameters = EntityField("zxentityDefaultParams_0");
    static readonly PropertyInfo Limit = Number("ZX.ZXEntityDefaultParams", "Life");

    static FieldInfo EntityField(string name)
    {
        try
        {
            var field = G.F("ZX.Entities.ZXEntity::" + name);
            if (!field.IsStatic) return field;
        }
        catch (Exception e) when (e is MissingMemberException || e is AmbiguousMatchException) { }
        Log.Info("SPECTATOR unavailable ZXEntity." + name);
        return null;
    }

    static PropertyInfo Number(string type, string name, bool isStatic = false)
    {
        try
        {
            var property = G.P(type, name);
            if (property.GetGetMethod(true)?.IsStatic == isStatic && property.GetIndexParameters().Length == 0)
                return property;
        }
        catch (Exception e) when (e is MissingMemberException || e is AmbiguousMatchException) { }
        Log.Info($"SPECTATOR unavailable {type}.{name}");
        return null;
    }

    static int? Read(PropertyInfo property, object target, FieldInfo field = null)
    {
        if (property == null) return null;
        try
        {
            if (field != null && (target = field.GetValue(target)) == null) return null;
            object value = property.GetValue(target);
            if (value is int i) return i;
            // Script variables can expose numeric values as floating point.
            if (value is double || value is float || value is long)
            {
                double d = Convert.ToDouble(value);
                if (d >= int.MinValue && d <= int.MaxValue && d == Math.Truncate(d)) return (int)d;
            }
        }
        catch (Exception e) when (e is TargetException || e is TargetInvocationException ||
                                e is MemberAccessException || e is ArgumentException) { }
        return null;
    }

    internal static int?[] Resources()
    {
        var result = new int?[7];
        if (Colonies.On || Hud.LevelStateCurrent == null) return result;
        object state;
        try { state = Hud.LevelState(); }
        catch (TargetInvocationException) { return result; }
        if (state == null) return result;
        for (int i = 0; i < Stocks.Length; ++i) result[i] = Read(Stocks[i], state);
        result[5] = Read(Food, null);
        result[6] = Read(Energy, null);
        return result;
    }

    internal static (int? hp, int? max) Health(DXEntity entity)
    {
        if (entity == null || entity.Disposed || LifeComponent == null) return (null, null);
        var hp = Read(Life, entity, LifeComponent);
        if (!hp.HasValue || hp.Value < 0) return (null, null);
        // The entity's current parameter object includes colony upgrades.
        // Never clamp an observed value to a stale or absent template limit.
        int? max = Parameters == null ? null : Read(Limit, entity, Parameters);
        if (max <= 0 || max < hp) max = null;
        return (hp, max);
    }
}
