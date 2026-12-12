namespace VSDirector.Data;

/// <summary>Something worth a shot: a death, a hit, a find, a speech turn, a building burst.</summary>
/// <param name="Time">Moment of the event (replay seconds).</param>
/// <param name="Length">How long it lasts after <paramref name="Time"/> (speech turns), 0 for instants.</param>
public readonly record struct SmartBeat(double Time, double Score, string Kind, string ActorKey, double Length = 0d);

/// <summary>A planned shot. <see cref="Beat"/> is null for filler (nothing happening).</summary>
public readonly record struct SmartPlannedShot(double Start, double End, SmartBeat? Beat)
{
    public double Length => End - Start;
}

/// <summary>
/// Shared directing rules for smart presets (research 2026-12-11,
/// research/smart-presets-directing-research.md): arrive before the event, hold
/// after it, minimum shot length, do not flip between targets, priority order.
/// </summary>
public sealed record SmartDirectionRules
{
    /// <summary>Shot starts this long before the event (the replay knows the future).</summary>
    public double LeadSeconds { get; init; } = 2.5d;
    /// <summary>Shot holds this long after the event.</summary>
    public double HoldSeconds { get; init; } = 1.5d;
    /// <summary>No shot is shorter than this.</summary>
    public double MinShotSeconds { get; init; } = 2d;
    /// <summary>Calm filler shots are at least this long.</summary>
    public double CalmShotSeconds { get; init; } = 4.5d;
    /// <summary>Filler shots are split at this length.</summary>
    public double MaxCalmShotSeconds { get; init; } = 7d;
    /// <summary>A new beat must out-rank the current shot by this much to cut away early.</summary>
    public double SwitchMargin { get; init; } = 1d;
    /// <summary>Strong effects (slow motion, freeze, FOV punch, shake) at least this far apart.</summary>
    public double EffectSpacingSeconds { get; init; } = 1.5d;

    public static SmartDirectionRules Default { get; } = new();
}

public static class DirectorSmartDirection
{
    /// <summary>Priority: death &gt; kill &gt; big hit &gt; discovery &gt; voice &gt; build.</summary>
    public static double Priority(string kind) => kind switch
    {
        "death" or "downed" or "corpse" => 5d,
        "kill" or "execute" or "execution" or "finisher" => 4.5d,
        "fight" or "hit" => 3d,
        "discovery" => 2.5d,
        "speech" => 1.5d,
        "build" => 1d,
        _ => 1d
    };

    /// <summary>Priority plus a small share of the beat's own score, so equal kinds still order.</summary>
    public static double Rank(SmartBeat beat) => Priority(beat.Kind) + Math.Clamp(beat.Score, 0d, 10d) * 0.05d;

    /// <summary>
    /// Turns beats into a gap-free shot list between <paramref name="from"/> and <paramref name="to"/>.
    /// Beat shots run [time - lead, time + length + hold]; a later beat only cuts in early when it
    /// out-ranks the current one by <see cref="SmartDirectionRules.SwitchMargin"/>, and never before the
    /// current shot reached its minimum length. Gaps become filler shots of calm length.
    /// </summary>
    public static List<SmartPlannedShot> Plan(IEnumerable<SmartBeat> beats, double from, double to,
        SmartDirectionRules? rules = null)
    {
        rules ??= SmartDirectionRules.Default;
        var result = new List<SmartPlannedShot>();
        if (!(to - from > 0d)) return result;
        var shots = new List<SmartPlannedShot>();
        foreach (SmartBeat beat in beats.Where(b => b.Time >= from && b.Time <= to && double.IsFinite(b.Time))
                     .OrderBy(b => b.Time).ThenByDescending(Rank))
        {
            double start = Math.Max(from, beat.Time - rules.LeadSeconds);
            double end = Math.Min(to, beat.Time + Math.Max(0d, beat.Length) + rules.HoldSeconds);
            if (end - start < rules.MinShotSeconds) end = Math.Min(to, start + rules.MinShotSeconds);
            if (shots.Count == 0 || shots[^1].End <= start)
            {
                shots.Add(new SmartPlannedShot(start, end, beat));
                continue;
            }
            SmartPlannedShot current = shots[^1];
            SmartBeat held = current.Beat!.Value;
            if (held.ActorKey == beat.ActorKey && Priority(held.Kind) >= Priority(beat.Kind))
            {
                // Same subject, same or lesser story: keep rolling.
                shots[^1] = current with { End = Math.Max(current.End, end) };
                continue;
            }
            if (Rank(beat) < Rank(held) + rules.SwitchMargin)
            {
                if (held.ActorKey == beat.ActorKey) shots[^1] = current with { End = Math.Max(current.End, end), Beat = beat };
                // Otherwise the weaker beat is dropped (no flip-flopping between subjects).
                continue;
            }
            double cut = Math.Max(start, current.Start + rules.MinShotSeconds);
            if (cut > beat.Time + rules.HoldSeconds) continue; // Could only arrive after it is over.
            shots[^1] = current with { End = cut };
            shots.Add(new SmartPlannedShot(cut, Math.Max(end, cut + rules.MinShotSeconds), beat));
        }

        // Fill gaps with calm shots; fold slivers into neighbours.
        double t = from;
        foreach (SmartPlannedShot shot in shots)
        {
            double start = Math.Max(shot.Start, t);
            if (start - t > 0d) AddFiller(result, t, start, rules);
            if (shot.End - start > 0d) result.Add(shot with { Start = start });
            t = Math.Max(t, shot.End);
        }
        if (to - t > 0d) AddFiller(result, t, to, rules);
        return MergeSlivers(result, rules.MinShotSeconds);
    }

    private static void AddFiller(List<SmartPlannedShot> result, double start, double end, SmartDirectionRules rules)
    {
        double span = end - start;
        if (span < rules.MinShotSeconds)
        {
            result.Add(new SmartPlannedShot(start, end, null));
            return;
        }
        int count = Math.Max(1, (int)Math.Ceiling(span / rules.MaxCalmShotSeconds));
        if (count > 1 && span / count < rules.CalmShotSeconds) count = Math.Max(1, (int)Math.Floor(span / rules.CalmShotSeconds));
        double length = span / count;
        for (int i = 0; i < count; i++)
        {
            result.Add(new SmartPlannedShot(start + i * length, i == count - 1 ? end : start + (i + 1) * length, null));
        }
    }

    /// <summary>Shots shorter than the minimum are absorbed by the previous shot (or the next one at the start).</summary>
    public static List<SmartPlannedShot> MergeSlivers(List<SmartPlannedShot> shots, double minShotSeconds)
    {
        var merged = new List<SmartPlannedShot>();
        foreach (SmartPlannedShot shot in shots)
        {
            if (shot.Length >= minShotSeconds || merged.Count == 0)
            {
                merged.Add(shot);
                continue;
            }
            merged[^1] = merged[^1] with { End = shot.End, Beat = merged[^1].Beat ?? shot.Beat };
        }
        if (merged.Count > 1 && merged[0].Length < minShotSeconds)
        {
            merged[1] = merged[1] with { Start = merged[0].Start };
            merged.RemoveAt(0);
        }
        return merged;
    }

    /// <summary>
    /// Which side of the subject a follow camera sits on: +1 right, -1 left, 0 on the line
    /// (straight behind or in front, free to pair with either side).
    /// Orbit angle 0 = behind the subject, 180 = in front, positive = to the right.
    /// </summary>
    public static int Side(double orbitAngleDegrees, double offsetX)
    {
        double sin = Math.Sin(orbitAngleDegrees * Math.PI / 180d);
        if (Math.Abs(sin) > 0.2d) return sin > 0d ? 1 : -1;
        if (Math.Abs(offsetX) > 0.05d) return offsetX > 0d ? 1 : -1;
        return 0;
    }

    /// <summary>Mirrors a follow rig across the subject's line of action.</summary>
    public static (double OrbitAngleDegrees, double OffsetX) Mirror(double orbitAngleDegrees, double offsetX)
        => (NormalizeDegrees(-orbitAngleDegrees), -offsetX);

    /// <summary>Yaw (follow/world-aligned convention) of the direction from one point to another.</summary>
    public static double YawToward(double fromX, double fromZ, double toX, double toZ)
        => NormalizeDegrees(Math.Atan2(-(toX - fromX), -(toZ - fromZ)) * 180d / Math.PI);

    public static double NormalizeDegrees(double value)
    {
        if (!double.IsFinite(value)) return 0d;
        double result = (value + 180d) % 360d;
        if (result < 0d) result += 360d;
        return result - 180d;
    }
}

/// <summary>Effect budget: one strong effect (slow motion, freeze, FOV punch, shake) per window.</summary>
public sealed class SmartEffectBudget
{
    private readonly List<double> claimed = new();
    private readonly double spacing;

    public SmartEffectBudget(double spacingSeconds = 1.5d) => spacing = spacingSeconds;

    /// <summary>True (and reserves the time) when no strong effect is closer than the spacing.</summary>
    public bool TryClaim(double time)
    {
        if (claimed.Any(other => Math.Abs(other - time) < spacing)) return false;
        claimed.Add(time);
        return true;
    }
}
