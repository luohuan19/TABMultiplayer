using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq.Expressions;
using DXVision;
using HarmonyLib;
using static System.Linq.Expressions.Expression;

namespace TABMP.Sim;

// Compile the two loops once. Every draw still visits the current list in order:
// both the virtual physical type and the template can change without a new tick.
// A batch reads or writes the two raw fields directly instead of invoking four
// field delegates per dynamic entity. No positions or membership survive End.
internal static class SeatInterpolation
{
    internal delegate int Batch(List<DXEntity> live, int count, DXEntity[] saved,
                                PointF[] positions, Point[] cells, List<DXEntityTemplate> templates);
    internal static Batch Capture { get; private set; }
    internal static Batch Restore { get; private set; }

    internal static void Prepare()
    {
        try
        {
            var capture = Compile(false);
            var restore = Compile(true);
            // Force compilation and access checks before either loop can be used.
            capture(null, 0, null, null, null, null);
            restore(null, 0, null, null, null, null);
            Restore = restore;
            Capture = capture;
            Log.Info("SEAT interpolation batch enabled");
        }
        catch (Exception error)
        {
            Capture = Restore = null;
            Log.Warn("SEAT interpolation using original field access: " + error.Message);
        }
    }

    static bool SaveTemplate(DXEntity entity, List<DXEntityTemplate> templates)
    {
        var template = entity.Template;
        if (template == null) return false;
        if (template.CacheWorldPosition)
        {
            templates.Add(template);
            template.CacheWorldPosition = false;
        }
        return true;
    }

    static Batch Compile(bool restore)
    {
        var live = Parameter(typeof(List<DXEntity>));
        var count = Parameter(typeof(int));
        var saved = Parameter(typeof(DXEntity[]));
        var positions = Parameter(typeof(PointF[]));
        var cells = Parameter(typeof(Point[]));
        var templates = Parameter(typeof(List<DXEntityTemplate>));
        var i = Variable(typeof(int));
        var n = Variable(typeof(int));
        var e = Variable(typeof(DXEntity));
        var done = Label(typeof(int));
        var empty = Constant(null, typeof(DXEntity));
        Expression Transfer(string name, Expression array)
        {
            var field = Field(e, AccessTools.Field(typeof(DXEntity), name));
            var slot = ArrayAccess(array, restore ? i : n);
            return restore ? Assign(field, slot) : Assign(slot, field);
        }

        var copy = Block(Transfer("_Position", positions), Transfer("_Cell", cells));
        Expression step;
        if (restore)
        {
            var slot = ArrayAccess(saved, i);
            step = Block(Assign(e, slot), copy, Assign(slot, empty));
        }
        else
        {
            // Keep the real virtual getter. Local effects and units without
            // bodies are treated exactly as in Smooth.Begin_Prefix.
            var eligible = AndAlso(NotEqual(e, empty),
                AndAlso(Not(PropertyOrField(e, "Disposed")),
                        Equal(PropertyOrField(e, "PhysicalType"), Constant(DXBodyType.Dynamic))));
            var valid = Call(typeof(SeatInterpolation), nameof(SaveTemplate), null, e, templates);
            step = Block(Assign(e, Property(live, "Item", i)),
                IfThen(eligible, Block(
                    // A missing template aborts the whole draw. The caller
                    // restores touched templates and clears this prefix.
                    IfThen(Not(valid), Break(done, Not(n))),
                    Assign(ArrayAccess(saved, n), e), copy, PostIncrementAssign(n))));
        }
        var loop = Loop(Block(IfThen(GreaterThanOrEqual(i, count), Break(done, n)),
                              step, PostIncrementAssign(i)), done);
        return Lambda<Batch>(Block(new[] { i, n, e }, loop),
                             live, count, saved, positions, cells, templates).Compile();
    }
}
