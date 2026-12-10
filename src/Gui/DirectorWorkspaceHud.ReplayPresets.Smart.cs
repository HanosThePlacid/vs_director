using Block = Vintagestory.API.Common.Block;
using IBlockAccessor = Vintagestory.API.Common.IBlockAccessor;
using BlockLayersAccess = Vintagestory.API.Common.BlockLayersAccess;
using Vintagestory.API.MathTools;
using VSDirector.Data;
using VSDirector.Replay;

namespace VSDirector.Gui;

/// <summary>
/// Presets that read the recording (voice, sounds, deaths, block edits, movement) and
/// bake the result into ordinary tracks and markers, so the outcome can be edited.
/// </summary>
internal sealed partial class DirectorWorkspaceHud
{
    private delegate void PresetAdder(string id, string group, string name, string help,
        System.Func<ReplayPresetContext, Guid?> apply, PresetNeeds needs = PresetNeeds.None);

    private readonly record struct SmartShot(double Start, double Length, DirectorReplayActorPathSource Actor,
        Action<DirectorReplayElementKeyframe> Rig);

    private readonly record struct SmartSegment(double Start, double End, string ActorKey);

    private readonly record struct SmartEvent(double Time, double Score, string Kind, string ActorKey);

    private static void AddSmartPresets(PresetAdder add)
    {
        AddWorldSmartPresets(add);
        add("smart-speaker-cam", PresetSmartGroup, "Smart: speaker cam",
            "Reads recorded voice chat for the next 3 minutes and cuts to a face-on close-up of whoever is talking.",
            c =>
            {
                List<SmartSegment> turns = VoiceTurns(c, c.Start, SmartEnd(c, 180d));
                var shots = new List<SmartShot>();
                foreach (SmartSegment turn in turns)
                {
                    if (SourceByKey(c, turn.ActorKey) is not DirectorReplayActorPathSource speaker) continue;
                    shots.Add(new SmartShot(turn.Start, turn.End - turn.Start, speaker, RigFaceOn));
                }
                return SmartCuts(c, "smart-speaker-cam", shots, "replay-preset-no-voice");
            });
        add("smart-conversation", PresetSmartGroup, "Smart: conversation",
            "Reads voice chat for the next 3 minutes and cuts with the talk: a wide side-on shot of the whole group, then a side-on shot of whoever speaks, back to the wide shot now and then. Every camera stays on one side of the group, so all faces show in profile.",
            ConversationPreset);
        add("smart-auto-director", PresetSmartGroup, "Smart: auto director",
            "Directs the next minute on its own: talking players get close-ups, fights get tight action angles, travel gets chase and wide shots.",
            c =>
            {
                double end = SmartEnd(c, 60d);
                List<SmartSegment> turns = VoiceTurns(c, c.Start, end);
                List<SmartEvent> hits = HurtEvents(c, c.Start, end);
                Action<DirectorReplayElementKeyframe>[] travel = { RigChase, RigWide, RigShoulder, RigFront, RigDrone, RigSide(c) };
                var shots = new List<SmartShot>();
                int rig = 0;
                double t = c.Start;
                while (t < end - 0.5d)
                {
                    SmartSegment? turn = turns.Where(item => item.End > t + 0.5d && item.Start <= t + 0.25d)
                        .Select(item => (SmartSegment?)item).FirstOrDefault();
                    if (turn is SmartSegment talking && SourceByKey(c, talking.ActorKey) is DirectorReplayActorPathSource speaker)
                    {
                        double length = Math.Clamp(talking.End - t, 1.5d, 6d);
                        shots.Add(new SmartShot(t, length, speaker, RigFaceOn));
                        t += length;
                        continue;
                    }
                    if (c.Player is not DirectorReplayActorPathSource player) break;
                    bool fight = hits.Any(hit => hit.Time >= t - 0.5d && hit.Time <= t + 3d);
                    double shot = fight ? 2.5d : 5d;
                    // Do not run into the next speech turn.
                    double nextTurn = turns.Where(item => item.Start > t + 0.25d).Select(item => item.Start).DefaultIfEmpty(end).Min();
                    shot = Math.Max(1.2d, Math.Min(shot, nextTurn - t));
                    shots.Add(new SmartShot(t, shot, player, fight ? (rig % 2 == 0 ? RigHip : RigLowHero) : travel[rig % travel.Length]));
                    rig++;
                    t += shot;
                }
                return SmartCuts(c, "smart-auto-director", shots, "replay-preset-no-player");
            }, PresetNeeds.Player);
        add("smart-combat", PresetSmartGroup, "Smart: combat punch-up",
            "Finds every hit near the player in the next 2 minutes and adds an impact shake, FOV pulse and a tiny hit-stop to each.",
            c =>
            {
                List<SmartEvent> hits = HurtEvents(c, c.Start, SmartEnd(c, 120d));
                if (hits.Count == 0)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-combat"));
                    return null;
                }
                var shake = new List<ShakeStep>();
                var fov = new List<FovStep>();
                Guid? id = null;
                foreach (SmartEvent hit in hits)
                {
                    double at = hit.Time - c.Start;
                    shake.Add(new(at, 0));
                    shake.Add(new(at + 0.04, 1, IEaseOut));
                    shake.Add(new(at + 0.4, 0));
                    fov.Add(new(at, c.BaseFov, IEaseOut));
                    fov.Add(new(at + 0.07, c.BaseFov + 10f, IEaseOut));
                    fov.Add(new(at + 0.5, c.BaseFov, IHold));
                    id = TimeEffectPreset(c, at, at + 0.08, DirectorReplayTimeEffect.Freeze, cameraContinues: true);
                }
                ShakePreset(c, 10f, 1.4f, 9f, 1.8f, 0f, shake.ToArray());
                FovPreset(c, true, fov.ToArray());
                return id;
            }, PresetNeeds.Player);
        add("smart-combat-frame", PresetSmartGroup, "Smart: combat framing",
            "20 s fixed camera that keeps the player and their nearest enemy both in frame, zooming as they move apart or close in.",
            c =>
            {
                if (CombatOpponent(c, c.Start, SmartEnd(c, 20d)) is not { } enemy)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-second-actor"));
                    return null;
                }
                return TripodPreset(c, "smart-combat-frame", 20d, k =>
                {
                    k.SecondaryEntityActorKey = enemy.ActorKey; k.SecondaryEntityId = enemy.EntityId;
                    k.TargetBlend = 0.5d; k.TrackAutoFrame = true; k.TrackFrameSize = 0.75d; k.TrackSmoothTimeSeconds = 0.35d;
                    k.BodyPart = "body";
                }, (0d, c.CameraPoint));
            }, PresetNeeds.Player);
        add("smart-kill-cam", PresetSmartGroup, "Smart: kill cam",
            "Jumps to the next death or knockdown after the playhead (vanilla deaths, Downed mod knockdowns and finishers, player corpses): slow motion into it, a frozen orbit round the body, then normal speed.",
            c =>
            {
                List<SmartEvent> deaths = Deaths(c, c.Start, c.Duration);
                if (deaths.Count == 0 || SourceByKey(c, deaths[0].ActorKey) is not DirectorReplayActorPathSource victim)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-death"));
                    return null;
                }
                double at = deaths[0].Time - c.Start;
                DirectorReplayElementTrack track = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, "smart-kill-cam", PlayerLabel(victim));
                AddFollowInterval(c, track, victim, at - 2d, 6d, k =>
                {
                    k.FollowWorldAligned = true; k.FollowOrbitAngleDegrees = c.Pose.Yaw;
                    k.FollowDistance = 4d; k.FollowHeight = 1.2d; k.FollowSmoothTimeSeconds = 0.15d; k.FollowFov = 60f;
                    k.FollowAnchor = CameraFollowAnchor.Body;
                }, k => k.FollowOrbitAngleDegrees = NormalizeDegrees(c.Pose.Yaw + 170d), IEase);
                SpeedPreset(c, new(at - 2d, 1, IEaseIn), new(at - 1.2d, 0.3, IHold), new(at + 0.2, 1));
                TimeEffectPreset(c, at + 0.2, at + 3, DirectorReplayTimeEffect.Freeze, cameraContinues: true);
                GradePreset(c, true, new GradeStep(at - 2d), new GradeStep(at, Sepia: 0.5f, Contrast: 0.2f, Vignette: 0.45f),
                    new GradeStep(at + 3, Sepia: 0.5f, Contrast: 0.2f, Vignette: 0.45f), new GradeStep(at + 4));
                c.AddedMarkers.Add(new DirectorReplayMarker { Label = PresetLang("vsdirector:replay-preset-marker-" + deaths[0].Kind) + " · " + PrettyActorName(victim),
                    TimeSeconds = deaths[0].Time });
                return track.Id;
            });
        add("smart-death-replay", PresetSmartGroup, "Smart: death replay",
            "Replays the next death after the playhead from the killer's side: 5 s over the killer's shoulder looking at the victim, slowing down into the blow, then a frozen orbit round the body.",
            DeathReplayPreset);
        add("smart-highlights", PresetSmartGroup, "Smart: highlight markers",
            "Scans the whole recording and drops timeline markers on deaths, fights, speech and big building bursts so you can jump between them.",
            c =>
            {
                List<SmartEvent> events = Highlights(c, 0d, c.Duration, minGap: 4d);
                if (events.Count == 0)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-highlights"));
                    return null;
                }
                foreach (SmartEvent item in events.Take(60))
                {
                    c.AddedMarkers.Add(new DirectorReplayMarker { Label = HighlightLabel(c, item), TimeSeconds = item.Time });
                }
                c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-highlights-added") + " " + Math.Min(60, events.Count));
                return null;
            });
        add("smart-montage", PresetSmartGroup, "Smart: skip the boring parts",
            "Plays stretches with nothing happening (no speech, fights, deaths or building) at 4x for the next 10 minutes, easing back to 1x around the action.",
            c =>
            {
                double end = SmartEnd(c, 600d);
                List<SmartEvent> events = Highlights(c, c.Start, end, minGap: 0.5d, includeBlocks: true);
                var steps = new List<RateStep>();
                double boringFrom = c.Start;
                void Close(double until)
                {
                    if (until - boringFrom >= 8d)
                    {
                        steps.Add(new(boringFrom + 1d - c.Start, 1, IEase));
                        steps.Add(new(boringFrom + 1.6d - c.Start, 4, IHold));
                        steps.Add(new(until - 2.5d - c.Start, 4, IEase));
                        steps.Add(new(until - 1.5d - c.Start, 1, IHold));
                    }
                }
                foreach (SmartEvent item in events)
                {
                    Close(item.Time - 1d);
                    boringFrom = Math.Max(boringFrom, item.Time + 2d);
                }
                Close(end);
                if (steps.Count == 0)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-nothing-boring"));
                    return null;
                }
                return SpeedPreset(c, steps.ToArray());
            });
        add("smart-trailer", PresetSmartGroup, "Smart: trailer",
            "Picks the 8 biggest moments of the rest of the recording, rushes between them at 8x and gives each a punchy cut with an FOV punch and hit-stop.",
            c =>
            {
                List<SmartEvent> top = Highlights(c, c.Start + 1d, c.Duration - 1d, minGap: 6d)
                    .OrderByDescending(item => item.Score).Take(8).OrderBy(item => item.Time).ToList();
                if (top.Count == 0)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-highlights"));
                    return null;
                }
                Action<DirectorReplayElementKeyframe>[] rigs = TrailerRigs(c);
                var shots = new List<SmartShot>();
                var rates = new List<RateStep>();
                double previousEnd = c.Start;
                for (int i = 0; i < top.Count; i++)
                {
                    SmartEvent item = top[i];
                    DirectorReplayActorPathSource? actor = SourceByKey(c, item.ActorKey) ?? c.Player;
                    if (actor is not DirectorReplayActorPathSource subject) continue;
                    double shotStart = item.Time - 1d;
                    if (shotStart - previousEnd > 3d)
                    {
                        rates.Add(new(previousEnd + 0.2d - c.Start, 8, IHold));
                        rates.Add(new(shotStart - c.Start, 1, IHold));
                    }
                    shots.Add(new SmartShot(shotStart, 2.2d, subject, rigs[i % rigs.Length]));
                    double at = item.Time - c.Start;
                    FovPreset(c, false, new FovStep(at - 1d, c.BaseFov - 10f, IEaseOut), new FovStep(at - 0.6d, c.BaseFov, IHold));
                    TimeEffectPreset(c, at, at + 0.12d, DirectorReplayTimeEffect.Freeze, cameraContinues: true);
                    previousEnd = shotStart + 2.2d;
                }
                if (rates.Count > 0)
                {
                    rates.Add(new(previousEnd - c.Start, 1, IHold));
                    SpeedPreset(c, rates.ToArray());
                }
                TitlePreset(c, previousEnd - c.Start, PresetLang("vsdirector:replay-preset-trailer-title"), string.Empty, 3d,
                    DirectorReplayTitlePosition.Center);
                GradePreset(c, false, new GradeStep(previousEnd - c.Start, Interpolation: ILinear),
                    new GradeStep(previousEnd + 3d - c.Start, Fade: 1f, Interpolation: IHold));
                return SmartCuts(c, "smart-trailer", shots, "replay-preset-no-highlights", allowGaps: true);
            });
        add("smart-chase", PresetSmartGroup, "Smart: follow the action",
            "Next 30 s: chase-cam whichever player is moving fastest, switching (at most every 3 s) when someone else takes the lead.",
            c =>
            {
                double end = SmartEnd(c, 30d);
                IReadOnlyList<DirectorReplayActorPathSource> players = c.Hud.ReplayPlayerSources().Where(item => item.IsPlayer).ToList();
                if (players.Count == 0 || c.Document is null)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-player"));
                    return null;
                }
                var shots = new List<SmartShot>();
                DirectorReplayActorPathSource? current = null;
                double shotStart = c.Start;
                for (double t = c.Start; t < end; t += 0.5d)
                {
                    DirectorReplayActorPathSource fastest = players
                        .OrderByDescending(player => ActorSpeed(c.Document, player.ActorKey, t))
                        .First();
                    if (current is null)
                    {
                        current = fastest;
                        continue;
                    }
                    if (fastest.ActorKey != current.Value.ActorKey && t - shotStart >= 3d
                        && ActorSpeed(c.Document, fastest.ActorKey, t) > ActorSpeed(c.Document, current.Value.ActorKey, t) + 1d)
                    {
                        shots.Add(new SmartShot(shotStart, t - shotStart, current.Value, RigChase));
                        current = fastest;
                        shotStart = t;
                    }
                }
                if (current is DirectorReplayActorPathSource last && end - shotStart > 0.2d)
                {
                    shots.Add(new SmartShot(shotStart, end - shotStart, last, RigChase));
                }
                return SmartCuts(c, "smart-chase", shots, "replay-preset-no-player");
            });
        add("smart-build-cam", PresetSmartGroup, "Smart: build cam",
            "Finds where blocks get placed or broken in the next 10 minutes and circles that area while it plays back as a 15 s timelapse.",
            c =>
            {
                double end = SmartEnd(c, 600d);
                List<DirectorReplayBlockEvent> edits = BlockEdits(c, c.Start, end);
                if (edits.Count < 4)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-building"));
                    return null;
                }
                int dimension = edits.GroupBy(item => item.Dimension).OrderByDescending(group => group.Count()).First().Key;
                edits = edits.Where(item => item.Dimension == dimension).ToList();
                double cx = edits.Average(item => item.X + 0.5d);
                double cy = edits.Average(item => item.Y + 0.5d);
                double cz = edits.Average(item => item.Z + 0.5d);
                // Ignore the far-away few (a stray dig) when sizing the shot.
                List<double> spread = edits.Select(item => Math.Sqrt((item.X - cx) * (item.X - cx) + (item.Z - cz) * (item.Z - cz)))
                    .OrderBy(value => value).ToList();
                double radius = spread[(int)(spread.Count * 0.9d) - (spread.Count >= 10 ? 1 : 0)];
                double first = edits.Min(item => item.TimeSeconds);
                double last = Math.Max(first + 2d, edits.Max(item => item.TimeSeconds));
                double distance = Math.Clamp(radius * 2.4d + 6d, 10d, 120d);
                PresetPoint center = new(cx, cy, cz, dimension);
                if (last - first > 20d)
                {
                    TimelapsePreset(c, "smart-build-cam", first - c.Start, last - first, 15d);
                }
                return OrbitPreset(c, "smart-build-cam", center,
                    new(first - c.Start, c.Pose.Yaw, -30, distance), new(last - c.Start, c.Pose.Yaw + 360, -30, distance));
            });
    }

    // ----- Death replay: killer's view ---------------------------------------------------------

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
        double lead = Math.Min(5d, Math.Max(0d, at));
        DirectorReplayActorPathSource? killer = KillerOf(c, victim.ActorKey, death);

        Guid first;
        if (killer is DirectorReplayActorPathSource k && lead >= 1d)
        {
            // Over the killer's shoulder, looking at the victim, up to the blow.
            DirectorReplayElementTrack view = PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity,
                "smart-death-replay", PrettyActorName(k));
            DirectorReplayElementKeyframe key = LookKey(PresetTime(c, at - lead), victim, DirectorReplayTrackMode.OverShoulder, c.CameraPoint);
            key.SecondaryEntityActorKey = k.ActorKey;
            key.SecondaryEntityId = k.EntityId;
            key.BodyPart = "body";
            key.TrackSmoothTimeSeconds = 0.2d;
            AddPresetKeyframe(c, view, key);
            EndPresetTrack(c, view, at);
            first = view.Id;
        }
        else
        {
            first = Guid.Empty;
        }

        DirectorReplayElementTrack orbit = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity,
            "smart-death-replay", PlayerLabel(victim));
        double orbitStart = first == Guid.Empty ? at - 2d : at;
        AddFollowInterval(c, orbit, victim, orbitStart, at + 6d - orbitStart, k =>
        {
            k.FollowWorldAligned = true; k.FollowOrbitAngleDegrees = c.Pose.Yaw;
            k.FollowDistance = 4d; k.FollowHeight = 1.2d; k.FollowSmoothTimeSeconds = 0.15d; k.FollowFov = 60f;
            k.FollowAnchor = CameraFollowAnchor.Body;
        }, k => k.FollowOrbitAngleDegrees = NormalizeDegrees(c.Pose.Yaw + 200d), IEase);

        SpeedPreset(c, new(at - lead, 1, IEaseIn), new(at - 1.2d, 0.25, IHold), new(at + 0.2, 1));
        TimeEffectPreset(c, at + 0.2, at + 5.2, DirectorReplayTimeEffect.Freeze, cameraContinues: true);
        GradePreset(c, true, new GradeStep(at - lead), new GradeStep(at, Sepia: 0.35f, Contrast: 0.25f, Vignette: 0.5f),
            new GradeStep(at + 5.2, Sepia: 0.35f, Contrast: 0.25f, Vignette: 0.5f), new GradeStep(at + 6.2));
        string label = PresetLang("vsdirector:replay-preset-marker-" + deaths[0].Kind) + " · " + PrettyActorName(victim);
        if (killer is DirectorReplayActorPathSource by) label += " ← " + PrettyActorName(by);
        c.AddedMarkers.Add(new DirectorReplayMarker { Label = label, TimeSeconds = death });
        return first == Guid.Empty ? orbit.Id : first;
    }

    /// <summary>
    /// Who killed the victim: the actor swinging (attack animation) closest to the victim in
    /// the 6 s before the death, else the nearest other living actor at the moment of death.
    /// </summary>
    private static DirectorReplayActorPathSource? KillerOf(ReplayPresetContext c, string victimKey, double death)
    {
        if (c.Document is null || ActorTrack(c.Document, victimKey) is not DirectorReplayActorTrack victim) return null;
        var score = new Dictionary<string, double>(StringComparer.Ordinal);
        string? nearest = null;
        double nearestDistance = 12d * 12d;
        foreach (DirectorReplayActorTrack actor in c.Document.Actors)
        {
            if (actor.ActorKey == victimKey || IsCorpseActor(actor)) continue;
            for (double t = death - 6d; t <= death + 0.01d; t += 0.25d)
            {
                if (SampleAt(actor, t) is not DirectorReplayActorSample a || SampleAt(victim, t) is not DirectorReplayActorSample v) continue;
                double distance = DistanceSquared(a, v);
                if (distance > 6d * 6d) continue;
                if (IsAttacking(a))
                {
                    // Later swings and closer swings count more.
                    score[actor.ActorKey] = score.GetValueOrDefault(actor.ActorKey) + (1d + (t - death + 6d) / 6d) / (1d + distance);
                }
            }
            if (SampleAt(actor, death) is DirectorReplayActorSample at && SampleAt(victim, death) is DirectorReplayActorSample dead)
            {
                double distance = DistanceSquared(at, dead);
                if (distance < nearestDistance)
                {
                    nearestDistance = distance;
                    nearest = actor.ActorKey;
                }
            }
        }
        foreach (string key in score.OrderByDescending(item => item.Value).Select(item => item.Key).Append(nearest ?? string.Empty))
        {
            if (key.Length > 0 && SourceByKey(c, key) is DirectorReplayActorPathSource source && !IsCorpseSource(source)) return source;
        }
        return null;
    }

    // ----- Conversation: side-on cuts ---------------------------------------------------------

    private sealed class ConversationScene
    {
        public double Start;
        public double End;
        public double CenterX;
        public double CenterZ;
        public readonly HashSet<string> Members = new(StringComparer.Ordinal);
        public readonly List<SmartSegment> Turns = new();
    }

    private readonly record struct ConversationMember(DirectorReplayActorPathSource Source, double X, double Y, double Z, float Yaw);

    /// <summary>Where a scene is filmed from: the side of the group's line the cameras keep to.</summary>
    private sealed record ConversationGeometry(
        List<ConversationMember> Members,
        ConversationMember First,
        ConversationMember Last,
        (double X, double Z) Axis,
        (double X, double Z) Side,
        PresetPoint Center,
        double WideDistance);

    /// <summary>Players within this many blocks of a speaker count as taking part.</summary>
    private const double ConversationRadius = 8d;

    /// <summary>Small swings round the profile line so consecutive shots do not look identical.</summary>
    private static readonly double[] ConversationAngles = { 0d, 18d, -18d };

    /// <summary>
    /// Every camera stays on one side of the group's line, so everyone is seen side-on and
    /// nobody jumps across the screen. Each scene opens on a wide shot of the whole group,
    /// then cuts to a side-on medium shot of whoever talks, back to the wide shot every third
    /// cut, and halfway through turns longer than 8 s. Shots alternate between two rows so a
    /// cut snaps instead of panning.
    /// </summary>
    private static Guid? ConversationPreset(ReplayPresetContext c)
    {
        double end = SmartEnd(c, 180d);
        List<SmartSegment> turns = VoiceTurns(c, c.Start, end);
        if (turns.Count == 0 && c.Player is DirectorReplayActorPathSource player)
        {
            // No recorded voice (old replay or voice capture off): film the player's group for 20 s.
            double until = SmartEnd(c, 20d);
            for (double t = c.Start; t < until - 1d; t += 5d)
            {
                turns.Add(new SmartSegment(t, Math.Min(until, t + 5d), player.ActorKey));
            }
        }

        var shots = new List<(double Start, DirectorReplayElementKeyframe Key)>();
        (double X, double Z)? side = null;
        int shotIndex = 0;
        double lastEnd = c.Start;
        foreach (ConversationScene scene in ConversationScenes(c, turns))
        {
            if (ConversationGeometryFor(c, scene, ref side) is not ConversationGeometry geometry) continue;
            var pieces = new List<SmartSegment>();
            foreach (SmartSegment turn in scene.Turns)
            {
                if (turn.End - turn.Start > 8d)
                {
                    double mid = (turn.Start + turn.End) / 2d;
                    pieces.Add(turn with { End = mid });
                    pieces.Add(turn with { Start = mid });
                }
                else
                {
                    pieces.Add(turn);
                }
            }
            for (int i = 0; i < pieces.Count; i++)
            {
                SmartSegment piece = pieces[i];
                double angle = ConversationAngles[shotIndex % ConversationAngles.Length];
                bool splitSecondHalf = i > 0 && pieces[i - 1].ActorKey == piece.ActorKey
                    && Math.Abs(pieces[i - 1].End - piece.Start) < 0.01d;
                bool wide = i == 0 || (geometry.Members.Count > 1 && (shotIndex % 3 == 2 || splitSecondHalf));
                DirectorReplayElementKeyframe? key = wide
                    ? null
                    : ConversationSingleShot(c, geometry, piece, angle);
                key ??= ConversationWideShot(c, geometry, piece.Start, angle);
                shots.Add((piece.Start, key));
                shotIndex++;
                lastEnd = Math.Max(lastEnd, piece.End);
            }
        }
        if (shots.Count == 0)
        {
            c.Hud.capi.ShowChatMessage(PresetLang("vsdirector:replay-preset-no-voice"));
            return null;
        }

        DirectorReplayElementTrack a = PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity, "smart-conversation", "A");
        DirectorReplayElementTrack? b = null;
        for (int i = 0; i < shots.Count; i++)
        {
            // Each shot runs until the next one starts, so pauses do not drop to the free camera.
            double shotEnd = i + 1 < shots.Count ? shots[i + 1].Start : lastEnd;
            if (shotEnd - shots[i].Start < 0.2d) continue;
            DirectorReplayElementTrack track = i % 2 == 0
                ? a
                : b ??= PresetNewTrack(c, DirectorReplayElementTrackType.TrackEntity, "smart-conversation", "B");
            DirectorReplayElementKeyframe key = shots[i].Key;
            AddPresetKeyframe(c, track, key);
            DirectorReplayElementKeyframe stop = key.DeepClone();
            stop.Id = Guid.NewGuid();
            stop.TimeSeconds = PresetTime(c, shotEnd - c.Start);
            stop.InterpolationToNext = IHold;
            stop.EndsElement = true;
            if (stop.TimeSeconds > key.TimeSeconds) AddPresetKeyframe(c, track, stop);
        }
        return a.Id;
    }

    /// <summary>
    /// Groups voice turns into scenes: turns stay in one scene while the group stays within
    /// 5 blocks of where the scene started and nobody pauses for more than 8 s.
    /// </summary>
    private static List<ConversationScene> ConversationScenes(ReplayPresetContext c, List<SmartSegment> turns)
    {
        var scenes = new List<ConversationScene>();
        ConversationScene? current = null;
        foreach (SmartSegment turn in turns)
        {
            double at = (turn.Start + turn.End) / 2d;
            List<ConversationMember> group = ConversationGroupAt(c, turn.ActorKey, at);
            if (group.Count == 0) continue;
            double cx = group.Average(member => member.X);
            double cz = group.Average(member => member.Z);
            bool sameScene = current is not null
                && turn.Start - current.End <= 8d
                && Math.Sqrt((cx - current.CenterX) * (cx - current.CenterX) + (cz - current.CenterZ) * (cz - current.CenterZ)) <= 5d;
            if (!sameScene)
            {
                current = new ConversationScene { Start = turn.Start, CenterX = cx, CenterZ = cz };
                scenes.Add(current);
            }
            current!.End = turn.End;
            current.Turns.Add(turn);
            foreach (ConversationMember member in group) current.Members.Add(member.Source.ActorKey);
        }
        return scenes;
    }

    /// <summary>The speaker plus every recorded player within <see cref="ConversationRadius"/> of them.</summary>
    private static List<ConversationMember> ConversationGroupAt(ReplayPresetContext c, string speakerKey, double time)
    {
        var group = new List<ConversationMember>();
        if (c.Document is null
            || ActorTrack(c.Document, speakerKey) is not DirectorReplayActorTrack speakerTrack
            || SampleAt(speakerTrack, time) is not DirectorReplayActorSample speaker)
        {
            return group;
        }
        foreach (DirectorReplayActorPathSource source in c.Hud.owner.ReplayActorPathSources)
        {
            if (!source.IsPlayer
                || ActorTrack(c.Document, source.ActorKey) is not DirectorReplayActorTrack track
                || SampleAt(track, time) is not DirectorReplayActorSample at
                || at.Dimension != speaker.Dimension)
            {
                continue;
            }
            double dx = at.X - speaker.X;
            double dz = at.Z - speaker.Z;
            if (source.ActorKey == speakerKey
                || (Math.Sqrt(dx * dx + dz * dz) <= ConversationRadius && Math.Abs(at.Y - speaker.Y) <= 4d))
            {
                group.Add(new ConversationMember(source, at.X, at.Y, at.Z, at.Yaw));
            }
        }
        return group;
    }

    /// <summary>
    /// The line the group stands along (its main horizontal axis; with one person, the way
    /// they face) and the side of it the cameras use. The side carries over from the
    /// previous scene unless that side is walled off.
    /// </summary>
    private static ConversationGeometry? ConversationGeometryFor(ReplayPresetContext c, ConversationScene scene,
        ref (double X, double Z)? previousSide)
    {
        if (c.Document is null) return null;
        var members = new List<ConversationMember>();
        int dimension = c.CameraPoint.Dimension;
        foreach (string actorKey in scene.Members)
        {
            if (SourceByKey(c, actorKey) is not DirectorReplayActorPathSource source
                || ActorTrack(c.Document, actorKey) is not DirectorReplayActorTrack track)
            {
                continue;
            }
            List<DirectorReplayActorSample> samples = new[] { scene.Start, (scene.Start + scene.End) / 2d, scene.End }
                .Select(time => SampleAt(track, time))
                .OfType<DirectorReplayActorSample>()
                .ToList();
            if (samples.Count == 0) continue;
            dimension = samples[0].Dimension;
            members.Add(new ConversationMember(source, samples.Average(item => item.X), samples.Average(item => item.Y),
                samples.Average(item => item.Z), samples[samples.Count / 2].Yaw));
        }
        if (members.Count == 0) return null;

        double cx = members.Average(item => item.X);
        double cz = members.Average(item => item.Z);
        double eyeY = members.Average(item => item.Y) + 1.55d;
        (double X, double Z) axis;
        ConversationMember first = members[0];
        ConversationMember last = members[0];
        double spread = 0d;
        if (members.Count == 1)
        {
            // Square to where they face: entity yaw is radians, forward = (sin, cos) up to sign.
            axis = (Math.Sin(first.Yaw), Math.Cos(first.Yaw));
        }
        else
        {
            double sxx = members.Sum(item => (item.X - cx) * (item.X - cx));
            double szz = members.Sum(item => (item.Z - cz) * (item.Z - cz));
            double sxz = members.Sum(item => (item.X - cx) * (item.Z - cz));
            double angle = 0.5d * Math.Atan2(2d * sxz, sxx - szz);
            axis = (Math.Cos(angle), Math.Sin(angle));
            double Along(ConversationMember item) => (item.X - cx) * axis.X + (item.Z - cz) * axis.Z;
            first = members.MinBy(Along);
            last = members.MaxBy(Along);
            spread = Along(last) - Along(first);
        }

        double distance = members.Count == 1 ? 4.5d : Math.Clamp(spread * 0.8d + 3.5d, 4.5d, 16d);
        PresetPoint center = new(cx, eyeY, cz, dimension);
        PresetPoint Camera((double X, double Z) side) => center.Offset(side.X * distance, 0.15d, side.Z * distance);
        (double X, double Z) plus = (-axis.Z, axis.X);
        (double X, double Z) minus = (axis.Z, -axis.X);
        (double X, double Z) preferred;
        if (previousSide is (double px, double pz))
        {
            preferred = plus.X * px + plus.Z * pz >= 0d ? plus : minus;
        }
        else
        {
            preferred = Distance(Camera(plus), c.CameraPoint) <= Distance(Camera(minus), c.CameraPoint) ? plus : minus;
        }
        (double X, double Z) other = preferred == plus ? minus : plus;
        double preferredBlocked = ConversationBlocked(c, center, Camera(preferred));
        double otherBlocked = ConversationBlocked(c, center, Camera(other));
        (double X, double Z) chosen = preferredBlocked > 0.25d && otherBlocked < preferredBlocked - 0.2d ? other : preferred;
        previousSide = chosen;
        return new ConversationGeometry(members, first, last, axis, chosen, center, distance);
    }

    private static (double X, double Z) RotateHorizontal((double X, double Z) direction, double degrees)
    {
        double radians = degrees * Math.PI / 180d;
        double cos = Math.Cos(radians);
        double sin = Math.Sin(radians);
        return (direction.X * cos - direction.Z * sin, direction.X * sin + direction.Z * cos);
    }

    /// <summary>Fixed camera on the scene's side, framing the two people at the ends of the line.</summary>
    private static DirectorReplayElementKeyframe ConversationWideShot(ReplayPresetContext c, ConversationGeometry geometry,
        double at, double angle)
    {
        (double X, double Z) side = RotateHorizontal(geometry.Side, angle);
        PresetPoint camera = geometry.Center.Offset(side.X * geometry.WideDistance, 0.15d, side.Z * geometry.WideDistance);
        DirectorReplayElementKeyframe key = LookKey(PresetTime(c, at - c.Start), geometry.First.Source,
            DirectorReplayTrackMode.Tripod, camera, IHold);
        key.TrackAutoFrame = true;
        key.TrackSmoothTimeSeconds = 0.3d;
        if (geometry.Members.Count > 1)
        {
            key.SecondaryEntityActorKey = geometry.Last.Source.ActorKey;
            key.SecondaryEntityId = geometry.Last.Source.EntityId;
            key.TargetBlend = 0.5d;
            key.TrackFrameSize = 0.8d;
        }
        else
        {
            key.TrackFrameSize = 0.5d;
        }
        return key;
    }

    /// <summary>
    /// Side-on medium shot of the speaker from the scene's side, nudged toward the middle of
    /// the group so the frame leans into the conversation. Null when the speaker is not in
    /// the scene or a wall is in the way.
    /// </summary>
    private static DirectorReplayElementKeyframe? ConversationSingleShot(ReplayPresetContext c, ConversationGeometry geometry,
        SmartSegment piece, double angle)
    {
        int speakerIndex = geometry.Members.FindIndex(member => member.Source.ActorKey == piece.ActorKey);
        if (c.Document is null
            || speakerIndex < 0
            || ActorTrack(c.Document, piece.ActorKey) is not DirectorReplayActorTrack track)
        {
            return null;
        }
        ConversationMember speaker = geometry.Members[speakerIndex];
        DirectorReplayActorSample? sample = SampleAt(track, (piece.Start + piece.End) / 2d);
        PresetPoint eye = new(sample?.X ?? speaker.X, (sample?.Y ?? speaker.Y) + 1.55d, sample?.Z ?? speaker.Z,
            geometry.Center.Dimension);
        double toward = (geometry.Center.X - eye.X) * geometry.Axis.X + (geometry.Center.Z - eye.Z) * geometry.Axis.Z;
        double lean = geometry.Members.Count > 1 ? Math.Sign(toward) * 0.7d : 0d;
        (double X, double Z) side = RotateHorizontal(geometry.Side, angle);
        PresetPoint camera = eye.Offset(side.X * 3.2d + geometry.Axis.X * lean, 0.1d, side.Z * 3.2d + geometry.Axis.Z * lean);
        if (ConversationBlocked(c, eye, camera) > 0.3d) return null;
        DirectorReplayElementKeyframe key = LookKey(PresetTime(c, piece.Start - c.Start), speaker.Source,
            DirectorReplayTrackMode.Tripod, camera, IHold);
        key.TrackAutoFrame = true;
        key.TrackFrameSize = 0.4d;
        key.TrackSmoothTimeSeconds = 0.3d;
        return key;
    }

    /// <summary>Share of the sight line (eye height, centre to camera) that runs through solid blocks.</summary>
    private static double ConversationBlocked(ReplayPresetContext c, PresetPoint from, PresetPoint to)
    {
        IBlockAccessor blocks = c.Hud.capi.World.BlockAccessor;
        double length = Distance(from, to);
        int steps = Math.Max(2, (int)Math.Ceiling(length / 0.5d));
        int solid = 0;
        int counted = 0;
        for (int i = 2; i <= steps; i++)
        {
            double t = i / (double)steps;
            BlockPos position = new((int)Math.Floor(from.X + (to.X - from.X) * t), (int)Math.Floor(from.Y + (to.Y - from.Y) * t),
                (int)Math.Floor(from.Z + (to.Z - from.Z) * t), from.Dimension);
            Block block = blocks.GetBlock(position, BlockLayersAccess.Solid);
            counted++;
            if (block.Id != 0 && block.CollisionBoxes is { Length: > 0 }) solid++;
        }
        return counted == 0 ? 0d : solid / (double)counted;
    }

    // ----- Rigs shared by smart cuts ------------------------------------------------------

    private static void RigFaceOn(DirectorReplayElementKeyframe k)
    {
        k.FollowDistance = 2.6d; k.FollowHeight = 0.15d; k.FollowOrbitAngleDegrees = 165d; k.FollowFov = 55f;
    }

    private static void RigChase(DirectorReplayElementKeyframe k)
    {
        k.FollowDistance = 5d; k.FollowHeight = 1.5d; k.FollowFov = 70f;
    }

    private static void RigWide(DirectorReplayElementKeyframe k)
    {
        k.FollowDistance = 14d; k.FollowHeight = 5d; k.FollowSmoothTimeSeconds = 1d; k.FollowFov = 55f;
    }

    private static void RigShoulder(DirectorReplayElementKeyframe k)
    {
        k.FollowDistance = 2.2d; k.FollowHeight = 0.35d; k.FollowOffsetX = 0.6d;
    }

    private static void RigFront(DirectorReplayElementKeyframe k)
    {
        k.FollowDistance = 6d; k.FollowHeight = 0.6d; k.FollowOrbitAngleDegrees = 180d;
    }

    private static void RigDrone(DirectorReplayElementKeyframe k)
    {
        k.FollowMotionMode = CameraFollowMotionMode.Delayed; k.FollowDelaySeconds = 1d;
        k.FollowDistance = 9d; k.FollowHeight = 6d; k.FollowFov = 60f;
    }

    private static void RigHip(DirectorReplayElementKeyframe k)
    {
        k.FollowDistance = 1.4d; k.FollowHeight = -0.35d; k.FollowOffsetX = 0.5d; k.FollowSmoothTimeSeconds = 0.12d; k.FollowFov = 75f;
    }

    private static void RigLowHero(DirectorReplayElementKeyframe k)
    {
        k.FollowDistance = 3d; k.FollowHeight = -0.9d; k.FollowOffsetX = 0.4d; k.FollowSmoothTimeSeconds = 0.15d;
    }

    private static Action<DirectorReplayElementKeyframe> RigSide(ReplayPresetContext c) => k =>
    {
        k.FollowWorldAligned = true; k.FollowOrbitAngleDegrees = NormalizeDegrees(c.Pose.Yaw + 90d);
        k.FollowDistance = 7d; k.FollowHeight = 0.5d;
    };

    private static double NormalizeDegrees(double value)
    {
        double result = (value + 180d) % 360d;
        if (result < 0d) result += 360d;
        return result - 180d;
    }

    /// <summary>Writes shots as alternating A/B follow rows (absolute replay times).</summary>
    private static Guid? SmartCuts(ReplayPresetContext c, string id, List<SmartShot> shots, string emptyKey,
        bool allowGaps = false)
    {
        shots = shots.Where(shot => shot.Length > 0.2d).OrderBy(shot => shot.Start).ToList();
        if (shots.Count == 0)
        {
            c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:" + emptyKey));
            return null;
        }
        DirectorReplayElementTrack a = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, id, "A");
        DirectorReplayElementTrack b = PresetNewTrack(c, DirectorReplayElementTrackType.FollowEntity, id, "B");
        for (int i = 0; i < shots.Count; i++)
        {
            SmartShot shot = shots[i];
            double length = shot.Length;
            if (!allowGaps && i + 1 < shots.Count)
            {
                // Close tiny gaps so the view does not flick back to the free camera.
                length = Math.Max(length, shots[i + 1].Start - shot.Start);
            }
            AddFollowInterval(c, i % 2 == 0 ? a : b, shot.Actor, shot.Start - c.Start, length, k =>
            {
                k.FollowSmoothTimeSeconds = 0.25d;
                k.FollowFov = 65f;
                shot.Rig(k);
            });
        }
        if (!c.Timeline.ElementKeyframes.Any(item => item.TrackId == b.Id))
        {
            c.Timeline.Tracks.Remove(b);
        }
        return a.Id;
    }

    // ----- Recording analysis ------------------------------------------------------------------

    private static double SmartEnd(ReplayPresetContext c, double seconds) => Math.Min(c.Duration, c.Start + seconds);

    private static DirectorReplayActorPathSource? SourceByKey(ReplayPresetContext c, string actorKey)
    {
        foreach (DirectorReplayActorPathSource source in c.Hud.owner.ReplayActorPathSources)
        {
            if (source.ActorKey == actorKey) return source;
        }
        return null;
    }

    /// <summary>Index of the first item at or after <paramref name="time"/>.</summary>
    private static int FirstAtOrAfter<T>(IReadOnlyList<T> items, Func<T, double> time, double value)
    {
        int low = 0;
        int high = items.Count;
        while (low < high)
        {
            int mid = (low + high) / 2;
            if (time(items[mid]) < value) low = mid + 1;
            else high = mid;
        }
        return low;
    }

    private static DirectorReplayActorTrack? ActorTrack(DirectorReplayDocument document, string actorKey)
        => document.Actors.FirstOrDefault(actor => actor.ActorKey == actorKey);

    private static DirectorReplayActorSample? SampleAt(DirectorReplayActorTrack track, double time)
    {
        IReadOnlyList<DirectorReplayActorSample> samples = track.Samples;
        if (samples.Count == 0) return null;
        int index = FirstAtOrAfter(samples, sample => sample.TimeSeconds, time);
        if (index >= samples.Count) return null;
        if (index > 0 && time - samples[index - 1].TimeSeconds < samples[index].TimeSeconds - time)
        {
            index--;
        }
        return Math.Abs(samples[index].TimeSeconds - time) <= 2d ? samples[index] : null;
    }

    /// <summary>Horizontal speed in blocks per second around <paramref name="time"/>.</summary>
    private static double ActorSpeed(DirectorReplayDocument document, string actorKey, double time)
    {
        if (ActorTrack(document, actorKey) is not DirectorReplayActorTrack track
            || SampleAt(track, time - 0.25d) is not DirectorReplayActorSample before
            || SampleAt(track, time + 0.25d) is not DirectorReplayActorSample after
            || after.TimeSeconds - before.TimeSeconds < 0.05d)
        {
            return 0d;
        }
        double dx = after.X - before.X;
        double dz = after.Z - before.Z;
        double speed = Math.Sqrt(dx * dx + dz * dz) / (after.TimeSeconds - before.TimeSeconds);
        return speed > 60d ? 0d : speed; // teleports
    }

    private static DirectorReplayActorPathSource? NearestPlayerAt(ReplayPresetContext c, string actorKey, double time)
    {
        if (c.Document is null || ActorTrack(c.Document, actorKey) is not DirectorReplayActorTrack origin
            || SampleAt(origin, time) is not DirectorReplayActorSample from)
        {
            return null;
        }
        DirectorReplayActorPathSource? best = null;
        double bestDistance = 48d;
        foreach (DirectorReplayActorPathSource source in c.Hud.owner.ReplayActorPathSources)
        {
            if (!source.IsPlayer || source.ActorKey == actorKey
                || ActorTrack(c.Document, source.ActorKey) is not DirectorReplayActorTrack track
                || SampleAt(track, time) is not DirectorReplayActorSample at)
            {
                continue;
            }
            double distance = Math.Sqrt((at.X - from.X) * (at.X - from.X) + (at.Y - from.Y) * (at.Y - from.Y)
                + (at.Z - from.Z) * (at.Z - from.Z));
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = source;
            }
        }
        return best;
    }

    /// <summary>
    /// Who talks when: voice frames are bucketed into quarter seconds, the loudest
    /// speaker above a noise floor wins each bucket, short pauses are bridged and turns
    /// shorter than 1.2 s are merged into their neighbour.
    /// </summary>
    private static List<SmartSegment> VoiceTurns(ReplayPresetContext c, double from, double to)
    {
        var result = new List<SmartSegment>();
        if (c.Document is null || to <= from) return result;
        IReadOnlyList<DirectorReplayVoiceFrame> frames = c.Document.VoiceFrames;
        const double bin = 0.25d;
        int bins = (int)Math.Ceiling((to - from) / bin);
        var loudness = new Dictionary<string, double[]>(StringComparer.Ordinal);
        var actorBySpeaker = new Dictionary<string, string?>(StringComparer.Ordinal);
        for (int index = FirstAtOrAfter(frames, frame => frame.TimeSeconds, from); index < frames.Count; index++)
        {
            DirectorReplayVoiceFrame frame = frames[index];
            if (frame.TimeSeconds >= to) break;
            byte[] pcm = frame.Pcm16;
            int count = pcm.Length / 2;
            if (count == 0) continue;
            string speaker = frame.SpeakerId.Length > 0 ? frame.SpeakerId : frame.SpeakerName;
            if (!actorBySpeaker.TryGetValue(speaker, out string? actorKey))
            {
                actorKey = c.Hud.owner.ReplayActorPathSources
                    .Where(source => source.IsPlayer
                        && ((frame.SpeakerId.Length > 0 && source.PlayerUid == frame.SpeakerId)
                            || (frame.SpeakerName.Length > 0 && source.DisplayName == frame.SpeakerName)))
                    .Select(source => source.ActorKey)
                    .FirstOrDefault();
                actorBySpeaker[speaker] = actorKey;
            }
            if (actorKey is null) continue;
            double sum = 0d;
            for (int i = 0; i + 1 < pcm.Length; i += 2)
            {
                double sample = (short)(pcm[i] | (pcm[i + 1] << 8)) / 32768d;
                sum += sample * sample;
            }
            double rms = Math.Sqrt(sum / count);
            int start = (int)((frame.TimeSeconds - from) / bin);
            int end = (int)((frame.TimeSeconds + count / (double)DirectorReplayVoiceFrame.SampleRate - from) / bin);
            if (!loudness.TryGetValue(actorKey, out double[]? values))
            {
                values = new double[bins];
                loudness[actorKey] = values;
            }
            for (int b = Math.Max(0, start); b <= Math.Min(bins - 1, end); b++)
            {
                values[b] = Math.Max(values[b], rms);
            }
        }
        if (loudness.Count == 0) return result;

        const double noiseFloor = 0.02d;
        var owners = new string?[bins];
        for (int b = 0; b < bins; b++)
        {
            double best = noiseFloor;
            foreach ((string key, double[] values) in loudness)
            {
                if (values[b] > best)
                {
                    best = values[b];
                    owners[b] = key;
                }
            }
        }
        // Bridge pauses up to 1 s inside one speaker's turn.
        string? last = null;
        int silent = 0;
        for (int b = 0; b < bins; b++)
        {
            if (owners[b] is null)
            {
                silent++;
                if (last is not null && silent <= 4) owners[b] = last;
                continue;
            }
            silent = 0;
            last = owners[b];
        }
        int runStart = -1;
        for (int b = 0; b <= bins; b++)
        {
            string? owner = b < bins ? owners[b] : null;
            if (runStart >= 0 && (b == bins || owner != owners[runStart]))
            {
                result.Add(new SmartSegment(from + runStart * bin, from + b * bin, owners[runStart]!));
                runStart = -1;
            }
            if (runStart < 0 && owner is not null) runStart = b;
        }
        // Merge very short turns into the previous one so cuts are not frantic.
        var merged = new List<SmartSegment>();
        foreach (SmartSegment turn in result)
        {
            if (merged.Count > 0 && (turn.End - turn.Start < 1.2d || merged[^1].ActorKey == turn.ActorKey)
                && turn.Start - merged[^1].End < 1.5d)
            {
                merged[^1] = merged[^1] with { End = turn.End };
                continue;
            }
            merged.Add(turn);
        }
        return merged.Where(turn => turn.End - turn.Start >= 0.75d).ToList();
    }

    /// <summary>"hurt" sounds near the player (or anywhere when no player), 0.3 s apart.</summary>
    private static List<SmartEvent> HurtEvents(ReplayPresetContext c, double from, double to)
    {
        var raw = new List<SmartEvent>();
        if (c.Document is null) return raw;
        DirectorReplayActorTrack? player = c.Player is DirectorReplayActorPathSource source ? ActorTrack(c.Document, source.ActorKey) : null;
        bool Near(double time, double x, double y, double z)
        {
            if (player is null || SampleAt(player, time) is not DirectorReplayActorSample at) return true;
            return (x - at.X) * (x - at.X) + (y - at.Y) * (y - at.Y) + (z - at.Z) * (z - at.Z) <= 24d * 24d;
        }

        // Hit sounds: vanilla "hurt" sounds are server side and often not recorded, so melee
        // strikes, slaps, shield blocks and projectile impacts count too.
        IReadOnlyList<DirectorReplaySoundEvent> sounds = c.Document.SoundEvents;
        for (int index = FirstAtOrAfter(sounds, sound => sound.TimeSeconds, from); index < sounds.Count; index++)
        {
            DirectorReplaySoundEvent sound = sounds[index];
            if (sound.TimeSeconds >= to) break;
            if (sound.Action != DirectorReplaySoundAction.Play || !IsHitSound(sound.Location)) continue;
            if (!sound.RelativePosition && !Near(sound.TimeSeconds, sound.X, sound.Y, sound.Z)) continue;
            raw.Add(new SmartEvent(sound.TimeSeconds, 3d, "hit", NearestActorKey(c, sound.TimeSeconds, sound.X, sound.Y, sound.Z)
                ?? c.Player?.ActorKey ?? string.Empty));
        }

        // The "hurt" animation (vanilla, Aegis Combat) or a Downed knockdown starting on any
        // actor near the player (whoever got hit).
        foreach (DirectorReplayActorTrack actor in c.Document.Actors)
        {
            if (IsCorpseActor(actor)) continue;
            IReadOnlyList<DirectorReplayActorSample> samples = actor.Samples;
            int index = FirstAtOrAfter(samples, sample => sample.TimeSeconds, from);
            // An actor first seen already hurt or downed was not hit at that moment.
            bool wasHurt = index > 0 ? IsHurt(samples[index - 1]) || IsDowned(samples[index - 1])
                : index < samples.Count && (IsHurt(samples[index]) || IsDowned(samples[index]));
            for (; index < samples.Count; index++)
            {
                DirectorReplayActorSample sample = samples[index];
                if (sample.TimeSeconds >= to) break;
                bool hurt = IsHurt(sample) || IsDowned(sample);
                if (hurt && !wasHurt && Near(sample.TimeSeconds, sample.X, sample.Y, sample.Z))
                {
                    raw.Add(new SmartEvent(sample.TimeSeconds, 3d, "hit", actor.ActorKey));
                }
                wasHurt = hurt;
            }
        }

        raw.Sort((left, right) => left.Time.CompareTo(right.Time));
        var result = new List<SmartEvent>();
        foreach (SmartEvent hit in raw)
        {
            if (result.Count > 0 && hit.Time - result[^1].Time < 0.3d) continue;
            result.Add(hit);
        }
        return result;
    }

    // ----- Combat and death vocabulary -------------------------------------------------------------
    // Vanilla, Combat Overhaul, Aegis Combat and the Downed mod all play vanilla sounds and entity
    // animations, which replays record. Hurt sounds themselves are server side and often missing.

    /// <summary>Hit sounds: vanilla and Combat Overhaul strikes, slaps, blocks, projectile and
    /// blunt ("thud") impacts, creature hurt sounds, and Downed's execution splatter.</summary>
    private static readonly string[] HitSoundParts =
    {
        "hurt", "/strike", "/slap", "shieldblock", "arrow-impact", "projectilehit", "-hit", "/hit",
        "sounds/thud", "downed:sounds/splatter"
    };

    private static bool IsHitSound(string location)
    {
        foreach (string part in HitSoundParts)
        {
            if (location.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }
        return false;
    }

    private static bool IsHurt(DirectorReplayActorSample sample)
        => sample.Animations.Any(animation => animation.Equals("hurt", StringComparison.OrdinalIgnoreCase));

    /// <summary>Downed mod: lying prone, crawling, or being dragged while down.</summary>
    private static bool IsDowned(DirectorReplayActorSample sample)
        => sample.Animations.Any(animation => animation.Equals("downedprone", StringComparison.OrdinalIgnoreCase)
            || animation.StartsWith("pronecrawl", StringComparison.OrdinalIgnoreCase)
            || animation.Equals("dragged", StringComparison.OrdinalIgnoreCase));

    /// <summary>A swing or thrust: Aegis Combat weapon attacks, vanilla held-item attacks, and
    /// the Downed finisher.</summary>
    private static bool IsAttacking(DirectorReplayActorSample sample)
        => sample.Animations.Any(IsAttackAnimation);

    private static bool IsAttackAnimation(string animation)
    {
        if (animation.StartsWith("aegiscombat-", StringComparison.OrdinalIgnoreCase))
        {
            return !animation.Contains("idle", StringComparison.OrdinalIgnoreCase)
                && !animation.Contains("walk", StringComparison.OrdinalIgnoreCase)
                && !animation.Contains("ready", StringComparison.OrdinalIgnoreCase);
        }
        return animation.Equals("spearhit", StringComparison.OrdinalIgnoreCase)
            || animation.Equals("bowhit", StringComparison.OrdinalIgnoreCase)
            || animation.Equals("attack", StringComparison.OrdinalIgnoreCase)
            || animation.Equals("standattack", StringComparison.OrdinalIgnoreCase)
            || animation.Equals("execute", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Player corpse entities (for example dead:playercorpse) are bodies, not actors.</summary>
    private static bool IsCorpseActor(DirectorReplayActorTrack actor)
        => actor.EntityCode.Contains("corpse", StringComparison.OrdinalIgnoreCase);

    private static bool IsCorpseSource(DirectorReplayActorPathSource source)
        => source.EntityCode.Contains("corpse", StringComparison.OrdinalIgnoreCase);

    private static string? NearestActorKey(ReplayPresetContext c, double time, double x, double y, double z)
    {
        if (c.Document is null) return null;
        string? best = null;
        double bestDistance = 6d * 6d;
        foreach (DirectorReplayActorTrack actor in c.Document.Actors)
        {
            if (SampleAt(actor, time) is not DirectorReplayActorSample at) continue;
            double distance = (at.X - x) * (at.X - x) + (at.Y - y) * (at.Y - y) + (at.Z - z) * (at.Z - z);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = actor.ActorKey;
            }
        }
        return best;
    }

    /// <summary>
    /// Who the player fights in the window: the actor (player or creature) involved in the
    /// most hits near the player, else the nearest other living actor.
    /// </summary>
    private static DirectorReplayActorPathSource? CombatOpponent(ReplayPresetContext c, double from, double to)
    {
        string? playerKey = c.Player?.ActorKey;
        var involvement = new Dictionary<string, int>();
        foreach (SmartEvent hit in HurtEvents(c, from, to))
        {
            if (hit.ActorKey.Length > 0 && hit.ActorKey != playerKey)
            {
                involvement[hit.ActorKey] = involvement.GetValueOrDefault(hit.ActorKey) + 1;
            }
        }
        // Whoever swings at the player (Aegis Combat, vanilla or Combat Overhaul weapons).
        foreach (SmartEvent swing in AttacksNearPlayer(c, from, to, 5d))
        {
            involvement[swing.ActorKey] = involvement.GetValueOrDefault(swing.ActorKey) + 1;
        }
        foreach (string key in involvement.OrderByDescending(item => item.Value).Select(item => item.Key))
        {
            if (SourceByKey(c, key) is DirectorReplayActorPathSource opponent && !IsCorpseSource(opponent))
            {
                return opponent;
            }
        }
        return NearestOtherActor(c, false, playersFirst: false);
    }

    /// <summary>
    /// Deaths and knockdowns, for kill cams and highlights:
    /// "death": a vanilla "die" animation, the Downed mod's "deathprone", or a player corpse
    /// (dead:playercorpse) appearing on a player when the animation was not recorded;
    /// "downed": a Downed mod knockdown (prone);
    /// "execute": a Downed finisher, credited to the downed victim.
    /// Actors already dead or down when they are first recorded are skipped.
    /// </summary>
    private static List<SmartEvent> Deaths(ReplayPresetContext c, double from, double to, bool includeExecutions = false)
    {
        var result = new List<SmartEvent>();
        if (c.Document is null) return result;
        foreach (DirectorReplayActorTrack actor in c.Document.Actors)
        {
            if (IsCorpseActor(actor)) continue;
            bool isPlayer = actor.PlayerUid.Length > 0;
            IReadOnlyList<DirectorReplayActorSample> samples = actor.Samples;
            int index = FirstAtOrAfter(samples, sample => sample.TimeSeconds, from);
            DirectorReplayActorSample? previous = index > 0 ? samples[index - 1]
                : index < samples.Count ? samples[index] : null;
            bool wasDying = previous is not null && IsDying(previous);
            bool wasDowned = previous is not null && IsDowned(previous);
            bool wasExecuting = previous is not null && IsExecuting(previous);
            double lastDowned = double.NegativeInfinity;
            for (; index < samples.Count; index++)
            {
                DirectorReplayActorSample sample = samples[index];
                if (sample.TimeSeconds >= to) break;
                bool dying = IsDying(sample);
                bool downed = IsDowned(sample) && !dying;
                bool executing = IsExecuting(sample);
                if (dying && !wasDying)
                {
                    // Knocked down and killed in the same breath: one death, not two events.
                    if (sample.TimeSeconds - lastDowned < 1d && result.Count > 0
                        && result[^1].Kind == "downed" && result[^1].ActorKey == actor.ActorKey)
                    {
                        result.RemoveAt(result.Count - 1);
                    }
                    result.Add(new SmartEvent(sample.TimeSeconds, isPlayer ? 10d : 5d, "death", actor.ActorKey));
                }
                else if (downed && !wasDowned && !wasDying)
                {
                    lastDowned = sample.TimeSeconds;
                    result.Add(new SmartEvent(sample.TimeSeconds, isPlayer ? 9d : 4d, "downed", actor.ActorKey));
                }
                if (includeExecutions && executing && !wasExecuting)
                {
                    string victim = DownedActorNear(c.Document, actor, sample) ?? actor.ActorKey;
                    result.Add(new SmartEvent(sample.TimeSeconds, 9.5d, "execute", victim));
                }
                wasDying = dying;
                wasDowned = downed;
                wasExecuting = executing;
            }
        }
        AddCorpseDeaths(c.Document, from, to, result);
        result.Sort((left, right) => left.Time.CompareTo(right.Time));
        return result;
    }

    private static bool IsDying(DirectorReplayActorSample sample)
        => sample.Animations.Any(animation => animation.StartsWith("die", StringComparison.OrdinalIgnoreCase)
            || animation.Equals("dead", StringComparison.OrdinalIgnoreCase)
            || animation.Equals("deathprone", StringComparison.OrdinalIgnoreCase));

    private static bool IsExecuting(DirectorReplayActorSample sample)
        => sample.Animations.Any(animation => animation.Equals("execute", StringComparison.OrdinalIgnoreCase));

    private static double DistanceSquared(DirectorReplayActorSample left, DirectorReplayActorSample right)
        => left.Dimension != right.Dimension ? double.MaxValue
            : (left.X - right.X) * (left.X - right.X) + (left.Y - right.Y) * (left.Y - right.Y)
                + (left.Z - right.Z) * (left.Z - right.Z);

    /// <summary>The downed player the executor stands over (within 3 blocks).</summary>
    private static string? DownedActorNear(DirectorReplayDocument document, DirectorReplayActorTrack executor,
        DirectorReplayActorSample at)
    {
        string? best = null;
        double bestDistance = 3d * 3d;
        foreach (DirectorReplayActorTrack actor in document.Actors)
        {
            if (actor.ActorKey == executor.ActorKey || IsCorpseActor(actor)
                || SampleAt(actor, at.TimeSeconds) is not DirectorReplayActorSample other
                || !IsDowned(other))
            {
                continue;
            }
            double distance = DistanceSquared(other, at);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = actor.ActorKey;
            }
        }
        return best;
    }

    /// <summary>
    /// A player corpse that appears during the take, on top of a player, marks that player's
    /// death when no death animation was recorded for them. Corpses already lying around show
    /// up in batches when terrain loads (spawn, arena entry) and are ignored.
    /// </summary>
    private static void AddCorpseDeaths(DirectorReplayDocument document, double from, double to, List<SmartEvent> result)
    {
        var corpses = document.Actors
            .Where(actor => IsCorpseActor(actor) && actor.Samples.Count > 0)
            .Select(actor => actor.Samples[0])
            .ToList();
        if (corpses.Count == 0) return;
        double recordingStart = document.Actors
            .Where(actor => actor.Samples.Count > 0)
            .Select(actor => actor.Samples[0].TimeSeconds)
            .DefaultIfEmpty(0d)
            .Min();
        var players = document.Actors.Where(actor => actor.PlayerUid.Length > 0 && actor.Samples.Count > 0).ToList();
        foreach (DirectorReplayActorSample corpse in corpses)
        {
            double time = corpse.TimeSeconds;
            if (time < from || time >= to || time - recordingStart < 1d) continue;
            if (corpses.Count(other => Math.Abs(other.TimeSeconds - time) < 0.5d) > 1) continue;
            string? victim = null;
            double bestDistance = 3d * 3d;
            foreach (DirectorReplayActorTrack player in players)
            {
                if (SampleAt(player, time) is not DirectorReplayActorSample at) continue;
                double distance = DistanceSquared(at, corpse);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    victim = player.ActorKey;
                }
            }
            if (victim is null) continue;
            if (result.Any(item => item.ActorKey == victim && item.Kind == "death" && Math.Abs(item.Time - time) < 5d))
            {
                continue;
            }
            result.Add(new SmartEvent(time, 10d, "death", victim));
        }
    }

    /// <summary>Attack swings by other actors within <paramref name="range"/> blocks of the player.</summary>
    private static List<SmartEvent> AttacksNearPlayer(ReplayPresetContext c, double from, double to, double range)
    {
        var result = new List<SmartEvent>();
        if (c.Document is null || c.Player is not DirectorReplayActorPathSource source
            || ActorTrack(c.Document, source.ActorKey) is not DirectorReplayActorTrack player)
        {
            return result;
        }
        foreach (DirectorReplayActorTrack actor in c.Document.Actors)
        {
            if (actor.ActorKey == player.ActorKey || IsCorpseActor(actor)) continue;
            IReadOnlyList<DirectorReplayActorSample> samples = actor.Samples;
            int index = FirstAtOrAfter(samples, sample => sample.TimeSeconds, from);
            bool was = index > 0 && IsAttacking(samples[index - 1]);
            for (; index < samples.Count; index++)
            {
                DirectorReplayActorSample sample = samples[index];
                if (sample.TimeSeconds >= to) break;
                bool attacking = IsAttacking(sample);
                if (attacking && !was && SampleAt(player, sample.TimeSeconds) is DirectorReplayActorSample at
                    && DistanceSquared(at, sample) <= range * range)
                {
                    result.Add(new SmartEvent(sample.TimeSeconds, 1d, "attack", actor.ActorKey));
                }
                was = attacking;
            }
        }
        return result;
    }

    private static List<DirectorReplayBlockEvent> BlockEdits(ReplayPresetContext c, double from, double to)
    {
        var result = new List<DirectorReplayBlockEvent>();
        if (c.Document is null) return result;
        IReadOnlyList<DirectorReplayBlockEvent> events = c.Document.BlockEvents;
        for (int index = FirstAtOrAfter(events, item => item.TimeSeconds, from); index < events.Count; index++)
        {
            DirectorReplayBlockEvent item = events[index];
            if (item.TimeSeconds >= to) break;
            result.Add(item);
        }
        return result;
    }

    /// <summary>
    /// Ranked moments: deaths, fights, speech starts and bursts of block edits, spaced at
    /// least <paramref name="minGap"/> seconds apart (the higher score wins).
    /// </summary>
    private static List<SmartEvent> Highlights(ReplayPresetContext c, double from, double to, double minGap,
        bool includeBlocks = true)
    {
        var events = new List<SmartEvent>();
        events.AddRange(Deaths(c, from, to, includeExecutions: true));
        List<SmartEvent> hits = HurtEvents(c, from, to);
        // A fight is several hits close together; score by how many.
        for (int i = 0; i < hits.Count; i++)
        {
            int count = hits.Count(hit => hit.Time >= hits[i].Time && hit.Time < hits[i].Time + 5d);
            events.Add(hits[i] with { Score = 1d + count, Kind = "fight" });
        }
        foreach (SmartSegment turn in VoiceTurns(c, from, to))
        {
            events.Add(new SmartEvent(turn.Start, 1.5d + Math.Min(3d, (turn.End - turn.Start) / 4d), "speech", turn.ActorKey));
        }
        if (includeBlocks)
        {
            List<DirectorReplayBlockEvent> edits = BlockEdits(c, from, to);
            int start = 0;
            for (int i = 0; i < edits.Count; i++)
            {
                while (edits[i].TimeSeconds - edits[start].TimeSeconds > 10d) start++;
                int burst = i - start + 1;
                if (burst >= 12 && (i + 1 == edits.Count || edits[i + 1].TimeSeconds - edits[i].TimeSeconds > 2d))
                {
                    events.Add(new SmartEvent(edits[start].TimeSeconds, 1d + Math.Min(4d, burst / 15d), "build", string.Empty));
                    start = i + 1;
                }
            }
        }
        var kept = new List<SmartEvent>();
        foreach (SmartEvent item in events.OrderByDescending(item => item.Score))
        {
            if (kept.All(other => Math.Abs(other.Time - item.Time) >= minGap)) kept.Add(item);
        }
        kept.Sort((left, right) => left.Time.CompareTo(right.Time));
        return kept;
    }

    private static string HighlightLabel(ReplayPresetContext c, SmartEvent item)
    {
        string name = SourceByKey(c, item.ActorKey) is DirectorReplayActorPathSource source ? " · " + PrettyActorName(source) : string.Empty;
        return PresetLang("vsdirector:replay-preset-marker-" + item.Kind) + name;
    }
}
