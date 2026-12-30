using Block = Vintagestory.API.Common.Block;
using BlockLayersAccess = Vintagestory.API.Common.BlockLayersAccess;
using Vintagestory.API.MathTools;
using VSDirector.Data;
using VSDirector.Replay;

namespace VSDirector.Gui;

/// <summary>
/// Shared directing rules for smart presets (research/smart-presets-directing-research.md):
/// every smart follow shot keeps one side of the action per scene (180° rule) and is moved
/// out of blocks; the planner (<see cref="DirectorSmartDirection"/>) handles lead-in, hold,
/// minimum shot length and target switching.
/// </summary>
internal sealed partial class DirectorWorkspaceHud
{
    private const double GoldenHourTick = 18300d;
    private const double SunriseTick = 6000d;
    private const double SunsetTick = 18600d;

    /// <summary>One scene = shots close in time and place; they share one side of the action line.</summary>
    private sealed class SmartScene
    {
        public double LastEnd = double.NegativeInfinity;
        public double OriginX, OriginZ;
        public int Dimension;
        public double AxisX, AxisZ;
        public int Side;
    }

    private static CameraFollowTargetPose? FollowTargetAt(ReplayPresetContext c, string actorKey, double time,
        CameraFollowAnchor anchor)
    {
        if (c.Document is null || ActorTrack(c.Document, actorKey) is not DirectorReplayActorTrack track
            || SampleAt(track, time) is not DirectorReplayActorSample sample) return null;
        double yaw = anchor == CameraFollowAnchor.Body && sample.BodyYaw != 0f ? sample.BodyYaw : sample.Yaw;
        return new CameraFollowTargetPose(sample.X, sample.Y + (DirectorReplaySubject.IsLying(sample) ? 0.5d : anchor == CameraFollowAnchor.Body ? 0.9d : 1.5d), sample.Z,
            sample.Dimension, yaw * 180d / Math.PI, 0d);
    }

    private static CameraFollowRig RigOf(DirectorReplayElementKeyframe k) => new()
    {
        ViewMode = k.FollowViewMode, Anchor = k.FollowAnchor,
        OffsetX = k.FollowOffsetX, OffsetY = k.FollowOffsetY, OffsetZ = k.FollowOffsetZ,
        Distance = k.FollowDistance, Height = k.FollowHeight, OrbitAngleDegrees = k.FollowOrbitAngleDegrees,
        Fov = k.FollowFov, WorldAligned = k.FollowWorldAligned, RollDegrees = k.Roll
    };

    private static bool SolidAt(ReplayPresetContext c, double x, double y, double z, int dimension)
    {
        Block block = c.Hud.capi.World.BlockAccessor.GetBlock(
            new BlockPos((int)Math.Floor(x), (int)Math.Floor(y), (int)Math.Floor(z), dimension), BlockLayersAccess.Solid);
        return block.Id != 0 && (block.CollisionBoxes is { Length: > 0 } || ViewBlockingMaterial(block));
    }

    /// <summary>0 = clear view of the subject for the whole shot, 1 = camera buried.</summary>
    private static double RigBlocked(ReplayPresetContext c, string actorKey, double start, double length,
        DirectorReplayElementKeyframe k, out (double X, double Z)? midCamera)
    {
        midCamera = null;
        if (k.FollowViewMode == CameraFollowViewMode.FirstPerson) return 0d;
        CameraFollowRig rig = RigOf(k);
        double sum = 0d;
        int count = 0;
        foreach (double share in new[] { 0.5d, 0.1d, 0.9d })
        {
            if (FollowTargetAt(c, actorKey, start + length * share, k.FollowAnchor) is not CameraFollowTargetPose target) continue;
            CameraFollowPose pose = CameraFollowMath.Evaluate(rig, target);
            if (count == 0) midCamera = (pose.X, pose.Z);
            PresetPoint eye = new(target.X, target.Y, target.Z, target.Dimension);
            PresetPoint camera = new(pose.X, pose.Y, pose.Z, target.Dimension);
            sum += Math.Min(1d, ConversationBlocked(c, eye, camera) + (SolidAt(c, pose.X, pose.Y, pose.Z, target.Dimension) ? 1d : 0d));
            count++;
        }
        return count == 0 ? 0d : sum / count;
    }

    /// <summary>
    /// Applies the 180° rule and the clip check to a follow keyframe already holding its rig.
    /// <paramref name="start"/> is absolute replay time.
    /// </summary>
    private static void DirectFollow(ReplayPresetContext c, SmartScene scene, DirectorReplayActorPathSource actor,
        double start, double length, DirectorReplayElementKeyframe k)
    {
        if (c.Document is null || k.FollowViewMode == CameraFollowViewMode.FirstPerson) return;
        if (FollowTargetAt(c, actor.ActorKey, start + length * 0.5d, k.FollowAnchor) is not CameraFollowTargetPose subject) return;

        bool newScene = start - scene.LastEnd > 3d || subject.Dimension != scene.Dimension
            || Math.Sqrt((subject.X - scene.OriginX) * (subject.X - scene.OriginX) + (subject.Z - scene.OriginZ) * (subject.Z - scene.OriginZ)) > 24d;
        if (newScene)
        {
            scene.OriginX = subject.X; scene.OriginZ = subject.Z; scene.Dimension = subject.Dimension; scene.Side = 0;
            string? other = NearestActorKey(c, start + length * 0.5d, subject.X, subject.Y, subject.Z);
            CameraFollowTargetPose? opponent = other is null || other == actor.ActorKey ? null
                : FollowTargetAt(c, other, start + length * 0.5d, CameraFollowAnchor.Body);
            if (opponent is CameraFollowTargetPose o && (o.X - subject.X) * (o.X - subject.X) + (o.Z - subject.Z) * (o.Z - subject.Z) is > 0.25d and < 144d)
            {
                scene.AxisX = o.X - subject.X; scene.AxisZ = o.Z - subject.Z;
            }
            else
            {
                double yaw = subject.YawDegrees * Math.PI / 180d;
                scene.AxisX = -Math.Sin(yaw); scene.AxisZ = -Math.Cos(yaw);
            }
        }
        scene.LastEnd = Math.Max(scene.LastEnd, start + length);

        int SideOf((double X, double Z)? camera)
        {
            if (camera is not (double x, double z)) return 0;
            double cross = scene.AxisX * (z - scene.OriginZ) - scene.AxisZ * (x - scene.OriginX);
            return Math.Abs(cross) < 0.5d ? 0 : Math.Sign(cross);
        }
        DirectorReplayElementKeyframe Mirrored(DirectorReplayElementKeyframe source)
        {
            DirectorReplayElementKeyframe copy = source.DeepClone();
            if (copy.FollowWorldAligned)
            {
                double axisYaw = DirectorSmartDirection.YawToward(0d, 0d, scene.AxisX, scene.AxisZ);
                copy.FollowOrbitAngleDegrees = DirectorSmartDirection.NormalizeDegrees(2d * axisYaw - copy.FollowOrbitAngleDegrees);
                copy.FollowOffsetX = -copy.FollowOffsetX;
            }
            else
            {
                (copy.FollowOrbitAngleDegrees, copy.FollowOffsetX) = DirectorSmartDirection.Mirror(copy.FollowOrbitAngleDegrees, copy.FollowOffsetX);
            }
            return copy;
        }
        DirectorReplayElementKeyframe Changed(DirectorReplayElementKeyframe source, double distance, double height)
        {
            DirectorReplayElementKeyframe copy = source.DeepClone();
            copy.FollowDistance = Math.Max(0.8d, copy.FollowDistance * distance);
            copy.FollowHeight += height;
            return copy;
        }

        double Penalty(DirectorReplayElementKeyframe candidate, int order, out int side)
        {
            double blocked = RigBlocked(c, actor.ActorKey, start, length, candidate, out (double X, double Z)? camera);
            side = SideOf(camera);
            return blocked + (scene.Side != 0 && side != 0 && side != scene.Side ? 0.5d : 0d) + order * 0.01d;
        }

        double best = Penalty(k, 0, out int bestSide);
        DirectorReplayElementKeyframe chosen = k;
        if (best > 0.12d)
        {
            DirectorReplayElementKeyframe mirrored = Mirrored(k);
            DirectorReplayElementKeyframe[] candidates =
            {
                mirrored, Changed(k, 0.6d, 0d), Changed(k, 0.8d, 1.5d), Changed(mirrored, 0.6d, 0d),
                Changed(k, 0.4d, 0.5d), Changed(mirrored, 0.8d, 1.5d)
            };
            for (int i = 0; i < candidates.Length && best > 0.12d; i++)
            {
                double penalty = Penalty(candidates[i], i + 1, out int side);
                if (penalty < best) { best = penalty; chosen = candidates[i]; bestSide = side; }
            }
        }
        if (best > 0.4d && k.FollowViewMode != CameraFollowViewMode.FirstPerson
            && ActorTrack(c.Document, actor.ActorKey) is DirectorReplayActorTrack track && DirectorReplaySubject.CanFilm(track, start, length))
        {
            // Too tight for any third-person spot (narrow tunnel): go through the player's eyes.
            k.FollowViewMode = CameraFollowViewMode.FirstPerson;
            return;
        }
        if (!ReferenceEquals(chosen, k))
        {
            k.FollowOrbitAngleDegrees = chosen.FollowOrbitAngleDegrees;
            k.FollowOffsetX = chosen.FollowOffsetX;
            k.FollowDistance = chosen.FollowDistance;
            k.FollowHeight = chosen.FollowHeight;
        }
        if (scene.Side == 0) scene.Side = bestSide;
    }

    /// <summary>Follow interval with the directing rules applied to its start (and end) rig.</summary>
    private static void AddDirectedFollow(ReplayPresetContext c, SmartScene scene, DirectorReplayElementTrack track,
        DirectorReplayActorPathSource actor, double startAbsolute, double length, Action<DirectorReplayElementKeyframe> rig,
        Action<DirectorReplayElementKeyframe>? rigEnd = null, DirectorReplayElementInterpolation blend = IEase)
    {
        AddFollowInterval(c, track, actor, startAbsolute - c.Start, length, k =>
        {
            k.FollowSmoothTimeSeconds = 0.25d; k.FollowFov = 65f;
            rig(k);
            DirectFollow(c, scene, actor, startAbsolute, length, k);
        }, rigEnd is null ? null : k =>
        {
            rigEnd(k);
            DirectFollow(c, scene, actor, startAbsolute, length, k);
        }, blend);
    }

    /// <summary>Smart beats for the planner: deaths, fights, discoveries, speech, building.</summary>
    private static List<SmartBeat> SmartBeats(ReplayPresetContext c, double from, double to)
    {
        var beats = new List<SmartBeat>();
        foreach (SmartEvent death in Deaths(c, from, to, includeExecutions: true))
            beats.Add(new SmartBeat(death.Time, death.Score, death.Kind, death.ActorKey));
        foreach (SmartEvent hit in HurtEvents(c, from, to))
            beats.Add(new SmartBeat(hit.Time, hit.Score, "fight", hit.ActorKey));
        foreach (SmartSegment turn in VoiceTurns(c, from, to))
            beats.Add(new SmartBeat(turn.Start, 1d, "speech", turn.ActorKey, Math.Min(6d, turn.End - turn.Start)));
        foreach ((double time, DirectorReplayActorPathSource player) in DiscoveryMoments(c, from, to))
            beats.Add(new SmartBeat(time, 2d, "discovery", player.ActorKey, 1.5d));
        foreach (SmartEvent build in Highlights(c, from, to, minGap: 4d).Where(item => item.Kind == "build"))
            if (c.Player is DirectorReplayActorPathSource builder)
                beats.Add(new SmartBeat(build.Time, build.Score, "build", builder.ActorKey, 3d));
        return beats;
    }

    /// <summary>Discovery markers (first copper, tin, clay, chest, trader) with the player who found them.</summary>
    private static List<(double Time, DirectorReplayActorPathSource Player)> DiscoveryMoments(ReplayPresetContext c, double from, double to)
    {
        var result = new List<(double, DirectorReplayActorPathSource)>();
        if (c.Document is null) return result;
        List<DirectorReplayActorPathSource> players = c.Hud.owner.ReplayActorPathSources.Where(source => source.IsPlayer).ToList();
        foreach (DirectorReplayMarker marker in c.Document.Markers.OrderBy(m => m.TimeSeconds))
        {
            if (marker.TimeSeconds < from || marker.TimeSeconds > to || !DirectorDiscovery.TryParseLabel(marker.Label, out string name, out _)) continue;
            DirectorReplayActorPathSource? who = players.FirstOrDefault(p =>
                string.Equals(PrettyActorName(p), name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p.DisplayName, name, StringComparison.OrdinalIgnoreCase));
            if (who is null && players.Count == 1) who = players[0];
            if (who is DirectorReplayActorPathSource player) result.Add((marker.TimeSeconds, player));
        }
        return result;
    }

    // ----- Kill cam -----------------------------------------------------------------------------

    /// <summary>
    /// Killer's shoulder 2.5 s before the blow, 0.5x for 0.6 s around it, then a 2 s frozen
    /// orbit of the victim that starts on the killer's side of the line. One effect at a time.
    /// </summary>
    private static Guid? KillCamPreset(ReplayPresetContext c)
    {
        List<SmartEvent> deaths = Deaths(c, c.Start, c.Duration);
        if (deaths.Count == 0 || SourceByKey(c, deaths[0].ActorKey) is not DirectorReplayActorPathSource victim)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-death"));
            return null;
        }
        double death = deaths[0].Time;
        double at = death - c.Start;
        double lead = Math.Min(2.5d, Math.Max(0d, at));
        DirectorReplayActorPathSource? killer = KillerOf(c, victim.ActorKey, death);
        var scene = new SmartScene();
        Guid first = Guid.Empty;
        double lineYaw = c.Pose.Yaw;
        if (killer is DirectorReplayActorPathSource k && lead >= 1d)
        {
            DirectorReplayElementTrack view = PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity, "smart-kill-cam", PrettyActorName(k));
            DirectorReplayElementKeyframe key = LookKey(PresetTime(c, at - lead), victim, DirectorReplayTrackMode.OverShoulder, c.CameraPoint);
            key.SecondaryEntityActorKey = k.ActorKey; key.SecondaryEntityId = k.EntityId;
            key.BodyPart = "body"; key.TrackSmoothTimeSeconds = 0.2d;
            AddPresetKeyframe(c, view, key);
            EndPresetTrack(c, view, at + 0.3d);
            first = view.Id;
            if (FollowTargetAt(c, k.ActorKey, death, CameraFollowAnchor.Body) is CameraFollowTargetPose from
                && FollowTargetAt(c, victim.ActorKey, death, CameraFollowAnchor.Body) is CameraFollowTargetPose to)
                lineYaw = DirectorSmartDirection.YawToward(from.X, from.Z, to.X, to.Z);
        }
        DirectorReplayElementTrack orbit = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, "smart-kill-cam", PlayerLabel(victim));
        double orbitStart = first == Guid.Empty ? death - lead : death + 0.3d;
        AddDirectedFollow(c, scene, orbit, victim, orbitStart, death + 2.3d - orbitStart, r =>
        {
            r.FollowWorldAligned = true; r.FollowOrbitAngleDegrees = lineYaw;
            r.FollowDistance = 4d; r.FollowHeight = 1.2d; r.FollowSmoothTimeSeconds = 0.15d; r.FollowFov = 60f;
            r.FollowAnchor = CameraFollowAnchor.Body;
        }, r => r.FollowOrbitAngleDegrees = NormalizeDegrees(r.FollowOrbitAngleDegrees + 60d));
        SpeedPreset(c, new(at - 0.6d, 1, IEaseIn), new(at - 0.3d, 0.5, IHold), new(at + 0.3d, 1));
        TimeEffectPreset(c, at + 0.3d, at + 2.3d, DirectorReplayTimeEffect.Freeze, cameraContinues: true);
        GradePreset(c, true, new GradeStep(at - 0.3d), new GradeStep(at, Contrast: 0.2f, Vignette: 0.3f),
            new GradeStep(at + 2.3d, Contrast: 0.2f, Vignette: 0.3f), new GradeStep(at + 3d));
        string label = PresetLang("vsdirector:replay-preset-marker-" + deaths[0].Kind) + " · " + PrettyActorName(victim);
        if (killer is DirectorReplayActorPathSource by) label += " ← " + PrettyActorName(by);
        c.AddedMarkers.Add(new DirectorReplayMarker { Label = label, TimeSeconds = death });
        return first == Guid.Empty ? orbit.Id : first;
    }

    // ----- Death replay -------------------------------------------------------------------------

    /// <summary>
    /// 4 s over the killer's shoulder, 0.35x on the final blow, then the world freezes while the
    /// camera cranes up and away from the body (isolation), the picture drains of colour and fades out.
    /// </summary>
    private static Guid? DeathReplayPreset(ReplayPresetContext c)
    {
        List<SmartEvent> deaths = Deaths(c, c.Start, c.Duration);
        if (deaths.Count == 0 || SourceByKey(c, deaths[0].ActorKey) is not DirectorReplayActorPathSource victim)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-death"));
            return null;
        }
        double death = deaths[0].Time;
        double at = death - c.Start;
        double lead = Math.Min(4d, Math.Max(0d, at));
        DirectorReplayActorPathSource? killer = KillerOf(c, victim.ActorKey, death);
        var scene = new SmartScene();
        Guid first = Guid.Empty;
        double lineYaw = c.Pose.Yaw;
        if (killer is DirectorReplayActorPathSource k && lead >= 1d)
        {
            DirectorReplayElementTrack view = PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity, "smart-death-replay", PrettyActorName(k));
            DirectorReplayElementKeyframe key = LookKey(PresetTime(c, at - lead), victim, DirectorReplayTrackMode.OverShoulder, c.CameraPoint);
            key.SecondaryEntityActorKey = k.ActorKey; key.SecondaryEntityId = k.EntityId;
            key.BodyPart = "body"; key.TrackSmoothTimeSeconds = 0.2d;
            AddPresetKeyframe(c, view, key);
            EndPresetTrack(c, view, at + 0.3d);
            first = view.Id;
            if (FollowTargetAt(c, k.ActorKey, death, CameraFollowAnchor.Body) is CameraFollowTargetPose from
                && FollowTargetAt(c, victim.ActorKey, death, CameraFollowAnchor.Body) is CameraFollowTargetPose to)
                lineYaw = DirectorSmartDirection.YawToward(from.X, from.Z, to.X, to.Z);
        }
        DirectorReplayElementTrack crane = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, "smart-death-replay", PlayerLabel(victim));
        double craneStart = first == Guid.Empty ? death - Math.Min(2d, lead) : death + 0.3d;
        double end = death + 4.3d;
        AddDirectedFollow(c, scene, crane, victim, craneStart, end - craneStart, r =>
        {
            r.FollowWorldAligned = true; r.FollowOrbitAngleDegrees = lineYaw;
            r.FollowDistance = 4d; r.FollowHeight = 1.2d; r.FollowSmoothTimeSeconds = 0.2d; r.FollowFov = 60f;
            r.FollowAnchor = CameraFollowAnchor.Body;
        }, r =>
        {
            r.FollowDistance = 10d; r.FollowHeight = 7d;
            r.FollowOrbitAngleDegrees = NormalizeDegrees(r.FollowOrbitAngleDegrees + 25d);
        });
        SpeedPreset(c, new(at - 0.8d, 1, IEaseIn), new(at - 0.5d, 0.35, IHold), new(at + 0.3d, 1));
        TimeEffectPreset(c, at + 0.3d, at + 4.3d, DirectorReplayTimeEffect.Freeze, cameraContinues: true);
        GradePreset(c, true, new GradeStep(at), new GradeStep(at + 2d, Sepia: 0.7f, Contrast: 0.15f, Vignette: 0.5f),
            new GradeStep(at + 3.3d, Sepia: 0.7f, Contrast: 0.15f, Vignette: 0.5f, Interpolation: ILinear),
            new GradeStep(at + 4.3d, Sepia: 0.7f, Vignette: 0.5f, Fade: 1f, Interpolation: IHold), new GradeStep(at + 4.6d));
        string label = PresetLang("vsdirector:replay-preset-marker-" + deaths[0].Kind) + " · " + PrettyActorName(victim);
        if (killer is DirectorReplayActorPathSource by) label += " ← " + PrettyActorName(by);
        c.AddedMarkers.Add(new DirectorReplayMarker { Label = label, TimeSeconds = death });
        return first == Guid.Empty ? crane.Id : first;
    }

    // ----- Discovery reveal ---------------------------------------------------------------------

    /// <summary>Every discovery: from behind the player 2 s before, pushing in over the shoulder, held 3 s after; warm lift.</summary>
    private static Guid? DiscoveryRevealPreset(ReplayPresetContext c)
    {
        List<(double Time, DirectorReplayActorPathSource Player)> finds = DiscoveryMoments(c, 0d, c.Duration);
        if (finds.Count == 0)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-discoveries"));
            return null;
        }
        DirectorReplayElementTrack a = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, "smart-discovery-cuts", "A");
        DirectorReplayElementTrack b = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, "smart-discovery-cuts", "B");
        var scene = new SmartScene();
        var grades = new List<GradeStep>();
        double lastEnd = double.NegativeInfinity;
        int index = 0;
        foreach ((double time, DirectorReplayActorPathSource player) in finds)
        {
            double start = Math.Max(Math.Max(0d, time - 2d), lastEnd);
            double end = Math.Min(c.Duration, time + 3d);
            if (end - start < 2d) continue;
            AddDirectedFollow(c, scene, index++ % 2 == 0 ? a : b, player, start, end - start, r =>
            {
                r.FollowDistance = 5d; r.FollowHeight = 1.5d; r.FollowFov = 65f;
            }, r =>
            {
                r.FollowDistance = 2.2d; r.FollowHeight = 0.4d; r.FollowOffsetX = 0.55d; r.FollowFov = 55f;
            });
            grades.Add(new GradeStep(start - c.Start));
            grades.Add(new GradeStep(time - c.Start, Sepia: 0.15f, Bloom: 0.35f));
            grades.Add(new GradeStep(end - 0.5d - c.Start, Sepia: 0.15f, Bloom: 0.35f));
            grades.Add(new GradeStep(end - c.Start));
            lastEnd = end;
        }
        if (grades.Count > 0) GradePreset(c, true, grades.ToArray());
        if (!c.Timeline.ElementKeyframes.Any(item => item.TrackId == b.Id)) c.Timeline.Tracks.Remove(b);
        return a.Id;
    }

    // ----- Hero shot -----------------------------------------------------------------------------

    /// <summary>6 s low, near-level push-in on the finished build at golden hour (after its last block).</summary>
    private static Guid? HeroShotPreset(ReplayPresetContext c, BuildSite? known = null, double? atOverride = null)
    {
        if ((known ?? MainBuildSite(c) ?? MostVisitedSite(c)) is not BuildSite site)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-build-site"));
            return null;
        }
        double at = atOverride ?? 0d;
        double far = Math.Clamp(site.Radius * 1.5d + 10d, 12d, 150d);
        double near = Math.Clamp(site.Radius * 1.15d + 7d, 9d, 120d);
        double yaw = c.Pose.Yaw;
        TimeOfDayPreset(c, (at, (int)GoldenHourTick, IHold), (at + 6d, (int)GoldenHourTick, IHold));
        GradePreset(c, true, new GradeStep(at, Sepia: 0.12f, Contrast: 0.12f, Bloom: 0.4f, Vignette: 0.2f, Interpolation: IHold),
            new GradeStep(at + 6d, Interpolation: IHold));
        return OrbitPreset(c, "smart-hero-shot", site.Center,
            new(at, yaw - 8d, -6, far, Interpolation: IEase), new(at + 6d, yaw + 8d, -3, near));
    }

    // ----- Auto director --------------------------------------------------------------------------

    /// <summary>
    /// Directs the next 90 s with the shared rules: shots arrive 2.5 s before each beat and hold
    /// 1.5 s after, deaths outrank fights outrank finds outrank speech outrank building, no flip-flops,
    /// calm stretches get 4.5-7 s travel shots, a wide establishing shot opens and follows each big move.
    /// </summary>
    private static Guid? AutoDirectorPreset(ReplayPresetContext c)
    {
        if (c.Document is null || c.Player is not DirectorReplayActorPathSource player)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-player"));
            return null;
        }
        double end = SmartEnd(c, 90d);
        List<SmartPlannedShot> plan = DirectorSmartDirection.Plan(SmartBeats(c, c.Start, end), c.Start, end);
        Action<DirectorReplayElementKeyframe>[] travel = { RigChase, RigShoulder, RigSide(c), RigDrone, RigFront };
        var shots = new List<SmartShot>();
        var budget = new SmartEffectBudget();
        int rig = 0, fightRig = 0;
        (double X, double Z)? lastPlace = null;
        DirectorReplayActorPathSource subject = player;
        foreach (SmartPlannedShot planned in plan)
        {
            if (planned.Beat is SmartBeat beat && SourceByKey(c, beat.ActorKey) is DirectorReplayActorPathSource who) subject = who;
            else if (planned.Beat is null) subject = player;
            // Dead, downed or missing players only get the shot of their own death. Somebody who is there gets the rest.
            if (planned.Beat?.Kind is not ("death" or "downed" or "execute") && !Filmable(subject))
            {
                List<DirectorReplayActorPathSource> others = Filmable(player) ? [player]
                    : c.Hud.owner.ReplayActorPathSources.Where(source => source.IsPlayer && Filmable(source)).ToList();
                if (others.Count > 0) subject = others.MinBy(source => DistanceTo(source, subject));
            }
            bool Filmable(DirectorReplayActorPathSource source)
                => ActorTrack(c.Document!, source.ActorKey) is DirectorReplayActorTrack track
                    && DirectorReplaySubject.CanFilm(track, planned.Start, planned.Length);
            double DistanceTo(DirectorReplayActorPathSource source, DirectorReplayActorPathSource from)
            {
                if (FollowTargetAt(c, source.ActorKey, planned.Start, CameraFollowAnchor.Body) is not CameraFollowTargetPose a) return double.MaxValue;
                if (FollowTargetAt(c, from.ActorKey, planned.Start, CameraFollowAnchor.Body) is not CameraFollowTargetPose b) return 0d;
                return a.Dimension != b.Dimension ? double.MaxValue : (a.X - b.X) * (a.X - b.X) + (a.Z - b.Z) * (a.Z - b.Z);
            }
            (double X, double Z)? place = FollowTargetAt(c, subject.ActorKey, planned.Start, CameraFollowAnchor.Body) is CameraFollowTargetPose p
                ? (p.X, p.Z) : null;
            bool moved = lastPlace is null || place is (double x, double z) && lastPlace is (double lx, double lz)
                && (x - lx) * (x - lx) + (z - lz) * (z - lz) > 48d * 48d;
            if (place is not null) lastPlace = place;
            Action<DirectorReplayElementKeyframe> shotRig;
            switch (planned.Beat?.Kind)
            {
                case "death" or "downed" or "execute":
                    shotRig = k => { k.FollowDistance = 3.5d; k.FollowHeight = 0.8d; k.FollowOrbitAngleDegrees = 150d; k.FollowFov = 60f; };
                    double hit = planned.Beat.Value.Time - c.Start;
                    if (budget.TryClaim(planned.Beat.Value.Time))
                        SpeedPreset(c, new(hit - 0.6d, 1, IEaseIn), new(hit - 0.3d, 0.5, IHold), new(hit + 0.3d, 1));
                    break;
                case "fight":
                    shotRig = fightRig++ % 2 == 0 ? RigHip : RigLowHero;
                    break;
                case "discovery":
                    shotRig = RigShoulder;
                    break;
                case "speech":
                    shotRig = RigFaceOn;
                    break;
                case "build":
                    shotRig = RigWide;
                    break;
                default:
                    shotRig = moved ? RigEstablish : travel[rig++ % travel.Length];
                    break;
            }
            if (moved && planned.Beat is not null && planned.Length >= 5d)
            {
                // Establish the new place first, then go in.
                shots.Add(new SmartShot(planned.Start, 2.5d, subject, RigEstablish));
                shots.Add(new SmartShot(planned.Start + 2.5d, planned.Length - 2.5d, subject, shotRig));
                continue;
            }
            shots.Add(new SmartShot(planned.Start, planned.Length, subject, shotRig));
        }
        return SmartCuts(c, "smart-auto-director", shots, "replay-preset-no-player");
    }

    private static void RigEstablish(DirectorReplayElementKeyframe k)
    {
        k.FollowDistance = 18d; k.FollowHeight = 8d; k.FollowSmoothTimeSeconds = 1.2d; k.FollowFov = 55f; k.FollowOrbitAngleDegrees = 35d;
    }

    // ----- Mood packs -------------------------------------------------------------------------------

    private static void AddMoodPacks(PresetAdder add)
    {
        add("style-epic-trailer", PresetStyleGroup, "Mood: epic trailer",
            "60 s from the playhead: golden hour, clear sky, punchy contrast with warm bloom. Lay it over any camera preset.",
            c =>
            {
                double length = Math.Min(60d, c.Duration - c.Start);
                VisualPreset(c, DirectorReplayElementTrackType.Weather, length, v => v.Environment.Weather = DirectorReplayWeatherMode.Clear);
                TimeOfDayPreset(c, (0d, (int)GoldenHourTick, IHold), (length, (int)GoldenHourTick, IHold));
                return GradePreset(c, true, new GradeStep(0d), new GradeStep(1d, Sepia: 0.08f, Contrast: 0.25f, Bloom: 0.45f, Vignette: 0.2f),
                    new GradeStep(length - 1d, Sepia: 0.08f, Contrast: 0.25f, Bloom: 0.45f, Vignette: 0.2f), new GradeStep(length));
            });
        add("style-survival-horror", PresetStyleGroup, "Mood: survival horror",
            "60 s from the playhead: night, thick blue-grey fog, drained colour, crushed contrast and a heavy vignette. Lay it over any camera preset.",
            c =>
            {
                double length = Math.Min(60d, c.Duration - c.Start);
                VisualPreset(c, DirectorReplayElementTrackType.Weather, length, v =>
                {
                    v.Environment.OverrideFog = true; v.Environment.FogColor = "#1C2430"; v.Environment.FogDensity = 0.012f;
                });
                TimeOfDayPreset(c, (0d, 22500, IHold), (length, 22500, IHold));
                return GradePreset(c, true, new GradeStep(0d), new GradeStep(1.5d, Sepia: 0.3f, Contrast: 0.3f, Vignette: 0.6f),
                    new GradeStep(length - 1.5d, Sepia: 0.3f, Contrast: 0.3f, Vignette: 0.6f), new GradeStep(length));
            });
    }
}
