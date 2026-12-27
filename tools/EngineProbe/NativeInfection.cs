using System;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// The authority already sends Building.Infected. Replay only its lasting
// appearance. Attaching CInfected would run defeat, grid and population logic.
internal sealed class NativeInfection
{
    readonly DXEntity owner;
    readonly ulong id;
    DXObject tinted;
    float brightness, saturation;
    DXEntity smoke;
    ulong smokeId;
    DXObject art;
    float opacity;
    bool borrowed, pending, active;
    static int skipped;

    NativeInfection(DXEntity entity)
    {
        owner = entity;
        id = owner.ID;
    }

    static bool Live(DXEntity e, ulong key) => e != null && key != 0 && e.ID == key && !e.Disposed && e.InScene;
    static void Report(Exception error)
    {
        if (++skipped <= 3)
            Log.Warn("NATIVE INFECTION skipped: " + (error.InnerException ?? error).GetType().Name);
    }

    internal static void Update(ref NativeInfection view, DXEntity entity, bool infected, bool seeded)
    {
        if (!ReplayClock.NativeSeat || ReplayClock.TestSeat || SimContext.InSim || Driver.InTick) return;
        SimContext.EnterVisual();
        try
        {
            view ??= new NativeInfection(entity);
            if (!ReferenceEquals(view.owner, entity) || !Live(entity, view.id)) return;
            if (seeded) view.Adopt();
            view.active = infected;
            if (!infected)
            {
                view.Clear();
                if (!view.borrowed) view = null;
                return;
            }
            // Original visual defaults can be applied during scene attachment.
            // Match the engine's frame boundary and ignore a queued callback
            // if the same batch already cured or retired this building.
            if (!view.pending && (view.tinted == null || !ReferenceEquals(view.tinted, entity.SceneObject)))
            {
                view.pending = true;
                try { DXGame.Current.InvokeOnStartFrame(view.Tint); }
                catch { view.pending = false; throw; }
            }
            view.Show();
        }
        catch (Exception e) { Report(e); }
        finally { SimContext.ExitVisual(); }
    }

    // A seed save can already contain CInfected and its own smoke. Never
    // free that reference: the original component owns its removal. The
    // first checkpoint may even describe a building cured since the save.
    void Adopt()
    {
        var field = G.F("ZX.Components.CInfected::dxentityRef_0");
        foreach (var c in owner.Components)
        {
            if (!field.DeclaringType.IsInstanceOfType(c) || !ReferenceEquals(c.Entity, owner)) continue;
            tinted = owner.SceneObject;
            if (tinted != null)
            {
                brightness = tinted.Brightness + .1f;
                saturation = tinted.Saturation + .8f;
            }
            var reference = (DXEntityRef)field.GetValue(c);
            var effect = reference.Entity;
            if (Live(effect, reference.IDEntity) && effect.SceneObject != null &&
                !ReferenceEquals(effect, owner) && effect.Template?.ID == Template().ID)
            {
                smoke = effect;
                smokeId = effect.ID;
                art = effect.SceneObject;
                opacity = art.Opacity;
                borrowed = true;
            }
            break;
        }
    }

    static DXEntityTemplate Template() =>
        (DXEntityTemplate)G.M("GClass119+GClass127::smethod_28").Invoke(null, null);

    void Tint()
    {
        pending = false;
        try
        {
            if (!active || !Live(owner, id) || owner.SceneObject == null || ReferenceEquals(owner.SceneObject, tinted))
                return;
            tinted = owner.SceneObject;
            brightness = tinted.Brightness;
            saturation = tinted.Saturation;
            tinted.Brightness = brightness - .1f;
            tinted.Saturation = saturation - .8f;
        }
        catch (Exception e) { Report(e); }
    }

    bool Bound => Live(smoke, smokeId) && ReferenceEquals(smoke.SceneObject, art);

    void Show()
    {
        if (Bound)
        {
            if (borrowed) art.Opacity = opacity;
            return;
        }
        // Only the built-in, local smoke template is eligible. No model
        // or effect ID comes from the remote player or enters the actor table.
        var model = Template();
        if (model?.ClassType == null || Hud.ZXEntityType.IsAssignableFrom(model.ClassType))
            throw new InvalidOperationException("Unsupported infection smoke");
        var effect = DXEntityPool.New(model);
        try
        {
            effect.Position = owner.Position;
            effect.Size = owner.Size;
            effect.AddToScene();
            if (!Live(effect, effect.ID) || effect.Body != null || effect.SceneObject == null)
                throw new InvalidOperationException("Invalid infection smoke");
            effect.SceneObject.PixelVisibilityMode = (DXObject.TPixelVisibilityMode)2;
            effect.SceneObject.Editable = false;
            smoke = effect;
            smokeId = effect.ID;
            art = effect.SceneObject;
            borrowed = false;
        }
        catch { Release(effect); throw; }
    }

    static void Release(DXEntity effect)
    {
        if (effect.InScene) effect.RemoveFromScene();
        if (!effect.Disposed) DXEntityPool.Free(effect);
    }

    void Clear()
    {
        if (Bound)
        {
            if (borrowed) art.Opacity = 0;
            else Release(smoke);
        }
        if (tinted == null || !Live(owner, id) || !ReferenceEquals(owner.SceneObject, tinted)) return;
        foreach (var c in owner.Components)
            if (c is DXComponentDefaultVisualState defaults && ReferenceEquals(c.Entity, owner) &&
                defaults.TemplateConfiguration is { } style)
            {
                brightness = style.Brightness;
                saturation = style.Saturation;
                break;
            }
        tinted.Brightness = brightness;
        tinted.Saturation = saturation;
        tinted = null;
    }

    internal void Retire()
    {
        active = false;
        SimContext.EnterVisual();
        try { Clear(); }
        catch (Exception e) { Report(e); }
        finally { SimContext.ExitVisual(); }
    }
}
