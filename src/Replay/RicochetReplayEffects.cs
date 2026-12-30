using System.Collections;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using VSDirector.Data;

namespace VSDirector.Replay;

/// <summary>
/// Ricochet draws gun smoke, explosions, smoke screens, flares, muzzle light, casings, bullet
/// holes and flying shells with its own renderers, so the particle recorder never sees them.
/// This records each one as it starts and, in a replay, hands the ones alive at the replay time
/// back to Ricochet's renderers. Every frame their start time is moved so their age matches the
/// replay time, which makes seeking, pausing, slow motion and exports work. Live effects of the
/// world behind the replay are set aside until it closes.
/// </summary>
internal sealed partial class RicochetReplayEffects : IRenderer
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MaxBulletHoles = 400;
    private const int MaxLiveKept = 64;
    private static readonly string[] PuffNumbers =
    [
        "Radius", "Seconds", "StartRadius", "GrowSeconds", "FadeInSeconds", "FadeOutSeconds", "Rise", "RiseSeconds",
        "DriftX", "DriftZ", "ThrowX", "ThrowY", "ThrowZ", "ThrowSeconds", "Thickness", "Flatten", "GlowSeconds"
    ];
    private static readonly string[] PuffColours = ["Colour", "GlowColour"];
    private static readonly string[] CloudNumbers = ["Radius", "Seconds", "DriftX", "DriftZ"];
    private static readonly string[] BurstNumbers = ["Seconds", "FallSpeed", "DriftX", "DriftZ", "Brightness", "Reach", "Climb"];
    private static readonly DirectorReplayModEffectKind[] VolumeKinds =
    [
        DirectorReplayModEffectKind.Puff, DirectorReplayModEffectKind.Smoke, DirectorReplayModEffectKind.RebuiltShot,
        DirectorReplayModEffectKind.RebuiltExplosion, DirectorReplayModEffectKind.RebuiltBurst
    ];

    private readonly ICoreClientAPI capi;
    private readonly HashSet<string> failures = new();
    private readonly HashSet<long> recordedFlares = new();

    // Replay state.
    private DirectorReplayDocument? document;
    private Task<DirectorReplayModEffectIndex>? indexing;
    private CancellationTokenSource? indexingCancellation;
    private double lastTime = double.NaN;
    private float casingDelta;
    private bool adding;
    private List<object>? collecting;
    private long nextId = -1;
    private readonly List<DirectorReplayModEffect> found = new();
    private readonly Dictionary<DirectorReplayModEffect, List<(object Volume, float Offset)>> volumes = new();
    private readonly Dictionary<DirectorReplayModEffect, object> flares = new();
    private readonly Dictionary<DirectorReplayModEffect, ReplayLight> lights = new();
    private readonly Dictionary<DirectorReplayModEffect, object> flights = new();
    private readonly List<(object Casing, double Start)> casings = new();
    private readonly List<object> liveVolumes = new(), liveClouds = new(), liveFlares = new(), liveCasings = new(), liveFlights = new();
    private object? liveHoles;

    private RicochetReplayEffects(ICoreClientAPI capi) => this.capi = capi;

    internal static RicochetReplayEffects? Current { get; private set; }

    /// <summary>After everything that moves the replay on, before the game gathers point lights (0.1).</summary>
    public double RenderOrder => 0.05;
    public int RenderRange => 0;
    private bool Replaying => document is not null;

    internal static void TryPatch(Harmony harmony, ICoreClientAPI capi)
    {
        Current = null;
        if (AccessTools.TypeByName("Ricochet.Volumes.VolumeSystem") is null
            && AccessTools.TypeByName("Ricochet.Weapons.ShootingSystem") is null) return;
        int patched = 0, wanted = 0;
        void Patch(string type, string method, string? prefix = null, string? postfix = null, string? finalizer = null, int parameters = -1)
        {
            wanted++;
            HarmonyMethod? Own(string? name) => name is null ? null : new HarmonyMethod(typeof(RicochetReplayEffects), name);
            try
            {
                MethodInfo? target = AccessTools.TypeByName(type)?.GetMethods(Any | BindingFlags.DeclaredOnly)
                    .FirstOrDefault(m => m.Name == method && (parameters < 0 || m.GetParameters().Length == parameters));
                if (target is null)
                {
                    capi.Logger.Warning("VS Director: this Ricochet version has no {0}.{1}; that effect is missing in replays.", type, method);
                    return;
                }
                harmony.Patch(target, Own(prefix), Own(postfix), finalizer: Own(finalizer));
                patched++;
            }
            catch (Exception exception)
            {
                capi.Logger.Warning("VS Director: Ricochet {0}.{1} could not be hooked: {2}", type, method, exception.Message);
            }
        }
        Patch("Ricochet.Volumes.VolumeSystem", "Add", nameof(OnVolume));
        Patch("Ricochet.Flares.FlareSystem", "onBurst", nameof(OnFlare));
        Patch("Ricochet.Flares.FlareSystem", "onTick", nameof(OnFlareTick));
        Patch("Ricochet.Weapons.MuzzleLight", "Flash", nameof(OnLight));
        Patch("Ricochet.Weapons.CasingRenderer", "Add", nameof(OnCasing));
        Patch("Ricochet.Weapons.CasingRenderer", "OnRenderFrame", nameof(OnCasingFrame));
        Patch("Ricochet.Weapons.BulletHoleRenderer", "Add", nameof(OnBulletHole));
        Patch("Ricochet.Weapons.ProjectileRenderer", "Add", nameof(OnFlight));
        Patch("Ricochet.Weapons.ProjectileRenderer", "Bend", nameof(OnBend));
        PatchWorld(Patch);
        Current = new RicochetReplayEffects(capi);
        capi.Event.RegisterRenderer(Current, EnumRenderStage.Before, "vsdirector-ricochet-effects");
        capi.Logger.Notification("VS Director: Ricochet smoke, explosions, lights, casings, bullet holes, shells, collapses, vehicle state and tracks are recorded ({0} of {1} hooks).", patched, wanted);
    }

    // ---- Recording. These run inside Ricochet's code, so they must never throw. ----

    private static bool OnVolume(object __0) => Hook("volume", fx =>
    {
        if (fx.collecting is { } list)
        {
            list.Add(__0);
            return false;
        }
        fx.RecordVolume(__0);
        return true;
    });

    private static bool OnFlare(object __0) => Hook("flare", fx =>
    {
        fx.RecordFlare(__0);
        return true;
    });

    private static bool OnFlareTick(object __instance) => Hook("flare tick", fx =>
    {
        // The pop of a flare is a recorded sound; without this it would play twice.
        if (fx.Replaying) SetField(__instance, "lastTick", fx.capi.World.ElapsedMilliseconds);
        return true;
    });

    private static bool OnLight(Vec3d __1, float __2, int __3) => Hook("light", fx =>
    {
        if (fx.Replaying) return false;
        if (__2 > 0f && __3 > 0) fx.Record(DirectorReplayModEffectKind.Light, __1, __3 / 1000f, values: [__2]);
        return true;
    });

    private static bool OnCasing(string __0, AssetLocation __1, Vec3d __2, Vec3d __3) => Hook("casing", fx =>
    {
        if (fx.adding) return true;
        if (fx.Replaying) return false;
        fx.Record(DirectorReplayModEffectKind.Casing, __2, 8f, text: __0, owner: __1.ToString(),
            values: [(float)__3.X, (float)__3.Y, (float)__3.Z]);
        return true;
    });

    private static void OnCasingFrame(ref float __0)
    {
        if (Current is not { Replaying: true } fx) return;
        __0 = fx.casingDelta;
        fx.casingDelta = 0f;
    }

    private static bool OnBulletHole(Vec3d __0, BlockFacing __1, BlockPos __2, int __3) => Hook("bullet hole", fx =>
    {
        if (fx.adding) return true;
        if (fx.Replaying) return false;
        fx.Record(DirectorReplayModEffectKind.BulletHole, __0, 1f, text: string.Create(CultureInfo.InvariantCulture,
            $"{__1.Index},{__2.X},{__2.Y},{__2.Z},{__2.dimension},{__3}"));
        return true;
    });

    private static bool OnFlight(List<Vec3d> __0, string __1, float __2, long? __3) => Hook("flight", fx =>
    {
        if (fx.adding) return true;
        if (fx.Replaying) return false;
        fx.RecordFlight(DirectorReplayModEffectKind.Flight, __0, __1, Math.Max((__0.Count - 1) * 0.05f, __2), __3);
        return true;
    });

    private static bool OnBend(long __0, List<Vec3d> __1) => Hook("flight path", fx =>
    {
        if (fx.Replaying) return false;
        fx.RecordFlight(DirectorReplayModEffectKind.Bend, __1, string.Empty, (__1.Count - 1) * 0.05f, __0);
        return true;
    });

    private static bool Hook(string what, global::System.Func<RicochetReplayEffects, bool> action)
    {
        if (Current is not { } fx) return true;
        try
        {
            return action(fx);
        }
        catch (Exception exception)
        {
            fx.Fail(what, exception);
            return true;
        }
    }

    private void Fail(string what, Exception exception)
    {
        if (failures.Add(what))
            capi.Logger.Warning("VS Director: Ricochet {0} skipped in replays: {1}", what, exception.GetBaseException().Message);
    }

    private static bool Recording => DirectorReplayRuntime.Manager?.IsCapturingModEffects == true;

    private void Record(DirectorReplayModEffectKind kind, Vec3d at, float life, float age = 0f, string text = "", string owner = "", float[]? values = null)
        => DirectorReplayRuntime.Manager?.CaptureModEffect(new DirectorReplayModEffect
        {
            Kind = kind, X = at.X, Y = at.Y, Z = at.Z, LifeSeconds = life, AgeSeconds = age, Text = text, Owner = owner, Values = values ?? []
        });

    private void RecordVolume(object volume)
    {
        if (!Recording) return;
        long now = capi.World.ElapsedMilliseconds;
        Type type = volume.GetType();
        if (type.Name == "Puff")
        {
            float[] values = PuffNumbers.Select(name => Convert.ToSingle(Get(volume, name)))
                .Concat(PuffColours.Select(name => Get(volume, name) as Vec3f ?? new Vec3f()).SelectMany(c => new[] { c.X, c.Y, c.Z })).ToArray();
            float age = (now - (long)Get(volume, "<start>P")!) / 1000f;
            Record(DirectorReplayModEffectKind.Puff, (Vec3d)Get(volume, "<origin>P")!, values[1], age, values: values);
        }
        else if (type.Name == "SmokeScreen")
        {
            object cloud = Call(volume, "ToCloud", now)!;
            float[] values = CloudNumbers.Select(name => Convert.ToSingle(Get(cloud, name))).ToArray();
            Record(DirectorReplayModEffectKind.Smoke, Position(cloud), values[1], Convert.ToSingle(Get(cloud, "Age")), values: values);
        }
    }

    private void RecordFlare(object burst)
    {
        if (!Recording || !recordedFlares.Add(Convert.ToInt64(Get(burst, "Id")))) return;
        // A flare that still climbs has a negative age.
        float age = Convert.ToSingle(Get(burst, "Age")), climb = Math.Min(0f, age);
        float[] values = BurstNumbers.Select(name => Convert.ToSingle(Get(burst, name))).Append(climb).ToArray();
        Record(DirectorReplayModEffectKind.Flare, Position(burst), values[0] - climb, Math.Max(0f, age), values: values);
    }

    private void RecordFlight(DirectorReplayModEffectKind kind, List<Vec3d> points, string item, float life, long? shooter)
    {
        if (!Recording || points.Count == 0) return;
        Vec3d first = points[0];
        Record(kind, first, life, text: item, owner: shooter?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            values: points.SelectMany(p => new[] { (float)(p.X - first.X), (float)(p.Y - first.Y), (float)(p.Z - first.Z) }).ToArray());
    }

    /// <summary>Records smoke and flares that are already there when a recording starts.</summary>
    internal void RecordActive()
    {
        recordedFlares.Clear();
        if (Replaying) return;
        RecordWorldStart();
        try
        {
            foreach (object volume in Items(VolumeSystem, "Volumes")?.Cast<object>().ToArray() ?? []) RecordVolume(volume);
            foreach (object flare in Items(FlareSystem, "Flares")?.Cast<object>().ToArray() ?? [])
                RecordFlare(Call(flare, "ToBurst", capi.World.ElapsedMilliseconds)!);
        }
        catch (Exception exception)
        {
            Fail("effects at the start of a recording", exception);
        }
    }

    // ---- Replay. ----

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        try
        {
            SampleWorld();
            Sync();
        }
        catch (Exception exception)
        {
            Fail("replay", exception);
        }
    }

    private void Sync()
    {
        if (DirectorReplayRuntime.Manager is not { } manager || !manager.TryGetModEffectView(out DirectorReplayDocument? shown, out double time, out bool show, out bool exporting))
        {
            End();
            return;
        }
        if (!ReferenceEquals(shown, document))
        {
            End();
            Begin(shown!);
        }
        if (indexing is not { } task) return;
        // An export must not start without its smoke.
        if (exporting && !task.IsCompleted) task.Wait(TimeSpan.FromSeconds(60));
        if (!task.IsCompleted) return;
        if (!task.IsCompletedSuccessfully)
        {
            indexing = null;
            Fail("effects of this recording", task.Exception ?? new Exception("cancelled"));
            return;
        }
        DirectorReplayModEffectIndex index = task.Result;
        if (double.IsNaN(lastTime))
            capi.Logger.Notification("VS Director: {0} Ricochet effects {1} for this replay.", index.Count, index.Rebuilt ? "rebuilt from sounds and sparks" : "loaded");
        bool jumped = !(time >= lastTime && time <= lastTime + 1d);
        long now = capi.World.ElapsedMilliseconds;
        Step("volumes", () => SyncVolumes(index, time, now, show));
        Step("flares", () => SyncFlares(index, time, now, show));
        Step("lights", () => SyncLights(index, time, show));
        Step("casings", () => SyncCasings(index, time, now, jumped));
        Step("bullet holes", () => SyncBulletHoles(index, time, jumped));
        Step("flights", () => SyncFlights(index, time, now, jumped, manager));
        SyncWorld(index, time, now, jumped, show, manager);
        lastTime = time;
    }

    private void Step(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception)
        {
            Fail(what, exception);
        }
        finally
        {
            adding = false;
            collecting = null;
        }
    }

    private void Begin(DirectorReplayDocument shown)
    {
        document = shown;
        lastTime = double.NaN;
        indexingCancellation = new CancellationTokenSource();
        CancellationToken token = indexingCancellation.Token;
        indexing = Task.Run(() => DirectorReplayModEffectIndex.Build(shown, token), token);
        Step("casings", () => TakeAll(Items(Casings, "casings"), liveCasings));
        Step("flights", () => TakeAll(Items(Projectiles, "flights"), liveFlights));
        Step("bullet holes", () =>
        {
            if (BulletHoles is not { } renderer || Get(renderer, "holes") is not { } holes) return;
            SetField(renderer, "holes", Activator.CreateInstance(holes.GetType())!);
            SetField(renderer, "dirty", true);
            liveHoles = holes;
        });
        BeginWorld();
    }

    private void End()
    {
        if (document is null) return;
        document = null;
        indexingCancellation?.Cancel();
        indexingCancellation = null;
        indexing = null;
        casingDelta = 0f;
        Step("volumes", () => GiveBack(Items(VolumeSystem, "Volumes"), liveVolumes));
        Step("smoke screens", () => GiveBack(Items(SmokeSystem, "Clouds"), liveClouds));
        Step("flares", () =>
        {
            foreach (object flare in flares.Values) Call(FlareSystem!, "putOut", flare);
            GiveBack(Items(FlareSystem, "Flares"), liveFlares);
        });
        Step("lights", () => { foreach (ReplayLight light in lights.Values) capi.Render.RemovePointLight(light); });
        Step("casings", () => GiveBack(Items(Casings, "casings"), liveCasings));
        Step("flights", () => GiveBack(Items(Projectiles, "flights"), liveFlights));
        Step("bullet holes", () =>
        {
            if (liveHoles is null || BulletHoles is not { } renderer) return;
            SetField(renderer, "holes", liveHoles);
            SetField(renderer, "dirty", true);
        });
        liveHoles = null;
        EndWorld();
        volumes.Clear();
        flares.Clear();
        lights.Clear();
        casings.Clear();
        flights.Clear();
    }

    private void SyncVolumes(DirectorReplayModEffectIndex index, double time, long now, bool show)
    {
        IList? list = Items(VolumeSystem, "Volumes"), clouds = Items(SmokeSystem, "Clouds");
        if (list is null) return;
        found.Clear();
        if (show) foreach (DirectorReplayModEffectKind kind in VolumeKinds) index.ActiveAt(kind, time, found);

        HashSet<object> mine = new(volumes.Values.SelectMany(items => items).Select(item => item.Volume), ReferenceEqualityComparer.Instance);
        SetAside(list, mine, liveVolumes);
        if (clouds is not null) SetAside(clouds, mine, liveClouds);

        Forget(volumes, found, null);
        foreach (DirectorReplayModEffect effect in found)
        {
            if (!volumes.TryGetValue(effect, out List<(object Volume, float Offset)>? items))
                volumes[effect] = items = MakeVolumes(effect, now);
            foreach ((object volume, float offset) in items)
            {
                SetField(volume, effect.Kind == DirectorReplayModEffectKind.Smoke ? "since" : "<start>P",
                    now - (long)Math.Round((time - effect.StartSeconds - offset) * 1000d));
                list.Add(volume);
                // Only drawn from here when the volumetric effects are switched off.
                if (effect.Kind == DirectorReplayModEffectKind.Smoke) clouds?.Add(volume);
            }
        }
    }

    private List<(object Volume, float Offset)> MakeVolumes(DirectorReplayModEffect effect, long now)
    {
        List<(object Volume, float Offset)> result = new();
        Vec3d at = new(effect.X, effect.Y, effect.Z);
        int dimension = capi.World.Player.Entity.Pos.Dimension;
        float[] v = effect.Values;
        object system = VolumeSystem!;
        try
        {
            switch (effect.Kind)
            {
                case DirectorReplayModEffectKind.Puff:
                    ConstructorInfo constructor = TypeOf("Ricochet.Volumes.Puff").GetConstructors().First(c => c.GetParameters().Length == 4);
                    object puff = constructor.Invoke([nextId--, at, dimension, now]);
                    for (int i = 0; i < PuffNumbers.Length; i++) SetProperty(puff, PuffNumbers[i], v[i]);
                    for (int i = 0; i < PuffColours.Length; i++)
                    {
                        int from = PuffNumbers.Length + i * 3;
                        SetProperty(puff, PuffColours[i], new Vec3f(v[from], v[from + 1], v[from + 2]));
                    }
                    result.Add((puff, 0f));
                    break;
                case DirectorReplayModEffectKind.Smoke:
                    object cloud = MakePacket("Ricochet.Protocol.SmokeCloud", at, dimension, CloudNumbers, v);
                    result.Add((Activator.CreateInstance(TypeOf("Ricochet.Smoke.SmokeScreen"), cloud, now)!, 0f));
                    break;
                default:
                    // Ricochet's own code makes the smoke; the hook on VolumeSystem.Add hands it over.
                    collecting = new List<object>();
                    if (effect.Kind == DirectorReplayModEffectKind.RebuiltShot)
                    {
                        Call(ArtilleryEffects!, "playShotVolumes", at, new Vec3f(v[2], v[3], v[4]), v[0], v[1]);
                    }
                    else if (effect.Kind == DirectorReplayModEffectKind.RebuiltBurst)
                    {
                        BlockPos ground = new((int)Math.Floor(at.X), (int)Math.Floor(at.Y) - 1, (int)Math.Floor(at.Z), dimension);
                        object earth = Call(system, "GetEarthColour", capi, capi.World.BlockAccessor.GetBlock(ground), ground)!;
                        Call(ArtilleryEffects!, "playBurstVolumes", at, v[0], v[1], earth, 0f, 0f, 1f);
                    }
                    else
                    {
                        Call(system, "AddFireball", at, dimension, v[0] * 0.45f);
                        Call(system, "AddCloud", at.AddCopy(0d, v[0] * 0.2d, 0d), dimension, v[0] * 0.8f, 6f, new Vec3f(0.275f, 0.275f, 0.275f), 1.2f);
                        Call(system, "AddDust", at, dimension, v[0] * 1.4f, 3f, new Vec3f(0.588f, 0.549f, 0.471f));
                    }
                    result.AddRange(collecting.Select(volume => (volume, ((long)Get(volume, "<start>P")! - now) / 1000f)));
                    break;
            }
        }
        catch (Exception exception)
        {
            // Kept as an empty entry, so it is not tried again every frame.
            Fail(effect.Kind + " smoke", exception);
        }
        finally
        {
            collecting = null;
        }
        return result;
    }

    private void SyncFlares(DirectorReplayModEffectIndex index, double time, long now, bool show)
    {
        if (FlareSystem is not { } system || Items(system, "Flares") is not { } list) return;
        found.Clear();
        if (show) index.ActiveAt(DirectorReplayModEffectKind.Flare, time, found);
        HashSet<object> mine = new(flares.Values, ReferenceEqualityComparer.Instance);
        foreach (object live in list.Cast<object>().Where(flare => !mine.Contains(flare)).ToArray()) Call(system, "putOut", live);
        SetAside(list, mine, liveFlares);
        Forget(flares, found, flare => Call(system, "putOut", flare));
        foreach (DirectorReplayModEffect effect in found)
        {
            if (!flares.TryGetValue(effect, out object? flare))
            {
                object burst = MakePacket("Ricochet.Protocol.FlareBurst", new Vec3d(effect.X, effect.Y, effect.Z),
                    capi.World.Player.Entity.Pos.Dimension, BurstNumbers, effect.Values);
                flares[effect] = flare = Activator.CreateInstance(TypeOf("Ricochet.Flares.Flare"), burst, now)!;
            }
            SetField(flare, "since", now - (long)Math.Round((time - effect.StartSeconds + effect.Values[BurstNumbers.Length]) * 1000d));
            list.Add(flare);
        }
    }

    private void SyncLights(DirectorReplayModEffectIndex index, double time, bool show)
    {
        found.Clear();
        if (show) index.ActiveAt(DirectorReplayModEffectKind.Light, time, found);
        Forget(lights, found, light => capi.Render.RemovePointLight(light));
        foreach (DirectorReplayModEffect effect in found)
        {
            if (!lights.TryGetValue(effect, out ReplayLight? light))
            {
                lights[effect] = light = new ReplayLight(new Vec3d(effect.X, effect.Y, effect.Z));
                capi.Render.AddPointLight(light);
            }
            // Ricochet's muzzle light: this colour, fading out evenly.
            float level = effect.Values[0] * (float)Math.Clamp(1d - (time - effect.StartSeconds) / effect.LifeSeconds, 0d, 1d);
            light.Color.Set(0.3f * level, 0.65f * level, level);
        }
    }

    private void SyncCasings(DirectorReplayModEffectIndex index, double time, long now, bool jumped)
    {
        if (Casings is not { } renderer || Items(renderer, "casings") is not { } list) return;
        if (jumped)
        {
            list.Clear();
            casings.Clear();
            casingDelta = 0f;
            return;
        }
        casingDelta = (float)(time - lastTime);
        found.Clear();
        index.StartedBetween(DirectorReplayModEffectKind.Casing, lastTime, time, found);
        foreach (DirectorReplayModEffect effect in found)
        {
            adding = true;
            int before = list.Count;
            object? oldest = before > 0 ? list[0] : null;
            Call(renderer, "Add", effect.Text, new AssetLocation(effect.Owner), new Vec3d(effect.X, effect.Y, effect.Z),
                new Vec3d(effect.Values[0], effect.Values[1], effect.Values[2]));
            adding = false;
            if (list.Count == 0 || (list.Count == before && ReferenceEquals(list[0], oldest))) continue; // No model for it.
            object casing = list[^1]!;
            // The clink on the floor is a recorded sound.
            SetProperty(casing, "Clinked", true);
            casings.Add((casing, effect.StartSeconds));
        }
        casings.RemoveAll(item => time - item.Start > 9d);
        foreach ((object casing, double start) in casings)
            SetField(casing, "<Since>k__BackingField", now - (long)Math.Round((time - start) * 1000d));
    }

    private void SyncBulletHoles(DirectorReplayModEffectIndex index, double time, bool jumped)
    {
        if (liveHoles is null || BulletHoles is not { } renderer) return;
        found.Clear();
        if (jumped)
        {
            Call(Get(renderer, "holes")!, "Clear");
            SetField(renderer, "dirty", true);
            index.LastUntil(DirectorReplayModEffectKind.BulletHole, time, MaxBulletHoles, found);
        }
        else
        {
            index.StartedBetween(DirectorReplayModEffectKind.BulletHole, lastTime, time, found);
        }
        adding = true;
        foreach (DirectorReplayModEffect effect in found)
        {
            int[] n = effect.Text.Split(',').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
            Call(renderer, "Add", new Vec3d(effect.X, effect.Y, effect.Z), BlockFacing.ALLFACES[n[0]], new BlockPos(n[1], n[2], n[3], n[4]), n[5]);
        }
        adding = false;
    }

    private void SyncFlights(DirectorReplayModEffectIndex index, double time, long now, bool jumped, DirectorReplayManager manager)
    {
        if (Projectiles is not { } renderer || Items(renderer, "flights") is not { } list) return;
        if (jumped)
        {
            list.Clear();
            flights.Clear();
        }
        found.Clear();
        index.ActiveAt(DirectorReplayModEffectKind.Flight, time, found);
        Forget(flights, found, flight => list.Remove(flight));
        foreach (DirectorReplayModEffect effect in found)
        {
            if (!flights.TryGetValue(effect, out object? flight))
            {
                List<Vec3d> points = new();
                for (int i = 0; i + 2 < effect.Values.Length; i += 3)
                    points.Add(new Vec3d(effect.X + effect.Values[i], effect.Y + effect.Values[i + 1], effect.Z + effect.Values[i + 2]));
                long? shooter = long.TryParse(effect.Owner, NumberStyles.Integer, CultureInfo.InvariantCulture, out long recorded)
                    ? manager.ReplayEntityIdOf(recorded)
                    : null;
                adding = true;
                Call(renderer, "Add", points, effect.Text, effect.LifeSeconds, shooter, null);
                adding = false;
                flights[effect] = flight = list[^1]!;
            }
            long since = now - (long)Math.Round((time - effect.StartSeconds) * 1000d);
            SetField(flight, "<Since>k__BackingField", since);
            SetField(flight, "<Until>k__BackingField", since + (long)(effect.LifeSeconds * 1000f));
        }
    }

    // ---- Helpers. ----

    private static void Forget<T>(Dictionary<DirectorReplayModEffect, T> kept, List<DirectorReplayModEffect> alive, Action<T>? remove)
    {
        if (kept.Count == 0) return;
        HashSet<DirectorReplayModEffect> still = new(alive);
        foreach (DirectorReplayModEffect gone in kept.Keys.Where(effect => !still.Contains(effect)).ToArray())
        {
            remove?.Invoke(kept[gone]);
            kept.Remove(gone);
        }
    }

    /// <summary>Empties a list of Ricochet and keeps what belongs to the live world.</summary>
    private static void SetAside(IList list, HashSet<object> mine, List<object> live)
    {
        foreach (object? item in list)
            if (item is not null && !mine.Contains(item)) live.Add(item);
        if (live.Count > MaxLiveKept) live.RemoveRange(0, live.Count - MaxLiveKept);
        list.Clear();
    }

    private static void TakeAll(IList? list, List<object> live)
    {
        live.Clear();
        if (list is null) return;
        live.AddRange(list.Cast<object>());
        list.Clear();
    }

    private static void GiveBack(IList? list, List<object> live)
    {
        if (list is not null)
        {
            list.Clear();
            foreach (object item in live) list.Add(item);
        }
        live.Clear();
    }

    private object? VolumeSystem => System("Ricochet.Volumes.VolumeSystem");
    private object? SmokeSystem => System("Ricochet.Smoke.SmokeSystem");
    private object? FlareSystem => System("Ricochet.Flares.FlareSystem");
    private object? ShootingSystem => System("Ricochet.Weapons.ShootingSystem");
    private object? ArtilleryEffects => System("Ricochet.Artillery.ArtillerySystem") is { } system ? Get(system, "Effects") : null;
    private object? Casings => ShootingSystem is { } system ? Get(system, "casings") : null;
    private object? BulletHoles => ShootingSystem is { } system ? Get(system, "holes") : null;
    private object? Projectiles => ShootingSystem is { } system ? Get(system, "projectiles") : null;

    private readonly Dictionary<string, object?> systems = new();

    private object? System(string name)
    {
        if (!systems.TryGetValue(name, out object? system)) systems[name] = system = capi.ModLoader.GetModSystem(name);
        return system;
    }

    private static IList? Items(object? owner, string name) => owner is null ? null : Get(owner, name) as IList;

    private static readonly Dictionary<(Type, string), MemberInfo?> members = new();

    private static MemberInfo Member(object owner, string name)
    {
        Type type = owner.GetType();
        if (!members.TryGetValue((type, name), out MemberInfo? member))
        {
            member = (MemberInfo?)type.GetField(name, Any) ?? type.GetProperty(name, Any);
            members[(type, name)] = member;
        }
        return member ?? throw new MissingMemberException(type.FullName, name);
    }

    private static object? Get(object owner, string name)
        => Member(owner, name) is FieldInfo field ? field.GetValue(owner) : ((PropertyInfo)Member(owner, name)).GetValue(owner);

    private static void SetField(object owner, string name, object value) => ((FieldInfo)Member(owner, name)).SetValue(owner, value);

    private static void SetProperty(object owner, string name, object value) => ((PropertyInfo)Member(owner, name)).SetValue(owner, value);

    private static object? Call(object owner, string name, params object?[] arguments)
    {
        MethodInfo method = MethodOf(owner, name, arguments.Length);
        ParameterInfo[] parameters = method.GetParameters();
        return method.Invoke(owner, parameters.Length == arguments.Length
            ? arguments
            : arguments.Concat(parameters.Skip(arguments.Length).Select(p => p.DefaultValue)).ToArray());
    }

    private static readonly Dictionary<(Type, string, int), MethodInfo> methods = new();

    private static MethodInfo MethodOf(object owner, string name, int arguments)
    {
        var key = (owner.GetType(), name, arguments);
        if (!methods.TryGetValue(key, out MethodInfo? method))
        {
            methods[key] = method = owner.GetType().GetMethods(Any).FirstOrDefault(m => m.Name == name && m.GetParameters().Length >= arguments
                    && m.GetParameters().Skip(arguments).All(p => p.HasDefaultValue))
                ?? throw new MissingMethodException(owner.GetType().FullName, name);
        }
        return method;
    }

    private static Type TypeOf(string name) => AccessTools.TypeByName(name) ?? throw new TypeLoadException(name);

    private static Vec3d Position(object packet)
        => new(Convert.ToDouble(Get(packet, "X")), Convert.ToDouble(Get(packet, "Y")), Convert.ToDouble(Get(packet, "Z")));

    private object MakePacket(string type, Vec3d at, int dimension, string[] names, float[] values)
    {
        object packet = Activator.CreateInstance(TypeOf(type))!;
        SetProperty(packet, "Id", nextId--);
        SetProperty(packet, "X", at.X);
        SetProperty(packet, "Y", at.Y);
        SetProperty(packet, "Z", at.Z);
        SetProperty(packet, "Dimension", dimension);
        for (int i = 0; i < names.Length; i++) SetProperty(packet, names[i], values[i]);
        return packet;
    }

    public void Dispose()
    {
        indexingCancellation?.Cancel();
        if (ReferenceEquals(Current, this)) Current = null;
    }

    private sealed class ReplayLight(Vec3d pos) : IPointLight
    {
        public Vec3f Color { get; } = new();
        public Vec3d Pos { get; } = pos;
    }
}
