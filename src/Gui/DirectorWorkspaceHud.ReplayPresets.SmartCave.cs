using VSDirector.Data;
using VSDirector.Replay;

namespace VSDirector.Gui;

/// <summary>
/// "Cave cross-section": films a cave dive from inside the rock beside the cave. The game
/// does not draw the faces of buried blocks, so a camera inside solid terrain looks straight
/// through it and sees the cave walls, the player and any other caves around them, like a
/// cutaway drawing. The camera keeps to one side of the player's route (it never swaps
/// sides) and deliberately ignores terrain.
/// </summary>
internal sealed partial class DirectorWorkspaceHud
{
    private static void AddCavePresets(PresetAdder add)
    {
        add("smart-cave-xray", PresetSmartGroup, "Smart: cave cross-section",
            "The next cave dive after the playhead, filmed from inside the rock beside the cave so the whole cave system shows from the side, like a cutaway: a wide still shot of the route, a camera sliding along beside the player through the rock, closer and farther in turn, and the wide shot again when they come out. On servers that block seeing underground the camera cannot enter rock.",
            CaveCrossSectionPreset, PresetNeeds.Player);
    }

    private static Guid? CaveCrossSectionPreset(ReplayPresetContext c)
    {
        if (c.Player is not DirectorReplayActorPathSource player || c.Document is null
            || FindCaveDive(c, player) is not (double into, var exit))
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-cave"));
            return null;
        }
        double inside = Math.Min(exit ?? into + 90d, into + 90d);
        double from = Math.Max(c.Start, into - 2d);
        double to = Math.Min(c.Duration, exit is double e && e <= into + 90d ? e + 3d : inside);

        // Route of the dive: centre, main direction (entry to farthest point) and size.
        var route = new List<DirectorReplayActorSample>();
        for (double t = from; t <= to; t += 0.5d)
            if (PlayerSample(c, player.ActorKey, t) is DirectorReplayActorSample s) route.Add(s);
        if (route.Count < 4)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-cave"));
            return null;
        }
        DirectorReplayActorSample start = route[0];
        DirectorReplayActorSample farthest = route.OrderByDescending(s => (s.X - start.X) * (s.X - start.X) + (s.Z - start.Z) * (s.Z - start.Z)).First();
        double ax = farthest.X - start.X, az = farthest.Z - start.Z;
        double along = Math.Sqrt(ax * ax + az * az);
        if (along < 2d)
        {
            // Straight down (shaft): use the player's heading instead.
            (ax, az) = Heading(c, player.ActorKey, into);
            along = 0d;
        }
        else { ax /= along; az /= along; }
        int dim = start.Dimension;
        double cx = route.Average(s => s.X), cy = route.Average(s => s.Y), cz = route.Average(s => s.Z);
        double depth = route.Max(s => s.Y) - route.Min(s => s.Y);

        // Side of the route: the one whose cameras sit deeper under the surface (no sky showing behind).
        (double X, double Z) side = (-az, ax);
        double Score((double X, double Z) direction)
        {
            double score = 0d;
            foreach (DirectorReplayActorSample s in route.Where((_, i) => i % 4 == 0))
            {
                double x = s.X + direction.X * 12d, z = s.Z + direction.Z * 12d;
                score += Math.Min(10d, SurfaceY(c, x, z, dim, s.Y + 10d) - (s.Y + 1.5d));
            }
            return score;
        }
        if (Score((-side.X, -side.Z)) > Score(side)) side = (-side.X, -side.Z);
        double sideYaw = Math.Atan2(side.X, side.Z) * 180d / Math.PI;

        var tracks = new List<Guid>();
        // 1. Wide still cutaway of the whole route.
        double wide = Math.Clamp(Math.Max(along, depth) * 0.75d + 12d, 16d, 70d);
        double openEnd = Math.Min(to, into + 6d);
        double wideMargin = Math.Clamp(Math.Max(along, depth) * 0.5d + 6d, 6d, wide - 2d);
        tracks.Add(CrossSectionWide(c, player, from, openEnd, side, sideYaw, wide, wideMargin));

        // 2. Sliding along beside the player through the rock, near and far in turn (always the same side).
        DirectorReplayElementTrack slideA = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, "smart-cave-xray", "A");
        DirectorReplayElementTrack slideB = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, "smart-cave-xray", "B");
        double slideEnd = exit is double outAt && outAt <= into + 90d ? outAt - 1d : to;
        double[] distances = { 9d, 16d, 6d, 13d };
        int index = 0;
        for (double t = openEnd; slideEnd - t >= 2d; index++)
        {
            double length = Math.Min(8d, slideEnd - t);
            if (slideEnd - (t + length) < 2d) length = slideEnd - t;
            double distance = distances[index % distances.Length];
            AddFollowInterval(c, index % 2 == 0 ? slideA : slideB, player, t - c.Start, length, k =>
            {
                k.FollowWorldAligned = true;
                k.FollowOrbitAngleDegrees = OrbitAngleForSide(c, player, t, side, sideYaw);
                k.FollowAnchor = CameraFollowAnchor.Body;
                k.FollowDistance = distance; k.FollowHeight = 1d + distance * 0.08d;
                k.FollowFov = 70f; k.FollowSmoothTimeSeconds = 0.8d;
                // Camera stays in the rock; the cutaway skips drawing everything up to 3 blocks before the player.
                k.FollowAvoidTerrain = false;
                k.FollowCutawayMargin = 3d;
            });
            t += length;
        }
        if (!c.Timeline.ElementKeyframes.Any(item => item.TrackId == slideB.Id)) c.Timeline.Tracks.Remove(slideB);
        if (!c.Timeline.ElementKeyframes.Any(item => item.TrackId == slideA.Id)) c.Timeline.Tracks.Remove(slideA);
        else tracks.Add(slideA.Id);

        // 3. Back to the wide cutaway as they come out.
        if (exit is double leave && leave <= into + 90d)
            tracks.Add(CrossSectionWide(c, player, leave - 1d, Math.Min(c.Duration, leave + 3d), side, sideYaw, wide, wideMargin));

        GradePreset(c, true, new GradeStep(from - c.Start), new GradeStep(from + 1d - c.Start, Contrast: 0.15f, Vignette: 0.25f),
            new GradeStep(to - 1d - c.Start, Contrast: 0.15f, Vignette: 0.25f), new GradeStep(to - c.Start));
        c.AddedMarkers.Add(new DirectorReplayMarker { Label = "Cave cross-section", TimeSeconds = into });
        return tracks[0];
    }

    /// <summary>Wide, slow cutaway from the chosen side: the near plane sits <paramref name="margin"/> blocks before the player.</summary>
    private static Guid CrossSectionWide(ReplayPresetContext c, DirectorReplayActorPathSource player, double from, double to,
        (double X, double Z) side, double sideYaw, double distance, double margin)
    {
        DirectorReplayElementTrack track = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, "smart-cave-xray", "wide");
        AddFollowInterval(c, track, player, from - c.Start, to - from, k =>
        {
            k.FollowWorldAligned = true;
            k.FollowOrbitAngleDegrees = OrbitAngleForSide(c, player, from, side, sideYaw);
            k.FollowAnchor = CameraFollowAnchor.Body;
            k.FollowDistance = distance; k.FollowHeight = 2d + distance * 0.1d;
            k.FollowFov = 60f; k.FollowSmoothTimeSeconds = 2.5d;
            k.FollowAvoidTerrain = false;
            k.FollowCutawayMargin = margin;
        });
        return track.Id;
    }

    private static Guid CrossSectionTripod(ReplayPresetContext c, DirectorReplayActorPathSource player, PresetPoint camera,
        double from, double to, double frame)
    {
        DirectorReplayElementTrack track = PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity, "smart-cave-xray", "wide");
        DirectorReplayElementKeyframe key = LookKey(PresetTime(c, from - c.Start), player, DirectorReplayTrackMode.Tripod, camera, IHold);
        key.BodyPart = "body"; key.TrackAutoFrame = true; key.TrackFrameSize = frame; key.TrackSmoothTimeSeconds = 0.8d;
        AddPresetKeyframe(c, track, key);
        EndPresetTrack(c, track, to - c.Start);
        return track.Id;
    }

    /// <summary>World-aligned orbit angle that puts the follow camera on <paramref name="side"/> of the player.</summary>
    private static double OrbitAngleForSide(ReplayPresetContext c, DirectorReplayActorPathSource player, double time,
        (double X, double Z) side, double sideYaw)
    {
        if (FollowTargetAt(c, player.ActorKey, time, CameraFollowAnchor.Body) is not CameraFollowTargetPose target) return sideYaw;
        double best = sideYaw, bestDot = double.NegativeInfinity;
        foreach (double candidate in new[] { sideYaw, sideYaw + 180d, -sideYaw, 180d - sideYaw, sideYaw + 90d, sideYaw - 90d })
        {
            var rig = new CameraFollowRig { Distance = 10d, Height = 0d, OrbitAngleDegrees = NormalizeDegrees(candidate), WorldAligned = true,
                Anchor = CameraFollowAnchor.Body };
            CameraFollowPose pose = CameraFollowMath.Evaluate(rig, target);
            double dx = pose.X - target.X, dz = pose.Z - target.Z, length = Math.Max(0.01d, Math.Sqrt(dx * dx + dz * dz));
            double dot = (dx * side.X + dz * side.Z) / length;
            if (dot > bestDot) { bestDot = dot; best = NormalizeDegrees(candidate); }
        }
        return best;
    }
}
