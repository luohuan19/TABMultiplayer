using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

// Fire is a DXEntity, outside the regular ZXEntity stream. Its OnUpdate
// inflicts damage and spreads fire. Reuse only the fixed local project's
// drawing objects. No Fire, entity reference, body or component is created.
internal sealed class NativeFire
{
    const int Limit = 4096, Unchanged = ushort.MaxValue;
    const byte Glow = 1, Loop = 2, Follow = 4, Additive = 8, GlowAdd = 16, Fading = 32, Atlas = 64;
    const string Fire = "ZX.Entities.Fire", Fuel = "ZX.Components.CInflamable";
    static readonly Type FireType = G.T(Fire), FuelType = G.T(Fuel);
    static readonly FieldInfo Life = G.F("ZX.Components.CLife::int_0");
    static readonly Func<object, DXObject> Auxiliary = Get<DXObject>(G.F(Fire + "::dxobject_0"));
    static readonly Func<object, int> Begin = Get<int>(G.F(Fire + "::int_0")), Health = Get<int>(Life);
    static readonly Func<object, bool> Finished = Get<bool>(G.F(Fire + "::bool_0")),
        DisposeOnFinish = Get<bool>(G.F(Fire + "::bool_3"));
    static readonly Func<object, DXEntity> Referenced = Reference(Fuel), Attached = Reference(Fire);
    static readonly Func<DXEntity, int> Depth = BindDepth();
    [ThreadStatic] static DXEntity victim;
    [ThreadStatic] static bool burning;

    // Fire.OnUpdateSceneObject only copies GetZ() while in the game's
    // camera. A publishing process can leave that camera anywhere. Read the
    // original layer calculation directly, without running a scene update.
    static Func<DXEntity, int> BindDepth()
    {
        var m = typeof(DXEntity).GetMethod("GetZ", G.All, null, Type.EmptyTypes, null);
        if (m == null || m.IsStatic || m.ReturnType != typeof(int)) return null;
        return Delegate.CreateDelegate(typeof(Func<DXEntity, int>), m, false) as Func<DXEntity, int>;
    }

    static Func<object, T> Get<T>(FieldInfo field)
    {
        if (field == null) return _ => default; // optional DXVision timing fields
        if (field.IsStatic || field.FieldType != typeof(T))
            throw new MissingMemberException("Unsupported fire display field");
        var arg = Expression.Parameter(typeof(object));
        var load = Expression.Field(Expression.Convert(arg, field.DeclaringType), field);
        return Expression.Lambda<Func<object, T>>(load, arg).Compile();
    }

    // DXEntityRef.get_Entity can cache the resolved actor. Read a *copy*
    // of the struct, leaving authority references and fire timers untouched.
    static Func<object, DXEntity> Reference(string owner)
    {
        var f = G.F(owner + "::dxentityRef_0");
        var entity = f.FieldType.GetProperty("Entity", G.All);
        if (f.IsStatic || !f.FieldType.IsValueType || entity?.PropertyType != typeof(DXEntity))
            throw new MissingMemberException("Unsupported fire reference");
        var component = Expression.Parameter(typeof(object));
        var copy = Expression.Variable(f.FieldType);
        var get = Expression.Block(new[] { copy },
            Expression.Assign(copy, Expression.Field(Expression.Convert(component, f.DeclaringType), f)),
            Expression.Property(copy, entity));
        return Expression.Lambda<Func<object, DXEntity>>(get, component).Compile();
    }

    internal static bool Burning(DXEntity actor)
    {
        if (actor?.Components == null) return false;
        foreach (var c in actor.Components)
            if (FuelType.IsInstanceOfType(c) && ReferenceEquals(c.Entity, actor))
                return FireType.IsInstanceOfType(Referenced(c));
        return false;
    }

    internal static void Install(Harmony h)
    {
        var check = G.M(Fuel + "::get_IsBurning");
        if (check.ReturnType != typeof(bool) || check.IsStatic || check.GetParameters().Length != 0)
            throw new MissingMemberException("Unsupported fire status");
        h.Patch(check, prefix: new HarmonyMethod(typeof(NativeFire), nameof(Status)));
    }

    static bool Status(DXComponent __instance, ref bool __result)
    {
        if (victim == null || !ReferenceEquals(__instance.Entity, victim)) return true;
        __result = burning;
        return false;
    }

    internal readonly struct DeathScope : IDisposable
    {
        readonly DXEntity previous;
        readonly bool prior;
        internal DeathScope(DXEntity actor, bool value)
        {
            previous = victim;
            prior = burning;
            victim = actor;
            burning = value;
        }
        public void Dispose() { victim = previous; burning = prior; }
    }
    internal static DeathScope AtDeath(DXEntity actor, bool value) => new DeathScope(actor, value);

    static bool Corpse(DXEntity actor)
    {
        if (actor == null || !actor.InScene || actor.Disposed || actor.SceneObject == null ||
            actor.Components == null || !Hud.ZXEntityType.IsInstanceOfType(actor)) return false;
        bool dead = false, fuel = false;
        foreach (var c in actor.Components)
        {
            if (c == null || !ReferenceEquals(c.Entity, actor)) continue;
            if (Life.DeclaringType.IsInstanceOfType(c)) dead = Health(c) == 0;
            if (FuelType.IsInstanceOfType(c)) fuel = true;
        }
        return dead && fuel;
    }

    // During the terminal fade the original Fire.OnUpdate also changes
    // its attached corpse. Capture only the resulting drawing attributes.
    struct Tint
    {
        internal float Alpha, Saturation, Brightness;
        internal bool Safe => Alpha >= 0 && Alpha <= 1 && Math.Abs(Saturation) <= 16 && Math.Abs(Brightness) <= 16;
        internal Tint(DXObject o) { Alpha = o.Opacity; Saturation = o.Saturation; Brightness = o.Brightness; }
        internal bool Same(Tint t) => Alpha == t.Alpha && Saturation == t.Saturation && Brightness == t.Brightness;
        internal void Apply(DXObject o)
        {
            o.Opacity = Alpha;
            o.Saturation = Saturation;
            o.Brightness = Brightness;
        }
    }

    // Read the exact native visual start options after the game has chosen
    // them. The seat neither runs DXComponentClip.OnCreateSceneObject (which
    // can use DXRandom) nor selects a clip by a name or ID off the wire.
    static class Timing
    {
        internal static readonly Func<object, int> Delay = Get<int>(Field("_StartScriptDelay")),
            Initial = Get<int>(Field("_StartScriptStartingTime"));
        internal static readonly Func<object, float> Speed = Get<float>(Field("_StartScriptSpeed"));
        internal static readonly Func<object, bool> Repeat = Get<bool>(Field("_StartScriptLoop"));
        static FieldInfo Field(string name) => typeof(DXObject_ProjectClip).GetField(name, G.All);
    }

    struct Row
    {
        internal ulong Key;
        internal PointF Position;
        internal float Height;
        internal SizeF Size, Halo;
        internal float Opacity, Saturation, Brightness, Light, Speed;
        internal int Z, LightZ, Start, Offset, Delay;
        internal byte Flags, Options;
        internal float Angle, Contrast, Hue;
        internal int ColorArgb;
        internal ulong Actor, Model;
        internal Tint Fade;

        static bool Valid(SizeF s) => s.Width > 0 && s.Width <= 4096 && s.Height > 0 && s.Height <= 4096;
        internal bool Safe => Key != 0 && Flags <= 127 && Valid(Size) &&
            ((Flags & Atlas) == 0 || ((Flags & Loop) == 0 && Delay == 0 && Offset == 0 && Speed == 1 &&
             Options < 16 && (Options & 3) != 3 && Math.Abs(Angle) <= 1000000 &&
             Math.Abs(Contrast) <= 16 && Math.Abs(Hue) <= 3600)) &&
            ((Flags & Fading) == 0 || (Actor != 0 && Model != 0 && Fade.Safe)) &&
            Math.Abs(Position.X) <= 1000000 && Math.Abs(Position.Y) <= 1000000 && Math.Abs(Height) <= 4096 &&
            Opacity >= 0 && Opacity <= 1 && Math.Abs(Saturation) <= 16 && Math.Abs(Brightness) <= 16 &&
            Speed > 0 && Speed <= 32 &&
            Delay >= 0 && Delay <= 600000 && Offset >= 0 && Offset <= 86400000 &&
            ((Flags & Glow) != 0 ? Valid(Halo) && Light >= 0 && Light <= 1 : (Flags & GlowAdd) == 0);

        internal bool Same(in Row b) => Key == b.Key && Position == b.Position && Height == b.Height &&
            Size == b.Size && Halo == b.Halo && Opacity == b.Opacity && Light == b.Light && Speed == b.Speed &&
            Saturation == b.Saturation && Brightness == b.Brightness &&
            Z == b.Z && LightZ == b.LightZ && Start == b.Start && Offset == b.Offset && Delay == b.Delay &&
            Flags == b.Flags && Actor == b.Actor && Model == b.Model && Fade.Same(b.Fade) &&
            Options == b.Options && Angle == b.Angle && Contrast == b.Contrast && Hue == b.Hue && ColorArgb == b.ColorArgb;

        internal static Row Capture(DXEntity e)
        {
            var o = e.SceneObject;
            var row = new Row { Key = e.ID, Position = e.Position, Height = e.H, Size = o.Size,
                Opacity = o.Opacity, Saturation = o.Saturation, Brightness = o.Brightness,
                Start = Begin(e), Z = Depth != null && e.Template != null ? Depth(e) : o.Z, Speed = 1 };
            if (o.BlendMode == DXObject.TBlendMode.Add) row.Flags |= Additive;
            if (o is DXObject_ProjectClip clip)
            {
                if (clip.FollowGameSpeed) row.Flags |= Follow;
                if (Timing.Repeat(clip)) row.Flags |= Loop;
                row.Delay = Math.Max(0, Timing.Delay(clip));
                row.Offset = Math.Max(0, Timing.Initial(clip));
                float speed = Timing.Speed(clip);
                if (speed > 0) row.Speed = speed;
            }
            else if (e.Components != null)
            {
                foreach (var c in e.Components)
                {
                    if (!(c is DXComponentAtlasClip atlas) || !ReferenceEquals(atlas.Entity, e)) continue;
                    row.Flags |= Atlas;
                    row.Start = atlas.TimeAnimationStart;
                    if (atlas.FollowGameSpeed) row.Flags |= Follow;
                    else
                    {
                        // VirtualTimeInt has a machine-local origin. Preserve the age at
                        // this tick, including the engine's randomized loop phase.
                        row.Start = unchecked(row.Start + DXGame.Current.GameTimeInt - DXScene.Current.VirtualTimeInt);
                    }
                    row.Options = (byte)((atlas.Reverse == null ? 0 : atlas.Reverse.Value ? 2 : 1) |
                        (e.FlipX ? 4 : 0) | (e.FlipY ? 8 : 0));
                    row.Angle = e.Angle;
                    row.Contrast = o.Contrast;
                    row.Hue = o.HueRotation;
                    row.ColorArgb = o.ColorHue.ToArgb();
                    break;
                }
            }
            if (Auxiliary(e) is DXObject light && light.Scene != null && Valid(light.Size))
            {
                row.Flags |= Glow;
                if (light.BlendMode == DXObject.TBlendMode.Add) row.Flags |= GlowAdd;
                row.Halo = light.Size;
                row.Light = light.Opacity;
                row.LightZ = light.Z;
            }
            if (Finished(e) && DisposeOnFinish(e))
            {
                var actor = Attached(e);
                if (Corpse(actor) && actor.ID != 0 && actor.Template?.ID is ulong model && model != 0)
                {
                    row.Flags |= Fading;
                    row.Actor = actor.ID;
                    row.Model = model;
                    row.Fade = new Tint(actor.SceneObject);
                }
            }
            return row;
        }

        internal void Write(BinaryWriter w)
        {
            w.Write(Key); w.Write(Flags);
            w.Write(Position.X); w.Write(Position.Y); w.Write(Height);
            w.Write(Size.Width); w.Write(Size.Height); w.Write(Opacity); w.Write(Z);
            w.Write(Saturation); w.Write(Brightness);
            w.Write(Start); w.Write(Offset); w.Write(Delay); w.Write(Speed);
            if ((Flags & Atlas) != 0)
            {
                w.Write(Options); w.Write(Angle); w.Write(Contrast); w.Write(Hue); w.Write(ColorArgb);
            }
            if ((Flags & Fading) != 0)
            {
                w.Write(Actor); w.Write(Model);
                w.Write(Fade.Alpha); w.Write(Fade.Saturation); w.Write(Fade.Brightness);
            }
            if ((Flags & Glow) == 0) return;
            w.Write(Halo.Width); w.Write(Halo.Height); w.Write(Light); w.Write(LightZ);
        }

        internal static Row Read(BinaryReader r)
        {
            var row = new Row { Key = r.ReadUInt64(), Flags = r.ReadByte(),
                Position = new PointF(r.ReadSingle(), r.ReadSingle()), Height = r.ReadSingle(),
                Size = new SizeF(r.ReadSingle(), r.ReadSingle()), Opacity = r.ReadSingle(), Z = r.ReadInt32(),
                Saturation = r.ReadSingle(), Brightness = r.ReadSingle(),
                Start = r.ReadInt32(), Offset = r.ReadInt32(), Delay = r.ReadInt32(), Speed = r.ReadSingle() };
            if ((row.Flags & Atlas) != 0)
            {
                row.Options = r.ReadByte();
                row.Angle = r.ReadSingle();
                row.Contrast = r.ReadSingle();
                row.Hue = r.ReadSingle();
                row.ColorArgb = r.ReadInt32();
            }
            if ((row.Flags & Fading) != 0)
            {
                row.Actor = r.ReadUInt64();
                row.Model = r.ReadUInt64();
                row.Fade = new Tint { Alpha = r.ReadSingle(), Saturation = r.ReadSingle(), Brightness = r.ReadSingle() };
            }
            if ((row.Flags & Glow) != 0)
            {
                row.Halo = new SizeF(r.ReadSingle(), r.ReadSingle());
                row.Light = r.ReadSingle();
                row.LightZ = r.ReadInt32();
            }
            return row;
        }
    }

    List<Row> published = new(), next = new();
    readonly HashSet<ulong> ids = new();
    readonly Dictionary<ulong, Visual> active = new();
    readonly List<ulong> expired = new();
    readonly List<Visual> moving = new();
    bool seeded, change, retryFades;
    int skipped, shown;
    internal bool Moving => moving.Count != 0;

    internal static void WriteEmpty(BinaryWriter w) => w.Write((ushort)0);

    internal void Write(BinaryWriter w)
    {
        next.Clear();
        foreach (var e in DXGame.Current.EntitiesOfType(FireType))
        {
            if (e == null || e.Disposed || !e.InScene || e.SceneObject == null) continue;
            var row = Row.Capture(e);
            if (row.Safe) next.Add(row);
            if (next.Count == Limit) break;
        }
        bool same = next.Count != 0 && next.Count == published.Count;
        for (int i = 0; same && i < next.Count; i++) same = next[i].Same(published[i]);
        if (same) w.Write((ushort)Unchanged);
        else
        {
            (published, next) = (next, published);
            WriteCheckpoint(w);
        }
    }

    internal void WriteCheckpoint(BinaryWriter w)
    {
        w.Write((ushort)published.Count);
        foreach (var row in published) row.Write(w);
    }

    internal void Read(BinaryReader r, bool stale)
    {
        int n = r.ReadUInt16();
        change = n != Unchanged;
        if (!change)
        {
            if (!stale && (!seeded || next.Count == 0)) throw new InvalidDataException("Missing fire baseline");
            return;
        }
        if (n > Limit) throw new InvalidDataException("Excess native fire");
        ids.Clear();
        published.Clear();
        for (int i = 0; i < n; i++)
        {
            var row = Row.Read(r);
            if (!row.Safe || !ids.Add(row.Key)) throw new InvalidDataException("Invalid native fire");
            published.Add(row);
        }
        if (!stale) (published, next) = (next, published);
    }

    // The seed may already show a burning actor. Keep its inert simulation
    // objects untouched, but do not draw a second, frozen fire at that spot.
    static void HideSeed()
    {
        foreach (var e in DXGame.Current.EntitiesOfType(FireType))
            if (e != null && !e.Disposed && e.InScene)
            {
                if (e.SceneObject != null) e.SceneObject.Opacity = 0;
                if (Auxiliary(e) is DXObject glow) glow.Opacity = 0;
            }
    }

    internal void Apply()
    {
        moving.Clear();
        retryFades = true;
        if (!seeded) { HideSeed(); seeded = true; }
        if (!change)
        {
            foreach (var view in active.Values) view.BindFade();
            return;
        }
        expired.Clear();
        foreach (var pair in active)
            if (!ids.Contains(pair.Key))
            {
                pair.Value.Remove();
                expired.Add(pair.Key);
            }
        foreach (var id in expired) active.Remove(id);
        foreach (var row in next)
        {
            if (!active.TryGetValue(row.Key, out var view))
                active.Add(row.Key, view = new Visual());
            try
            {
                if (view.Update(row, ref shown)) moving.Add(view);
            }
            catch (Exception e) { Skip(view, e); }
        }
    }

    void Skip(Visual view, Exception e)
    {
        moving.Remove(view);
        view.Remove();
        if (++skipped <= 3) Log.Warn("NATIVE FIRE skipped: " + (e.InnerException ?? e).GetType().Name);
    }

    internal void Present(float t)
    {
        foreach (var view in moving) view.Place(t);
    }

    internal void Draw()
    {
        if (active.Count == 0) return;
        foreach (var view in active.Values)
        {
            try
            {
                // Actors and health arrive after effects. Retry on the first
                // draw only, even if a paused checkpoint is the last packet.
                if (retryFades) view.BindFade();
                view.Draw();
            }
            catch (Exception e) { Skip(view, e); }
        }
        retryFades = false;
    }

    // The GOG flame has no IDClip or IDImage. Use the native atlas and
    // frame selector from this one local template. Do not attach the
    // component: OnSceneAdded randomizes the phase, and OnUpdate may run
    // the entity's finish action. The authority has already done both.
    sealed class AtlasArt
    {
        readonly DXComponentAtlasClip.TTemplateConfiguration config;
        readonly DXAtlas atlas;
        readonly List<DXAtlasImageInfo> frames;

        static DXComponentAtlasClip.TTemplateConfiguration Find(DXEntityTemplate template)
        {
            if (template?.ComponentTemplateConfigurations == null) return null;
            foreach (var value in template.ComponentTemplateConfigurations.Values)
            {
                if (value is DXComponentAtlasClip.TTemplateConfiguration settings &&
                    (settings.Atlas != null || !string.IsNullOrEmpty(settings.File))) return settings;
            }
            return null;
        }

        internal AtlasArt(DXEntityTemplate template)
        {
            config = Find(template);
            if (config == null && DXProject.Current.EntityTemplates.TryGetValue(template.ID, out var project) &&
                project != null && !ReferenceEquals(template, project) && project.ClassType == FireType)
                config = Find(project);
            if (config == null || config.Duration <= 0)
                throw new MissingMemberException("Missing fire atlas configuration");
            atlas = config.Atlas ?? DXAtlas.GetAtlas(config.File);
            frames = atlas?.GetFrames(config.Name);
            if (atlas?.FullImage == null || frames == null || frames.Count == 0)
                throw new MissingMemberException("Missing fire atlas");
        }

        internal DXObject NewObject() => new DXObject { Image = atlas.FullImage };

        internal DXAtlasImageInfo Sample(int elapsed, bool? reverse)
        {
            float factor = config.GetFactorFrame(Math.Max(0, elapsed), reverse);
            return config.Loop ? atlas.GetFrameLooped(frames, factor) : atlas.GetFrame(frames, factor);
        }
    }

    sealed class Visual
    {
        static DXEntityTemplate template;
        static DXProjectImage halo;
        static bool haloChecked, missingReported;
        static AtlasArt art;
        DXAtlasImageInfo frame;
        int localStart, sampledAt;
        bool? reverse;
        DXObject body, glow;
        bool initialized;
        Row from, to;
        DXObject faded;
        DXEntity owner;
        Tint before;

        static DXProjectImage Halo()
        {
            if (haloChecked) return halo;
            haloChecked = true;
            try { halo = (DXProjectImage)G.M("GClass31+GClass40::smethod_47").Invoke(null, null); }
            catch (MissingMemberException) { } // Some builds omit this gallery accessor.
            // ID resolved from the same accessor on GOG. Never accept artwork IDs from a peer.
            return halo ??= DXProject.Current.ImageGalleryFromID(1333999397267061206UL);
        }

        internal void Draw()
        {
            if (body == null || (to.Flags & Atlas) == 0) return;
            int time = (to.Flags & Follow) != 0 ? DXGame.Current.GameTimeInt : DXScene.Current.VirtualTimeInt;
            if (frame != null && time == sampledAt) return;
            var image = art.Sample(unchecked(time - localStart), reverse);
            if (!ReferenceEquals(frame, image)) image.SetImageFor(body);
            frame = image;
            sampledAt = time;
        }

        internal void BindFade()
        {
            if (!initialized || to.Actor == 0) return;
            // A checkpoint may replace a matching seed corpse between
            // Apply and Draw. Never restore our tint onto a retired object.
            if (faded != null)
            {
                if (Bound()) return;
                faded = null;
                owner = null;
            }
            var actor = DXGame.Current.GetEntityByID(to.Actor);
            if (!Corpse(actor) || actor.Template?.ID != to.Model) return;
            owner = actor;
            faded = actor.SceneObject;
            before = new Tint(faded);
            to.Fade.Apply(faded);
        }

        bool Bound() => faded != null && owner.ID == to.Actor && owner.Template?.ID == to.Model &&
            ReferenceEquals(owner.SceneObject, faded) && Corpse(owner);

        void ReleaseFade()
        {
            if (Bound() && to.Fade.Same(new Tint(faded))) before.Apply(faded);
            faded = null;
            owner = null;
        }

        internal void Remove()
        {
            ReleaseFade();
            if (body?.Scene != null) body.RemoveFromScene();
            if (glow?.Scene != null) glow.RemoveFromScene();
            body = glow = null;
            frame = null;
            initialized = false;
        }

        DXObject Flame(in Row row)
        {
            template ??= (DXEntityTemplate)G.M("GClass119+GClass127::smethod_21").Invoke(null, null);
            if ((row.Flags & Atlas) != 0)
            {
                art ??= new AtlasArt(template);
                localStart = (row.Flags & Follow) != 0 ? row.Start :
                    unchecked(row.Start + DXScene.Current.VirtualTimeInt - DXGame.Current.GameTimeInt);
                return art.NewObject();
            }
            if (template.IDClip is ulong clip)
            {
                var o = DXProject.Current.GetDXObjectFromClip(clip, row.Size, 0);
                o.FollowGameSpeed = (row.Flags & Follow) != 0;
                return o;
            }
            if (template.IDImage is ulong image)
            {
                var o = new DXObject();
                DXProject.Current.ImageGalleryFromID(image).SetImageFor(o);
                return o;
            }
            throw new MissingMemberException("Unsupported native fire visual");
        }

        void ApplyBody(in Row row, bool create)
        {
            if (create)
            {
                try { body = Flame(row); }
                catch (Exception e)
                {
                    // A missing optional atlas must not suppress the light
                    // and corpse fade, or attach a blank rectangle.
                    if (!missingReported) Log.Warn("NATIVE FIRE image skipped: " + (e.InnerException ?? e).GetType().Name);
                    missingReported = true;
                    return;
                }
                body.InheritImageAttributes = false;
                if ((row.Flags & Additive) != 0) body.BlendMode = DXObject.TBlendMode.Add;
            }
            if (body == null) return;
            body.Size = row.Size;
            body.Z = row.Z;
            body.Opacity = row.Opacity;
            body.Saturation = row.Saturation;
            body.Brightness = row.Brightness;
            if ((row.Flags & Atlas) != 0)
            {
                bool? requested = (row.Options & 3) == 0 ? (bool?)null : (row.Options & 3) == 2;
                if (requested != reverse) frame = null;
                reverse = requested;
                body.FlipX = (row.Options & 4) != 0;
                body.FlipY = (row.Options & 8) != 0;
                body.Angle = row.Angle;
                body.Contrast = row.Contrast;
                body.HueRotation = row.Hue;
                body.ColorHue = Color.FromArgb(row.ColorArgb);
                Draw();
            }
        }

        internal bool Update(in Row row, ref int shown)
        {
            // Independent scene clocks can drift between updates. Only
            // translate their origins at creation, including a fresh seat.
            bool virtualClock = (row.Flags & (Atlas | Follow)) == Atlas;
            bool create = !initialized || (!virtualClock && row.Start != to.Start) ||
                ((row.Flags ^ to.Flags) & ~Fading) != 0 ||
                row.Delay != to.Delay || row.Offset != to.Offset || row.Speed != to.Speed;
            if (create) Remove();
            else if (faded != null && (row.Actor != to.Actor || row.Model != to.Model || !Bound())) ReleaseFade();
            from = create ? row : to;
            to = row;
            ApplyBody(row, create);
            if (create && (row.Flags & Glow) != 0)
            {
                try
                {
                    if (Halo() is DXProjectImage light)
                    {
                        glow = new DXObject { InheritImageAttributes = false };
                        light.SetImageFor(glow);
                        glow.ColorHue = Color.Orange;
                        if ((row.Flags & GlowAdd) != 0) glow.BlendMode = DXObject.TBlendMode.Add;
                    }
                }
                catch (Exception e)
                {
                    glow = null;
                    Log.Warn("NATIVE FIRE halo skipped: " + (e.InnerException ?? e).GetType().Name);
                }
            }
            if (glow != null)
            {
                glow.Size = row.Halo;
                glow.Z = row.LightZ;
                glow.Opacity = row.Light;
            }
            Place(1);
            if (create)
            {
                var scene = DXIsometricGridObject.Current;
                if (body != null) scene.AddObject(body);
                if (glow != null) scene.AddObject(glow);
                if (body is DXObject_ProjectClip animation)
                {
                    long age = Math.Max(0L, (long)DXGame.Current.GameTimeInt - row.Start);
                    int delay = (int)Math.Max(0L, row.Delay - age);
                    int offset = (int)Math.Min(86400000L, row.Offset + Math.Max(0L, age - row.Delay));
                    animation.StartScript(delay, (row.Flags & Loop) != 0, row.Speed, false, offset);
                }
                initialized = true;
                if (++shown == 1) Log.Info("NATIVE FIRE first=" + (body?.GetType().Name ?? "missing") +
                    " atlas=" + (frame != null) + " halo=" + (glow != null));
            }
            if (faded != null) to.Fade.Apply(faded);
            else BindFade();
            return from.Position != to.Position || from.Height != to.Height;
        }

        internal void Place(float t)
        {
            var p = t >= 1 ? to.Position : new PointF(from.Position.X + (to.Position.X - from.Position.X) * t,
                from.Position.Y + (to.Position.Y - from.Position.Y) * t);
            float h = t >= 1 ? to.Height : from.Height + (to.Height - from.Height) * t;
            var center = DXWorldGrid.ScenePointFromWorldPoint(p, h);
            if (body != null) body.Center = center;
            if (glow != null) glow.Center = center;
        }
    }
}
