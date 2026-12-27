using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// Native seats send a minimap target to the authority. Only the authority
// distributes it across the selected units and issues the movement command.
internal static class NativeMinimap
{
    static readonly Type Map = G.T("ZX.GUI.OMiniMap"), Unit = G.T("ZX.Entities.Unit");
    static readonly FieldInfo Area = G.F("ZX.GUI.OMiniMap::rectangle_0"),
        Team = G.F("ZX.Entities.ZXEntity::zxteamType_0");
    static readonly object Player = Enum.Parse(Team.FieldType, "Player");
    static readonly MethodInfo First = G.M("ZX.Components.CSelectable::smethod_2"),
        Travel = G.M("ZX.Commands.ZXCommand::smethod_2").MakeGenericMethod(G.T("ZX.Commands.Travel")),
        Distribute = G.M("Class54::method_64"), Controller = G.M("ZX.Entities.ZXEntity::method_2"),
        Target = G.M("ZX.Components.CCommandable::get_Target"),
        Issue = G.M("ZX.Commands.ZXCommand::method_19");

    internal static void Install(Harmony h)
    {
        if (!ReplayClock.Native || !ReplayClock.NativeSeat) return;
        // OnMouseRightDown contains an exception filter on GOG. Hook its
        // unfiltered virtual dispatcher, only for right clicks on OMiniMap.
        if (Area.FieldType != typeof(Rectangle) || !typeof(DXObject).IsAssignableFrom(Map))
            throw new InvalidOperationException("Unsupported native minimap layout");
        var mouse = AccessTools.Method(typeof(DXObject), "OnMouseDown", new[] { typeof(DXMouseState.TButton) });
        h.Patch(mouse, prefix: new HarmonyMethod(typeof(NativeMinimap), nameof(MouseDown)));
    }

    static bool PlayerEntity(DXEntity entity) => !entity.Disposed && Hud.ZXEntityType.IsInstanceOfType(entity)
        && Player.Equals(Team.GetValue(entity));

    static bool Inside(PointF point) => Math.Abs(point.X) <= 1000000 && Math.Abs(point.Y) <= 1000000 &&
        DXWorldGrid.ExistCell(DXWorldGrid.CellFromPoint(point));

    static bool MouseDown(DXObject __instance, DXMouseState.TButton __0, ref bool __result)
    {
        if (!ReplayClock.NativeSeat || __0 != DXMouseState.TButton.Right || !Map.IsInstanceOfType(__instance))
            return true;
        try
        {
            if (!Unit.IsInstanceOfType(First.Invoke(null, null))) return true;
            __result = true;
            if (Replay.Active || SimContext.InSim) return false;
            if (!Session.LockstepRunning || Session.OrdersOnHold) { Session.OrderHeld("minimap"); return false; }
            var pixel = DXMouseState.Current.WindowPosition;
            PointF local = __instance.PixelPointToObjectPoint(pixel, false);
            var scene = DXHelper_Point.ChangeCoordinates(local, __instance.InnerArea, (Rectangle)Area.GetValue(__instance));
            var world = DXWorldGrid.WorldPointFromScenePoint(scene);
            if (!Inside(world)) return false;

            // The main HUD can still be pointing at an enemy or building
            // under the minimap. Nothing from that target belongs here.
            var selected = Ownership.OwnOnly(Hud.SelectedEntities(), Session.Instance.Me);
            if (selected.Count == 0 || !selected.TrueForAll(PlayerEntity)) return false;
            if (selected.Count > AuthorityWire.NativeSelectionLimit)
            {
                Session.Instance.ShowNotice($"小地图移动未提交，单次最多选中 {AuthorityWire.NativeSelectionLimit} 个单位。", 3500);
                return false;
            }
            var input = new HudSnapshot {
                Selection = selected.Select(e => e.ID).ToArray(),
                CommandId = -1, MousePoint = world, MouseCell = DXWorldGrid.CellFromPoint(world),
                Extra = Replay.ModifierBits(), Flag = true
            };
            if (Feedback.OnRightClick(Hud.Current(), input)) input.Extra |= Feedback.Played;
            Session.Instance.QueueCommand(CmdKind.HudRightClick, input.Serialize());
        }
        catch (Exception ex)
        {
            // Never fall through to local method_19 on a capture error.
            Log.Error("Native minimap order capture failed", ex);
            Session.Instance?.ShowNotice("小地图移动未提交，请重新选择单位和目的地。", 3500);
        }
        return false;
    }

    // Flag is unused on ordinary right clicks. ReplayHud has already
    // installed the surviving selection, modifier bits and simulation RNG.
    // Reproduce OMiniMap's Travel lookup and native formation assignment;
    // do not run the main map's context-sensitive attack/default command.
    internal static bool Execute(object hud, HudSnapshot s)
    {
        if (!ReplayClock.Native || !s.Flag) return false;
        if (ReplayClock.NativeSeat || !Replay.Active || !SimContext.InSim) return true;
        if (s.CommandId != -1) return Reject(NativeDispatch.Reason.Refused);
        if (s.MouseEntity != 0 || !Inside(s.MousePoint)) return Reject(NativeDispatch.Reason.Target);
        if (s.Selection == null || s.Selection.Length == 0 || !Unit.IsInstanceOfType(First.Invoke(null, null)))
            return Reject(NativeDispatch.Reason.Selection);
        var selected = Hud.SelectedEntities();
        var requested = new HashSet<ulong>(s.Selection);
        if (selected.Count == 0 || !selected.TrueForAll(e => PlayerEntity(e) && requested.Contains(e.ID)))
            return Reject(NativeDispatch.Reason.Selection);

        var command = Travel.Invoke(null, null);
        Distribute.Invoke(hud, new object[] { command, s.MousePoint });
        command = Travel.Invoke(null, null);
        bool issued = false;
        foreach (var actor in selected)
        {
            if (actor.Disposed || !Hud.ZXEntityType.IsInstanceOfType(actor)) continue;
            var controller = Controller.Invoke(actor, null);
            if (controller == null) continue;
            Issue.Invoke(command, new[] { actor, Target.Invoke(controller, null) });
            issued = true;
        }
        if (!issued) NativeDispatch.Reject(NativeDispatch.Reason.Refused);
        return true;
    }

    static bool Reject(NativeDispatch.Reason reason)
    {
        NativeDispatch.Reject(reason);
        return true;
    }
}
