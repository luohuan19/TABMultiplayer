using System;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

// A bonus, garrison or mercenary command identifies a position. By the
// time a second player's click executes the position can have a new owner.
internal static class NativeSlot
{
    static readonly Type Bonus = G.T("ZX.Commands.EntityBonusCreation");
    static readonly Type Extract = G.T("ZX.Commands.ExtractFromUnitHolderSlot");
    static readonly Type Hire = G.T("ZX.Commands.ContractMercenary");
    static readonly PropertyInfo Template = Bonus.GetProperty("EntityTemplate");
    const BindingFlags Access = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
    static readonly PropertyInfo Inn = Hire.GetProperty("Inn", Access);
    static readonly PropertyInfo Offer = Hire.GetProperty("EntityTemplate", Access);

    static bool Resolve(object command, ulong[] selected, out uint tag, out ulong id)
    {
        tag = 0;
        id = 0;
        if (command == null) return true;
        Type type = command.GetType();
        if (type != Bonus && type != Extract && type != Hire) return true;
        try
        {
            if (type == Bonus)
            {
                tag = NativePacket.BonusSlot;
                if (Template.GetValue(command) is DXEntityTemplate template)
                    id = template.ID;
            }
            else
            {
                if (selected == null || selected.Length != 1) return false;
                var owner = DXGame.Current.GetEntityByID(selected[0]);
                if (owner == null || owner.Disposed) return false;
                if (type == Hire)
                {
                    // The game resolves the inn itself. Check the actual
                    // building as well as the template behind the button.
                    tag = NativePacket.MercenarySlot;
                    if (ReferenceEquals(owner, Inn.GetValue(command)) &&
                        Offer.GetValue(command) is DXEntityTemplate offer)
                        id = offer.ID;
                }
                else
                {
                    tag = NativePacket.GarrisonSlot;
                    id = NativeGarrison.Occupant(owner, Hud.SlotOf(command));
                }
            }
            return id != 0;
        }
        // Resolving a slot that just disappeared can throw in the game's
        // property accessor. Never fall back to executing an unbound order.
        catch (TargetInvocationException) { return false; }
        catch (ArgumentOutOfRangeException) { return false; }
        catch (IndexOutOfRangeException) { return false; }
    }

    internal static bool Bind(object command, HudSnapshot input, ref byte[] data)
    {
        if (!Resolve(command, input.Selection, out uint tag, out ulong id)) return false;
        if (tag != 0) data = NativePacket.WithSlot(data, tag, id);
        return true;
    }

    // Before the map click there is no packet to bind. Read the same
    // template getter on both sides of a bonus list update. A disappeared
    // slot maps to zero, as it does when Bind rejects a stale click.
    internal static ulong PreviewBonusId(object command) =>
        command?.GetType() == Bonus && Resolve(command, null, out _, out ulong id) ? id : 0;

    internal static bool Matches(object command, HudSnapshot input)
    {
        // Modern journals include *rejected* clicks too. Replay the room's
        // rejection instead of executing a previously unbound hire. Only
        // explicit offline playback of pre-binding journals can opt out.
        if (ReplayClock.Benchmark && input.SlotTag == 0 &&
            Environment.GetEnvironmentVariable("TABMP_PROBE_LEGACY_SLOTS") == "1") return true;
        return Resolve(command, input.Selection, out uint tag, out ulong id) &&
               tag == input.SlotTag && id == input.SlotId;
    }
}
