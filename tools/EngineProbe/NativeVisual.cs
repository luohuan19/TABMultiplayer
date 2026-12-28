using System;
using System.Drawing;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using DXVision;
using TABMP.Game;
using static System.Linq.Expressions.Expression;

namespace TABMP.MP;

// One instance per lifetime, reused for successive authoritative samples OR for
// a private display replica. No simulation callbacks, orders or template
// writes. The owner deals with actor identity, pooling and component hooks.
internal sealed class NativeVisual
{
    // Arguments: entity, CBuildable present, veteran component present.
    internal static Action<DXEntity, bool, bool> EnsureComponents;

    // One-byte change mask. A turn takes five bytes. Animation time advances
    // locally from the last start time, so idle clips produce no network data.
    const int Turn = 1, State = 2, Health = 4, Clip = 8, Start = 16,
              Build = 32, Detail = 64, Full = 128;
    const int HasLife = 1, HasSprite = 2, Enabled = 4, FlipX = 8, FlipY = 16,
              Veteran = 32, HasBuild = 64, Constructing = 128, Repairing = 256,
              Upgraded = 512, Infected = 1024, PowerOff = 2048, Disabled = 4096,
              Connected = 8192, Bonus = 16384, Telescope = 32768;
    const int StructureFlags = HasBuild | Constructing | Repairing | Upgraded | Bonus;
    const int BuildingFlags = Infected | PowerOff | Disabled | Connected;

    // Each lifetime has exactly one locally verified model type. The type
    // selects the payload for bit 6, never a discriminator supplied by the
    // packet. Keep integer values and floating-point bit patterns intact.
    enum DetailKind : byte { None, Experience, Open, Charge, Attack, Delay, Quantity }

    // A signed zero is distinguishable in the transmitted IEEE-754 value.
    [StructLayout(LayoutKind.Explicit)]
    struct FloatBits
    {
        [FieldOffset(0)] internal float Number;
        [FieldOffset(0)] internal int Word;
    }

    static int Bits(float x) => new FloatBits { Number = x }.Word;

    struct Values
    {
        internal float Angle, Factor;
        internal int Flags, Life, Mode, Team, Relation;
        internal FloatBits Detail;
        internal int Action, SpriteAction, Duration, Start, Options, RotorFrame;
        internal bool DetailFlag; // attacking or quantity present
    }

    readonly DXEntity entity;
    readonly int allowed;
    readonly DetailKind detail;
    Values value;
    int mask = -1; // Never captured. Zero means an established but unchanged sample.
    bool received;
    object displaySprite;
    ConstructionTint construction;
    NativeInfection infection;

    // A cured seed still owns its original smoke. Keep watching for late
    // scene attachment until retirement. Ordinary cures drop the view.
    internal bool InfectedView => infection != null;
    internal void DrawInfection() => infection?.Draw();

    internal void Retire()
    {
        infection?.Retire();
        infection = null;
    }

    internal NativeVisual(DXEntity e)
    {
        entity = e ?? throw new ArgumentNullException(nameof(e));
        allowed = FlipX | FlipY;
        if (IsEntity(e)) allowed |= HasLife | HasSprite | Enabled;
        if (IsHuman(e))
        {
            allowed |= Veteran;
            detail = DetailKind.Experience;
        }
        if (IsStructure(e))
        {
            allowed |= StructureFlags;
            if (IsGate(e)) detail = DetailKind.Open;
        }
        if (IsBuilding(e))
        {
            allowed |= BuildingFlags;
            if (IsCenter(e)) allowed |= Telescope;
            if (IsShockingTower(e)) detail = DetailKind.Charge;
            else if (IsBallista(e)) detail = DetailKind.Attack;
        }
        if (IsDelayedTrap(e)) detail = DetailKind.Delay;
        else if (IsPickup(e)) detail = DetailKind.Quantity;
    }

    object Buildable()
    {
        if ((allowed & HasBuild) == 0) return null;
        var components = entity.Components;
        if (components != null)
            for (int i = 0; i < components.Count; i++)
                if (IsBuildable(components[i])) return components[i];
        return null;
    }

    internal bool Capture(bool full)
    {
        if (received) throw new InvalidOperationException("Cannot capture a display replica");
        // Compare all idle horde fields except facing in one pass and take
        // the live angle from that same read. Turning alone never requires
        // sampling every component a second time.
        if (!full && (mask == 0 || mask == Turn) && detail == DetailKind.None &&
            allowed == (HasLife | HasSprite | Enabled | FlipX | FlipY) &&
            Reader.SameExceptTurn(entity, ref value, out float angle))
        {
            if (Bits(angle) == Bits(value.Angle))
            {
                if (mask != 0) mask = 0;
                return false;
            }
            CheckAngle(angle);
            value.Angle = angle;
            mask = Turn;
            return true;
        }
        full |= mask < 0;
        Values v;
        if ((allowed & Enabled) != 0)
            Reader.Sample(entity, out v);
        else v = new Values { Angle = entity.Angle,
            Flags = (XFlip.Get(entity) ? FlipX : 0) | (YFlip.Get(entity) ? FlipY : 0) };
        if (detail != DetailKind.None || (allowed & HasBuild) != 0) CaptureSpecial(ref v);

        int changes = full ? Full | Required(v.Flags) : 0;
        if (Bits(v.Angle) != Bits(value.Angle)) changes |= Turn;
        if (v.Flags != value.Flags || v.Team != value.Team || v.Relation != value.Relation ||
            v.RotorFrame != value.RotorFrame)
            changes |= State | (Required(v.Flags) & ~Required(value.Flags));
        if ((v.Flags & HasLife) != 0 && v.Life != value.Life) changes |= Health;
        if ((v.Flags & HasSprite) != 0)
        {
            if (v.Start != value.Start) changes |= Start;
            if (v.Action != value.Action || v.SpriteAction != value.SpriteAction ||
                v.Duration != value.Duration || v.Options != value.Options) changes |= Clip;
        }
        if ((v.Flags & HasBuild) != 0 && (Bits(v.Factor) != Bits(value.Factor) || v.Mode != value.Mode)) changes |= Build;
        if (v.Detail.Word != value.Detail.Word || v.DetailFlag != value.DetailFlag) changes |= Detail;
        if (changes == 0) { mask = 0; return false; }
        Validate(v, changes);
        mask = changes;
        value = v;
        return true;
    }

    void CaptureSpecial(ref Values v)
    {
        if ((allowed & Veteran) != 0)
        {
            if (IsVeteran(entity)) v.Flags |= Veteran;
            v.Detail.Word = Xp.Get(entity);
        }
        else if (detail == DetailKind.Open) v.Detail.Word = GateOpen.Get(entity) ? 1 : 0;
        else if (detail == DetailKind.Charge) v.Detail.Number = TowerCharge.Get(entity);
        else if (detail == DetailKind.Attack)
        {
            v.DetailFlag = Attacking.Get(entity);
            v.Detail.Number = AttackFactor.Get(entity);
        }
        else if (detail == DetailKind.Delay) v.Detail.Word = Delay.Get(entity);
        else if (detail == DetailKind.Quantity)
        {
            int? quantity = Quantity.Get(entity);
            v.DetailFlag = quantity.HasValue;
            v.Detail.Word = quantity.GetValueOrDefault();
        }
        if ((allowed & HasBuild) != 0)
        {
            if (BuildingNow.Get(entity)) v.Flags |= Constructing;
            if (RepairNow.Get(entity)) v.Flags |= Repairing;
            if (Upgrade.Get(entity)) v.Flags |= Upgraded;
            object component = Buildable();
            if (component != null)
            {
                v.Flags |= HasBuild;
                if (IsBonus.Get(component)) v.Flags |= Bonus;
                v.Factor = Factor.Get(component);
                v.Mode = Mode.Get(component);
            }
        }
        if ((allowed & Infected) != 0)
        {
            if (HasEnergy.Get(entity)) v.Flags |= Connected;
            if (Infection.Get(entity)) v.Flags |= Infected;
            if (LowEnergy.Get(entity)) v.Flags |= PowerOff;
            if (ManualOff.Get(entity)) v.Flags |= Disabled;
        }
        if ((allowed & Telescope) != 0)
        {
            if (TelescopeEnabled.Get(entity)) v.Flags |= Telescope;
            var engine = RotatingEngine();
            if (engine != null) v.RotorFrame = RotorFrame.Get(engine);
        }
    }

    // The command center's cached engine is filled on scene attachment.
    // A checkpoint may reach the display earlier. Use only this lifetime's
    // own component, never a cached reference to a pooled center.
    DXComponent RotatingEngine()
    {
        var list = entity.Components;
        if (list != null)
            for (int i = 0; i < list.Count; i++)
            {
                var component = list[i];
                if (IsRotor(component) && ReferenceEquals(component.Entity, entity)) return component;
            }
        return null;
    }

    int Required(int flags) => State | Turn |
        ((flags & HasLife) != 0 ? Health : 0) |
        ((flags & HasSprite) != 0 ? Clip | Start : 0) |
        ((flags & HasBuild) != 0 ? Build : 0) |
        (detail != DetailKind.None ? Detail : 0);

    static void CheckAngle(float angle)
    {
        if (!(Math.Abs(angle) <= 1000000f)) throw new InvalidDataException("Invalid native facing");
    }

    void Validate(in Values v, int changes)
    {
        int fields = Required(v.Flags);
        if ((v.Flags & ~allowed) != 0 || (v.Flags & (HasBuild | Bonus)) == Bonus ||
            changes == 0 || (changes & ~(fields | Full)) != 0 ||
            ((changes & Full) != 0 && changes != (Full | fields)) ||
            (fields & ~Required(value.Flags) & ~changes) != 0)
            throw new InvalidDataException("Invalid native visual fields");
        if ((changes & Turn) != 0) CheckAngle(v.Angle);
        if ((changes & State) != 0 && (allowed & Enabled) != 0 &&
            (!Teams.Valid(v.Team) || !Relations.Valid(v.Relation)))
            throw new InvalidDataException("Invalid native allegiance");
        if ((changes & Health) != 0 && v.Life < 0)
            throw new InvalidDataException("Invalid native life");
        if ((changes & Detail) != 0)
        {
            if (detail == DetailKind.Experience && v.Detail.Word < 0)
                throw new InvalidDataException("Invalid native experience");
            if (detail == DetailKind.Open && (uint)v.Detail.Word > 1)
                throw new InvalidDataException("Invalid native gate state");
            if (detail == DetailKind.Charge && !(v.Detail.Number >= 0f && v.Detail.Number <= 1f))
                throw new InvalidDataException("Invalid native tower charge");
            if (detail == DetailKind.Attack && (float.IsNaN(v.Detail.Number) || float.IsInfinity(v.Detail.Number)))
                throw new InvalidDataException("Invalid ballista animation factor");
        }
        if ((changes & Clip) != 0 && (!AnimationIds.Valid(v.Action) ||
            !AnimationIds.Valid(v.SpriteAction) || v.Duration < 0 || v.Options > 7))
            throw new InvalidDataException("Invalid native animation");
        if ((changes & Build) != 0 && (!BuildModes.Valid(v.Mode) || !(v.Factor >= 0f && v.Factor <= 1f)))
            throw new InvalidDataException("Invalid native construction");
    }

    internal void Write(BinaryWriter w)
    {
        if (mask <= 0 || received) throw new InvalidOperationException("No captured visual changes");
        WriteCore(w, mask);
    }

    // Every published actor has a complete, validated sample, even if
    // its most recent delta was empty. Keep that delta intact for live seats.
    internal void WriteCheckpoint(BinaryWriter w)
    {
        if (mask < 0 || received) throw new InvalidOperationException("No captured visual baseline");
        WriteCore(w, Full | Required(value.Flags));
    }

    void WriteCore(BinaryWriter w, int mask)
    {
        w.Write((byte)mask);
        if ((mask & State) != 0)
        {
            w.Write((ushort)value.Flags);
            // Pair independent team and relationship indices, including
            // sparse or signed game IDs.
            if ((allowed & Enabled) != 0)
                w.Write((byte)(Teams.Index(value.Team) |
                    (Relations.Index(value.Relation) << 4)));
            if ((allowed & Telescope) != 0) w.Write(value.RotorFrame);
        }
        if ((mask & Turn) != 0) w.Write(value.Angle);
        if ((mask & Health) != 0) w.Write(value.Life);
        if ((mask & Clip) != 0)
        {
            w.Write((byte)AnimationIds.Index(value.Action));
            w.Write((byte)AnimationIds.Index(value.SpriteAction));
            w.Write((byte)value.Options);
            w.Write(value.Duration);
        }
        if ((mask & Start) != 0) w.Write(value.Start);
        if ((mask & Build) != 0)
        {
            w.Write((byte)BuildModes.Index(value.Mode));
            w.Write(value.Factor);
        }
        if ((mask & Detail) != 0)
        {
            if (detail == DetailKind.Attack || detail == DetailKind.Quantity) w.Write(value.DetailFlag);
            if (detail == DetailKind.Open) w.Write((byte)value.Detail.Word);
            else if (detail != DetailKind.Quantity || value.DetailFlag) w.Write(value.Detail.Word);
        }
    }

    internal void Read(BinaryReader r)
    {
        if (mask >= 0) throw new InvalidOperationException("Cannot update an authority entity");
        int changes = r.ReadByte();
        if (!received && (changes & Full) == 0) throw new InvalidDataException("Missing visual baseline");
        // An isolated turn cannot change an established baseline's fields.
        // Validate before touching the live entity or its last known angle.
        if (changes == Turn)
        {
            float angle = r.ReadSingle();
            CheckAngle(angle);
            Facing.Set(entity, angle);
            value.Angle = angle;
            return;
        }
        Values v = value;
        if ((changes & State) != 0)
        {
            v.Flags = r.ReadUInt16();
            if ((allowed & Enabled) != 0)
            {
                int pair = r.ReadByte();
                int team = pair & 15, relation = pair >> 4;
                if (team >= Teams.Length || relation >= Relations.Length)
                    throw new InvalidDataException("Unknown native allegiance");
                v.Team = Teams[team];
                v.Relation = Relations[relation];
            }
            if ((allowed & Telescope) != 0) v.RotorFrame = r.ReadInt32();
        }
        if ((changes & Turn) != 0) v.Angle = r.ReadSingle();
        if ((changes & Health) != 0) v.Life = r.ReadInt32();
        if ((changes & Clip) != 0)
        {
            v.Action = ReadId(r, AnimationIds);
            v.SpriteAction = ReadId(r, AnimationIds);
            v.Options = r.ReadByte();
            v.Duration = r.ReadInt32();
        }
        if ((changes & Start) != 0) v.Start = r.ReadInt32();
        if ((changes & Build) != 0)
        {
            v.Mode = ReadId(r, BuildModes);
            v.Factor = r.ReadSingle();
        }
        if ((changes & Detail) != 0)
        {
            if (detail == DetailKind.None) throw new InvalidDataException("Unexpected native visual detail");
            if (detail == DetailKind.Attack || detail == DetailKind.Quantity)
            {
                int bit = r.ReadByte();
                if (bit > 1) throw new InvalidDataException("Invalid native detail flag");
                v.DetailFlag = bit != 0;
            }
            if (detail == DetailKind.Open) v.Detail.Word = r.ReadByte();
            else v.Detail.Word = detail == DetailKind.Quantity && !v.DetailFlag ? 0 : r.ReadInt32();
        }
        Validate(v, changes);
        Apply(v, changes);
        value = v;
        received = true;
    }

    // The normal completion callback also grants production and triggers
    // notifications. Only reproduce its three scene writes. A newly attached
    // component's OnSceneAdded may still be queued during a catch-up burst.
    // For an existing save the original values are already in CBuildable.
    sealed class ConstructionTint
    {
        readonly DXObject scene;
        readonly float contrast;
        readonly Color hue;
        internal ConstructionTint(DXObject scene)
        {
            this.scene = scene;
            contrast = scene.Contrast;
            hue = scene.ColorHue;
        }

        internal static void Restore(DXObject scene, object builder, ConstructionTint before)
        {
            if (scene == null) return;
            bool captured = before != null && ReferenceEquals(scene, before.scene);
            scene.Contrast = captured ? before.contrast : (float)OriginalContrast.GetValue(builder);
            scene.Opacity = 1f;
            scene.ColorHue = captured ? before.hue : (Color)OriginalHue.GetValue(builder);
        }
    }

    void Apply(in Values v, int changes)
    {
        bool state = (changes & State) != 0;
        bool build = (v.Flags & HasBuild) != 0, veteran = (v.Flags & Veteran) != 0;
        object life = null, sprite = null;
        if ((changes & (State | Health)) != 0 && (allowed & HasLife) != 0)
        {
            life = LifeComponent(entity);
            if ((life != null) != ((v.Flags & HasLife) != 0))
                throw new InvalidDataException("Native life component mismatch");
        }
        if ((changes & (State | Clip | Start)) != 0 && (allowed & HasSprite) != 0)
        {
            sprite = SpriteComponent(entity);
            if ((sprite != null) != ((v.Flags & HasSprite) != 0))
                throw new InvalidDataException("Native sprite component mismatch");
        }
        // The template's default faction can differ from the actor's live
        // team. Install both fields before attaching display components and
        // before NativeOrders validates the controller for this same row.
        if (state && (allowed & Enabled) != 0)
        {
            bool recolor = life != null && Team.Get(entity) != v.Team;
            Team.Set(entity, v.Team);
            Relation.Set(entity, v.Relation);
            if (recolor && ReferenceEquals(((DXComponent)life).Entity, entity)) Meter.Refresh(life);
        }
        object builder = null;
        if ((changes & (State | Build)) != 0 && (allowed & (HasBuild | Veteran)) != 0)
        {
            builder = Buildable();
            if ((builder != null) != build || ((allowed & Veteran) != 0 && IsVeteran(entity) != veteran))
            {
                if (builder != null && !build)
                {
                    ConstructionTint.Restore(entity.SceneObject, builder, construction);
                    construction = null;
                }
                else if (builder == null && build && entity.SceneObject != null)
                    construction = new ConstructionTint(entity.SceneObject);
                EnsureComponents?.Invoke(entity, build, veteran);
                builder = Buildable();
                if ((builder != null) != build || ((allowed & Veteran) != 0 && IsVeteran(entity) != veteran))
                    throw new InvalidDataException("Missing native build or veteran component transition");
            }
        }
        // A state or build callback can replace a component. A plain
        // animation update can reuse the sprite validated above.
        if ((changes & (State | Clip | Start)) != 0)
            displaySprite = (changes & (State | Build)) != 0 && (v.Flags & HasSprite) != 0
                ? SpriteComponent(entity) : sprite;
        if ((changes & Turn) != 0) Facing.Set(entity, v.Angle);
        if ((changes & Health) != 0) Hp.Set(life, v.Life);
        if ((changes & Detail) != 0)
        {
            // The original draw and command-label paths read these fields.
            // Never invoke Gate.OnUpdate, physics rebuilds, or the tower's
            // target, damage and sound callbacks on a display replica.
            if (detail == DetailKind.Experience) Xp.Set(entity, v.Detail.Word);
            else if (detail == DetailKind.Open) GateOpen.Set(entity, v.Detail.Word != 0);
            else if (detail == DetailKind.Charge) TowerCharge.Set(entity, v.Detail.Number);
            else if (detail == DetailKind.Attack)
            {
                Attacking.Set(entity, v.DetailFlag);
                AttackFactor.Set(entity, v.Detail.Number);
            }
            else if (detail == DetailKind.Delay) Delay.Set(entity, v.Detail.Word);
            else if (detail == DetailKind.Quantity) Quantity.Set(entity, v.DetailFlag ? (int?)v.Detail.Word : null);
        }
        if ((changes & Clip) != 0) SetClip(displaySprite, in v);
        if ((changes & Start) != 0) StartTime.Set(displaySprite, v.Start);
        if ((changes & Build) != 0)
        {
            Factor.Set(builder, v.Factor);
            Mode.Set(builder, v.Mode);
        }
        if (!state) return;
        XFlip.Set(entity, (v.Flags & FlipX) != 0);
        YFlip.Set(entity, (v.Flags & FlipY) != 0);
        if ((allowed & Enabled) != 0) Active.Set(entity, (v.Flags & Enabled) != 0);
        if ((allowed & HasBuild) != 0)
        {
            if (builder != null) IsBonus.Set(builder, (v.Flags & Bonus) != 0);
            BuildingNow.Set(entity, (v.Flags & Constructing) != 0);
            RepairNow.Set(entity, (v.Flags & Repairing) != 0);
            Upgrade.Set(entity, (v.Flags & Upgraded) != 0);
        }
        if ((allowed & Infected) != 0)
        {
            bool infected = (v.Flags & Infected) != 0;
            bool seeded = !received && Infection.Get(entity);
            HasEnergy.Set(entity, (v.Flags & Connected) != 0);
            Infection.Set(entity, infected);
            LowEnergy.Set(entity, (v.Flags & PowerOff) != 0);
            ManualOff.Set(entity, (v.Flags & Disabled) != 0);
            if (infected || seeded || infection != null)
                NativeInfection.Update(ref infection, entity, infected, seeded);
        }
        if ((allowed & Telescope) != 0)
        {
            // OnUpdateSceneObject already swaps @Engine / @Telescope in
            // view. CRotatingEngine.method_3 samples the original frame
            // modulo the local atlas length. Never invoke its RNG-driven
            // update or Telescope.AfterTick on a display replica.
            TelescopeEnabled.Set(entity, (v.Flags & Telescope) != 0);
            var engine = RotatingEngine();
            if (engine != null) RotorFrame.Set(engine, v.RotorFrame);
        }
    }

    // CLife.OnSceneAdded styles the bar from the template's team, before
    // the first display packet. The scene callback only updates its value
    // and visibility. Repeat the original style-only step on a team change,
    // never a team setter, a life update or a scene/physics callback.
    static class Meter
    {
        static readonly Action<object> Restyle = Bind();
        static bool reported;

        internal static void Refresh(object life)
        {
            try { Restyle?.Invoke(life); }
            catch (Exception e) { Report(e); }
        }

        static void Report(Exception e)
        {
            if (reported) return;
            reported = true;
            Log.Warn("Native life bar style unavailable: " + e.GetType().Name);
        }

        static Action<object> Bind()
        {
            try
            {
                var type = G.T("ZX.Components.CLife");
                var bar = G.F("ZX.Components.CLife::oentityMeter_0");
                var style = G.M("ZX.Components.CLife::method_4");
                if (bar.IsStatic || bar.DeclaringType != type || bar.FieldType != G.T("ZX.GUI.OEntityMeter") ||
                    style.IsStatic || style.DeclaringType != type || style.GetParameters().Length != 0 ||
                    style.ReturnType != typeof(void))
                    throw new MissingMemberException("Unsupported life bar");
                var item = Parameter(typeof(object));
                var life = Convert(item, type);
                var present = ReferenceNotEqual(Field(life, bar), Constant(null, bar.FieldType));
                return Lambda<Action<object>>(IfThen(present, Call(life, style)), item).Compile();
            }
            catch (Exception e) { Report(e); return null; }
        }
    }

    // The original pure evaluator only reads the clip timing. Never call the
    // sprite's movement, animation transition, damage or completion callbacks.
    internal void Interpolate(int gameTime)
    {
        if (displaySprite == null || !received || value.Duration <= 0) return;
        if (!ReferenceEquals(displaySprite, SpriteComponent(entity)))
            throw new InvalidDataException("Native sprite changed outside its visual lifetime");
        int elapsed = unchecked(gameTime - value.Start);
        if (elapsed >= 0) Progress(displaySprite, elapsed);
    }

    // Explicit allowlist from the game name map, compiled once. All animation
    // members are accessed in-place on the nested SpriteAnimation value type.
    // No reflection arguments, boxing or component list copies on hot paths.
    const string ZX = "ZX.Entities.ZXEntity", Human = "ZX.Entities.Human",
                 Structure = "ZX.Entities.Structure", Building = "ZX.Entities.Building",
                 Gate = "ZX.Entities.Gate", ShockingTower = "ZX.Entities.ShockingTower",
                 Ballista = "ZX.Entities.Ballista", DelayedTrap = "ZX.Entities.TrapDelayable",
                 Pickup = "ZX.Entities.PickableItem",
                 Center = "ZX.Entities.CommandCenter", Rotor = "ZX.Components.CRotatingEngine",
                 Builder = "ZX.Components.CBuildable", Sprite = "ZX.Components.CSprite",
                 Animation = "ZX.Components.SpriteAnimation";
    static readonly FieldInfo ClipField = G.F(Sprite + "::spriteAnimation_0");
    static readonly FieldInfo OriginalContrast = G.F(Builder + "::float_2"), OriginalHue = G.F(Builder + "::color_0");
    static readonly Func<object, object> SpriteComponent = Component("csprite_0", Sprite);
    static readonly Func<object, object> LifeComponent = Component("clife_0", "ZX.Components.CLife");
    static readonly Func<object, bool> IsBuildable = TypeTest(G.T(Builder)), IsEntity = TypeTest(G.T(ZX)),
        IsCenter = TypeTest(G.T(Center)), IsRotor = TypeTest(G.T(Rotor)),
        IsGate = TypeTest(G.T(Gate)), IsShockingTower = TypeTest(G.T(ShockingTower)),
        IsBallista = TypeTest(G.T(Ballista)), IsDelayedTrap = TypeTest(G.T(DelayedTrap)), IsPickup = TypeTest(G.T(Pickup)),
        IsHuman = TypeTest(G.T(Human)), IsStructure = TypeTest(G.T(Structure)), IsBuilding = TypeTest(G.T(Building));
    static readonly Func<object, bool> IsVeteran = Getter(G.M(Human + "::get_IsVeteran"));
    static readonly EnumIds AnimationIds = new EnumIds("ZX.ZXAnimationType"), BuildModes = new EnumIds("ZX.ZXBuildMode"),
        Teams = new EnumIds("ZX.ZXTeamType", 16), Relations = new EnumIds("ZX.ZXRelationshipType", 16);
    static readonly Action<object, int> Progress = CompileProgress();
    static readonly Slot<float> Facing = new Slot<float>(typeof(DXEntity).GetField("_Angle", G.All));
    static readonly Slot<bool> XFlip = new Slot<bool>(typeof(DXEntity).GetProperty("FlipX", G.All));
    static readonly Slot<bool> YFlip = new Slot<bool>(typeof(DXEntity).GetProperty("FlipY", G.All));
    static readonly Slot<bool> Active = FieldSlot<bool>(ZX, "bool_0"),
        TelescopeEnabled = FieldSlot<bool>(Center, "bool_11"),
        GateOpen = FieldSlot<bool>(Gate, "bool_6"),
        Attacking = FieldSlot<bool>(Ballista, "bool_11"),
        BuildingNow = FieldSlot<bool>(Structure, "bool_2"), RepairNow = FieldSlot<bool>(Structure, "bool_3"),
        IsBonus = FieldSlot<bool>(Builder, "bool_0"), HasEnergy = FieldSlot<bool>(Building, "bool_6"),
        Upgrade = FieldSlot<bool>(Structure, "bool_4"), Infection = FieldSlot<bool>(Building, "bool_7"),
        LowEnergy = FieldSlot<bool>(Building, "bool_8"), ManualOff = FieldSlot<bool>(Building, "bool_9");
    static readonly Slot<int> Team = FieldSlot<int>(ZX, "zxteamType_0"),
        RotorFrame = FieldSlot<int>(Rotor, "int_1"),
        Delay = FieldSlot<int>(DelayedTrap, "int_2"),
        Relation = FieldSlot<int>(ZX, "zxrelationshipType_0"),
        Hp = FieldSlot<int>("ZX.Components.CLife", "int_0"),
        Xp = FieldSlot<int>(Human, "int_3"), Mode = FieldSlot<int>(Builder, "zxbuildMode_0"),
        StartTime = FieldSlot<int>(Sprite, "int_1");
    static readonly Slot<int?> Quantity = FieldSlot<int?>(Pickup, "nullable_1");
    static readonly FieldInfo ActionId = CheckedField<int>(Animation, "zxanimationType_0"),
        SpriteId = CheckedField<int>(Animation, "zxanimationType_1"), Duration = CheckedField<int>(Animation, "int_0"),
        Reverse = CheckedField<bool>(Animation, "bool_0"), Return = CheckedField<bool>(Animation, "bool_1"),
        Loop = CheckedField<bool>(Animation, "bool_2");
    static readonly Slot<float> Factor = FieldSlot<float>(Builder, "float_0"),
        AttackFactor = FieldSlot<float>(Ballista, "float_0"),
        TowerCharge = FieldSlot<float>(ShockingTower, "float_0");
    delegate void UpdateClip(object component, in Values value);
    static readonly UpdateClip SetClip = CompileClip();

    // Write the six allowlisted fields in place with a single typed cast.
    // The remaining animation state belongs to the local renderer.
    static UpdateClip CompileClip()
    {
        var component = Parameter(typeof(object));
        var sprite = Variable(G.T(Sprite));
        var clip = Field(sprite, ClipField);
        var value = Parameter(typeof(Values).MakeByRefType());
        Expression SetId(FieldInfo slot, string name)
        {
            var field = Field(clip, slot);
            return Assign(field, Convert(Field(value, name), field.Type));
        }
        Expression SetOption(FieldInfo slot, int bit) =>
            Assign(Field(clip, slot),
                NotEqual(And(Field(value, nameof(Values.Options)), Constant(bit)), Constant(0)));
        var body = Block(new[] { sprite }, Assign(sprite, Convert(component, sprite.Type)),
            SetId(ActionId, nameof(Values.Action)), SetId(SpriteId, nameof(Values.SpriteAction)),
            Assign(Field(clip, Duration), Field(value, nameof(Values.Duration))),
            SetOption(Reverse, 1), SetOption(Return, 2), SetOption(Loop, 4));
        return Lambda<UpdateClip>(body, component, value).Compile();
    }

    delegate void CaptureEntity(DXEntity source, out Values target);
    delegate bool CompareEntity(DXEntity source, ref Values known, out float angle);
    static readonly (CaptureEntity Sample, CompareEntity SameExceptTurn) Reader = CompileSample();

    // All ZX entities (including the entire horde) use one compiled read
    // instead of a separate cast and delegate invocation per field. Read
    // current component references each time: a pooled life component or
    // replaced animation must be visible on the very next sample. The
    // temporaries belong to this call, never to a shared worker buffer.
    static (CaptureEntity, CompareEntity) CompileSample()
    {
        var source = Parameter(typeof(DXEntity));
        var target = Parameter(typeof(Values).MakeByRefType());
        var actor = Variable(G.T(ZX));
        var life = Variable(G.T("ZX.Components.CLife"));
        var sprite = Variable(G.T(Sprite));
        var clip = Field(sprite, ClipField);
        var flags = Field(target, nameof(Values.Flags));
        Expression Bit(Expression test, int bit) => Condition(test, Constant(bit), Constant(0));
        Expression Store(string member, Expression read) => Assign(Field(target, member), read);
        Expression Match(string member, Expression read) => Equal(Field(target, member), read);
        Expression Id(FieldInfo slot) => Convert(Field(clip, slot), typeof(int));
        var variables = new[] { actor, life, sprite };
        var getActor = Assign(actor, Convert(source, actor.Type));
        var getLife = Assign(life, Field(actor, G.F(ZX + "::clife_0")));
        var getSprite = Assign(sprite, Field(actor, G.F(ZX + "::csprite_0")));
        var hasLife = ReferenceNotEqual(life, Constant(null, life.Type));
        var hasSprite = ReferenceNotEqual(sprite, Constant(null, sprite.Type));
        var angle = MakeMemberAccess(source, Facing.Member);
        var team = Convert(MakeMemberAccess(actor, Team.Member), typeof(int));
        var relation = Convert(MakeMemberAccess(actor, Relation.Member), typeof(int));
        var hp = MakeMemberAccess(life, Hp.Member);
        var visible = Or(Bit(MakeMemberAccess(actor, Active.Member), Enabled),
            Or(Bit(MakeMemberAccess(source, XFlip.Member), FlipX),
               Bit(MakeMemberAccess(source, YFlip.Member), FlipY)));
        var duration = Field(clip, Duration);
        var start = MakeMemberAccess(sprite, StartTime.Member);
        var options = Or(Bit(Field(clip, Reverse), 1),
            Or(Bit(Field(clip, Return), 2), Bit(Field(clip, Loop), 4)));
        var body = Block(variables,
            Assign(target, Default(typeof(Values))),
            getActor,
            Store(nameof(Values.Angle), angle),
            Store(nameof(Values.Team), team),
            Store(nameof(Values.Relation), relation),
            Assign(flags, visible),
            getLife,
            IfThen(hasLife, Block(
                Assign(flags, Or(flags, Constant(HasLife))),
                Store(nameof(Values.Life), hp))),
            getSprite,
            IfThen(hasSprite, Block(
                Assign(flags, Or(flags, Constant(HasSprite))),
                Store(nameof(Values.Action), Id(ActionId)),
                Store(nameof(Values.SpriteAction), Id(SpriteId)),
                Store(nameof(Values.Duration), duration),
                Store(nameof(Values.Start), start),
                Store(nameof(Values.Options), options))));
        // Only dereference live components. Missing or newly attached
        // components take the full reader so presence changes are encoded.
        var facing = Parameter(typeof(float).MakeByRefType());
        Expression matching = Match(nameof(Values.Flags), Or(visible, Constant(HasLife | HasSprite)));
        matching = And(matching, Match(nameof(Values.Team), team));
        matching = And(matching, Match(nameof(Values.Relation), relation));
        matching = And(matching, Match(nameof(Values.Life), hp));
        matching = And(matching, Match(nameof(Values.Start), start));
        matching = And(matching, Match(nameof(Values.Action), Id(ActionId)));
        matching = And(matching, Match(nameof(Values.SpriteAction), Id(SpriteId)));
        matching = And(matching, Match(nameof(Values.Duration), duration));
        matching = And(matching, Match(nameof(Values.Options), options));
        var same = Block(variables, getActor, Assign(facing, angle), getLife, getSprite,
            AndAlso(And(hasLife, hasSprite), matching));
        return (Lambda<CaptureEntity>(body, source, target).Compile(),
            Lambda<CompareEntity>(same, source, target, facing).Compile());
    }

    static Slot<T> FieldSlot<T>(string type, string name) => new Slot<T>(CheckedField<T>(type, name));

    static FieldInfo CheckedField<T>(string type, string name)
    {
        var field = G.F(type + "::" + name);
        Type expected = name == "zxbuildMode_0" ? G.T("ZX.ZXBuildMode") :
            name == "zxteamType_0" ? G.T("ZX.ZXTeamType") :
            name == "zxrelationshipType_0" ? G.T("ZX.ZXRelationshipType") :
            name == "zxanimationType_0" || name == "zxanimationType_1" ? G.T("ZX.ZXAnimationType") : typeof(T);
        if (field.IsStatic || field.IsInitOnly || field.FieldType != expected)
            throw new MissingMemberException("Unsupported native visual field: " + type + "." + name);
        return field;
    }

    sealed class Slot<T>
    {
        internal readonly MemberInfo Member;
        internal readonly Func<object, T> Get;
        internal readonly Action<object, T> Set;

        internal Slot(MemberInfo member)
        {
            if (member == null) throw new MissingMemberException("Missing native visual field");
            Member = member;
            var obj = Parameter(typeof(object));
            var input = Parameter(typeof(T));
            var target = Convert(obj, member.DeclaringType);
            var field = MakeMemberAccess(target, member);
            bool numeric = field.Type.IsEnum && typeof(T) == typeof(int);
            if (!numeric && field.Type != typeof(T)) throw new MissingMemberException("Unexpected visual field type");
            Get = Lambda<Func<object, T>>(numeric ? Convert(field, typeof(T)) : field, obj).Compile();
            Set = Lambda<Action<object, T>>(Assign(field, numeric ? Convert(input, field.Type) : input), obj, input).Compile();
        }
    }

    static Func<object, object> Component(string name, string type)
    {
        var obj = Parameter(typeof(object));
        var field = G.F(ZX + "::" + name);
        if (field.FieldType != G.T(type)) throw new MissingMemberException("Unexpected visual component type");
        return Lambda<Func<object, object>>(Field(Convert(obj, field.DeclaringType), field), obj).Compile();
    }

    static Func<object, bool> TypeTest(Type type)
    {
        var obj = Parameter(typeof(object));
        return Lambda<Func<object, bool>>(TypeIs(obj, type), obj).Compile();
    }

    static Func<object, bool> Getter(MethodInfo method)
    {
        var obj = Parameter(typeof(object));
        return Lambda<Func<object, bool>>(Call(Convert(obj, method.DeclaringType), method), obj).Compile();
    }

    static Action<object, int> CompileProgress()
    {
        var obj = Parameter(typeof(object));
        var elapsed = Parameter(typeof(int));
        var sprite = Convert(obj, ClipField.DeclaringType);
        var eval = Call(Field(sprite, ClipField), G.M(Animation + "::method_0"), elapsed);
        return Lambda<Action<object, int>>(Assign(Field(sprite, G.F(Sprite + "::float_0")), eval), obj, elapsed).Compile();
    }

    // The one-byte wire index need not match the numeric game ID. Preserve
    // sparse or negative values and reject indices missing from the local build.
    sealed class EnumIds
    {
        readonly int[] ids;
        readonly short[] indices;
        readonly int min;

        internal EnumIds(string type, int maxCount = 256)
        {
            Array values = Enum.GetValues(G.T(type));
            if (values.Length == 0 || values.Length > maxCount)
                throw new InvalidDataException("Unsupported visual enum: " + type);
            ids = new int[values.Length];
            for (int i = 0; i < ids.Length; ++i) ids[i] = System.Convert.ToInt32(values.GetValue(i));
            Array.Sort(ids);
            // Reverse lookup once for the common dense range. Use the same
            // binary search for aliases and keep sparse outliers bounded.
            min = ids[0];
            long span = 1L + ids[ids.Length - 1] - min;
            indices = new short[(int)Math.Min(256L, span)];
            for (int i = 0; i < indices.Length; ++i)
                indices[i] = (short)Array.BinarySearch(ids, min + i);
        }

        internal int Length => ids.Length;
        internal int this[int index] => ids[index];

        internal int Index(int id)
        {
            uint i = unchecked((uint)(id - min));
            return i < indices.Length ? indices[i] : Array.BinarySearch(ids, id);
        }

        internal bool Valid(int id) => Index(id) >= 0;
    }

    static int ReadId(BinaryReader r, EnumIds ids)
    {
        int index = r.ReadByte();
        if (index >= ids.Length) throw new InvalidDataException("Unknown native visual ID");
        return ids[index];
    }
}
