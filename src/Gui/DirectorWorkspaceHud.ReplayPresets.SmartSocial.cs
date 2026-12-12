using VSDirector.Data;
using VSDirector.Replay;

namespace VSDirector.Gui;

/// <summary>
/// Smart presets batch 2 (research/smart-presets-directing-research.md, social and combat tables):
/// group arrival, laugh/reaction inserts, duel, plus the remaining mood packs (cozy homestead,
/// grim aftermath, nature documentary). Detection lives in <see cref="DirectorSmartSocial"/>.
/// </summary>
internal sealed partial class DirectorWorkspaceHud
{
    private static void AddSocialPresets(PresetAdder add)
    {
        add("smart-group-arrival", PresetSmartGroup, "Smart: group arrival",
            "Every time players come together in the next 3 minutes (3 or more, or both when only 2 are recorded): a wide shot of the whole group from 1.5 s before they meet, slowly pulling out for 5 s, with a warm grade.",
            GroupArrivalPreset);
        add("smart-reaction", PresetSmartGroup, "Smart: laugh and reaction",
            "Reads voice chat for the next 3 minutes and finds sudden loud moments (laughs, shouts, screams): a face-on shot of whoever made the sound, then a quick 1.5 s cut to the nearest other player's reaction. Needs recorded voice and at least two players.",
            ReactionPreset);
        add("smart-duel", PresetSmartGroup, "Smart: duel",
            "The first fight between two players in the next 3 minutes: a two-shot of both from one side (the camera never crosses the line between them), cutting to over-the-shoulder of the attacker on hits, slow motion if one of them goes down, with a punchy grade.",
            DuelPreset);
    }

    private static List<DirectorReplayActorPathSource> RecordedPlayers(ReplayPresetContext c)
        => c.Hud.owner.ReplayActorPathSources.Where(source => source.IsPlayer && !IsCorpseSource(source)).ToList();

    private static double? PlayerDistance(ReplayPresetContext c, string a, string b, double time)
    {
        if (PlayerSample(c, a, time) is not DirectorReplayActorSample left || PlayerSample(c, b, time) is not DirectorReplayActorSample right
            || left.Dimension != right.Dimension) return null;
        return Math.Sqrt(DistanceSquared(left, right));
    }

    /// <summary>Adds a held shot from <paramref name="startAbsolute"/> to <paramref name="endAbsolute"/> that releases its row at the end.</summary>
    private static void AddHeldShot(ReplayPresetContext c, DirectorReplayElementTrack track, DirectorReplayElementKeyframe key,
        double startAbsolute, double endAbsolute)
    {
        key.TimeSeconds = PresetTime(c, startAbsolute - c.Start);
        key.InterpolationToNext = IHold;
        AddPresetKeyframe(c, track, key);
        DirectorReplayElementKeyframe stop = key.DeepClone();
        stop.Id = Guid.NewGuid();
        stop.TimeSeconds = PresetTime(c, endAbsolute - c.Start);
        stop.EndsElement = true;
        if (stop.TimeSeconds > key.TimeSeconds) AddPresetKeyframe(c, track, stop);
    }

    // ----- Group arrival --------------------------------------------------------------------------

    private static Guid? GroupArrivalPreset(ReplayPresetContext c)
    {
        List<DirectorReplayActorPathSource> players = RecordedPlayers(c);
        if (players.Count < 2)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-group"));
            return null;
        }
        IReadOnlyList<SmartPlayerAt> Sample(double time)
        {
            var list = new List<SmartPlayerAt>();
            foreach (DirectorReplayActorPathSource player in players)
                if (PlayerSample(c, player.ActorKey, time) is DirectorReplayActorSample s)
                    list.Add(new SmartPlayerAt(player.ActorKey, s.X, s.Y, s.Z, s.Dimension));
            return list;
        }
        List<SmartGathering> found = DirectorSmartSocial.Gatherings(Sample, c.Start, SmartEnd(c, 180d), Math.Min(3, players.Count));
        if (found.Count == 0)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-group"));
            return null;
        }
        Guid? first = null;
        var grades = new List<GradeStep>();
        foreach (SmartGathering gathering in found.Take(6))
        {
            double start = Math.Max(0d, gathering.Time - c.Start - 1.5d);
            if (start + 5d > c.Duration - c.Start) break;
            var center = new PresetPoint(gathering.CenterX, gathering.CenterY + 1.2d, gathering.CenterZ, gathering.Dimension);
            double near = Math.Clamp(gathering.Radius * 1.6d + 5d, 6d, 30d);
            double far = near * 1.6d;
            // Pick the side with the clearest view of the group (orbit camera sits behind its yaw).
            double yaw = c.Pose.Yaw, best = double.MaxValue;
            for (int i = 0; i < 8; i++)
            {
                double candidate = c.Pose.Yaw + i * 45d;
                double radians = candidate * Math.PI / 180d;
                PresetPoint camera = center.Offset(Math.Sin(radians) * far, far * 0.35d, Math.Cos(radians) * far);
                double blocked = ConversationBlocked(c, center, camera) + i * 0.001d;
                if (blocked < best) { best = blocked; yaw = candidate; }
            }
            Guid? id = OrbitPreset(c, "smart-group-arrival", center,
                new(start, yaw - 6d, -16, near, Interpolation: IEase), new(start + 5d, yaw + 6d, -22, far));
            first ??= id;
            grades.Add(new GradeStep(start));
            grades.Add(new GradeStep(start + 0.8d, Sepia: 0.12f, Contrast: 0.08f, Bloom: 0.3f, Vignette: 0.12f));
            grades.Add(new GradeStep(start + 4.4d, Sepia: 0.12f, Contrast: 0.08f, Bloom: 0.3f, Vignette: 0.12f));
            grades.Add(new GradeStep(start + 5d));
            string names = string.Join(", ", gathering.Members.Select(key => SourceByKey(c, key)).OfType<DirectorReplayActorPathSource>().Select(PrettyActorName));
            c.AddedMarkers.Add(new DirectorReplayMarker { Label = PresetLang("vsdirector:replay-preset-marker-group") + " · " + names, TimeSeconds = gathering.Time });
        }
        if (grades.Count > 0) GradePreset(c, true, grades.ToArray());
        return first;
    }

    // ----- Laugh / reaction -----------------------------------------------------------------------

    private static Guid? ReactionPreset(ReplayPresetContext c)
    {
        const double bin = 0.25d;
        double end = SmartEnd(c, 180d);
        Dictionary<string, double[]> loudness = VoiceLoudness(c, c.Start, end, bin);
        if (loudness.Count == 0)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-voice"));
            return null;
        }
        var shots = new List<SmartShot>();
        double lastEnd = double.NegativeInfinity;
        foreach (SmartVoicePeak peak in DirectorSmartSocial.VoicePeaks(loudness, c.Start, bin))
        {
            if (SourceByKey(c, peak.ActorKey) is not DirectorReplayActorPathSource speaker
                || NearestPlayerAt(c, peak.ActorKey, peak.Time) is not DirectorReplayActorPathSource listener
                || PlayerDistance(c, speaker.ActorKey, listener.ActorKey, peak.Time) is not double distance || distance > 12d)
            {
                continue;
            }
            double setup = Math.Max(lastEnd, peak.Time - 1.5d);
            double cut = peak.Time + 0.3d;
            if (cut - setup >= 0.8d) shots.Add(new SmartShot(setup, cut - setup, speaker, RigFaceOn));
            shots.Add(new SmartShot(cut, 1.5d, listener, RigReaction));
            lastEnd = cut + 1.5d;
            c.AddedMarkers.Add(new DirectorReplayMarker
            {
                Label = PresetLang("vsdirector:replay-preset-marker-reaction") + " · " + PrettyActorName(speaker) + " → " + PrettyActorName(listener),
                TimeSeconds = peak.Time
            });
        }
        return SmartCuts(c, "smart-reaction", shots, "replay-preset-no-reaction", allowGaps: true);
    }

    private static void RigReaction(DirectorReplayElementKeyframe k)
    {
        k.FollowDistance = 2.1d; k.FollowHeight = 0.1d; k.FollowOrbitAngleDegrees = 160d; k.FollowFov = 50f; k.FollowSmoothTimeSeconds = 0.1d;
    }

    // ----- Duel -----------------------------------------------------------------------------------

    private static Guid? DuelPreset(ReplayPresetContext c)
    {
        var players = RecordedPlayers(c).Select(p => p.ActorKey).ToHashSet(StringComparer.Ordinal);
        List<(double Time, string Victim)> hits = HurtEvents(c, c.Start, SmartEnd(c, 180d))
            .Where(hit => players.Contains(hit.ActorKey)).Select(hit => (hit.Time, hit.ActorKey)).ToList();
        List<SmartDuel> duels = DirectorSmartSocial.Duels(hits, (a, b, t) => PlayerDistance(c, a, b, t));
        if (duels.Count == 0 || SourceByKey(c, duels[0].A) is not DirectorReplayActorPathSource a
            || SourceByKey(c, duels[0].B) is not DirectorReplayActorPathSource b)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-duel"));
            return null;
        }
        SmartDuel duel = duels[0];
        double start = Math.Max(c.Start, duel.Start - 2.5d);
        double end = Math.Min(c.Duration, duel.End + 1.5d);
        SmartEvent? fall = Deaths(c, start, end + 3d).Cast<SmartEvent?>()
            .FirstOrDefault(d => d!.Value.ActorKey == a.ActorKey || d!.Value.ActorKey == b.ActorKey);
        if (fall is SmartEvent down) end = Math.Min(c.Duration, Math.Max(end, down.Time + 3d));

        // One side of the line between the duellists for the whole fight (180° rule).
        (double X, double Z)? side = null;
        PresetPoint? TwoShotCamera(double time)
        {
            if (PlayerSample(c, a.ActorKey, time) is not DirectorReplayActorSample sa || PlayerSample(c, b.ActorKey, time) is not DirectorReplayActorSample sb)
                return null;
            double lx = sb.X - sa.X, lz = sb.Z - sa.Z;
            double length = Math.Max(0.01d, Math.Sqrt(lx * lx + lz * lz));
            (double X, double Z) perpendicular = (-lz / length, lx / length);
            var mid = new PresetPoint((sa.X + sb.X) / 2d, (sa.Y + sb.Y) / 2d + 1.4d, (sa.Z + sb.Z) / 2d, sa.Dimension);
            double distance = Math.Clamp(length * 1.2d + 4d, 5d, 14d);
            if (side is (double sx, double sz))
            {
                if (perpendicular.X * sx + perpendicular.Z * sz < 0d) perpendicular = (-perpendicular.X, -perpendicular.Z);
            }
            else
            {
                PresetPoint left = mid.Offset(perpendicular.X * distance, 0.6d, perpendicular.Z * distance);
                PresetPoint right = mid.Offset(-perpendicular.X * distance, 0.6d, -perpendicular.Z * distance);
                if (ConversationBlocked(c, mid, right) < ConversationBlocked(c, mid, left)) perpendicular = (-perpendicular.X, -perpendicular.Z);
            }
            side = perpendicular;
            return mid.Offset(perpendicular.X * distance, 0.6d, perpendicular.Z * distance);
        }

        // Two-shot until a hit, then over the attacker's shoulder onto the victim, back to the two-shot (min 2 s each).
        var segments = new List<(double Start, double End, bool TwoShot, string Victim)>();
        double cursor = start;
        bool twoShot = true;
        string victim = duel.Hits[0].Victim;
        foreach ((double time, string hurt) in duel.Hits)
        {
            double cut = time - 0.8d;
            if (cut - cursor < 2d) continue;
            segments.Add((cursor, cut, twoShot, victim));
            cursor = cut; twoShot = !twoShot; victim = hurt;
        }
        segments.Add((cursor, end, twoShot, victim));

        DirectorReplayElementTrack rowA = PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity, "smart-duel", "A");
        DirectorReplayElementTrack rowB = PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity, "smart-duel", "B");
        int index = 0;
        foreach ((double from, double to, bool wide, string hurt) in segments)
        {
            DirectorReplayActorPathSource target = hurt == a.ActorKey ? a : b;
            DirectorReplayActorPathSource attacker = target == a ? b : a;
            DirectorReplayElementKeyframe key;
            if (wide && TwoShotCamera(from) is PresetPoint camera)
            {
                key = LookKey(0d, a, DirectorReplayTrackMode.Tripod, camera, IHold);
                key.SecondaryEntityActorKey = b.ActorKey; key.SecondaryEntityId = b.EntityId;
                key.TargetBlend = 0.5d; key.TrackAutoFrame = true; key.TrackFrameSize = 0.8d; key.TrackSmoothTimeSeconds = 0.3d;
            }
            else
            {
                key = LookKey(0d, target, DirectorReplayTrackMode.OverShoulder, c.CameraPoint, IHold);
                key.SecondaryEntityActorKey = attacker.ActorKey; key.SecondaryEntityId = attacker.EntityId;
                key.BodyPart = "body"; key.TrackSmoothTimeSeconds = 0.2d;
            }
            AddHeldShot(c, index++ % 2 == 0 ? rowA : rowB, key, from, to);
        }
        if (!c.Timeline.ElementKeyframes.Any(item => item.TrackId == rowB.Id)) c.Timeline.Tracks.Remove(rowB);

        double s = start - c.Start, e = end - c.Start;
        GradePreset(c, true, new GradeStep(s), new GradeStep(s + 0.8d, Contrast: 0.22f, Bloom: 0.2f, Vignette: 0.15f),
            new GradeStep(e - 0.6d, Contrast: 0.22f, Bloom: 0.2f, Vignette: 0.15f), new GradeStep(e));
        if (fall is SmartEvent hit)
        {
            double at = hit.Time - c.Start;
            SpeedPreset(c, new(at - 0.6d, 1, IEaseIn), new(at - 0.3d, 0.5, IHold), new(at + 0.5d, 1));
        }
        c.AddedMarkers.Add(new DirectorReplayMarker
        {
            Label = PresetLang("vsdirector:replay-preset-marker-duel") + " · " + PrettyActorName(a) + " vs " + PrettyActorName(b),
            TimeSeconds = duel.Start
        });
        return rowA.Id;
    }

    // ----- More mood packs ------------------------------------------------------------------------

    private static void AddMoodPacksBatch2(PresetAdder add)
    {
        add("style-cozy-homestead", PresetStyleGroup, "Mood: cozy homestead",
            "60 s from the playhead: soft morning light, clear sky, warm and gentle grade with a light bloom. Lay it over any camera preset.",
            c => MoodPack(c, 8000, v => v.Environment.Weather = DirectorReplayWeatherMode.Clear,
                new GradeStep(0d, Sepia: 0.18f, Contrast: 0.04f, Bloom: 0.35f, Vignette: 0.12f)));
        add("style-grim-aftermath", PresetStyleGroup, "Mood: grim aftermath",
            "60 s from the playhead: overcast rain, grey haze, drained bleach-bypass look and long shadows. Lay it over any camera preset, good after a battle or death.",
            c => MoodPack(c, 15000, v =>
            {
                v.Environment.Weather = DirectorReplayWeatherMode.Rain; v.Environment.Precipitation = 0.6f;
                v.Environment.OverrideFog = true; v.Environment.FogColor = "#8A9096"; v.Environment.FogDensity = 0.006f;
            }, new GradeStep(0d, Sepia: 0.45f, Contrast: 0.28f, Vignette: 0.35f)));
        add("style-nature-doc-mood", PresetStyleGroup, "Mood: nature documentary",
            "60 s from the playhead: early morning with a light mist, natural colour with a slight warmth. Lay it over any camera preset.",
            c => MoodPack(c, 7000, v =>
            {
                v.Environment.Weather = DirectorReplayWeatherMode.Clear;
                v.Environment.OverrideFog = true; v.Environment.FogColor = "#C8D8E8"; v.Environment.FogDensity = 0.003f;
            }, new GradeStep(0d, Sepia: 0.06f, Contrast: 0.08f, Bloom: 0.15f, Vignette: 0.08f)));
    }

    /// <summary>A mood pack: fixed time of day, weather/fog and one grade for 60 s, easing in and out over 1 s.</summary>
    private static Guid? MoodPack(ReplayPresetContext c, int tick, Action<DirectorReplayVisualSettings> environment, GradeStep look)
    {
        double length = Math.Min(60d, c.Duration - c.Start);
        VisualPreset(c, DirectorReplayElementTrackType.Weather, length, environment);
        TimeOfDayPreset(c, (0d, tick, IHold), (length, tick, IHold));
        return GradePreset(c, true, new GradeStep(0d), look with { At = 1d },
            look with { At = length - 1d }, new GradeStep(length));
    }
}
