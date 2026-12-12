using Block = Vintagestory.API.Common.Block;
using Vintagestory.API.MathTools;
using VSDirector.Data;
using VSDirector.Replay;

namespace VSDirector.Gui;

/// <summary>
/// Activity presets (research/smart-presets-directing-research.md, travel/activity section):
/// journey montage, farming, hunting, mining, tree felling and cave diving. They share a
/// small shot vocabulary — following, leading, side tracking, pass-by, extreme long shot,
/// aerial reveal, low ground tracking, overhead, arc, POV, block's-eye insert — and compress
/// long stretches with speed ramps (process montage) so each shot plays about 3-4 s at 1x.
/// </summary>
internal sealed partial class DirectorWorkspaceHud
{
    private enum ShotKind
    {
        Following, Leading, SideTrack, LowGround, Overhead, Arc, Pov, Shoulder, CaveShoulder, CaveLow,
        AerialReveal, ExtremeLong, PassBy, WorkInsert, Establish, CaveMouth, Emergence
    }

    /// <summary>A planned activity shot. Times are absolute replay seconds; Focus is a world point for tripods.</summary>
    private readonly record struct ActivityShot(double Start, double End, ShotKind Kind, DirectorReplayActorPathSource Actor,
        PresetPoint? Focus = null);

    private static void AddActivityPresets(PresetAdder add)
    {
        add("smart-journey", PresetSmartGroup, "Smart: journey montage",
            "The next long trip after the playhead (20 s or more of travelling): aerial reveal, then a varied run of travel shots - extreme long shot, following, side tracking, pass-by, low ground, leading, overhead, arc, POV - each about 3.5 s at normal speed with the stretches between sped up, ending on a wide arrival shot.",
            JourneyPreset, PresetNeeds.Player);
        add("smart-farming", PresetSmartGroup, "Smart: farming",
            "The next farming session after the playhead (tilling, planting, harvesting): wide shot of the field, then side, block's-eye inserts from the soil and close shoulder shots, sped up between shots; ends with a crane up over the field.",
            c => WorkPreset(c, "smart-farming", "farming"), PresetNeeds.Player);
        add("smart-mining", PresetSmartGroup, "Smart: mining",
            "The next mining session after the playhead: tight shoulder and low torch-lit angles, block's-eye inserts from the rock face, sped up between shots, with a short push-in on every ore found. Cameras are kept out of the rock (first person when the tunnel is too tight).",
            c => WorkPreset(c, "smart-mining", "mining"), PresetNeeds.Player);
        add("smart-tree-felling", PresetSmartGroup, "Smart: tree felling",
            "The next tree cutting after the playhead: side and block's-eye shots of the chopping, and a wide tripod at half speed when a tree comes down.",
            c => WorkPreset(c, "smart-tree-felling", "tree"), PresetNeeds.Player);
        add("smart-hunting", PresetSmartGroup, "Smart: hunting",
            "The next animal the player kills after the playhead: stalk (low, slow, behind the hunter), chase (leading shot on the prey, following the hunter), the kill over the hunter's shoulder at half speed, then a slow orbit of the catch.",
            HuntingPreset, PresetNeeds.Player);
        add("smart-cave-dive", PresetSmartGroup, "Smart: cave dive",
            "The next time the player goes underground after the playhead: a camera waiting at the cave mouth watches them go into the dark, then tight shoulder, low torch-lit and first-person shots inside (kept out of the rock), and if they come out again a wide shot from outside as they emerge.",
            CaveDivePreset, PresetNeeds.Player);
    }

    // ----- Shared helpers ---------------------------------------------------------------------

    private static DirectorReplayActorSample? PlayerSample(ReplayPresetContext c, string actorKey, double time)
        => c.Document is not null && ActorTrack(c.Document, actorKey) is DirectorReplayActorTrack track ? SampleAt(track, time) : null;

    private static bool Underground(ReplayPresetContext c, DirectorReplayActorSample sample)
    {
        int height = c.Hud.capi.World.BlockAccessor.GetRainMapHeightAt(
            new BlockPos((int)Math.Floor(sample.X), (int)Math.Floor(sample.Y), (int)Math.Floor(sample.Z), sample.Dimension));
        return height > 0 && height > sample.Y + 3d;
    }

    /// <summary>Horizontal travel direction (unit) over the next 2 s, else facing.</summary>
    private static (double X, double Z) Heading(ReplayPresetContext c, string actorKey, double time)
    {
        if (PlayerSample(c, actorKey, time) is DirectorReplayActorSample a && PlayerSample(c, actorKey, time + 2d) is DirectorReplayActorSample b)
        {
            double dx = b.X - a.X, dz = b.Z - a.Z, length = Math.Sqrt(dx * dx + dz * dz);
            if (length > 0.5d) return (dx / length, dz / length);
            return (-Math.Sin(a.Yaw), -Math.Cos(a.Yaw));
        }
        return (0d, -1d);
    }

    /// <summary>Raises a tripod point until it is out of blocks and can see the target (up to 8 blocks).</summary>
    private static PresetPoint ClearTripod(ReplayPresetContext c, PresetPoint camera, PresetPoint target)
    {
        PresetPoint best = camera;
        double bestBlocked = double.MaxValue;
        // Lift first, then walk in toward the subject: a spot inside a hill is never kept when a clear one exists.
        foreach (double toward in new[] { 0d, 0.25d, 0.45d, 0.6d, 0.75d })
        {
            PresetPoint moved = new(camera.X + (target.X - camera.X) * toward, camera.Y + (target.Y - camera.Y) * toward,
                camera.Z + (target.Z - camera.Z) * toward, camera.Dimension);
            for (int lift = 0; lift <= 8; lift += 2)
            {
                PresetPoint candidate = moved with { Y = moved.Y + lift };
                double blocked = (SolidAt(c, candidate.X, candidate.Y, candidate.Z, candidate.Dimension) ? 1d : 0d)
                    + ConversationBlocked(c, target, candidate) + toward * 0.05d;
                if (blocked < bestBlocked) { best = candidate; bestBlocked = blocked; }
                if (blocked < 0.08d) return best;
            }
        }
        return best;
    }

    private static double SurfaceY(ReplayPresetContext c, double x, double z, int dimension, double fallback)
    {
        int height = c.Hud.capi.World.BlockAccessor.GetRainMapHeightAt(new BlockPos((int)Math.Floor(x), 0, (int)Math.Floor(z), dimension));
        return height > 0 ? height + 1d : fallback;
    }

    private static void ApplyRig(ShotKind kind, DirectorReplayElementKeyframe k)
    {
        switch (kind)
        {
            case ShotKind.Following: RigChase(k); k.FollowSmoothTimeSeconds = 0.9d; break;
            case ShotKind.Leading: k.FollowDistance = 5.5d; k.FollowHeight = 0.8d; k.FollowOrbitAngleDegrees = 180d; k.FollowFov = 60f; k.FollowSmoothTimeSeconds = 0.9d; break;
            case ShotKind.SideTrack: k.FollowDistance = 7d; k.FollowHeight = 1.2d; k.FollowOrbitAngleDegrees = 90d; k.FollowFov = 55f; k.FollowSmoothTimeSeconds = 1d; break;
            case ShotKind.LowGround: k.FollowAnchor = CameraFollowAnchor.Body; k.FollowDistance = 4d; k.FollowHeight = 0.2d; k.FollowOrbitAngleDegrees = 35d; k.FollowFov = 62f; k.FollowSmoothTimeSeconds = 0.7d; break;
            case ShotKind.Overhead: k.FollowDistance = 1d; k.FollowHeight = 18d; k.FollowFov = 60f; k.FollowSmoothTimeSeconds = 0.8d; break;
            case ShotKind.Arc: k.FollowDistance = 6d; k.FollowHeight = 1.5d; k.FollowOrbitSpeedDegreesPerSecond = 18d; k.FollowFov = 60f; break;
            case ShotKind.Pov: k.FollowViewMode = CameraFollowViewMode.FirstPerson; k.FollowShowBody = true; k.FollowFov = 75f; break;
            case ShotKind.Shoulder: RigShoulder(k); k.FollowDistance = 3.2d; k.FollowHeight = 0.6d; k.FollowFov = 60f; k.FollowSmoothTimeSeconds = 0.8d; break;
            // Caves: ride the player's own path 3.5 blocks back (always open space), smooth.
            case ShotKind.CaveShoulder: k.FollowDistance = 3.5d; k.FollowHeight = 0.6d; k.FollowFov = 70f; k.FollowSmoothTimeSeconds = 0.7d; k.FollowTrail = true; break;
            case ShotKind.CaveLow: k.FollowAnchor = CameraFollowAnchor.Body; k.FollowDistance = 1.6d; k.FollowHeight = -0.5d; k.FollowOrbitAngleDegrees = 150d; k.FollowFov = 80f; k.FollowSmoothTimeSeconds = 0.15d; break;
            default: RigEstablish(k); break;
        }
    }

    /// <summary>
    /// Bakes activity shots: follow kinds go to alternating A/B rows through the directing
    /// rules; tripod kinds get their own row each. <paramref name="realSeconds"/> &gt; 0 plays
    /// that much of each shot at 1x and runs the rest at <paramref name="rate"/>.
    /// </summary>
    private static Guid? BakeActivityShots(ReplayPresetContext c, string id, List<ActivityShot> shots, string emptyKey,
        double realSeconds = 0d, double rate = 1d, bool avoidTerrain = true)
    {
        shots = shots.Where(s => s.End - s.Start > 0.3d).OrderBy(s => s.Start).ToList();
        if (shots.Count == 0)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:" + emptyKey));
            return null;
        }
        DirectorReplayElementTrack a = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, id, "A");
        DirectorReplayElementTrack b = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, id, "B");
        var scene = new SmartScene();
        var rates = new List<RateStep>();
        Guid? first = null;
        int follow = 0;
        foreach (ActivityShot shot in shots)
        {
            double length = shot.End - shot.Start;
            if (realSeconds > 0d && rate > 1.01d && length > realSeconds + 5d)
            {
                rates.Add(new(shot.Start - c.Start, 1, IHold));
                rates.Add(new(shot.Start + realSeconds - c.Start, 1, IEaseIn));
                rates.Add(new(shot.Start + realSeconds + 0.6d - c.Start, rate, IHold));
                rates.Add(new(shot.End - 0.6d - c.Start, rate, IEaseOut));
            }
            switch (shot.Kind)
            {
                case ShotKind.AerialReveal:
                    AddDirectedFollow(c, scene, follow++ % 2 == 0 ? a : b, shot.Actor, shot.Start, length,
                        k => { k.FollowDistance = 4d; k.FollowHeight = 1.6d; k.FollowFov = 60f; k.FollowSmoothTimeSeconds = 0.4d; k.FollowAvoidTerrain = avoidTerrain; },
                        k => { k.FollowDistance = 28d; k.FollowHeight = 24d; k.FollowOrbitAngleDegrees = 25d; k.FollowFov = 55f; });
                    first ??= a.Id;
                    break;
                case ShotKind.ExtremeLong or ShotKind.PassBy or ShotKind.WorkInsert or ShotKind.Establish or ShotKind.CaveMouth or ShotKind.Emergence:
                    Guid tripod = TripodShot(c, id, shot);
                    first ??= tripod;
                    break;
                default:
                    AddDirectedFollow(c, scene, follow++ % 2 == 0 ? a : b, shot.Actor, shot.Start, length, k =>
                    {
                        ApplyRig(shot.Kind, k);
                        // Runtime guard: the camera slides in toward the player whenever rock is in the way.
                        k.FollowAvoidTerrain = avoidTerrain;
                    });
                    first ??= a.Id;
                    break;
            }
        }
        if (rates.Count > 0)
        {
            rates.Add(new(shots[^1].End - c.Start, 1, IHold));
            SpeedPreset(c, rates.ToArray());
        }
        if (!c.Timeline.ElementKeyframes.Any(item => item.TrackId == b.Id)) c.Timeline.Tracks.Remove(b);
        if (!c.Timeline.ElementKeyframes.Any(item => item.TrackId == a.Id)) c.Timeline.Tracks.Remove(a);
        return first;
    }

    /// <summary>Places a static camera for the tripod kinds and returns its row.</summary>
    private static Guid TripodShot(ReplayPresetContext c, string id, ActivityShot shot)
    {
        DirectorReplayActorSample? at = PlayerSample(c, shot.Actor.ActorKey, shot.Start);
        DirectorReplayActorSample? mid = PlayerSample(c, shot.Actor.ActorKey, (shot.Start + shot.End) * 0.5d) ?? at;
        DirectorReplayActorSample? end = PlayerSample(c, shot.Actor.ActorKey, shot.End) ?? mid;
        (double hx, double hz) = Heading(c, shot.Actor.ActorKey, shot.Start);
        // Screen direction: tripods sit on the right of the travel direction.
        (double rx, double rz) = (-hz, hx);
        int dim = at?.Dimension ?? 0;
        PresetPoint camera;
        double frame = 0.45d;
        if (at is not DirectorReplayActorSample s || mid is not DirectorReplayActorSample m || end is not DirectorReplayActorSample e)
        {
            camera = c.CameraPoint;
        }
        else
        {
            switch (shot.Kind)
            {
                case ShotKind.ExtremeLong:
                {
                    double x = m.X + rx * 70d - hx * 10d, z = m.Z + rz * 70d - hz * 10d;
                    camera = new PresetPoint(x, Math.Max(m.Y + 12d, SurfaceY(c, x, z, dim, m.Y) + 4d), z, dim);
                    frame = 0.08d;
                    break;
                }
                case ShotKind.PassBy:
                {
                    // On the path ahead, a step to the side, at eye height: the subject walks up and past.
                    double x = e.X + rx * 2.5d, z = e.Z + rz * 2.5d;
                    camera = new PresetPoint(x, e.Y + 1.4d, z, dim);
                    frame = 0.5d;
                    break;
                }
                case ShotKind.WorkInsert:
                {
                    // Block's-eye view: from the worked block, looking back at the player.
                    PresetPoint focus = shot.Focus ?? new PresetPoint(s.X + hx * 1.5d, s.Y, s.Z + hz * 1.5d, dim);
                    double dx = s.X - focus.X, dz = s.Z - focus.Z, length = Math.Max(0.01d, Math.Sqrt(dx * dx + dz * dz));
                    camera = new PresetPoint(focus.X + 0.5d - dx / length * 0.6d + rx * 0.6d, focus.Y + 0.6d, focus.Z + 0.5d - dz / length * 0.6d + rz * 0.6d, dim);
                    frame = 0.55d;
                    break;
                }
                case ShotKind.CaveMouth:
                {
                    // Outside, behind and above where the player enters, looking into the dark.
                    PresetPoint focus = shot.Focus ?? new PresetPoint(e.X, e.Y, e.Z, dim);
                    double x = focus.X - hx * 6d + rx * 2d, z = focus.Z - hz * 6d + rz * 2d;
                    camera = new PresetPoint(x, Math.Max(focus.Y + 2.5d, SurfaceY(c, x, z, dim, focus.Y) + 1.5d), z, dim);
                    frame = 0.35d;
                    break;
                }
                case ShotKind.Emergence:
                {
                    PresetPoint focus = shot.Focus ?? new PresetPoint(e.X, e.Y, e.Z, dim);
                    double x = focus.X + hx * 9d + rx * 3d, z = focus.Z + hz * 9d + rz * 3d;
                    camera = new PresetPoint(x, Math.Max(focus.Y + 3d, SurfaceY(c, x, z, dim, focus.Y) + 2d), z, dim);
                    frame = 0.3d;
                    break;
                }
                default:
                {
                    PresetPoint focus = shot.Focus ?? new PresetPoint(m.X, m.Y, m.Z, dim);
                    double x = focus.X + rx * 14d - hx * 6d, z = focus.Z + rz * 14d - hz * 6d;
                    camera = new PresetPoint(x, Math.Max(focus.Y + 7d, SurfaceY(c, x, z, dim, focus.Y) + 3d), z, dim);
                    frame = 0.25d;
                    break;
                }
            }
            // Block's-eye inserts stay at the worked block, except among trees where trunks and leaves hide the player.
            if (shot.Kind is not ShotKind.WorkInsert || id == "smart-tree-felling")
                camera = ClearTripod(c, camera, new PresetPoint(m.X, m.Y + 1.5d, m.Z, dim));
        }
        DirectorReplayElementTrack track = PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity, id, shot.Kind.ToString());
        DirectorReplayElementKeyframe key = LookKey(PresetTime(c, shot.Start - c.Start), shot.Actor, DirectorReplayTrackMode.Tripod, camera, IHold);
        key.BodyPart = "body"; key.TrackAutoFrame = true; key.TrackFrameSize = frame; key.TrackSmoothTimeSeconds = 0.6d;
        AddPresetKeyframe(c, track, key);
        EndPresetTrack(c, track, shot.End - c.Start);
        return track.Id;
    }

    // ----- Journey montage ----------------------------------------------------------------------

    /// <summary>First stretch after the playhead with 20 s or more of travel (pauses under 4 s allowed).</summary>
    private static (double From, double To)? NextJourney(ReplayPresetContext c, string actorKey)
    {
        if (c.Document is null) return null;
        double end = SmartEnd(c, 1800d);
        double? from = null;
        double lastMoving = double.NegativeInfinity;
        for (double t = c.Start; t < end; t += 0.5d)
        {
            bool moving = ActorSpeed(c.Document, actorKey, t) > 1.8d;
            if (moving)
            {
                from ??= t;
                lastMoving = t;
            }
            else if (from is double started && t - lastMoving > 4d)
            {
                if (lastMoving - started >= 20d) return (started, lastMoving + 1d);
                from = null;
            }
        }
        return from is double open && lastMoving - open >= 20d ? (open, Math.Min(c.Duration, lastMoving + 1d)) : null;
    }

    private static Guid? JourneyPreset(ReplayPresetContext c)
    {
        if (c.Player is not DirectorReplayActorPathSource player || NextJourney(c, player.ActorKey) is not (double from, double to))
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-journey"));
            return null;
        }
        // About one shot per 12 s of trip, 6 to 14 shots, each 3.5 s at 1x then sped up.
        double span = to - from;
        int count = Math.Clamp((int)Math.Round(span / 12d), 6, 14);
        ShotKind[] cycle =
        {
            ShotKind.ExtremeLong, ShotKind.Following, ShotKind.SideTrack, ShotKind.PassBy, ShotKind.LowGround,
            ShotKind.Leading, ShotKind.Overhead, ShotKind.Arc, ShotKind.Pov, ShotKind.SideTrack
        };
        var shots = new List<ActivityShot>();
        double step = span / count;
        for (int i = 0; i < count; i++)
        {
            double start = from + i * step, end = from + (i + 1) * step;
            ShotKind kind = i == 0 ? ShotKind.AerialReveal : i == count - 1 ? ShotKind.Establish : cycle[(i - 1) % cycle.Length];
            if (PlayerSample(c, player.ActorKey, start) is DirectorReplayActorSample s && (s.Swimming || s.FeetInLiquid)
                && kind is ShotKind.LowGround or ShotKind.PassBy) kind = ShotKind.SideTrack;
            if (PlayerSample(c, player.ActorKey, start) is DirectorReplayActorSample u && Underground(c, u)
                && kind is ShotKind.ExtremeLong or ShotKind.Overhead or ShotKind.AerialReveal) kind = ShotKind.Shoulder;
            shots.Add(new ActivityShot(start, end, kind, player));
        }
        double rate = Math.Clamp((step - 3.5d) / 1.5d, 2d, 12d);
        c.AddedMarkers.Add(new DirectorReplayMarker { Label = "Journey", TimeSeconds = from });
        return BakeActivityShots(c, "smart-journey", shots, "replay-preset-no-journey", realSeconds: 3.5d, rate: rate);
    }

    // ----- Work activities: farming, mining, tree felling ----------------------------------------

    private readonly record struct WorkEvent(double Time, string Kind, PresetPoint Where, bool Payoff);

    private static string? BlockPath(ReplayPresetContext c, int id)
    {
        if (id <= 0) return null;
        Block? block = c.Hud.capi.World.GetBlock(id);
        return block?.Code?.Path;
    }

    private static string? ActivityOfCode(string? path, bool placed)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (path.StartsWith("farmland", StringComparison.Ordinal) || path.StartsWith("crop-", StringComparison.Ordinal)) return "farming";
        if (placed) return null;
        if (path.StartsWith("log-", StringComparison.Ordinal) || path.StartsWith("logsection", StringComparison.Ordinal)
            || path.StartsWith("treehollow", StringComparison.Ordinal)) return "tree";
        if (path.StartsWith("rock-", StringComparison.Ordinal) || path.StartsWith("ore-", StringComparison.Ordinal)
            || path.StartsWith("crackedrock", StringComparison.Ordinal) || path.StartsWith("looseores", StringComparison.Ordinal)) return "mining";
        return null;
    }

    private static string? ActivityOfSound(string location)
    {
        string path = location.ToLowerInvariant();
        if (path.Contains("treefell") || path.Contains("chop")) return "tree";
        if (path.Contains("pickaxe") || path.Contains("rock-")) return "mining";
        if (path.Contains("hoe") || path.Contains("till") || path.Contains("seed")) return "farming";
        return null;
    }

    /// <summary>Classified work around the player: tilling/planting/harvesting, rock/ore breaking, log breaking.</summary>
    private static List<WorkEvent> WorkEvents(ReplayPresetContext c, double from, double to)
    {
        var result = new List<WorkEvent>();
        if (c.Document is null) return result;
        var previous = new Dictionary<(int, int, int, int), int>();
        foreach (DirectorReplayBlockEvent edit in c.Document.BlockEvents.OrderBy(e => e.TimeSeconds))
        {
            var key = (edit.X, edit.Y, edit.Z, edit.Dimension);
            if (edit.TimeSeconds >= from && edit.TimeSeconds <= to)
            {
                bool placed = edit.SolidBlockId > 0;
                string? path = placed ? BlockPath(c, edit.SolidBlockId)
                    : previous.TryGetValue(key, out int before) ? BlockPath(c, before)
                    : c.Hud.capi.World.BlockAccessor.GetBlock(new BlockPos(edit.X, edit.Y, edit.Z, edit.Dimension))?.Code?.Path;
                if (ActivityOfCode(path, placed) is string kind)
                {
                    bool payoff = !placed && path!.StartsWith("ore-", StringComparison.Ordinal);
                    result.Add(new WorkEvent(edit.TimeSeconds, kind, new PresetPoint(edit.X, edit.Y, edit.Z, edit.Dimension), payoff));
                }
            }
            previous[key] = edit.SolidBlockId;
        }
        foreach (DirectorReplaySoundEvent sound in c.Document.SoundEvents)
        {
            if (sound.TimeSeconds < from || sound.TimeSeconds > to || sound.Action != DirectorReplaySoundAction.Play) continue;
            if (ActivityOfSound(sound.Location) is not string kind) continue;
            bool fell = sound.Location.Contains("treefell", StringComparison.OrdinalIgnoreCase);
            if (!fell && result.Any(item => item.Kind == kind && Math.Abs(item.Time - sound.TimeSeconds) < 1d)) continue;
            result.Add(new WorkEvent(sound.TimeSeconds, kind, new PresetPoint(sound.X, sound.Y, sound.Z, c.Pose.Dimension), fell));
        }
        // Several logs gone within a second = a tree came down.
        List<WorkEvent> logs = result.Where(item => item.Kind == "tree" && !item.Payoff).ToList();
        foreach (WorkEvent log in logs)
        {
            if (logs.Count(other => other.Time >= log.Time && other.Time < log.Time + 1d) >= 4
                && !result.Any(item => item.Payoff && item.Kind == "tree" && Math.Abs(item.Time - log.Time) < 3d))
                result.Add(log with { Payoff = true });
        }
        result.Sort((left, right) => left.Time.CompareTo(right.Time));
        return result;
    }

    /// <summary>First cluster of one activity after the playhead (gaps under 12 s), at most 3 minutes.</summary>
    private static List<WorkEvent>? NextWorkSession(ReplayPresetContext c, string kind)
    {
        List<WorkEvent> events = WorkEvents(c, c.Start, SmartEnd(c, 1800d)).Where(item => item.Kind == kind).ToList();
        if (events.Count < 3) return null;
        var session = new List<WorkEvent> { events[0] };
        for (int i = 1; i < events.Count; i++)
        {
            if (events[i].Time - session[^1].Time > 12d || events[i].Time - session[0].Time > 180d)
            {
                if (session.Count >= 3) break;
                session.Clear();
            }
            session.Add(events[i]);
        }
        return session.Count >= 3 ? session : null;
    }

    private static Guid? WorkPreset(ReplayPresetContext c, string id, string kind)
    {
        if (c.Player is not DirectorReplayActorPathSource player || NextWorkSession(c, kind) is not List<WorkEvent> session)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-activity"));
            return null;
        }
        double from = Math.Max(c.Start, session[0].Time - 2.5d);
        double to = Math.Min(c.Duration, session[^1].Time + 2d);
        bool underground = PlayerSample(c, player.ActorKey, session[0].Time) is DirectorReplayActorSample first && Underground(c, first);
        ShotKind[] cycle = kind switch
        {
            // Few shot types, long holds (research: deliberate cuts, minimum 4 s on calm work).
            "mining" => underground
                ? new[] { ShotKind.CaveShoulder, ShotKind.SideTrack }
                : new[] { ShotKind.Shoulder, ShotKind.SideTrack },
            "tree" => new[] { ShotKind.SideTrack, ShotKind.Shoulder },
            _ => new[] { ShotKind.SideTrack, ShotKind.Shoulder, ShotKind.WorkInsert }
        };
        // Shot boundaries every ~8 s of work, a 3 s payoff shot round each payoff.
        var shots = new List<ActivityShot>();
        var budget = new SmartEffectBudget(4d);
        double t = from;
        int index = 0;
        if (!underground)
        {
            shots.Add(new ActivityShot(t, Math.Min(to, t + 3.5d), ShotKind.Establish, player, session[0].Where));
            t += 3.5d;
        }
        foreach (WorkEvent payoff in session.Where(item => item.Payoff))
        {
            if (payoff.Time - 1.5d < t || payoff.Time + 1.5d > to) continue;
            AddWorkShots(shots, session, player, cycle, ref index, t, payoff.Time - 1.5d);
            ShotKind payoffKind = kind == "tree" ? ShotKind.Establish : underground ? ShotKind.CaveShoulder : ShotKind.Shoulder;
            shots.Add(new ActivityShot(payoff.Time - 1.5d, payoff.Time + 1.5d, payoffKind, player, payoff.Where));
            if (budget.TryClaim(payoff.Time))
            {
                double at = payoff.Time - c.Start;
                SpeedPreset(c, new(at - 0.5d, 1, IEaseIn), new(at - 0.2d, 0.5, IHold), new(at + 0.8d, 1));
                if (kind == "mining") FovPreset(c, false, new FovStep(at - 0.3d, c.BaseFov, IEaseOut), new FovStep(at + 0.6d, c.BaseFov - 8f, IEase), new FovStep(at + 1.4d, c.BaseFov, IHold));
            }
            c.AddedMarkers.Add(new DirectorReplayMarker { Label = kind == "tree" ? "Timber!" : "Ore", TimeSeconds = payoff.Time });
            t = payoff.Time + 1.5d;
        }
        AddWorkShots(shots, session, player, cycle, ref index, t, kind == "farming" && !underground ? to - 4d : to);
        if (kind == "farming" && to - 4d > t)
            shots.Add(new ActivityShot(to - 4d, to, ShotKind.AerialReveal, player));
        if (underground)
            GradePreset(c, true, new GradeStep(from - c.Start, Contrast: 0.2f, Vignette: 0.4f, Interpolation: IHold), new GradeStep(to - c.Start, Interpolation: IHold));
        return BakeActivityShots(c, id, shots, "replay-preset-no-activity", realSeconds: 5d, rate: 2d);
    }

    private static void AddWorkShots(List<ActivityShot> shots, List<WorkEvent> session, DirectorReplayActorPathSource player,
        ShotKind[] cycle, ref int index, double from, double to)
    {
        if (to - from < 4d)
        {
            if (shots.Count > 0 && to > shots[^1].End) shots[^1] = shots[^1] with { End = to };
            return;
        }
        int count = Math.Max(1, (int)Math.Round((to - from) / 10d));
        double step = (to - from) / count;
        for (int i = 0; i < count; i++)
        {
            double start = from + i * step, end = from + (i + 1) * step;
            ShotKind kind = cycle[index++ % cycle.Length];
            // Block's-eye inserts look from the block worked on during the shot.
            PresetPoint? focus = session.Where(item => item.Time >= start && item.Time < end).Select(item => (PresetPoint?)item.Where).FirstOrDefault();
            if (kind == ShotKind.WorkInsert && focus is null) kind = ShotKind.Shoulder;
            shots.Add(new ActivityShot(start, end, kind, player, focus));
        }
    }

    // ----- Hunting ----------------------------------------------------------------------------------

    private static Guid? HuntingPreset(ReplayPresetContext c)
    {
        if (c.Player is not DirectorReplayActorPathSource hunter || c.Document is null)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-player"));
            return null;
        }
        SmartEvent? kill = null;
        DirectorReplayActorPathSource? prey = null;
        foreach (SmartEvent candidate in Deaths(c, c.Start, c.Duration))
        {
            if (SourceByKey(c, candidate.ActorKey) is not DirectorReplayActorPathSource victim || victim.IsPlayer) continue;
            if (KillerOf(c, victim.ActorKey, candidate.Time) is not DirectorReplayActorPathSource by || !by.IsPlayer) continue;
            kill = candidate; prey = victim; hunter = by;
            break;
        }
        if (kill is not SmartEvent hit || prey is not DirectorReplayActorPathSource animal)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-hunt"));
            return null;
        }
        double death = hit.Time;
        // Chase starts when the prey began running (or 6 s before), stalk covers up to 12 s before that.
        double chase = death - 6d;
        for (double t = death - 1d; t > Math.Max(c.Start, death - 20d); t -= 0.5d)
        {
            if (ActorSpeed(c.Document, animal.ActorKey, t) < 2.5d) { chase = Math.Min(death - 2d, t + 0.5d); break; }
            chase = t;
        }
        double stalk = Math.Max(c.Start, chase - 12d);
        var shots = new List<ActivityShot>();
        if (chase - stalk >= 2d)
        {
            double half = stalk + (chase - stalk) / 2d;
            if (chase - stalk >= 8d)
            {
                shots.Add(new ActivityShot(stalk, half, ShotKind.SideTrack, hunter));
                shots.Add(new ActivityShot(half, chase, ShotKind.Shoulder, hunter));
            }
            else shots.Add(new ActivityShot(stalk, chase, ShotKind.Shoulder, hunter));
        }
        double kill0 = death - 2.5d;
        if (kill0 - chase >= 8d)
        {
            double half = chase + (kill0 - chase) / 2d;
            shots.Add(new ActivityShot(chase, half, ShotKind.Leading, animal));
            shots.Add(new ActivityShot(half, kill0, ShotKind.Following, hunter));
        }
        else if (kill0 - chase >= 1d)
        {
            if (shots.Count > 0 && kill0 - chase < 4d) shots[^1] = shots[^1] with { End = kill0 };
            else shots.Add(new ActivityShot(chase, kill0, ShotKind.Following, hunter));
        }
        Guid? id = BakeActivityShots(c, "smart-hunting", shots, "replay-preset-no-hunt", avoidTerrain: true);
        // The kill: over the hunter's shoulder at the prey, half speed, then a slow orbit of the catch.
        double at = death - c.Start;
        DirectorReplayElementTrack view = PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity, "smart-hunting", PrettyActorName(hunter));
        DirectorReplayElementKeyframe key = LookKey(PresetTime(c, at - 2.5d), animal, DirectorReplayTrackMode.OverShoulder, c.CameraPoint);
        key.SecondaryEntityActorKey = hunter.ActorKey; key.SecondaryEntityId = hunter.EntityId;
        key.BodyPart = "body"; key.TrackSmoothTimeSeconds = 0.2d;
        AddPresetKeyframe(c, view, key);
        EndPresetTrack(c, view, at + 0.4d);
        DirectorReplayElementTrack orbit = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, "smart-hunting", PlayerLabel(animal));
        AddDirectedFollow(c, new SmartScene(), orbit, animal, death + 0.4d, 4d, r =>
        {
            r.FollowAnchor = CameraFollowAnchor.Body; r.FollowDistance = 3.5d; r.FollowHeight = 1d; r.FollowFov = 60f;
            r.FollowOrbitSpeedDegreesPerSecond = 15d;
        });
        SpeedPreset(c, new(at - 0.6d, 1, IEaseIn), new(at - 0.3d, 0.5, IHold), new(at + 0.4d, 1));
        c.AddedMarkers.Add(new DirectorReplayMarker { Label = "Hunt · " + PrettyActorName(animal), TimeSeconds = death });
        return id ?? view.Id;
    }

    // ----- Cave dive --------------------------------------------------------------------------------

    private static Guid? CaveDivePreset(ReplayPresetContext c)
    {
        if (c.Player is not DirectorReplayActorPathSource player || c.Document is null)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-player"));
            return null;
        }
        if (FindCaveDive(c, player) is not (double into, var exit))
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-cave"));
            return null;
        }
        double inside = Math.Min(exit ?? into + 60d, into + 60d);
        PresetPoint? mouth = PlayerSample(c, player.ActorKey, into) is DirectorReplayActorSample m
            ? new PresetPoint(m.X, m.Y, m.Z, m.Dimension) : null;
        var shots = new List<ActivityShot>
        {
            // Entry: chase from behind as they walk in (a fixed camera at the mouth often faced the hill).
            new(Math.Max(c.Start, into - 4d), into + 1.5d, ShotKind.Following, player, mouth)
        };
        ShotKind[] cycle = { ShotKind.CaveShoulder, ShotKind.Pov };
        double t0 = into + 1.5d;
        int count = Math.Max(1, (int)Math.Round((inside - t0) / 8d));
        double step = (inside - t0) / count;
        for (int i = 0; i < count && step >= 4d; i++)
            shots.Add(new ActivityShot(t0 + i * step, t0 + (i + 1) * step, cycle[i % cycle.Length], player));
        if (exit is double outAt && outAt <= into + 60d)
        {
            PresetPoint? opening = PlayerSample(c, player.ActorKey, outAt) is DirectorReplayActorSample o
                ? new PresetPoint(o.X, o.Y, o.Z, o.Dimension) : null;
            shots.Add(new ActivityShot(outAt - 1d, Math.Min(c.Duration, outAt + 5d), ShotKind.Emergence, player, opening));
        }
        GradePreset(c, true, new GradeStep(into - c.Start), new GradeStep(into + 1.5d - c.Start, Contrast: 0.22f, Vignette: 0.45f),
            new GradeStep(inside - c.Start, Contrast: 0.22f, Vignette: 0.45f), new GradeStep(inside + 1d - c.Start));
        c.AddedMarkers.Add(new DirectorReplayMarker { Label = "Cave", TimeSeconds = into });
        // Long dives: the first 4 s of each inside shot at 1x, the rest at 3x.
        return BakeActivityShots(c, "smart-cave-dive", shots, "replay-preset-no-cave", realSeconds: 5d, rate: inside - into > 40d ? 2d : 1d,
            avoidTerrain: true);
    }

    /// <summary>First time after the playhead the player goes underground (3 s on the surface, then 5 s under) and when they come out (within 4 min).</summary>
    private static (double Into, double? Exit)? FindCaveDive(ReplayPresetContext c, DirectorReplayActorPathSource player)
    {
        double end = SmartEnd(c, 1800d);
        double? surfaceSince = null, entry = null;
        for (double t = c.Start; t < end; t += 0.5d)
        {
            if (PlayerSample(c, player.ActorKey, t) is not DirectorReplayActorSample s) continue;
            bool under = Underground(c, s);
            if (!under) { surfaceSince ??= t; continue; }
            if (surfaceSince is double since && t - since >= 3d)
            {
                // Must stay under for 5 s to count as going in.
                bool stays = true;
                for (double u = t; u < Math.Min(end, t + 5d); u += 1d)
                    if (PlayerSample(c, player.ActorKey, u) is DirectorReplayActorSample v && !Underground(c, v)) { stays = false; break; }
                if (stays) { entry = t; break; }
            }
            surfaceSince = null;
        }
        if (entry is not double into) return null;
        double? exit = null;
        for (double t = into + 5d; t < Math.Min(end, into + 240d); t += 0.5d)
        {
            if (PlayerSample(c, player.ActorKey, t) is DirectorReplayActorSample s && !Underground(c, s)
                && PlayerSample(c, player.ActorKey, t + 2d) is DirectorReplayActorSample s2 && !Underground(c, s2)) { exit = t; break; }
        }
        return (into, exit);
    }
}
