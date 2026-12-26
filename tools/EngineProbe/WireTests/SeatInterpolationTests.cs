using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP.Sim;

// Stubs for the isolated wire test project. The real engine is never loaded.
namespace HarmonyLib
{
    internal static class AccessTools
    {
        internal static FieldInfo Field(Type t, string name) =>
            t.GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
    }
}

namespace TABMP
{
    internal static class Log
    {
        internal static void Info(string text) { }
        internal static void Warn(string text) => throw new Exception(text);
    }
}

namespace DXVision
{
    internal enum DXBodyType { None, Dynamic }
    internal class DXEntityTemplate { public bool CacheWorldPosition = true; }
    internal class DXEntity
    {
        PointF _Position;
        Point _Cell;
        public DXEntityTemplate Template { get; set; }
        public bool Disposed { get; set; }
        public virtual DXBodyType PhysicalType => DXBodyType.None;
        public void Move(int x) { _Position = new PointF(x + .5f, x); _Cell = new Point(x, x + 1); }
        public bool At(int x) => _Position == new PointF(x + .5f, x) && _Cell == new Point(x, x + 1);
    }
}

internal static class SeatInterpolationTests
{
    sealed class Unit : DXEntity
    {
        internal bool Active;
        public override DXBodyType PhysicalType => Active ? DXBodyType.Dynamic : DXBodyType.None;
    }

    internal static void Run()
    {
        SeatInterpolation.Prepare();
        var template = new DXEntityTemplate();
        var a = new Unit { Template = template, Active = true };
        var b = new Unit { Template = template };
        a.Move(12);
        b.Move(42);
        var live = new List<DXEntity> { null, a, b };
        var saved = new DXEntity[live.Count];
        var positions = new PointF[live.Count];
        var cells = new Point[live.Count];
        var templates = new List<DXEntityTemplate>();
        int Capture() => SeatInterpolation.Capture(live, live.Count, saved, positions, cells, templates);
        if (Capture() != 1 || saved[0] != a || template.CacheWorldPosition || templates.Count != 1)
            throw new Exception("Interpolation captured wrong entities or templates");
        a.Move(0);
        SeatInterpolation.Restore(null, 1, saved, positions, cells, null);
        if (!a.At(12) || saved[0] != null) throw new Exception("Incomplete pose restore");

        // Each of these changes is possible without advancing the clock.
        a.Disposed = true;
        b.Active = true;
        if (Capture() != 1 || saved[0] != b) throw new Exception("Stale body eligibility");
        b.Move(0);
        SeatInterpolation.Restore(null, 1, saved, positions, cells, null);
        if (!b.At(42)) throw new Exception("Stale pose");
        live[1] = new Unit { Active = true, Template = template };
        b.Template = null;
        if (Capture() != ~1 || saved[0] != live[1]) throw new Exception("Missing partial cleanup count");
        live[1] = null;
        if (Capture() != ~0) throw new Exception("Invalid empty prefix");
    }
}
