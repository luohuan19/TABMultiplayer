using System;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// Only the local content clip of Class54.method_71. The stock ZXWindow
// changes pause and the modal stack, and its setup initializes a building.
// A seat has already received that building and all its effects.
internal static class NativeWonder
{
    const double Duration = 6000;
    static DXObject_ProjectClip card;
    static DXScene scene;
    static Rectangle screen;
    static double started;

    static bool Available => ReplayClock.NativeSeat && !ReplayClock.TestSeat &&
        !Mayors.NativeModalPause && !DXModalScreen.IsInModal;

    // Called in the event reader's visual scope, after template validation.
    // Return false for the ordinary HUD line if another presentation owns
    // the screen or this installation doesn't have the expected artwork.
    internal static bool TryShow(string id, string name, string description, string bonus)
    {
        if (card != null || SimContext.InSim || Driver.InTick) return false;
        try
        {
            if (!Available || DXScene.Current == null) return false;
            var clip = G.M("GClass60+GClass88::smethod_128").Invoke(null, null) as DXProjectClip;
            if (clip == null || clip.Size.Width <= 0 || clip.Size.Height <= 0) return false;
            screen = DXScene.ScreenArea;
            float scale = Math.Min(DXScene.ScreenVirtualRatio,
                Math.Min(.48f * screen.Width / clip.Size.Width, .48f * screen.Height / clip.Size.Height));
            if (!(scale > 0)) return false;
            var view = clip.GetDXObject(scale, 0);
            if (view == null || view.Scene != null || !(view.Width > 0 && view.Width <= screen.Width) ||
                !(view.Height > 0 && view.Height <= screen.Height)) return false;
            if (!Populate(view, id, name, description, bonus)) return false;
            view.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            // Like Overlay.Make, opt out of mouse picking at every depth.
            view.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
            view.Z = int.MaxValue - 1;
            view.X = (screen.Width - view.Width) * .5f;
            view.Y = screen.Height * .05f;
            view.Opacity = 0;
            view.Visible = true;
            scene = DXScene.Current;
            started = Driver.WallMs;
            card = view;
            scene.AddObjectSafe(view);
            Log.Info("NATIVE WONDER displayed " + id);
            return true;
        }
        catch (Exception ex)
        {
            Clear();
            Log.Warn("NATIVE WONDER using HUD: " + ex.GetType().Name);
            return false;
        }
    }

    static bool Populate(DXObject_ProjectClip view, string id, string name, string description, string bonus)
    {
        bool title = false, info = false, reward = false, art = false;
        foreach (var child in view.DescendantsZAscending)
        {
            child.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
            if (child.ID == "@Name") title = true;
            else if (child.ID == "@Description") info = true;
            else if (child.ID == "@Bonus") reward = true;
            else if (child.ID?.StartsWith("The", StringComparison.Ordinal) == true)
            {
                // The telescope has three separately positioned layers.
                bool selected = child.ID == id || (id == "TheGreatTelescope" &&
                    (child.ID == "TheGreatTelescope1" || child.ID == "TheGreatTelescope2" ||
                     child.ID == "TheGreatTelescope3"));
                child.Visible = selected;
                art |= selected;
            }
        }
        if (!title || !info || !reward || !art) return false;
        view.ChangeObjectText("@Description", description ?? "");
        view.ChangeObjectText("@Bonus", bonus ?? "");
        view.ChangeObjectText("@Name", name);
        return true;
    }

    // Wall time keeps dismissal independent of pause, stalls and catch-up.
    internal static void Update(DXGame game)
    {
        if (card == null) return;
        try
        {
            double age = Driver.WallMs - started;
            if (age < 0 || age >= Duration || !ReferenceEquals(game?.Scene, scene) ||
                !ReferenceEquals(DXScene.Current, scene) || DXScene.ScreenArea != screen || !Available)
            {
                Clear();
                return;
            }
            card.Opacity = (float)Math.Min(1, Math.Min(age / 180, (Duration - age) / 400));
        }
        catch (Exception) { Clear(); }
    }

    internal static void Clear()
    {
        var old = card;
        card = null;
        scene = null;
        if (old == null) return;
        try { old.Visible = false; } catch (Exception) { }
        try { old.RemoveFromScene(); } catch (Exception) { }
    }
}
