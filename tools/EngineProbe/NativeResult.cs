using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// Only the result artwork and labels. The actual end action can delete a
// save, award achievements and transfer campaign state. A disconnected seat
// must never call it or run a second simulation to calculate a local score.
internal static class NativeResult
{
    static DXObject_ProjectClip panel;
    static DXScene scene;
    static Rectangle screen;
    static bool armed;
    static double opened;

    internal static bool TryShow(string result)
    {
        if (panel != null || !ReplayClock.NativeSeat || ReplayClock.TestSeat) return false;
        var stats = NativeEnd.Confirmed(result);
        if (stats == null) return false;
        try
        {
            var current = DXScene.Current;
            if (current == null || !ReferenceEquals(current, DXGame.Current?.Scene)) return false;
            var clip = G.M("GClass60+GClass88::smethod_98").Invoke(null, null) as DXProjectClip;
            if (clip == null || clip.Size.Width <= 0 || clip.Size.Height <= 0) return false;
            var area = DXScene.ScreenArea;
            float scale = Math.Min(DXScene.ScreenVirtualRatio,
                Math.Min(.94f * area.Width / clip.Size.Width, .90f * area.Height / clip.Size.Height));
            if (!(scale > 0)) return false;
            var view = clip.GetDXObject(scale, 0);
            if (view == null || view.Scene != null || !(view.Width > 0 && view.Width <= area.Width) ||
                !(view.Height > 0 && view.Height <= area.Height) || !Populate(view, stats)) return false;
            view.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            view.Z = int.MaxValue;
            // Own mouse events over the panel, including clicks during the
            // input guard. Update checks focus and release before closing.
            view.MouseClickInteractionEnabled = true;
            view.MouseLeftDown += ConsumeClick;
            view.MouseLeftUp += ConsumeClick;
            view.MouseRightDown += ConsumeClick;
            view.MouseRightUp += ConsumeClick;
            view.MouseDoubleClick += ConsumeClick;
            view.Opacity = 1;
            view.Visible = true;
            scene = current;
            panel = view;
            Center(area);
            scene.AddObjectSafe(view);
            Log.Info("NATIVE RESULT displayed " + result);
            NativeEnd.Consume(stats);
            return true;
        }
        catch (Exception ex)
        {
            Clear();
            Log.Warn("NATIVE RESULT using summary: " + ex.GetType().Name);
            return false;
        }
    }

    static void ConsumeClick(DXObject _) { }

    static bool Populate(DXObject_ProjectClip view, NativeEnd.Summary stats)
    {
        bool won = stats.Result == "Won";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var child in view.DescendantsZAscending)
        {
            ids.Add(child.ID);
            if (won && child.ID?.StartsWith("Blood_Stain_A", StringComparison.Ordinal) == true)
                child.Visible = false;
        }
        // Only display the authority's complete pair. If scoring is not
        // available, replace both labels and values with confirmed counts.
        bool scored = stats.Score.HasValue && stats.Factor.HasValue;
        string exit = "按回车或点击面板退出游戏。";
        string heading = "存续时间    " + stats.Time;
        if (scored)
        {
            if (view.Width >= 640)
                heading += $"    当前人口 {stats.Population}    居民死亡 {stats.ColonistsDead}";
        }
        else exit = (won ? "基地守住了！" : "基地失守。") + exit;
        bool Set(string id, string text)
        {
            if (!ids.Contains(id)) return false;
            view.ChangeObjectText(id, text);
            return true;
        }
        return Set("@Title", won ? "胜利" : "失败") &&
            Set("@MessageLabel", exit) && Set("@StatsLabel", heading) &&
            Set("@MaxPopulationLabel", "最高人口") && Set("@MaxPopulationValue", stats.Peak) &&
            Set("@InfectedKilledLabel", "消灭感染者") && Set("@InfectedKilledValue", stats.InfectedKilled) &&
            Set("@SoldiersDeadLabel", "士兵阵亡") && Set("@SoldiersDeadValue", stats.SoldiersDead) &&
            Set("@ColonistsInfectedLabel", "居民感染") && Set("@ColonistsInfectedValue", stats.ColonistsInfected) &&
            Set("@ScoreFactorLabel", scored ? "分数倍率" : "居民死亡") &&
            Set("@ScoreFactorValue", scored ? stats.Factor.Value.ToString("0.##%") : stats.ColonistsDead) &&
            Set("@ScoreLabel", scored ? "得分" : "当前人口") &&
            Set("@ScoreValue", scored ? stats.Score.Value.ToString("N0") : stats.Population);
    }

    static void Center(Rectangle area)
    {
        screen = area;
        panel.X = (area.Width - panel.Width) * .5f;
        panel.Y = (area.Height - panel.Height) * .5f;
        armed = false;
        opened = Driver.WallMs;
    }

    // Poll without holding the network or blocking the render loop. A key
    // held during combat or a click that refocuses the game cannot dismiss.
    internal static bool Update()
    {
        if (panel == null) return false;
        try
        {
            var game = DXGame.Current;
            if (!ReferenceEquals(game?.Scene, scene) || !ReferenceEquals(DXScene.Current, scene))
                return Clear();
            if (!game.Focused)
            {
                armed = false;
                return true;
            }
            var area = DXScene.ScreenArea;
            if (area != screen && area.Width > 0 && area.Height > 0) Center(area);
            var mouse = DXMouseState.Current;
            bool enter = Replay.IsRealKeyDown(DXKeys.Enter);
            bool click = mouse != null && mouse.Buttons.Contains(DXMouseState.TButton.Left);
            if (!enter && !click)
            {
                armed = Driver.WallMs - opened >= 400;
                return true;
            }
            if (!armed) return true;
            armed = false;
            if (enter || new RectangleF(panel.X, panel.Y, panel.Width, panel.Height).Contains(mouse.WindowPosition))
                return Clear();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("NATIVE RESULT closed: " + ex.GetType().Name);
            return Clear();
        }
    }

    static bool Clear()
    {
        var old = panel;
        panel = null;
        scene = null;
        armed = false;
        if (old != null)
        {
            try { old.Visible = false; } catch (Exception) { }
            try { old.RemoveFromScene(); } catch (Exception) { }
        }
        return false;
    }
}
