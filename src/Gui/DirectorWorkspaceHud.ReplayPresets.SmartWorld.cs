using VSDirector.Data;
using VSDirector.Replay;

namespace VSDirector.Gui;

/// <summary>
/// Smart presets about places and creatures: a whole-recording build timelapse, an orbit
/// round the base, and a chase cam on the next creature running at or from a player.
/// </summary>
internal sealed partial class DirectorWorkspaceHud
{
    private readonly record struct BuildSite(PresetPoint Center, double Radius, List<DirectorReplayBlockEvent> Edits);

    private static void AddWorldSmartPresets(PresetAdder add)
    {
        add("smart-build-timelapse", PresetSmartGroup, "Smart: build timelapse",
            "The whole recording's main building site, from its first block to its last, squeezed into 20 s from a high three-quarter view that slowly swings round, with the time of day held at noon.",
            c =>
            {
                if (MainBuildSite(c) is not BuildSite site)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-build-site"));
                    return null;
                }
                double first = site.Edits.Min(item => item.TimeSeconds);
                double last = Math.Max(first + 2d, site.Edits.Max(item => item.TimeSeconds));
                double at = first - c.Start;
                double distance = Math.Clamp(site.Radius * 2.6d + 8d, 12d, 160d);
                TimelapsePreset(c, "smart-build-timelapse", at, last - first, 20d);
                TimeOfDayPreset(c, (at, 12000, IHold), (last - c.Start, 12000, IHold));
                c.AddedMarkers.Add(new DirectorReplayMarker { Label = "Build timelapse", TimeSeconds = first });
                return OrbitPreset(c, "smart-build-timelapse", site.Center,
                    new(at, c.Pose.Yaw - 45d, -35, distance), new(last - c.Start, c.Pose.Yaw + 45d, -35, distance));
            });
        add("smart-base-orbit", PresetSmartGroup, "Smart: base orbit",
            "Circles the base once over 30 s from the playhead: the place with the most building in the recording, or where players spent the most time.",
            c =>
            {
                BuildSite? site = MainBuildSite(c) ?? MostVisitedSite(c);
                if (site is not BuildSite found)
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-build-site"));
                    return null;
                }
                double distance = Math.Clamp(found.Radius * 2.2d + 8d, 10d, 140d);
                return OrbitPreset(c, "smart-base-orbit", found.Center,
                    new(0d, c.Pose.Yaw, -28, distance), new(30d, c.Pose.Yaw + 360d, -28, distance));
            });
        add("smart-discovery-cuts", PresetSmartGroup, "Smart: discovery cuts",
            "Over the whole recording, cuts to a player for 5 s whenever they find their first copper, tin or clay, open their first chest or meet their first trader (uses the discovery markers).",
            c =>
            {
                var shots = new List<SmartShot>();
                if (c.Document is not null)
                {
                    List<DirectorReplayActorPathSource> players = c.Hud.owner.ReplayActorPathSources.Where(source => source.IsPlayer).ToList();
                    double lastEnd = double.NegativeInfinity;
                    foreach (DirectorReplayMarker marker in c.Document.Markers.OrderBy(m => m.TimeSeconds))
                    {
                        if (!DirectorDiscovery.TryParseLabel(marker.Label, out string name, out _)) continue;
                        DirectorReplayActorPathSource? who = players.FirstOrDefault(p =>
                            string.Equals(PrettyActorName(p), name, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(p.DisplayName, name, StringComparison.OrdinalIgnoreCase));
                        if (who is null && players.Count == 1) who = players[0];
                        if (who is not DirectorReplayActorPathSource player) continue;
                        double start = Math.Max(Math.Max(0d, marker.TimeSeconds - 1d), lastEnd);
                        double end = Math.Min(c.Duration, marker.TimeSeconds + 4d);
                        if (end - start < 1d) continue;
                        shots.Add(new SmartShot(start, end - start, player, RigFaceOn));
                        lastEnd = end;
                    }
                }
                return SmartCuts(c, "smart-discovery-cuts", shots, "replay-preset-no-discoveries", allowGaps: true);
            });
        add("smart-mob-chase", PresetSmartGroup, "Smart: mob chase",
            "Finds the next creature running at or away from a player after the playhead and follows it from behind until the chase ends (at most 20 s).",
            c =>
            {
                if (NextMobChase(c) is not (DirectorReplayActorPathSource mob, double from, double until))
                {
                    c.Hud.ShowWorkspaceNotification(PresetLang("vsdirector:replay-preset-no-chase"));
                    return null;
                }
                c.AddedMarkers.Add(new DirectorReplayMarker { Label = "Chase · " + PrettyActorName(mob), TimeSeconds = from });
                return SmartCuts(c, "smart-mob-chase", [new SmartShot(from, until - from, mob, RigChase)], "replay-preset-no-chase");
            });
    }

    /// <summary>Densest cluster of block edits in the whole recording (16-block grid, then 48 blocks round the busiest cell).</summary>
    private static BuildSite? MainBuildSite(ReplayPresetContext c)
    {
        List<DirectorReplayBlockEvent> edits = BlockEdits(c, 0d, c.Duration);
        if (edits.Count < 4) return null;
        var busiest = edits.GroupBy(item => (item.Dimension, X: item.X >> 4, Z: item.Z >> 4))
            .OrderByDescending(group => group.Count()).First().Key;
        double gx = busiest.X * 16 + 8, gz = busiest.Z * 16 + 8;
        List<DirectorReplayBlockEvent> site = edits.Where(item => item.Dimension == busiest.Dimension
            && (item.X - gx) * (item.X - gx) + (item.Z - gz) * (item.Z - gz) <= 48d * 48d).ToList();
        if (site.Count < 4) return null;
        double cx = site.Average(item => item.X + 0.5d), cy = site.Average(item => item.Y + 0.5d), cz = site.Average(item => item.Z + 0.5d);
        List<double> spread = site.Select(item => Math.Sqrt((item.X - cx) * (item.X - cx) + (item.Z - cz) * (item.Z - cz))).OrderBy(v => v).ToList();
        double radius = spread[Math.Max(0, (int)(spread.Count * 0.9d) - 1)];
        return new BuildSite(new PresetPoint(cx, cy, cz, busiest.Dimension), Math.Max(4d, radius), site);
    }

    /// <summary>Where players stood most (8-block grid over every player sample).</summary>
    private static BuildSite? MostVisitedSite(ReplayPresetContext c)
    {
        if (c.Document is null) return null;
        var counts = new Dictionary<(int Dim, int X, int Z), (int Count, double Y)>();
        foreach (DirectorReplayActorTrack actor in c.Document.Actors.Where(a => a.PlayerUid.Length > 0))
            foreach (DirectorReplayActorSample sample in actor.Samples)
            {
                var key = (sample.Dimension, (int)Math.Floor(sample.X / 8d), (int)Math.Floor(sample.Z / 8d));
                counts.TryGetValue(key, out var value);
                counts[key] = (value.Count + 1, value.Y + sample.Y);
            }
        if (counts.Count == 0) return null;
        var best = counts.OrderByDescending(pair => pair.Value.Count).First();
        return new BuildSite(new PresetPoint(best.Key.X * 8 + 4, best.Value.Y / best.Value.Count + 1, best.Key.Z * 8 + 4, best.Key.Dim), 10d, []);
    }

    /// <summary>
    /// First creature after the playhead moving faster than 3.5 blocks/s within 24 blocks of a
    /// player; the chase lasts until it slows below 1.5 for 2 s (or 20 s).
    /// </summary>
    private static (DirectorReplayActorPathSource Mob, double From, double Until)? NextMobChase(ReplayPresetContext c)
    {
        if (c.Document is null) return null;
        List<DirectorReplayActorPathSource> mobs = c.Hud.owner.ReplayActorPathSources
            .Where(source => !source.IsPlayer && !IsCorpseSource(source)).ToList();
        if (mobs.Count == 0) return null;
        double end = SmartEnd(c, 1800d);
        for (double t = c.Start; t < end; t += 0.5d)
        {
            foreach (DirectorReplayActorPathSource mob in mobs)
            {
                if (ActorSpeed(c.Document, mob.ActorKey, t) < 3.5d || NearestPlayerAt(c, mob.ActorKey, t) is not DirectorReplayActorPathSource player)
                    continue;
                if (ActorTrack(c.Document, mob.ActorKey) is not DirectorReplayActorTrack mobTrack
                    || ActorTrack(c.Document, player.ActorKey) is not DirectorReplayActorTrack playerTrack
                    || SampleAt(mobTrack, t) is not DirectorReplayActorSample a || SampleAt(playerTrack, t) is not DirectorReplayActorSample b
                    || a.Dimension != b.Dimension || DistanceSquared(a, b) > 24d * 24d)
                    continue;
                double from = Math.Max(c.Start, t - 1d);
                double slowSince = -1d, until = Math.Min(c.Duration, from + 20d);
                for (double u = t; u < Math.Min(c.Duration, from + 20d); u += 0.25d)
                {
                    if (ActorSpeed(c.Document, mob.ActorKey, u) >= 1.5d) { slowSince = -1d; continue; }
                    if (slowSince < 0d) slowSince = u;
                    if (u - slowSince >= 2d) { until = u; break; }
                }
                if (until - from >= 2d) return (mob, from, until);
            }
        }
        return null;
    }
}
