using System;
using System.Drawing;
using DXVision;
using DXVision.GUI;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// Reuse the stock message box, not Class54.method_71 (building setup)
// or ZXWindow's modal open/close pair (pause and modal stack changes).
internal static class NativeWonder
{
    const double Duration = 6000;
    static DXObject card;
    static DXButton close;
    static bool dismiss;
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
            // ZXWindow scales its own artwork at the screen's virtual ratio.
            float scale = DXScene.ScreenVirtualRatio;
            if (!(scale > 0)) return false;
            var view = clip.GetDXObject(scale, 0);
            if (view == null || view.Scene != null || !(view.Width > 0 && view.Width <= screen.Width) ||
                !(view.Height > 0 && view.Height <= screen.Height)) return false;
            if (!Populate(view, id, name, description, bonus)) return false;
            view.PixelVisibilityMode = DXObject.TPixelVisibilityMode.Invisible;
            view.Visible = true;
            var window = (DXObject)Activator.CreateInstance(G.T("ZX.GUI.ZXWindow"), new object[] {
                NativeNoticeText.Local("Wonder"), Enum.Parse(G.T("ZX.GUI.ZXWindow+TWindowType"), "MessageBox") });
            var content = (DXObject)G.M("ZX.GUI.ZXWindow::get_OContent").Invoke(window, null);
            if (window.Scene != null || !(content?.Parent is DXObject_ProjectClip frame) ||
                frame.Parent != window || Math.Abs(content.Width - view.Width) > 1) return false;

            // method_9 also binds the modal close action and Enter/Escape.
            // Configure the same centre button directly with no shortcuts.
            var button = (DXButton)G.M("ZX.GUI.ZXWindow::method_8").Invoke(window, new object[] {
                Enum.Parse(G.T("ZX.GUI.ZXWindow+TButtonPosition"), "Center"),
                NativeNoticeText.Local("Close"), null, (DXKeys)0, -120 });
            if (button == null || button.Parent != frame || !button.Visible || !button.Enabled) return false;
            button.KeyboardInteractionEnabled = false;
            button.MouseClickInteractionEnabled = true;

            // Resize using the frame's anchors so its lower border and button
            // move together below the artwork. Only the window uses pixels.
            window.State.AreaStyle = DXObjectState.TAreaStyle.AreaInPixels;
            frame.SetSizeApplyingAnchors(new SizeF(frame.Width, frame.Height + view.Bottom - content.Height));
            content.AddObject(view);
            window.Size = frame.Size;
            if (!(window.Width > 0 && window.Width <= screen.Width && window.Height > 0 &&
                window.Height <= screen.Height && button.Y >= content.Y + view.Bottom)) return false;
            window.Z = int.MaxValue - 1;
            window.X = (screen.Width - window.Width) * .5f;
            window.Y = (screen.Height - window.Height) * .5f;
            // The decorative base of the button extends beyond the frame.
            if (window.Y + button.Bottom > screen.Height) return false;
            window.Opacity = 0;
            window.Visible = true;
            scene = DXScene.Current;
            started = Driver.WallMs;
            card = window;
            close = button;
            button.Activated += RequestClose;
            scene.AddObjectSafe(window);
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

    // Let the button finish handling mouse-up before removing its parent.
    static void RequestClose(DXButton sender)
    {
        if (ReferenceEquals(sender, close)) dismiss = true;
    }

    // Wall time keeps dismissal independent of pause, stalls and catch-up.
    internal static void Update(DXGame game)
    {
        if (card == null) return;
        try
        {
            double age = Driver.WallMs - started;
            if (dismiss || age < 0 || age >= Duration || !ReferenceEquals(game?.Scene, scene) ||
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
        if (close != null) close.Activated -= RequestClose;
        close = null;
        dismiss = false;
        card = null;
        scene = null;
        if (old == null) return;
        try { old.Visible = false; } catch (Exception) { }
        try { old.RemoveFromScene(); } catch (Exception) { }
    }
}
