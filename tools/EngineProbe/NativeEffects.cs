using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// Read before retiring the previous frame's actors. A fatal blow and an
// actor's removal can be in the same tick. Projectiles are DXEntity, not
// ZXEntity, so they have their own small, self-contained in-flight snapshot.
// No damage, projectile target, command or arbitrary template is accepted.
internal sealed class NativeEffects
{
    const int Limit = 4096;
    const string Missile = "ZX.Entities.Proyectile";
    const string Flash = "ZX.Components.CShotEffect";
    static readonly Type MissileType = G.T(Missile), FlashType = G.T(Flash);
    static readonly Type DefaultStyle = typeof(DXEntity).Assembly.GetType("DXVision.DXComponentDefaultVisualState");
    static readonly object[] Models = Values("ZX.ZXProyectileType",
        "Arrow", "TestBall", "Missile", "Venom", "BigArrow", "Grenade");
    static readonly object[] Causes = Values("ZX.ZXDamageType",
        "None", "Shot", "Arrow", "Fire", "ZombieClaw", "ZombieVenom", "Melee", "Shock", "Water");
    static readonly object[] Explosions = Values("ZX.ZXExplosionType", "WoodMedium", "StoneMedium",
        "BloodMedium", "FireMedium", "Venom", "Debris", "MachineGun", "ExplosionSmallFire",
        "ExplosionInfectedCapsule", "WoodBig", "StoneBig", "WoodAndStoneBig");
    static object[] Values(string type, params string[] names) =>
        Array.ConvertAll(names, name => Enum.Parse(G.T(type), name));

    // Keep the per-projectile and per-draw paths free of boxing. In
    // particular, both current and previous poses are written every draw.
    sealed class Slot<T>
    {
        internal readonly Func<object, T> Get;
        internal readonly Action<object, T> Set;
        internal Slot(FieldInfo f)
        {
            bool model = typeof(T) == typeof(byte) && f?.FieldType == G.T("ZX.ZXProyectileType");
            if (f == null || f.IsStatic || f.IsInitOnly || (!model && f.FieldType != typeof(T)))
                throw new MissingMemberException("Missing native effect field");
            var instance = Expression.Parameter(typeof(object));
            var value = Expression.Parameter(typeof(T));
            var field = Expression.Field(Expression.Convert(instance, f.DeclaringType), f);
            Get = Expression.Lambda<Func<object, T>>(Expression.Convert(field, typeof(T)), instance).Compile();
            Set = Expression.Lambda<Action<object, T>>(
                Expression.Assign(field, Expression.Convert(value, f.FieldType)), instance, value).Compile();
        }
    }

    static readonly byte[] ModelIds = Array.ConvertAll(Models, value => Convert.ToByte(value));
    static readonly Slot<byte> Model = new(G.F(Missile + "::zxproyectileType_0"));
    static readonly Slot<PointF> Origin = new(G.F(Missile + "::pointF_0")),
        Destination = new(G.F(Missile + "::pointF_1")), Previous = new(typeof(DXEntity).GetField("_LastPosition", G.All));
    static readonly Slot<float> Speed = new(G.F(Missile + "::float_2")),
        LastHeight = new(G.F(Missile + "::float_14")), Height = new(typeof(DXEntity).GetField("_H", G.All));
    static readonly Slot<int> Direction = new(G.F(Flash + "::int_1"));
    static readonly Slot<bool> Suppressed = new(G.F(Flash + "::bool_1"));
    static readonly Func<DXComponent, DXObject>
        Light = ReadLight("dxobject_0"), Secondary = ReadLight("dxobject_1");
    static Func<DXComponent, DXObject> ReadLight(string name)
    {
        var source = Expression.Parameter(typeof(DXComponent));
        var field = Expression.Field(Expression.Convert(source, FlashType), G.F(Flash + "::" + name));
        return Expression.Lambda<Func<DXComponent, DXObject>>(field, source).Compile();
    }
    static readonly MethodInfo Rent = typeof(DXEntity).Assembly.GetType("DXVision.DXPool", true)
        .GetMethod("New", G.All, null, Type.EmptyTypes, null).MakeGenericMethod(MissileType);
    static readonly MethodInfo Release = G.M(Missile + "::method_3"),
        Aim = G.M(Flash + "::method_3"), Restart = G.M(Flash + "::method_8"),
        Wound = G.M("Class47::smethod_3"), Fatal = G.M("Class47::smethod_4"),
        Flinch = G.M("ZX.Components.CLife::method_3", typeof(float)),
        Explosion = G.M("Class47::smethod_6"), Shake = G.M("Class47::smethod_8"),
        OnActor = G.M("Class47::smethod_7", G.T("ZX.ZXExplosionType"), typeof(DXEntity), typeof(SizeF)),
        Demolition = G.M("Class47::smethod_9", G.T("ZX.ZXExplosionType"), typeof(DXEntity), typeof(bool)),
        Impact = G.M("Class47::smethod_1");
    // Fixed local art used by Proyectile and TABMP.Sim.HitEffects.
    static readonly MethodInfo[] ImpactArt = {
        G.M("GClass119+GClass127::smethod_8"), G.M("GClass119+GClass127::smethod_10"),
        G.M("GClass119+GClass127::smethod_11")
    };
    static volatile NativeEffects publisher;
    static bool remoteHits;
    [ThreadStatic] static int nested;
    [ThreadStatic] static NativeEffects playing;
    [ThreadStatic] static Point? hitCell;

    enum Kind : byte { Wound, Fatal, Explosion, Demolition, Shake, Impact, OnActor, Flinch, Spark }
    struct Effect
    {
        internal Kind Kind;
        internal byte Style;
        internal ulong Actor;
        internal Point Cell;
        internal PointF Pos;
        internal SizeF Size, Bounds;
        internal float Amount;
        internal bool Option;
        internal int Range;
    }
    struct Flight
    {
        internal ulong Key;
        internal byte Style;
        internal PointF From, To, Pos;
        internal float Speed, Height, Angle, Opacity;
    }
    struct Burst
    {
        internal ulong Actor;
        internal uint Serial;
        internal int Angle;
        internal byte Flags;
    }
    struct Motion
    {
        internal DXEntity Entity;
        internal PointF From, To;
        internal float FromH, ToH;
    }

    readonly bool publishing;
    readonly List<Effect> pending = new(), received = new();
    readonly List<Flight> flights = new();
    readonly List<Burst> flashes = new();
    // Only unresolved targets can be born later in this same packet.
    readonly List<Burst> waitingFlashes = new();
    readonly List<Effect> waitingEffects = new();
    // Count bounds each set independently. A projectile key can equal the
    // firing actor's ID. Keep both validated sets until expiry in Mirror.
    readonly HashSet<ulong> flightIds = new(), flashIds = new();
    readonly List<ulong> expired = new();
    readonly Dictionary<ulong, (DXComponent light, uint serial)> firing = new();
    readonly Dictionary<ulong, DXEntity> replicas = new();
    readonly List<Motion> moving = new();
    readonly NativeFire fire = new();
    readonly List<Decoration> decorations = new();
    long observed, finished, sparks, offCamera;
    internal bool Moving => moving.Count != 0 || fire.Moving;
    readonly Dictionary<ulong, (DXComponent light, uint serial)> started = new();
    readonly object[] art = new object[ImpactArt.Length];
    delegate DXEntity ImpactPlayer(DXEntityTemplate template, PointF pos, SizeF size, float height, bool option, int range);
    readonly ImpactPlayer playImpact;
    readonly Action<DXEntity, object> playWound, playFatal;
    readonly Action<DXComponent, float> playFlinch;
    readonly Action<DXComponent, int> aimFlash;
    uint serial;
    long last = -1, emitted, launched, triggered, skipped, remoteDraws;

    static bool IsHitLeaf(MethodInfo method)
    {
        var args = method.GetParameters();
        return method.IsStatic && method.ReturnType == typeof(void) && args.Length == 2 &&
            args[0].ParameterType == typeof(DXEntity) && args[1].ParameterType == G.T("ZX.ZXDamageType");
    }

    internal static void Install(Harmony h, bool publishing)
    {
        publisher = null;
        remoteHits = publishing && Environment.GetEnvironmentVariable("TABMP_PROBE_REMOTE_HITS") == "1" &&
            ModInfo.Build?.Id == "gog" && ModInfo.Build.Md5 == ModInfo.ExpectedExeMd5 &&
            IsHitLeaf(Wound) && IsHitLeaf(Fatal);
        if (!publishing)
        {
            NativeFire.Install(h);
            var create = G.M("Class47::smethod_0");
            if (create.ReturnType != typeof(DXEntity) || !create.IsStatic)
                throw new MissingMemberException("Unsupported native impact factory");
            h.Patch(create, postfix: new HarmonyMethod(typeof(NativeEffects), nameof(Created)));
            return;
        }
        void Hook(MethodInfo method, string name, bool wrapper = false) =>
            h.Patch(method, prefix: new HarmonyMethod(typeof(NativeEffects), name),
                finalizer: wrapper ? new HarmonyMethod(typeof(NativeEffects), nameof(Unwrap)) : null);
        // Let the normal visual scope enter first. The finalizer still
        // restores the local RNG/ID scope if the prefix skips the draw.
        h.Patch(Wound, prefix: new HarmonyMethod(typeof(NativeEffects), nameof(Hurt)) { priority = Priority.Last });
        h.Patch(Fatal, prefix: new HarmonyMethod(typeof(NativeEffects), nameof(Death)) { priority = Priority.Last });
        // The caller calculates damage. This leaf only adds the horizontal
        // vibration clip to an actor's scene object and its visual children.
        Hook(Flinch, nameof(Vibrate));
        Hook(Explosion, nameof(Blast), true);
        Hook(OnActor, nameof(ActorBlast), true);
        Hook(Demolition, nameof(Demolish), true);
        Hook(Impact, nameof(Contact));
        Hook(Shake, nameof(Tremor));
        // The actual flash can start in the next start-frame queue. Watch
        // that visual callback, never replay the shooting command or watcher.
        h.Patch(Restart, postfix: new HarmonyMethod(typeof(NativeEffects), nameof(Fired)));
    }

    internal NativeEffects(bool publishing)
    {
        this.publishing = publishing;
        for (int i = 0; i < art.Length; i++) art[i] = ImpactArt[i].Invoke(null, null);
        if (publishing) publisher = this;
        else
        {
            // Bind only on a seat, after the game's visual hooks are installed.
            playImpact = (ImpactPlayer)Delegate.CreateDelegate(typeof(ImpactPlayer), Impact, false);
            playWound = BindHit(Wound);
            playFatal = BindHit(Fatal);
            playFlinch = BindComponent<float>(Flinch);
            aimFlash = BindComponent<int>(Aim);
            // A projectile present in the seed is replaced by the first
            // authority snapshot. Even a seed's shot must not keep moving.
            var seed = new List<DXEntity>(DXGame.Current.EntitiesOfType(MissileType));
            foreach (var e in seed) if (e.InScene) Release.Invoke(e, null);
        }
    }

    // The installed game supplies the enum and component types. Unbox
    // the existing cause once per call without constructing an object[]
    // or boxing the animation strength/angle for each hit in a volley.
    static Action<DXEntity, object> BindHit(MethodInfo method)
    {
        var actor = Expression.Parameter(typeof(DXEntity));
        var cause = Expression.Parameter(typeof(object));
        var call = Expression.Call(method, actor, Expression.Convert(cause, Causes[0].GetType()));
        return Expression.Lambda<Action<DXEntity, object>>(call, actor, cause).Compile();
    }

    static Action<DXComponent, T> BindComponent<T>(MethodInfo method)
    {
        var component = Expression.Parameter(typeof(DXComponent));
        var value = Expression.Parameter(typeof(T));
        var call = Expression.Call(Expression.Convert(component, method.DeclaringType), method, value);
        return Expression.Lambda<Action<DXComponent, T>>(call, component, value).Compile();
    }

    static bool Bounded(PointF p) => Math.Abs(p.X) < 1000000 && Math.Abs(p.Y) < 1000000;
    static bool Valid(in Effect item)
    {
        switch (item.Kind)
        {
            case Kind.Wound:
            case Kind.Fatal:
                return item.Actor != 0 && item.Style < Causes.Length;
            case Kind.Flinch:
                return item.Actor != 0 && item.Style == 0 && Math.Abs(item.Amount) <= 256f;
            case Kind.Demolition:
                return item.Actor != 0 && item.Style < Explosions.Length;
            case Kind.OnActor:
                return item.Actor != 0 && item.Style < Explosions.Length &&
                    item.Size.Width >= 0 && item.Size.Width <= 256 && item.Size.Height >= 0 && item.Size.Height <= 256;
            case Kind.Shake:
                return (uint)item.Cell.X < 4096 && (uint)item.Cell.Y < 4096 &&
                    item.Amount >= 0 && item.Amount <= 256;
            case Kind.Spark:
                return (uint)item.Cell.X < 4096 && (uint)item.Cell.Y < 4096 && Bounded(item.Pos) &&
                    item.Style <= 2 && item.Size.Width > 0 && item.Size.Width <= 256 &&
                    item.Size.Height > 0 && item.Size.Height <= 256 &&
                    item.Amount >= 0 && item.Amount <= 65536 &&
                    (item.Style != 0 || (item.Bounds.Width >= 0 && item.Bounds.Width <= 4096 &&
                     item.Bounds.Height >= 0 && item.Bounds.Height <= 4096));
            case Kind.Explosion:
            case Kind.Impact:
                return Bounded(item.Pos) && item.Size.Width >= 0 && item.Size.Width <= 256 &&
                    item.Size.Height >= 0 && item.Size.Height <= 256 && Math.Abs(item.Amount) <= 65536 &&
                    (item.Kind == Kind.Explosion ? item.Style < Explosions.Length :
                        item.Style < ImpactArt.Length && item.Range >= 0 && item.Range <= 360);
            default: return false;
        }
    }

    bool Push(Effect item)
    {
        lock (pending)
        {
            if (pending.Count >= Limit || !Valid(item)) { skipped++; return false; }
            if (item.Kind == Kind.Spark)
            {
                sparks++;
                if (item.Style == 0) offCamera++;
            }
            pending.Add(item);
            return true;
        }
    }

    // These two GOG leaves only create local artwork. The damage, death
    // and lightning beam run in their callers. Preserve the original on
    // any capture failure, including an unsupported cause or a full queue.
    bool DrawLocally(Effect item)
    {
        if (!Push(item) || !remoteHits || !ReplayClock.Native || ReplayClock.NativeSeat ||
            !ReplayClock.Optimize || !SimContext.InVisual) return true;
        System.Threading.Interlocked.Increment(ref remoteDraws);
        return false;
    }
    static bool Hurt(DXEntity __0, object __1) => publisher?.DrawLocally(new Effect {
        Kind = Kind.Wound, Actor = __0?.ID ?? 0, Style = Code(Causes, __1) }) ?? true;
    static bool Death(DXEntity __0, object __1) => publisher?.DrawLocally(new Effect {
        Kind = Kind.Fatal, Actor = __0?.ID ?? 0, Style = Code(Causes, __1), Option = NativeFire.Burning(__0) }) ?? true;
    static void Vibrate(DXComponent __instance, float __0) => publisher?.Push(new Effect {
        Kind = Kind.Flinch, Actor = __instance.Entity?.ID ?? 0, Amount = __0 });
    static byte Code(object[] values, object value) => unchecked((byte)Array.IndexOf(values, value));
    static void Blast(object __0, PointF __1, SizeF __2, float __3, out bool __state)
    {
        __state = true;
        if (nested++ == 0) publisher?.Push(new Effect { Kind = Kind.Explosion,
            Style = Code(Explosions, __0), Pos = __1, Size = __2, Amount = __3 });
    }
    static void Demolish(object __0, DXEntity __1, bool __2, out bool __state)
    {
        __state = true;
        if (nested++ == 0) publisher?.Push(new Effect { Kind = Kind.Demolition,
            Style = Code(Explosions, __0), Actor = __1?.ID ?? 0, Option = __2 });
    }
    static void ActorBlast(object __0, DXEntity __1, SizeF __2, out bool __state)
    {
        __state = true;
        if (nested++ == 0) publisher?.Push(new Effect { Kind = Kind.OnActor,
            Style = Code(Explosions, __0), Actor = __1?.ID ?? 0, Size = __2 });
    }
    static void Unwrap(bool __state) { if (__state) nested--; }
    static void Tremor(Point __0, float __1) => publisher?.Push(new Effect {
        Kind = Kind.Shake, Cell = __0, Amount = __1 });

    // The private HitEffects finalizer has already checked the target,
    // damage and eligible shooter. If the authority sees this cell, tag
    // only its original spawn. Otherwise publish geometry and let each
    // visible seat draw the same effect without advancing server RNG.
    internal static bool CapturingHits => publisher != null;

    internal readonly struct HitScope : IDisposable
    {
        readonly Point? previous;
        readonly bool active;
        internal HitScope(Point cell)
        {
            previous = hitCell;
            active = true;
            hitCell = cell;
        }
        public void Dispose() { if (active) hitCell = previous; }
    }

    internal static void HiddenHit(Point cell, RectangleF area, SizeF size, float halfHeight) =>
        publisher?.Push(new Effect { Kind = Kind.Spark, Cell = cell, Pos = area.Location, Bounds = area.Size,
            Size = size, Amount = halfHeight });

    static void Contact(DXEntityTemplate __0, PointF __1, SizeF __2, float __3, bool __4, int __5)
    {
        var source = publisher;
        if (nested != 0 || source == null || __0 == null) return;
        for (byte i = 0; i < source.art.Length; i++)
            if (ReferenceEquals(source.art[i], __0))
            {
                bool spark = hitCell.HasValue && i != 0 && __4 && __5 == 180;
                source.Push(new Effect { Kind = spark ? Kind.Spark : Kind.Impact, Style = i,
                    Cell = hitCell.GetValueOrDefault(), Pos = __1, Size = __2, Amount = __3, Option = __4, Range = __5 });
                return;
            }
    }
    static void Fired(DXComponent __instance)
    {
        var source = publisher;
        ulong id = __instance.Entity?.ID ?? 0;
        if (source == null || id == 0) return;
        lock (source.pending)
        {
            if (source.firing.Count >= Limit && !source.firing.ContainsKey(id)) { source.skipped++; return; }
            if (++source.serial == 0) source.serial++;
            source.firing[id] = (__instance, source.serial);
        }
    }

    static bool Valid(in Flight shot) =>
        shot.Key != 0 && shot.Style < Models.Length && Bounded(shot.From) && Bounded(shot.To) &&
        Bounded(shot.Pos) && shot.Speed > 0 && shot.Speed < 1000000 && Math.Abs(shot.Height) < 1000000 &&
        Math.Abs(shot.Angle) <= 1000000 && shot.Opacity >= 0 && shot.Opacity <= 1;

    void Sample()
    {
        flights.Clear();
        foreach (var e in DXGame.Current.EntitiesOfType(MissileType))
        {
            if (!e.InScene || e.Disposed || e.SceneObject == null) continue;
            if (flights.Count == Limit) { skipped++; break; }
            var shot = new Flight {
                Key = e.ID, Style = unchecked((byte)Array.IndexOf(ModelIds, Model.Get(e))),
                From = Origin.Get(e), To = Destination.Get(e),
                Speed = Speed.Get(e), Pos = e.Position, Height = Height.Get(e),
                Angle = e.SceneObject.Angle, Opacity = e.SceneObject.Opacity
            };
            if (Valid(shot)) flights.Add(shot); else skipped++;
        }
        flashes.Clear();
        expired.Clear();
        foreach (var pair in firing)
        {
            var c = pair.Value.light;
            if (c.Entity == null || c.Entity.Disposed || !c.Entity.InScene || c.Entity.ID != pair.Key ||
                !(Light(c) is DXObject light)) { expired.Add(pair.Key); continue; }
            int angle = Direction.Get(c);
            bool paused = light.Animation.Paused;
            if (paused) expired.Add(pair.Key);
            if (angle < -360 || angle > 360) { skipped++; continue; }
            flashes.Add(new Burst { Actor = pair.Key, Serial = pair.Value.serial,
                Angle = angle, Flags = (byte)((paused ? 1 : 0) | (Suppressed.Get(c) ? 2 : 0)) });
        }
        foreach (ulong id in expired) firing.Remove(id);
    }

    internal static void WriteEmpty(BinaryWriter w, long tick)
    {
        if (tick < 0) throw new InvalidDataException("Invalid effect baseline");
        w.Write((ushort)0);
        w.Write((ushort)0);
        w.Write((ushort)0);
        NativeFire.WriteEmpty(w);
    }

    // A projectile can remain in flight indefinitely while paused. Use the
    // already published pose, without resampling the world or consuming any
    // subsequent muzzle, hit or death events from the live publisher.
    internal void WriteCheckpoint(BinaryWriter w, long tick)
    {
        lock (pending)
        {
            if (!publishing || tick < 0 || tick != last)
                throw new InvalidDataException("Invalid effect checkpoint");
            WriteFlights(w);
            WriteFlashes(w, true);
            w.Write((ushort)0);
            fire.WriteCheckpoint(w);
        }
    }

    void WriteFlights(BinaryWriter w)
    {
        w.Write((ushort)flights.Count);
        foreach (var s in flights)
        {
            w.Write(s.Key); w.Write(s.Style);
            w.Write(s.From.X); w.Write(s.From.Y); w.Write(s.To.X); w.Write(s.To.Y);
            w.Write(s.Speed); w.Write(s.Pos.X); w.Write(s.Pos.Y);
            w.Write(s.Height); w.Write(s.Angle); w.Write(s.Opacity);
        }
    }

    void WriteFlashes(BinaryWriter w, bool checkpoint)
    {
        w.Write((ushort)flashes.Count);
        foreach (var f in flashes)
        {
            w.Write(f.Actor); w.Write(f.Serial); w.Write((short)f.Angle);
            // The ongoing shot started before this seat returned. Send its
            // serial in the existing paused form so the first live packet
            // cannot start it again. Never change the published animation.
            w.Write((byte)(checkpoint ? f.Flags | 1 : f.Flags));
        }
    }

    internal void Write(BinaryWriter w, long tick)
    {
        if (!publishing || tick != last + 1) throw new InvalidDataException("Invalid effect publication");
        lock (pending)
        {
            Sample();
            WriteFlights(w);
            WriteFlashes(w, false);
            w.Write((ushort)pending.Count);
            foreach (var effect in pending)
            {
                w.Write((byte)effect.Kind);
                if (effect.Kind == Kind.Shake)
                {
                    w.Write(effect.Cell.X); w.Write(effect.Cell.Y); w.Write(effect.Amount);
                    continue;
                }
                w.Write((byte)(effect.Kind == Kind.Fatal && effect.Option ? effect.Style | 128 : effect.Style));
                if (effect.Kind == Kind.Explosion || effect.Kind == Kind.Impact || effect.Kind == Kind.Spark)
                {
                    w.Write(effect.Pos.X); w.Write(effect.Pos.Y);
                    w.Write(effect.Size.Width); w.Write(effect.Size.Height); w.Write(effect.Amount);
                    if (effect.Kind == Kind.Impact) { w.Write(effect.Option); w.Write(effect.Range); }
                    if (effect.Kind == Kind.Spark)
                    {
                        w.Write((ushort)effect.Cell.X); w.Write((ushort)effect.Cell.Y);
                        if (effect.Style == 0) { w.Write(effect.Bounds.Width); w.Write(effect.Bounds.Height); }
                    }
                }
                else
                {
                    w.Write(effect.Actor);
                    if (effect.Kind == Kind.Demolition) w.Write(effect.Option);
                    if (effect.Kind == Kind.Flinch) w.Write(effect.Amount);
                    if (effect.Kind == Kind.OnActor) { w.Write(effect.Size.Width); w.Write(effect.Size.Height); }
                }
            }
            fire.Write(w);
            emitted += pending.Count;
            pending.Clear();
            last = tick;
        }
        Report();
    }

    static int Count(BinaryReader r)
    {
        int n = r.ReadUInt16();
        if (n > Limit) throw new InvalidDataException("Excess native effects");
        return n;
    }

    static Effect Parse(BinaryReader r)
    {
        var e = new Effect { Kind = (Kind)r.ReadByte() };
        if (e.Kind == Kind.Shake)
        {
            e.Cell = new Point(r.ReadInt32(), r.ReadInt32()); e.Amount = r.ReadSingle();
        }
        else
        {
            e.Style = r.ReadByte();
            if (e.Kind == Kind.Fatal)
            {
                e.Option = (e.Style & 128) != 0;
                e.Style &= 127;
            }
            if (e.Kind == Kind.Explosion || e.Kind == Kind.Impact || e.Kind == Kind.Spark)
            {
                e.Pos = new PointF(r.ReadSingle(), r.ReadSingle());
                e.Size = new SizeF(r.ReadSingle(), r.ReadSingle()); e.Amount = r.ReadSingle();
                if (e.Kind == Kind.Spark)
                {
                    e.Cell = new Point(r.ReadUInt16(), r.ReadUInt16());
                    if (e.Style == 0) e.Bounds = new SizeF(r.ReadSingle(), r.ReadSingle());
                }
            }
            else e.Actor = r.ReadUInt64();
            if (e.Kind == Kind.Flinch) e.Amount = r.ReadSingle();
            if (e.Kind == Kind.OnActor) e.Size = new SizeF(r.ReadSingle(), r.ReadSingle());
            if (e.Kind == Kind.Demolition || e.Kind == Kind.Impact)
            {
                int flag = r.ReadByte();
                if (flag > 1) throw new InvalidDataException("Invalid effect flag");
                e.Option = flag != 0;
                if (e.Kind == Kind.Impact) e.Range = r.ReadInt32();
            }
        }
        if (!Valid(e)) throw new InvalidDataException("Invalid native effect");
        return e;
    }

    internal void Read(BinaryReader r, long tick)
    {
        if (publishing || tick < 0 || (last >= 0 && tick > last + 1) || SimContext.InSim || Driver.InTick)
            throw new InvalidDataException("Invalid native effects boundary");
        flights.Clear();
        flightIds.Clear();
        for (int i = Count(r); i > 0; i--)
        {
            var s = new Flight {
                Key = r.ReadUInt64(), Style = r.ReadByte(),
                From = new PointF(r.ReadSingle(), r.ReadSingle()), To = new PointF(r.ReadSingle(), r.ReadSingle()),
                Speed = r.ReadSingle(), Pos = new PointF(r.ReadSingle(), r.ReadSingle()),
                Height = r.ReadSingle(), Angle = r.ReadSingle(), Opacity = r.ReadSingle()
            };
            if (!Valid(s) || !flightIds.Add(s.Key)) throw new InvalidDataException("Invalid native projectile");
            flights.Add(s);
        }
        flashes.Clear();
        flashIds.Clear();
        for (int i = Count(r); i > 0; i--)
        {
            var f = new Burst { Actor = r.ReadUInt64(), Serial = r.ReadUInt32(),
                Angle = r.ReadInt16(), Flags = r.ReadByte() };
            if (f.Actor == 0 || f.Serial == 0 || f.Angle < -360 || f.Angle > 360 || f.Flags > 3 ||
                !flashIds.Add(f.Actor)) throw new InvalidDataException("Invalid native shot");
            flashes.Add(f);
        }
        received.Clear();
        for (int i = Count(r); i > 0; i--) received.Add(Parse(r));
        fire.Read(r, tick <= last);
        if (tick <= last) return;
        last = tick;
        waitingFlashes.Clear();
        waitingEffects.Clear();
        SimContext.EnterVisual();
        try
        {
            Mirror();
            fire.Apply();
            AdvanceDecorations();
            PlayEffects(received, true);
        }
        finally { SimContext.ExitVisual(); }
        Report();
    }

    // Keep fatal hits on the outgoing actors. Retry only missing identities
    // after Spawn has attached this tick's actors and applied their state.
    // A draw may contain many ticks, so never carry this work into Draw.
    internal void ActorsReady()
    {
        if (waitingFlashes.Count == 0 && waitingEffects.Count == 0) return;
        if (SimContext.InSim || Driver.InTick) throw new InvalidDataException("Invalid effect retry boundary");
        SimContext.EnterVisual();
        try
        {
            ShowFlashes(waitingFlashes, false);
            PlayEffects(waitingEffects, false);
        }
        finally
        {
            SimContext.ExitVisual();
            waitingFlashes.Clear();
            waitingEffects.Clear();
        }
    }

    void PlayEffects(List<Effect> items, bool defer)
    {
        var prior = playing;
        playing = this;
        try
        {
            foreach (var effect in items)
            {
                try { Play(effect, defer); }
                catch (Exception ex) { Missing(ex); }
            }
        }
        finally { playing = prior; }
    }

    void ShowFlashes(List<Burst> items, bool defer)
    {
        foreach (var f in items)
        {
            try { Show(f, defer); }
            catch (Exception ex) { Missing(ex); }
        }
    }

    void Mirror()
    {
        moving.Clear();
        foreach (var s in flights)
        {
            if (!replicas.TryGetValue(s.Key, out var e))
            {
                // Local DXPool identity only. Wire keys never enter the
                // game's global entity table and never become target refs.
                e = (DXEntity)Rent.Invoke(null, null);
                Model.Set(e, ModelIds[s.Style]);
                Origin.Set(e, s.From); Destination.Set(e, s.To); Speed.Set(e, s.Speed);
                e.Position = s.From;
                Height.Set(e, s.Height);
                e.AddToScene();
                replicas.Add(s.Key, e);
                launched++;
            }
            else if (Model.Get(e) != ModelIds[s.Style])
                throw new InvalidDataException("Changed native projectile model");
            else if (e.Position != s.Pos || Height.Get(e) != s.Height)
                moving.Add(new Motion { Entity = e, From = e.Position, To = s.Pos,
                    FromH = Height.Get(e), ToH = s.Height });
            if (!e.InScene || e.Disposed || e.Body != null || e.SceneObject == null)
                throw new InvalidDataException("Invalid local projectile scene");
            Pose(e, s.Pos, s.Height);
            e.SceneObject.Angle = s.Angle;
            e.SceneObject.Opacity = s.Opacity;
        }
        expired.Clear();
        foreach (var pair in replicas)
            if (!flightIds.Contains(pair.Key))
            {
                Release.Invoke(pair.Value, null);
                expired.Add(pair.Key);
            }
        foreach (ulong id in expired) replicas.Remove(id);

        ShowFlashes(flashes, true);
        expired.Clear();
        foreach (var pair in started)
            if (!flashIds.Contains(pair.Key))
            {
                var c = pair.Value.light;
                if (c?.Entity?.ID == pair.Key && c.Entity.InScene) Pause(c);
                expired.Add(pair.Key);
            }
        foreach (ulong id in expired) started.Remove(id);
    }

    // The stock sprite and its shadow interpolate against LastPosition and
    // LastH. Supply one already sampled point so neither can extrapolate.
    static void Pose(DXEntity e, PointF p, float height)
    {
        e.Position = p;
        Previous.Set(e, p);
        Height.Set(e, height);
        LastHeight.Set(e, height);
    }

    internal void Draw()
    {
        fire.Draw();
        if (decorations.Count == 0) return;
        SimContext.EnterVisual();
        try { AdvanceDecorations(); }
        finally { SimContext.ExitVisual(); }
    }

    // Class47 creates short-lived, standalone atlas effects for both
    // position and actor hits. In a regular game Entity_EventOnUpdate
    // calls Finish once the clip expires. A native seat never updates
    // entities. Recover just this lifetime for objects this viewer made,
    // without ticking the entity or any of its components.
    struct Decoration
    {
        internal DXEntity Entity;
        internal DXEntityTemplate Template;
        internal DXComponentAtlasClip Clip;
        internal ulong Id;
        internal DXObject Scene;
        internal int Start;
        internal long CreatedAt;
    }

    static void Created(DXEntityTemplate __0, DXEntity __result)
    {
        var view = playing;
        if (view == null || view.publishing || __0 == null || __result == null ||
            __result.GetType() != typeof(DXEntity) || __result.Disposed || __result.ID == 0 ||
            !ReferenceEquals(__result.Template, __0) || __result.Body != null || __result.Components == null) return;
        var clip = EffectClip(__result);
        if (clip == null) return;
        view.decorations.Add(new Decoration { Entity = __result, Template = __0, Id = __result.ID,
            Clip = clip, CreatedAt = view.last });
        view.observed++;
    }

    // Audited GOG impact templates contain one atlas clip and an optional
    // visual style. A modded template with extra behaviour is not ours.
    static DXComponentAtlasClip EffectClip(DXEntity entity)
    {
        DXComponentAtlasClip result = null;
        if (entity.Components == null) return null;
        foreach (var c in entity.Components)
        {
            if (c == null || !ReferenceEquals(c.Entity, entity)) return null;
            if (c.GetType() == DefaultStyle) continue;
            if (c.GetType() != typeof(DXComponentAtlasClip) || result != null) return null;
            result = (DXComponentAtlasClip)c;
        }
        return result;
    }

    static class Lifetime
    {
        // Read the same loaded instance configuration the engine uses.
        // TemplateConfiguration may instead produce an uninitialized default.
        internal static readonly Func<DXComponentAtlasClip, DXComponentAtlasClip.TTemplateConfiguration> Config = Bind();
        internal static readonly Action<DXComponentAtlasClip> Finish = (Action<DXComponentAtlasClip>)
            Delegate.CreateDelegate(typeof(Action<DXComponentAtlasClip>),
                typeof(DXComponentAtlasClip).GetMethod("Finish", G.All, null, Type.EmptyTypes, null));
        static Func<DXComponentAtlasClip, DXComponentAtlasClip.TTemplateConfiguration> Bind()
        {
            var clip = Expression.Parameter(typeof(DXComponentAtlasClip));
            var field = typeof(DXComponentAtlasClip).GetField("_TemplateConfiguration", G.All);
            return Expression.Lambda<Func<DXComponentAtlasClip, DXComponentAtlasClip.TTemplateConfiguration>>(
                Expression.Field(clip, field), clip).Compile();
        }
    }

    long sampledTick = -1;
    int sampledTime;
    void AdvanceDecorations()
    {
        if (decorations.Count == 0) return;
        int sceneTime = DXScene.Current.VirtualTimeInt;
        if (last == sampledTick && sceneTime == sampledTime) return;
        sampledTick = last;
        sampledTime = sceneTime;
        int keep = 0;
        for (int i = 0; i < decorations.Count; i++)
        {
            var d = decorations[i];
            var e = d.Entity;
            try
            {
                if (e.Disposed || e.ID != d.Id || !ReferenceEquals(d.Clip.Entity, e) ||
                    !ReferenceEquals(e.Template, d.Template) || e.Body != null) continue;
                if (!e.InScene || e.SceneObject == null)
                {
                    // The factory queues AddToScene; several network ticks
                    // can arrive in a draw. Never free a pending/cancelled job.
                    if (d.Scene == null && last - d.CreatedAt <= 120) decorations[keep++] = d;
                    continue;
                }
                if (d.Scene == null)
                {
                    d.Scene = e.SceneObject;
                    d.Start = d.Clip.TimeAnimationStart;
                }
                if (!ReferenceEquals(d.Scene, e.SceneObject) || d.Start != d.Clip.TimeAnimationStart) continue;
                var config = Lifetime.Config(d.Clip);
                if (config == null || config.Loop ||
                    (config.ActionOnFinish != DXComponentAtlasClip.TActionOnFinish.DisposeEntity &&
                     config.ActionOnFinish != DXComponentAtlasClip.TActionOnFinish.DisposeEntityInPool)) continue;
                int time = d.Clip.FollowGameSpeed ? DXGame.Current.GameTimeInt : sceneTime;
                if (!config.IsFinished(unchecked(time - d.Start)))
                {
                    decorations[keep++] = d;
                    continue;
                }
                if (!ReferenceEquals(EffectClip(e), d.Clip)) continue;
                Lifetime.Finish(d.Clip);
                finished++;
            }
            catch (Exception ex) { Missing(ex); }
        }
        decorations.RemoveRange(keep, decorations.Count - keep);
    }

    internal void Present(float t)
    {
        if (publishing || !(t >= 0 && t <= 1)) throw new InvalidDataException("Invalid projectile display time");
        fire.Present(t);
        foreach (var m in moving)
        {
            if (t >= 1) Pose(m.Entity, m.To, m.ToH);
            else Pose(m.Entity, new PointF(m.From.X + (m.To.X - m.From.X) * t,
                                          m.From.Y + (m.To.Y - m.From.Y) * t),
                      m.FromH + (m.ToH - m.FromH) * t);
        }
    }

    static void Pause(DXComponent c)
    {
        if (Light(c) is DXObject first) first.Animation.Paused = true;
        if (Secondary(c) is DXObject second) second.Animation.Paused = true;
    }

    void Show(Burst f, bool defer)
    {
        // An ended serial is a tombstone even when its actor has not yet
        // been created. NativeWorld installs new actors after this section.
        bool paused = (f.Flags & 1) != 0;
        if (paused) started[f.Actor] = (null, f.Serial);
        else if (started.TryGetValue(f.Actor, out var ended) && ended.light == null && ended.serial == f.Serial)
            return;
        DXEntity entity = DXGame.Current.GetEntityByID(f.Actor);
        if (entity == null && defer) { waitingFlashes.Add(f); return; }
        if (entity?.Components == null || !entity.InScene || !Hud.ZXEntityType.IsInstanceOfType(entity)) return;
        foreach (var c in entity.Components)
        {
            if (!FlashType.IsInstanceOfType(c) || !ReferenceEquals(c.Entity, entity)) continue;
            Suppressed.Set(c, (f.Flags & 2) != 0);
            if (paused) { Pause(c); return; }
            bool begin = !started.TryGetValue(f.Actor, out var previous) ||
                previous.serial != f.Serial || !ReferenceEquals(previous.light, c);
            if (begin || Direction.Get(c) != f.Angle)
                aimFlash(c, f.Angle);
            if (begin)
            {
                Restart.Invoke(c, null);
                started[f.Actor] = (c, f.Serial);
                triggered++;
            }
            return;
        }
    }

    // Avoid an argument array and five boxes per visible hit. Keep the
    // original invocation for builds with a different factory return type.
    void PlayImpact(in Effect e, bool option, int range)
    {
        if (playImpact != null)
            playImpact((DXEntityTemplate)art[e.Style], e.Pos, e.Size, e.Amount, option, range);
        else Impact.Invoke(null, new object[] { art[e.Style], e.Pos, e.Size, e.Amount, option, range });
    }

    void Play(Effect e, bool defer)
    {
        if (e.Kind == Kind.Spark)
        {
            bool[,] cells = DXWorldGrid.VisibleCells;
            if (cells == null || !DXWorldGrid.ExistCell(e.Cell) || e.Cell.X >= cells.GetLength(0) ||
                e.Cell.Y >= cells.GetLength(1) || !cells[e.Cell.X, e.Cell.Y]) return;

            if (e.Style == 0)
            {
                // The same two fixed local templates, visual sampling order,
                // speed flag and angle as TABMP.Sim.HitEffects.Finalizer.
                var random = DXRandom.Global;
                e.Style = (byte)(1 + random.Next(2));
                e.Pos = new RectangleF(e.Pos, e.Bounds).GetRandomPoint();
                e.Amount *= random.NextFloat();
                offCamera++;
            }
            if (art[e.Style] == null || !DXWorldGrid.ExistCell(DXWorldGrid.CellFromPoint(e.Pos))) return;
            PlayImpact(e, true, 180);
            sparks++;
        }
        else if (e.Kind == Kind.Shake)
        {
            Shake.Invoke(null, new object[] { e.Cell, e.Amount });
        }
        else if (e.Kind == Kind.Explosion || e.Kind == Kind.Impact)
        {
            if (!DXWorldGrid.ExistCell(DXWorldGrid.CellFromPoint(e.Pos))) return;
            if (e.Kind == Kind.Explosion) Explosion.Invoke(null, new object[] {
                Explosions[e.Style], e.Pos, e.Size, e.Amount });
            else if (art[e.Style] != null) PlayImpact(e, e.Option, e.Range);
        }
        else
        {
            var actor = DXGame.Current.GetEntityByID(e.Actor);
            if (actor == null && defer) { waitingEffects.Add(e); return; }
            if (actor?.SceneObject == null || !actor.InScene || !Hud.ZXEntityType.IsInstanceOfType(actor)) return;
            if (e.Kind == Kind.Demolition)
                Demolition.Invoke(null, new object[] { Explosions[e.Style], actor, e.Option });
            else if (e.Kind == Kind.Flinch)
            {
                if (actor.Components == null) return;
                foreach (var component in actor.Components)
                    if (Flinch.DeclaringType.IsInstanceOfType(component) && ReferenceEquals(component.Entity, actor))
                    {
                        playFlinch(component, e.Amount);
                        emitted++;
                        return;
                    }
                return;
            }
            else if (e.Kind == Kind.OnActor)
                OnActor.Invoke(null, new object[] { Explosions[e.Style], actor, e.Size });
            else if (e.Kind == Kind.Fatal)
            {
                // The fire can already be gone by the end of this tick.
                // Use the status at death, scoped to the original drawing helper.
                using (NativeFire.AtDeath(actor, e.Option))
                    playFatal(actor, Causes[e.Style]);
            }
            else playWound(actor, Causes[e.Style]);
        }
        emitted++;
    }

    void Missing(Exception ex)
    {
        if (++skipped <= 3) Log.Warn("NATIVE EFFECTS skipped: " + (ex.InnerException ?? ex).Message);
    }

    void Report()
    {
        if (last == 0 || last % 300 == 299)
            Log.Info($"NATIVE EFFECTS tick={last} flights={flights.Count} launched={launched} " +
                $"flashes={flashes.Count} triggered={triggered} effects={emitted} skipped={skipped} " +
                $"atlas={decorations.Count} observed={observed} finished={finished} sparks={sparks} offCamera={offCamera} remoteDraws={remoteDraws}");
    }
}
