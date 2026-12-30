using System.Collections;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using VSDirector.Data;
using Vector3 = System.Numerics.Vector3;

namespace VSDirector.Replay;

/// <summary>
/// The solid part of Ricochet's world: collapsing buildings, burning ground, gun recoil, reloads,
/// satchel hands, railway tracks, and the state and lean of vehicles between two entity states.
/// </summary>
internal sealed partial class RicochetReplayEffects
{
    private const string Collapsing = "Ricochet.Collapse.";
    private const long SampleMilliseconds = 50;
    private const float KickSeconds = 3f, GunFireSeconds = 0.6f;
    /// <summary>Ricochet drops a collapse it has not heard of for this long.</summary>
    private const double RubbleSilence = 10d;

    // Recording state.
    private readonly List<(long At, float Type, object Packet, string Site, byte[] Chisels)> recentRubble = new();
    private readonly Dictionary<string, (Vec3d Place, long HeardAt)> rubbleSites = new();
    private readonly Dictionary<int, string> rubblePieces = new();
    private readonly Dictionary<long, Dictionary<string, IAttribute>> sampledAttributes = new();
    private readonly Dictionary<long, (float X, float Z)> sampledTilts = new();
    private readonly Dictionary<string, long> sampledFires = new();
    private long sampledAt;

    // Replay state.
    private bool feeding;
    private double feedTime;
    private float rubbleDelta, debrisDelta;
    private double shownTime;
    private TreeAttribute? feedChisels;
    private Dictionary<string, (double First, double Last)>? rubbleTimes;
    private Dictionary<string, DirectorReplayModEffect[]>? tiltTracks;
    private readonly Dictionary<long, (float X, float Z)> tilts = new();
    private readonly Dictionary<long, (Entity Entity, bool Visible)> actors = new();
    private readonly Dictionary<long, (float Age, double Since)> wrecks = new();
    private readonly Dictionary<long, (Vec3d Place, double Time)> cars = new();
    private readonly Dictionary<string, ReplayLight> fires = new();
    private readonly HashSet<long> reloading = new();
    private readonly Dictionary<Entity, IPlayer> players = new();
    private readonly List<object> heldTrackViews = new();
    private object? liveTracks;
    private int tracksApplied = -1;
    private bool showGhostPlayers;

    /// <summary>The open recording has the loops of its vehicles, so theirs are not played again.</summary>
    internal bool HasRecordedLoops { get; private set; }

    private delegate void Patcher(string type, string method, string? prefix = null, string? postfix = null, string? finalizer = null, int parameters = -1);

    private static void PatchWorld(Patcher patch)
    {
        patch(Collapsing + "RubbleScene", "Start", nameof(OnRubbleStart));
        patch(Collapsing + "RubbleScene", "Move", nameof(OnRubbleMove));
        patch(Collapsing + "RubbleScene", "Settle", nameof(OnRubbleSettle));
        patch(Collapsing + "RubbleScene", "End", nameof(OnRubbleEnd));
        patch(Collapsing + "RubbleScene", "Advance", nameof(OnRubbleAdvance));
        patch(Collapsing + "Debris", "Advance", nameof(OnDebrisAdvance));
        patch(Collapsing + "CollapseEffects", "Loosen", nameof(NotInReplay));
        patch(Collapsing + "CollapseEffects", "Hit", nameof(NotInReplay));
        patch(Collapsing + "CollapseEffects", "Trail", nameof(NotInReplay));
        patch(Collapsing + "CollapseEffects", "Break", nameof(OnRubbleBreak));
        patch(Collapsing + "CollapseSystem", "getBlock", postfix: nameof(AfterRubbleBlock), parameters: 2);
        patch("Ricochet.Artillery.BlockEntityHeavyGun", "Kick", nameof(OnKick));
        patch("Ricochet.Pillboxes.BlockEntityPillbox", "Kick", nameof(OnKick));
        patch("Ricochet.Pillboxes.PillboxGunRenderer", "Fire", nameof(OnGunFire));
        patch("Ricochet.Weapons.ShootingSystem", "ShowReload", nameof(OnReload));
        patch("Ricochet.Satchels.SatchelHands", "StartPlacing", nameof(OnStartPlacing));
        patch("Ricochet.Satchels.SatchelHands", "endPlacing", nameof(OnEndPlacing));
        patch("Ricochet.Satchels.SatchelHands", "StartPressing", nameof(OnStartPressing));
        patch("Ricochet.Satchels.SatchelHands", "StopPressing", nameof(OnStopPressing));
        patch("Ricochet.Satchels.SatchelHands", "change", postfix: nameof(AfterHeldChanged));
        patch("Ricochet.Satchels.SatchelHandsSystem", "GetPlacingSeconds", postfix: nameof(AfterPlacingSeconds));
        patch("Ricochet.Satchels.SatchelHandsSystem", "GetDetonatorSeconds", postfix: nameof(AfterDetonatorSeconds));
        patch("Ricochet.Trains.TrackSystem", "onView", nameof(OnTrackView));
        patch("Ricochet.Trains.EntityRailCar", "Glide", nameof(NotForActors));
        patch("Ricochet.Trains.EntityRailCar", "Follow", nameof(NotForActors));
        patch("Ricochet.Vehicles.EntityVehicle", "GetBodyTilt", postfix: nameof(AfterBodyTilt));
        patch("Ricochet.Vehicles.VehiclePose", "OnFrame", postfix: nameof(AfterPose));
        patch("Ricochet.Trains.RailCarPose", "OnFrame", postfix: nameof(AfterPose));
        patch("Ricochet.Artillery.TowedGunPose", "OnFrame", postfix: nameof(AfterPose));
        foreach (string renderer in new[] { "Flags.FlagRenderer", "Vehicles.VehicleCargoRenderer", "Cranes.CraneRopeRenderer", "Cranes.CraneChainRenderer", "Satchels.SatchelRenderer" })
            patch("Ricochet." + renderer, "OnRenderFrame", nameof(BeforeWorldRender), finalizer: nameof(AfterWorldRender));
        patch("Ricochet.Cranes.CraneChainRenderer", "OnRenderFrame", nameof(ShowGhostPlayers), finalizer: nameof(HideGhostPlayers));
        patch("Ricochet.Weapons.ScopeGlints", "check", nameof(ShowGhostPlayers), finalizer: nameof(HideGhostPlayers));
        patch("Ricochet.Weapons.ScopeGlints", "getStrength", nameof(OnGlintStrength));
        patch("Ricochet.Birds.BirdViewSystem", "update", nameof(ShowGhostPlayers), finalizer: nameof(HideGhostPlayers));
        patch("Vintagestory.Client.NoObf.ClientMain", "get_AllOnlinePlayers", postfix: nameof(AfterOnlinePlayers));
    }

    // ---- Hooks. ----

    private static bool NotInReplay() => Current is not { Replaying: true };

    private static bool NotForActors(Entity __instance) => Current is not { Replaying: true } fx || !fx.actors.ContainsKey(__instance.EntityId);

    private static bool OnRubbleStart(object __0, ref double __1) => OnRubble(DirectorReplayModEffectIndex.RubbleStart, __0, ref __1);

    private static bool OnRubbleMove(object __0, ref double __1) => OnRubble(DirectorReplayModEffectIndex.RubbleMove, __0, ref __1);

    private static bool OnRubbleEnd(object __0, ref double __1) => OnRubble(DirectorReplayModEffectIndex.RubbleEnd, __0, ref __1);

    private static bool OnRubbleSettle(object __0)
    {
        double unused = 0d;
        return OnRubble(DirectorReplayModEffectIndex.RubbleSettle, __0, ref unused);
    }

    private static bool OnRubble(float type, object packet, ref double now)
    {
        if (Current is { feeding: true } replay)
        {
            now = replay.feedTime;
            return true;
        }
        return Hook("rubble", fx =>
        {
            if (fx.Replaying) return false;
            fx.HearRubble(type, packet);
            return true;
        });
    }

    private static void OnRubbleAdvance(ref double __0, ref float __1)
    {
        if (Current is not { Replaying: true, feeding: false } fx) return;
        __0 = fx.shownTime;
        __1 = fx.rubbleDelta;
        fx.rubbleDelta = 0f;
    }

    private static void OnDebrisAdvance(ref float __0)
    {
        if (Current is not { Replaying: true, feeding: false } fx) return;
        __0 = fx.debrisDelta;
        fx.debrisDelta = 0f;
    }

    /// <summary>Dust, sounds and smoke are recorded on their own; only the bits are thrown again.</summary>
    private static bool OnRubbleBreak(object __instance, object __0) => Hook("rubble bits", fx =>
    {
        if (!fx.Replaying) return true;
        fx.ThrowDebris(Get(__instance, "<debris>P")!, __0);
        return false;
    });

    private static void AfterRubbleBlock(BlockPos __0, ref object __result)
    {
        if (Current is not { feeding: true, feedChisels: { } chisels } fx) return;
        try
        {
            if (chisels.GetTreeAttribute(ChiselKey(__0)) is not { } tree || Get(__result, "Partial") is true) return;
            BlockEntityMicroBlock chiselled = new();
            chiselled.FromTreeAttributes(tree, fx.capi.World);
            __result = Activator.CreateInstance(__result.GetType(), Get(__result, "Mesh"), false, chiselled, Get(__result, "Block"))!;
        }
        catch (Exception exception)
        {
            fx.Fail("chiselled rubble", exception);
        }
    }

    private static bool OnKick(BlockEntity __instance) => Hook("gun recoil", fx =>
    {
        if (fx.Replaying) return false;
        fx.Record(DirectorReplayModEffectKind.Kick, Middle(__instance.Pos), KickSeconds, text: Write(__instance.Pos));
        return true;
    });

    private static bool OnGunFire(object __instance, Vec3d __0) => Hook("pillbox gun", fx =>
    {
        if (fx.adding) return true;
        if (fx.Replaying) return false;
        BlockPos pos = ((BlockEntity)Get(__instance, "<entity>P")!).Pos;
        fx.Record(DirectorReplayModEffectKind.GunFire, Middle(pos), GunFireSeconds, text: Write(pos), values: [(float)__0.X, (float)__0.Y, (float)__0.Z]);
        return true;
    });

    private static bool OnReload(EntityAgent __0, CollectibleObject __1, int __2) => Hook("reload", fx =>
    {
        if (!fx.Replaying)
            fx.Record(DirectorReplayModEffectKind.Reload, __0.Pos.XYZ, Convert.ToSingle(Get(Get(__1, "Stats")!, "ReloadSeconds")),
                text: __1.Code.ToString(), owner: Id(__0), values: [__2]);
        return true;
    });

    private static bool OnStartPlacing(object __instance, object __0)
        => OnHands(__instance, "place", _ => Convert.ToSingle(Get(__0, "HandsSeconds")));

    private static bool OnEndPlacing(object __instance)
        => OnHands(__instance, "place-stop", hands => Get(hands, "placing") is null ? null : 0f);

    private static bool OnStartPressing(object __instance) => OnHands(__instance, "press", _ => 60f);

    private static bool OnStopPressing(object __instance)
        => OnHands(__instance, "press-stop", hands => Get(hands, "pressing") is { } pressing ? Convert.ToSingle(Get(pressing, "Seconds")) : null);

    private static void AfterHeldChanged(object __instance)
        => OnHands(__instance, "draw", hands => Get(hands, "drawing") is null ? null : 60f);

    private static bool OnHands(object hands, string what, global::System.Func<object, float?> value) => Hook("satchel hands", fx =>
    {
        if (Recording && !fx.Replaying && value(hands) is { } seconds && Get(hands, "<player>P") is Entity player)
            fx.Record(DirectorReplayModEffectKind.Hands, player.Pos.XYZ, 60f, text: what, owner: Id(player), values: [seconds]);
        return true;
    });

    private static void AfterPlacingSeconds(long __0, ref float? __result)
    {
        if (Current is not { Replaying: true } fx || fx.LastHands(__0, "place") is not { } last) return;
        double age = fx.shownTime - last.StartSeconds;
        __result = last.Text == "place" && age < last.Values[0] ? (float)age : null;
    }

    private static void AfterDetonatorSeconds(long __0, object __1, ref float? __result)
    {
        if (Current is not { Replaying: true } fx || fx.LastHands(__0, "draw", "press") is not { } last) return;
        try
        {
            float age = (float)(fx.shownTime - last.StartSeconds);
            float draw = Convert.ToSingle(Get(__1, "DrawSeconds")), press = Convert.ToSingle(Get(__1, "PressSeconds"));
            // The same course as in Ricochet's SatchelHands.
            __result = last.Text switch
            {
                "draw" => Math.Min(age, draw),
                "press" => draw + Math.Min(age, press),
                _ => draw + Math.Max(0f, 1f - age / 0.25f) * last.Values[0]
            };
        }
        catch (Exception exception)
        {
            fx.Fail("detonator", exception);
        }
    }

    private static bool OnTrackView(object __0) => Hook("tracks", fx =>
    {
        if (fx.adding) return true;
        if (fx.Replaying)
        {
            // Belongs to the live world, which comes back when the replay closes.
            fx.heldTrackViews.Add(__0);
            return false;
        }
        if (Recording) fx.RecordTracks(__0);
        return true;
    });

    private static void AfterBodyTilt(Entity __instance, ref double __0, ref double __1)
    {
        if (Current is not { Replaying: true } fx || !fx.tilts.TryGetValue(__instance.EntityId, out (float X, float Z) tilt)) return;
        __0 = -tilt.Z;
        __1 = -tilt.X;
    }

    private static void AfterPose(object __instance)
    {
        if (Current is not { Replaying: true } fx || fx.tilts.Count == 0) return;
        try
        {
            if (PoseOwner(__instance) is not { } entity || !fx.tilts.TryGetValue(entity.EntityId, out (float X, float Z) tilt)
                || entity.Properties?.Client?.Renderer is not EntityShapeRenderer renderer) return;
            renderer.xangle = tilt.X;
            renderer.zangle = tilt.Z;
        }
        catch (Exception exception)
        {
            fx.Fail("vehicle lean", exception);
        }
    }

    /// <summary>
    /// These renderers go through all vehicles and draw flags, cargo, ropes and charges of the ones
    /// the replay hides too.
    /// </summary>
    private static void BeforeWorldRender(out List<(object Owner, string Field, Array Items)>? __state)
    {
        __state = null;
        if (Current is not { Replaying: true } fx) return;
        try
        {
            foreach ((string system, string list) in new[]
            {
                ("Ricochet.Vehicles.VehicleSystem", "Vehicles"), ("Ricochet.Pallets.PalletSystem", "Pallets"), ("Ricochet.Satchels.SatchelSystem", "Charges")
            })
            {
                if (fx.System(system) is not { } owner || Get(owner, list) is not Array all) continue;
                Entity[] shown = all.Cast<Entity>().Where(entity => entity.IsRendered || entity.IsShadowRendered).ToArray();
                if (shown.Length == all.Length) continue;
                Array some = Array.CreateInstance(all.GetType().GetElementType()!, shown.Length);
                Array.Copy(shown, some, shown.Length);
                string field = $"<{list}>k__BackingField";
                SetField(owner, field, some);
                (__state ??= new()).Add((owner, field, all));
            }
        }
        catch (Exception exception)
        {
            fx.Fail("flags and cargo", exception);
        }
    }

    private static void AfterWorldRender(List<(object Owner, string Field, Array Items)>? __state)
    {
        if (__state is null) return;
        foreach ((object owner, string field, Array items) in __state) SetField(owner, field, items);
    }

    /// <summary>These go through the online players, which the copies in a replay are not among.</summary>
    private static void ShowGhostPlayers()
    {
        if (Current is { Replaying: true } fx) fx.showGhostPlayers = true;
    }

    private static void HideGhostPlayers()
    {
        if (Current is { } fx) fx.showGhostPlayers = false;
    }

    private static void AfterOnlinePlayers(ref IPlayer[] __result)
    {
        if (Current is not { showGhostPlayers: true } fx) return;
        __result = fx.actors.Values.Where(actor => actor.Visible && actor.Entity is EntityPlayer).Select(actor => fx.PlayerOf(actor.Entity)).ToArray();
    }

    private static void OnGlintStrength(ref Vec3d __1)
    {
        // Seen from the camera, not from where the player's body stands.
        if (Current is { Replaying: true } fx) __1 = fx.capi.World.Player.Entity.CameraPos.Clone();
    }

    // ---- Recording. ----

    private void RecordWorldStart()
    {
        sampledAttributes.Clear();
        sampledTilts.Clear();
        sampledFires.Clear();
        sampledAt = 0;
        Vec3d here = capi.World.Player.Entity.Pos.XYZ;
        Record(DirectorReplayModEffectKind.Loops, here, 1f);
        Step("tracks", () =>
        {
            if (System("Ricochet.Trains.TrackSystem") is { } system) RecordTracks(AllTracks(system));
        });
        Step("rubble", () =>
        {
            long now = capi.World.ElapsedMilliseconds;
            ForgetRubble(now);
            foreach ((long at, float type, object packet, string site, byte[] chisels) in recentRubble)
                RecordRubble(type, packet, site, chisels, (now - at) / 1000f);
        });
    }

    private void HearRubble(float type, object packet)
    {
        long now = capi.World.ElapsedMilliseconds;
        string site;
        byte[] chisels = [];
        if (type == DirectorReplayModEffectIndex.RubbleSettle)
        {
            if (!rubblePieces.TryGetValue(Convert.ToInt32(Get(packet, "Id")), out string? known)) return;
            site = known;
        }
        else
        {
            site = Convert.ToInt32(Get(packet, "Site")).ToString(CultureInfo.InvariantCulture);
        }
        if (type == DirectorReplayModEffectIndex.RubbleStart)
        {
            rubblePieces[Convert.ToInt32(Get(packet, "Id"))] = site;
            rubbleSites[site] = (new Vec3d(Convert.ToInt32(Get(packet, "CellsX")), Convert.ToInt32(Get(packet, "CellsY")), Convert.ToInt32(Get(packet, "CellsZ"))), now);
            chisels = CopyChisels(packet);
        }
        else if (rubbleSites.TryGetValue(site, out (Vec3d Place, long HeardAt) heard))
        {
            rubbleSites[site] = (heard.Place, now);
        }
        else
        {
            return;
        }
        ForgetRubble(now);
        recentRubble.Add((now, type, packet, site, chisels));
        if (Recording) RecordRubble(type, packet, site, chisels, 0f);
    }

    private void ForgetRubble(long now)
    {
        foreach (string site in rubbleSites.Where(site => now - site.Value.HeardAt > RubbleSilence * 1000d).Select(site => site.Key).ToArray())
        {
            rubbleSites.Remove(site);
            foreach (int piece in rubblePieces.Where(piece => piece.Value == site).Select(piece => piece.Key).ToArray()) rubblePieces.Remove(piece);
        }
        // Of the movements only the newest matter to a recording that starts now.
        recentRubble.RemoveAll(item => !rubbleSites.ContainsKey(item.Site) || (item.Type == DirectorReplayModEffectIndex.RubbleMove && now - item.At > 1500));
    }

    private void RecordRubble(float type, object packet, string site, byte[] chisels, float age)
    {
        if (!Recording) return;
        byte[] message = Serialize(packet);
        using MemoryStream data = new();
        using (BinaryWriter writer = new(data))
        {
            writer.Write(message.Length);
            writer.Write(message);
            writer.Write(chisels);
        }
        string codes = string.Empty;
        if (RubbleBlocks(type) is { } list && Get(packet, list) is int[] ids)
        {
            // Block numbers differ between worlds.
            codes = string.Join('|', ids.Distinct().Select(id => (Id: id, capi.World.GetBlock(id)?.Code)).Where(block => block.Code is not null)
                .Select(block => string.Create(CultureInfo.InvariantCulture, $"{block.Id}={block.Code}")));
        }
        DirectorReplayRuntime.Manager?.CaptureModEffect(new DirectorReplayModEffect
        {
            Kind = DirectorReplayModEffectKind.Rubble, X = rubbleSites[site].Place.X, Y = rubbleSites[site].Place.Y, Z = rubbleSites[site].Place.Z,
            LifeSeconds = 1f, AgeSeconds = age, Text = codes, Owner = site, Values = [type], Data = data.ToArray()
        });
    }

    private static string? RubbleBlocks(float type) => type switch
    {
        DirectorReplayModEffectIndex.RubbleStart => "Blocks",
        DirectorReplayModEffectIndex.RubbleEnd => "CrumbBlocks",
        _ => null
    };

    private static string ChiselKey(BlockPos pos) => string.Create(CultureInfo.InvariantCulture, $"{pos.X},{pos.Y},{pos.Z}");

    /// <summary>Chiselled blocks have their shape in the world, where it is gone a moment later.</summary>
    private byte[] CopyChisels(object start)
    {
        if (Convert.ToInt32(Get(start, "Parent")) != 0 || Get(start, "Blocks") is not int[] ids || Get(start, "Cells") is not byte[] cells) return [];
        int x = Convert.ToInt32(Get(start, "CellsX")), y = Convert.ToInt32(Get(start, "CellsY")), z = Convert.ToInt32(Get(start, "CellsZ"));
        TreeAttribute all = new();
        for (int i = 0; i < ids.Length && i * 3 + 2 < cells.Length; i++)
        {
            if (capi.World.GetBlock(ids[i]) is not BlockMicroBlock) continue;
            BlockPos pos = new(x + cells[i * 3], y + cells[i * 3 + 1], z + cells[i * 3 + 2], 0);
            if (capi.World.BlockAccessor.GetBlockEntity(pos) is not BlockEntityMicroBlock chiselled) continue;
            TreeAttribute tree = new();
            chiselled.ToTreeAttributes(tree);
            if (chiselled.BlockIds is { } materials)
                tree["materials"] = new StringArrayAttribute(materials.Select(id => capi.World.GetBlock(id)?.Code?.ToString() ?? "rock-granite").ToArray());
            all[ChiselKey(pos)] = tree;
        }
        return all.Count == 0 ? [] : all.ToBytes();
    }

    private void RecordTracks(object view)
        => DirectorReplayRuntime.Manager?.CaptureModEffect(new DirectorReplayModEffect
        {
            Kind = DirectorReplayModEffectKind.Tracks, LifeSeconds = 1f, Values = [Get(view, "Full") is true ? 1f : 0f], Data = Serialize(view)
        });

    private static object AllTracks(object system)
    {
        object track = Get(system, "Track")!, view = Activator.CreateInstance(TypeOf("Ricochet.Protocol.TrackView"))!;
        SetProperty(view, "Full", true);
        foreach (string list in new[] { "Nodes", "Pieces" })
        {
            IList items = (IList)Activator.CreateInstance(((PropertyInfo)Member(view, list)).PropertyType)!;
            foreach (object? item in ((IDictionary)Get(track, list)!).Values) items.Add(item);
            SetProperty(view, list, items);
        }
        return view;
    }

    /// <summary>Entity states are recorded about once per second; this fills in what happens between.</summary>
    private void SampleWorld()
    {
        long now = capi.World.ElapsedMilliseconds;
        if (!Recording || now - sampledAt < SampleMilliseconds) return;
        sampledAt = now;
        Step("vehicle state", () =>
        {
            foreach (Entity entity in capi.World.LoadedEntities.Values)
            {
                if (!IsModEntity(entity) || entity.WatchedAttributes is null) continue;
                SampleAttributes(entity);
                if (Leans(entity)) SampleTilt(entity);
            }
        });
        Step("fire light", () => SampleFires(now));
    }

    private static readonly Dictionary<Type, (bool Mod, bool Leans)> entityTypes = new();

    private static (bool Mod, bool Leans) Classify(Entity entity)
    {
        Type type = entity.GetType();
        if (entityTypes.TryGetValue(type, out (bool Mod, bool Leans) known)) return known;
        bool leans = new[] { "Ricochet.Vehicles.EntityVehicle", "Ricochet.Trains.EntityRailCar", "Ricochet.Artillery.EntityTowedGun" }
            .Any(name => AccessTools.TypeByName(name)?.IsAssignableFrom(type) == true);
        return entityTypes[type] = (ReplayModEntityState.IsModEntity(entity), leans);
    }

    private static bool IsModEntity(Entity entity) => Classify(entity).Mod;
    private static bool Leans(Entity entity) => Classify(entity).Leans;
    private static string Id(Entity entity) => entity.EntityId.ToString(CultureInfo.InvariantCulture);

    private void SampleAttributes(Entity entity)
    {
        SyncedTreeAttribute attributes = entity.WatchedAttributes;
        bool known = sampledAttributes.TryGetValue(entity.EntityId, out Dictionary<string, IAttribute>? last);
        if (!known) sampledAttributes[entity.EntityId] = last = new();
        TreeAttribute changes = new();
        List<string> removed = last!.Keys.Where(key => !attributes.HasAttribute(key)).ToList();
        foreach (string key in removed) last.Remove(key);
        foreach ((string key, IAttribute value) in attributes)
        {
            if (value is null || !ReplayModEntityState.IsReplayed(key)
                || (last.TryGetValue(key, out IAttribute? old) && ReplayModEntityState.Same(old, value))) continue;
            last[key] = value.Clone();
            changes[key] = last[key];
        }
        // The first look only sets the base: the entity's recorded state has it all.
        if (!known || (changes.Count == 0 && removed.Count == 0)) return;
        Vec3d at = entity.Pos.XYZ;
        DirectorReplayRuntime.Manager?.CaptureModEffect(new DirectorReplayModEffect
        {
            Kind = DirectorReplayModEffectKind.Attributes, X = at.X, Y = at.Y, Z = at.Z, LifeSeconds = 1f,
            Owner = Id(entity), Text = string.Join('|', removed), Data = changes.ToBytes()
        });
    }

    private void SampleTilt(Entity entity)
    {
        if (entity.Properties?.Client?.Renderer is not EntityShapeRenderer renderer) return;
        (float x, float z) = (renderer.xangle, renderer.zangle);
        if (sampledTilts.TryGetValue(entity.EntityId, out (float X, float Z) last)
            && Math.Abs(last.X - x) < 0.002f && Math.Abs(last.Z - z) < 0.002f) return;
        sampledTilts[entity.EntityId] = (x, z);
        Record(DirectorReplayModEffectKind.Tilt, entity.Pos.XYZ, 1f, owner: Id(entity), values: [x, z]);
    }

    private void SampleFires(long now)
    {
        if (System("Ricochet.Flames.FlameSystem") is not { } system) return;
        foreach (object ground in Items(system, "ground") ?? Array.Empty<object>())
        {
            Vec3d at = (Vec3d)Get(ground, "Pos")!;
            long until = Convert.ToInt64(Get(ground, "Until"));
            string place = Place(at.X, at.Y, at.Z);
            if (until <= now || (sampledFires.TryGetValue(place, out long known) && until - known < 200)) continue;
            sampledFires[place] = until;
            Record(DirectorReplayModEffectKind.Fire, at, (until - now) / 1000f, values: [17f, 1f]);
        }
        foreach (DictionaryEntry jet in (IDictionary)Get(system, "jets")!)
        {
            object light = Get(jet.Value!, "light")!;
            float strength = Convert.ToSingle(Get(light, "Strength"));
            if (strength > 0.02f)
                Record(DirectorReplayModEffectKind.Fire, (Vec3d)Get(light, "Pos")!, 0.15f, owner: Convert.ToString(jet.Key, CultureInfo.InvariantCulture)!, values: [24f, strength]);
        }
    }

    private static string Place(double x, double y, double z) => string.Create(CultureInfo.InvariantCulture, $"{x:0.0} {y:0.0} {z:0.0}");

    // ---- Replay. ----

    private void BeginWorld()
    {
        Step("rubble", () => { if (System(Collapsing + "CollapseSystem") is { } collapse) Call(collapse, "clear"); });
        recentRubble.Clear();
        rubbleSites.Clear();
        rubblePieces.Clear();
    }

    private void EndWorld()
    {
        HasRecordedLoops = false;
        Step("rubble", () => { if (System(Collapsing + "CollapseSystem") is { } collapse) Call(collapse, "clear"); });
        Step("fire light", () => { foreach (ReplayLight light in fires.Values) capi.Render.RemovePointLight(light); });
        Step("reloads", () =>
        {
            if (reloading.Count > 0 && Get(ShootingSystem!, "reloads") is IDictionary list) foreach (long id in reloading) list.Remove(id);
        });
        Step("tracks", () =>
        {
            if (System("Ricochet.Trains.TrackSystem") is not { } system) return;
            adding = true;
            if (liveTracks is not null) Call(system, "onView", liveTracks);
            foreach (object view in heldTrackViews) Call(system, "onView", view);
        });
        liveTracks = null;
        tracksApplied = -1;
        heldTrackViews.Clear();
        rubbleTimes = null;
        tiltTracks = null;
        feedChisels = null;
        rubbleDelta = debrisDelta = 0f;
        showGhostPlayers = false;
        fires.Clear();
        reloading.Clear();
        tilts.Clear();
        actors.Clear();
        wrecks.Clear();
        cars.Clear();
        players.Clear();
    }

    private void SyncWorld(DirectorReplayModEffectIndex index, double time, long now, bool jumped, bool show, DirectorReplayManager manager)
    {
        shownTime = time;
        if (!HasRecordedLoops && index.All(DirectorReplayModEffectKind.Loops).Count > 0)
        {
            HasRecordedLoops = true;
            Step("vehicle sounds", manager.SilenceActorLoops);
        }
        Step("tracks", () => SyncTracks(index, time));
        Step("vehicles", () => SyncActors(index, time, jumped, manager));
        Step("rubble", () => SyncRubble(index, time, jumped));
        Step("fire light", () => SyncFires(index, time, show));
        Step("gun recoil", () => SyncKicks(index, time, now, jumped));
        Step("reloads", () => SyncReloads(index, time, now, manager));
    }

    private void SyncActors(DirectorReplayModEffectIndex index, double time, bool jumped, DirectorReplayManager manager)
    {
        actors.Clear();
        tilts.Clear();
        tiltTracks ??= index.All(DirectorReplayModEffectKind.Tilt).GroupBy(effect => effect.Owner).ToDictionary(group => group.Key, group => group.ToArray());
        Dictionary<string, Entity> byRecordedId = new();
        foreach ((Entity entity, long recordedId, bool visible, bool ghost) in manager.ModEffectActors())
        {
            string owner = recordedId.ToString(CultureInfo.InvariantCulture);
            actors[entity.EntityId] = (entity, visible);
            if (ghost || entity is not EntityPlayer) byRecordedId[owner] = entity;
            if (tiltTracks.TryGetValue(owner, out DirectorReplayModEffect[]? track)) tilts[entity.EntityId] = TiltAt(track, time);
        }

        found.Clear();
        // After a jump the entity state is at most a few seconds old; the changes since bring it up to date.
        index.StartedBetween(DirectorReplayModEffectKind.Attributes, jumped ? time - 10d : lastTime, time, found);
        foreach (DirectorReplayModEffect change in found)
        {
            if (!byRecordedId.TryGetValue(change.Owner, out Entity? entity)) continue;
            foreach (string key in change.Text.Split('|', StringSplitOptions.RemoveEmptyEntries)) ReplayModEntityState.Remove(entity.WatchedAttributes, key);
            ReplayModEntityState.Merge(TreeAttribute.CreateFromBytes(change.Data), entity.WatchedAttributes, manager.ReplayEntityIdOf);
        }

        foreach ((Entity entity, bool visible) in actors.Values)
        {
            switch (entity.GetType().Name)
            {
                case "EntityWreck":
                    SyncWreck(entity, visible, time);
                    break;
                case "EntityRailCar":
                    SyncRailCar(entity, time);
                    break;
            }
        }

        // The lamps of a hidden vehicle would still light up the ground.
        if (System("Ricochet.Vehicles.VehicleSystem") is { } vehicles)
        {
            foreach (Entity vehicle in ((Array)Get(vehicles, "Vehicles")!).Cast<Entity>())
            {
                bool shown = actors.TryGetValue(vehicle.EntityId, out (Entity Entity, bool Visible) actor) ? actor.Visible : vehicle.IsRendered;
                if (!shown) (Get(vehicle, "Lights") as IDisposable)?.Dispose();
            }
        }
    }

    private static (float X, float Z) TiltAt(DirectorReplayModEffect[] track, double time)
    {
        int next = 0, high = track.Length;
        while (next < high)
        {
            int middle = next + (high - next) / 2;
            if (track[middle].StartSeconds <= time) next = middle + 1; else high = middle;
        }
        if (next == 0) return (track[0].Values[0], track[0].Values[1]);
        DirectorReplayModEffect from = track[next - 1];
        if (next == track.Length) return (from.Values[0], from.Values[1]);
        DirectorReplayModEffect to = track[next];
        // Nothing was recorded while it stood still, so the way to the next one starts just before it.
        double start = Math.Max(from.StartSeconds, to.StartSeconds - 0.12d);
        float share = (float)Math.Clamp((time - start) / Math.Max(0.001d, to.StartSeconds - start), 0d, 1d);
        return (from.Values[0] + (to.Values[0] - from.Values[0]) * share, from.Values[1] + (to.Values[1] - from.Values[1]) * share);
    }

    /// <summary>A wreck burns out by its age, which would run on while the replay is paused.</summary>
    private void SyncWreck(Entity wreck, bool visible, double time)
    {
        float recorded = wreck.WatchedAttributes.GetFloat("ricochetWreckAge");
        if (!wrecks.TryGetValue(wreck.EntityId, out (float Age, double Since) known) || known.Age != recorded || time < known.Since)
            wrecks[wreck.EntityId] = known = (recorded, time);
        // Old enough to be cold: no light where the wreck is not yet, or not any more.
        SetField(wreck, "age", visible ? recorded + (float)(time - known.Since) : 1e6f);
    }

    /// <summary>Puts a car's wheels on the track below its recorded place, without moving the car.</summary>
    private void SyncRailCar(Entity car, double time)
    {
        EntityPos pos = car.Pos;
        Vec3d at = pos.XYZ;
        Vec3d motion = pos.Motion.Clone();
        float yaw = pos.Yaw;
        double speed = 0d;
        if (cars.TryGetValue(car.EntityId, out (Vec3d Place, double Time) last) && time - last.Time is > 0d and < 1d)
            speed = ((at.X - last.Place.X) * Math.Sin(yaw) + (at.Z - last.Place.Z) * Math.Cos(yaw)) / (time - last.Time);
        cars[car.EntityId] = (at, time);
        SetProperty(car, "Speed", speed);
        if (Get(car, "Derailed") is not true && System("Ricochet.Trains.TrackSystem") is { } system
            && ((IDictionary)Get(Get(system, "Track")!, "Pieces")!).Count > 0)
        {
            try
            {
                (double gap, double aside) = RailGap(car, at);
                if (Get(car, "onRails") is not true || Math.Abs(gap) > 8d || aside > 1.5d)
                {
                    Call(car, "loadRails");
                    if (Call(car, "Place") is not true) return;
                    pos.Yaw = yaw;
                    gap = RailGap(car, at).Gap;
                }
                Call(car, "MoveAlong", gap);
                Call(car, "Place");
            }
            finally
            {
                pos.SetPos(at.X, at.Y, at.Z);
                pos.Yaw = yaw;
                pos.Motion.Set(motion);
            }
        }
        if (tilts.TryGetValue(car.EntityId, out (float X, float Z) tilt))
        {
            SetProperty(car, "Pitch", (double)-tilt.Z);
            SetProperty(car, "Roll", (double)-tilt.X);
        }
    }

    private static (double Gap, double Aside) RailGap(Entity car, Vec3d at)
    {
        object?[] arguments = [at, null];
        double gap = (double)MethodOf(car, "getGap", 2).Invoke(car, arguments)!;
        return (gap, (double)arguments[1]!);
    }

    private void SyncTracks(DirectorReplayModEffectIndex index, double time)
    {
        IReadOnlyList<DirectorReplayModEffect> all = index.All(DirectorReplayModEffectKind.Tracks);
        if (all.Count == 0 || System("Ricochet.Trains.TrackSystem") is not { } system) return;
        int target = 0;
        while (target + 1 < all.Count && all[target + 1].StartSeconds <= time) target++;
        if (target == tracksApplied) return;
        int from = tracksApplied + 1;
        if (target < tracksApplied || tracksApplied < 0)
        {
            from = target;
            while (from > 0 && all[from].Values[0] == 0f) from--;
        }
        for (int i = from; i <= target; i++)
        {
            object current = AllTracks(system);
            // The recorded world is usually this one: nothing to draw again.
            if (all[i].Values[0] != 0f && Serialize(current).AsSpan().SequenceEqual(all[i].Data)) continue;
            liveTracks ??= current;
            adding = true;
            Call(system, "onView", Deserialize(TypeOf("Ricochet.Protocol.TrackView"), all[i].Data));
            adding = false;
        }
        tracksApplied = target;
    }

    private void SyncRubble(DirectorReplayModEffectIndex index, double time, bool jumped)
    {
        IReadOnlyList<DirectorReplayModEffect> all = index.All(DirectorReplayModEffectKind.Rubble);
        if (all.Count == 0 || System(Collapsing + "CollapseSystem") is not { } collapse) return;
        object scene = Get(collapse, "scene")!, debris = Get(collapse, "debris")!;
        rubbleTimes ??= all.GroupBy(effect => effect.Owner).ToDictionary(group => group.Key, group => (group.First().StartSeconds, group.Last().StartSeconds));
        if (!jumped)
        {
            found.Clear();
            index.StartedBetween(DirectorReplayModEffectKind.Rubble, lastTime, time, found);
            try
            {
                foreach (DirectorReplayModEffect effect in found) FeedRubble(collapse, scene, effect);
            }
            finally
            {
                feeding = false;
            }
            rubbleDelta = debrisDelta = (float)(time - lastTime);
            return;
        }

        Call(collapse, "clear");
        rubbleDelta = debrisDelta = 0f;
        HashSet<string> sites = rubbleTimes.Where(site => site.Value.First <= time && time <= site.Value.Last + RubbleSilence).Select(site => site.Key).ToHashSet();
        if (sites.Count == 0) return;
        // Let the collapse run again from its start, unseen, up to this moment.
        double clock = sites.Min(site => rubbleTimes[site].First);
        void RunTo(double end)
        {
            while (clock < end - 1e-6)
            {
                double step = Math.Min(end - clock, time - clock > 8d ? 0.2d : 0.05d);
                clock += step;
                feedTime = clock;
                Call(scene, "Advance", clock, (float)step);
                if (time - clock < 6d) Call(debris, "Advance", (float)step);
            }
        }
        try
        {
            feeding = true;
            foreach (DirectorReplayModEffect effect in all)
            {
                if (effect.StartSeconds > time) break;
                if (!sites.Contains(effect.Owner)) continue;
                RunTo(effect.StartSeconds);
                FeedRubble(collapse, scene, effect);
            }
            RunTo(time);
        }
        finally
        {
            feeding = false;
        }
    }

    private void FeedRubble(object collapse, object scene, DirectorReplayModEffect effect)
    {
        float type = effect.Values[0];
        int size = BitConverter.ToInt32(effect.Data);
        object packet = Deserialize(TypeOf("Ricochet.Protocol." + type switch
        {
            DirectorReplayModEffectIndex.RubbleStart => "RubbleStart",
            DirectorReplayModEffectIndex.RubbleMove => "RubbleMotions",
            DirectorReplayModEffectIndex.RubbleSettle => "RubbleSettle",
            _ => "RubbleEnd"
        }), effect.Data[sizeof(int)..(sizeof(int) + size)]);
        if (RubbleBlocks(type) is { } list && Get(packet, list) is int[] ids)
        {
            Dictionary<int, int> here = effect.Text.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('=', 2))
                .ToDictionary(pair => int.Parse(pair[0], CultureInfo.InvariantCulture), pair => capi.World.GetBlock(new AssetLocation(pair[1]))?.Id ?? 0);
            SetProperty(packet, list, ids.Select(id => here.GetValueOrDefault(id, id)).ToArray());
        }
        feedTime = effect.StartSeconds;
        feeding = true;
        try
        {
            switch (type)
            {
                case DirectorReplayModEffectIndex.RubbleStart:
                    byte[] chisels = effect.Data[(sizeof(int) + size)..];
                    feedChisels = chisels.Length > 0 ? TreeAttribute.CreateFromBytes(chisels) : null;
                    Call(collapse, "onStart", packet);
                    break;
                case DirectorReplayModEffectIndex.RubbleMove:
                    Call(scene, "Move", packet, feedTime);
                    break;
                case DirectorReplayModEffectIndex.RubbleSettle:
                    Call(scene, "Settle", packet);
                    break;
                default:
                    Call(scene, "End", packet, feedTime);
                    break;
            }
        }
        finally
        {
            feedChisels = null;
        }
    }

    /// <summary>The flying bits of Ricochet's CollapseEffects.Break, without its dust and sounds.</summary>
    private void ThrowDebris(object debris, object end)
    {
        int[] blocks = (int[])Get(end, "CrumbBlocks")!;
        float[] places = (float[])Get(end, "CrumbPlaces")!;
        int count = Math.Min(blocks.Length, places.Length / 3);
        if (count == 0) return;
        Vector3 At(int i) => new(places[i * 3], places[i * 3 + 1], places[i * 3 + 2]);
        Vec3d origin = Position(end);
        float speed = Math.Max(Convert.ToSingle(Get(end, "HitSpeed")), 3f);
        Vector3 middle = Vector3.Zero;
        for (int i = 0; i < count; i++) middle += At(i) / count;
        int each = Math.Clamp(8 / count, 2, 5);
        for (int i = 0; i < Math.Min(count, 14); i++)
        {
            int from = count > 14 ? i * count / 14 : i;
            if (capi.World.GetBlock(blocks[from]) is not { } block) continue;
            Vector3 at = At(from), outward = at - middle;
            outward = outward.LengthSquared() > 0.01f ? Vector3.Normalize(outward) : Vector3.Zero;
            for (int k = 0; k < each; k++) Call(debris, "Throw", block, origin.X + at.X, origin.Y + at.Y, origin.Z + at.Z, outward, speed);
        }
    }

    private void SyncFires(DirectorReplayModEffectIndex index, double time, bool show)
    {
        if (System("Ricochet.Flames.FlameSystem") is { } system)
        {
            foreach (object ground in Items(system, "ground") ?? Array.Empty<object>())
                if (Get(ground, "Light") is { } light) SetProperty(light, "Strength", 0f);
            foreach (object? jet in ((IDictionary)Get(system, "jets")!).Values) SetProperty(Get(jet!, "light")!, "Strength", 0f);
        }
        found.Clear();
        if (show) index.ActiveAt(DirectorReplayModEffectKind.Fire, time, found);
        Dictionary<string, (Vec3d At, float Level)> burning = new();
        foreach (DirectorReplayModEffect fire in found)
        {
            Vec3d at = new(fire.X, fire.Y, fire.Z);
            string key = fire.Owner.Length > 0 ? fire.Owner : Place(fire.X, fire.Y, fire.Z);
            if (fire.Owner.Length == 0)
            {
                at.Y += 0.5d;
                // Like Ricochet: one light for all flames within three blocks.
                if (!burning.ContainsKey(key) && burning.Any(other => other.Key.Contains(' ') && other.Value.At.SquareDistanceTo(at) < 9f)) continue;
            }
            burning[key] = (at, fire.Values[0] * fire.Values[1] * (fire.Owner.Length > 0 ? 1f : (float)Math.Min(1d, fire.EndSeconds - time)));
        }
        foreach (string gone in fires.Keys.Where(key => !burning.ContainsKey(key)).ToArray())
        {
            capi.Render.RemovePointLight(fires[gone]);
            fires.Remove(gone);
        }
        foreach ((string key, (Vec3d at, float level)) in burning)
        {
            if (!fires.TryGetValue(key, out ReplayLight? light))
            {
                fires[key] = light = new ReplayLight(at);
                capi.Render.AddPointLight(light);
            }
            light.Pos.Set(at);
            // The flicker of Ricochet's FlameLight, on replay time.
            double beat = time + (at.X * 0.37d + at.Z * 0.73d) % 10d;
            float shine = level * (float)(0.88d + 0.07d * Math.Sin(beat * 23d) + 0.05d * Math.Sin(beat * 41d));
            light.Color.Set(0.16f * shine, 0.52f * shine, shine);
        }
    }

    private void SyncKicks(DirectorReplayModEffectIndex index, double time, long now, bool jumped)
    {
        if (!jumped)
        {
            found.Clear();
            index.StartedBetween(DirectorReplayModEffectKind.GunFire, lastTime, time, found);
            foreach (DirectorReplayModEffect shot in found)
            {
                if (capi.World.BlockAccessor.GetBlockEntity(ReadPos(shot.Text)) is not { } gun || gun.GetType().Name != "BlockEntityPillbox"
                    || Get(gun, "gun") is not { } renderer) continue;
                adding = true;
                Call(renderer, "Fire", new Vec3d(shot.Values[0], shot.Values[1], shot.Values[2]));
                adding = false;
            }
        }
        found.Clear();
        index.ActiveAt(DirectorReplayModEffectKind.Kick, time, found);
        index.ActiveAt(DirectorReplayModEffectKind.GunFire, time, found);
        foreach (DirectorReplayModEffect shot in found)
        {
            if (capi.World.BlockAccessor.GetBlockEntity(ReadPos(shot.Text)) is not { } gun) continue;
            string? field = gun.GetType().Name switch
            {
                "BlockEntityHeavyGun" => "renderer",
                "BlockEntityPillbox" => shot.Kind == DirectorReplayModEffectKind.Kick ? "cannon" : "gun",
                _ => null
            };
            if (field is not null && Get(gun, field) is { } renderer)
                SetField(renderer, "firedAt", now - (long)Math.Round((time - shot.StartSeconds) * 1000d));
        }
    }

    private void SyncReloads(DirectorReplayModEffectIndex index, double time, long now, DirectorReplayManager manager)
    {
        if (ShootingSystem is not { } system || Get(system, "reloads") is not IDictionary list) return;
        found.Clear();
        index.ActiveAt(DirectorReplayModEffectKind.Reload, time, found);
        HashSet<long> active = new();
        foreach (DirectorReplayModEffect reload in found)
        {
            if (!long.TryParse(reload.Owner, NumberStyles.Integer, CultureInfo.InvariantCulture, out long recorded)
                || manager.ReplayEntityIdOf(recorded) is not long id || capi.World.GetItem(new AssetLocation(reload.Text)) is not { } firearm) continue;
            list[id] = Activator.CreateInstance(list.GetType().GetGenericArguments()[1],
                now - (long)Math.Round((time - reload.StartSeconds) * 1000d), firearm, (int)reload.Values[0]);
            active.Add(id);
        }
        foreach (long id in reloading) if (!active.Contains(id)) list.Remove(id);
        reloading.Clear();
        reloading.UnionWith(active);
    }

    private DirectorReplayModEffect? LastHands(long entityId, params string[] kinds)
    {
        if (!actors.ContainsKey(entityId) || indexing is not { IsCompletedSuccessfully: true } task
            || DirectorReplayRuntime.Manager?.RecordedEntityIdOf(entityId) is not long recorded) return null;
        string owner = recorded.ToString(CultureInfo.InvariantCulture);
        List<DirectorReplayModEffect> recent = new();
        task.Result.StartedBetween(DirectorReplayModEffectKind.Hands, shownTime - 120d, shownTime, recent);
        return recent.LastOrDefault(effect => effect.Owner == owner && kinds.Any(kind => effect.Text.StartsWith(kind, StringComparison.Ordinal)));
    }

    // ---- Helpers. ----

    private IPlayer PlayerOf(Entity entity)
    {
        if (!players.TryGetValue(entity, out IPlayer? player))
        {
            player = DispatchProxy.Create<IPlayer, RicochetReplayPlayer>();
            ((RicochetReplayPlayer)(object)player).Body = (EntityPlayer)entity;
            players[entity] = player;
        }
        return player;
    }

    private static readonly Dictionary<Type, FieldInfo?> poseOwners = new();

    private static Entity? PoseOwner(object pose)
    {
        Type type = pose.GetType();
        if (!poseOwners.TryGetValue(type, out FieldInfo? field))
        {
            for (Type? t = type; t is not null && field is null; t = t.BaseType)
                field = t.GetFields(Any | BindingFlags.DeclaredOnly).FirstOrDefault(f => !f.IsStatic && typeof(Entity).IsAssignableFrom(f.FieldType));
            poseOwners[type] = field;
        }
        return field?.GetValue(pose) as Entity;
    }

    private static Vec3d Middle(BlockPos pos) => new(pos.X + 0.5d, pos.InternalY + 0.5d, pos.Z + 0.5d);

    private static string Write(BlockPos pos) => string.Create(CultureInfo.InvariantCulture, $"{pos.X},{pos.Y},{pos.Z},{pos.dimension}");

    private static BlockPos ReadPos(string text)
    {
        int[] n = text.Split(',').Select(part => int.Parse(part, CultureInfo.InvariantCulture)).ToArray();
        return new BlockPos(n[0], n[1], n[2], n[3]);
    }

    private static byte[] Serialize(object packet)
    {
        using MemoryStream stream = new();
        ProtoBuf.Serializer.NonGeneric.Serialize(stream, packet);
        return stream.ToArray();
    }

    private static object Deserialize(Type type, byte[] data) => ProtoBuf.Serializer.NonGeneric.Deserialize(type, new MemoryStream(data));
}

/// <summary>Stands in for the player of a replay copy where Ricochet goes through the online players.</summary>
public class RicochetReplayPlayer : DispatchProxy
{
    internal EntityPlayer? Body { get; set; }

    protected override object? Invoke(MethodInfo? method, object?[]? arguments) => method?.Name switch
    {
        "get_Entity" => Body,
        "get_PlayerUID" => Body?.PlayerUID,
        "get_PlayerName" => Body?.GetName(),
        _ => method?.ReturnType is { IsValueType: true } type && type != typeof(void) ? Activator.CreateInstance(type) : null
    };
}
