namespace VSDirector.Data;

/// <summary>Whether a recorded player can be filmed like a standing one.</summary>
public static class DirectorReplaySubject
{
    private const double LongestSampleGap = 2d;

    public static bool IsLying(DirectorReplayActorSample sample)
        => sample.Animations?.Any(static code => code is "die" or "dead" or "deathprone" or "downedprone" or "pronecrawl") == true;

    /// <summary>Lying: downed or dead. Absent: not recorded around this time (respawning, out of range).</summary>
    public static (bool Lying, bool Absent) StateAt(DirectorReplayActorTrack actor, double timeSeconds)
    {
        int after = DirectorReplayTimeSearch.UpperBound(actor.Samples, timeSeconds + 0.000001d, static s => s.TimeSeconds);
        double before = after > 0 ? timeSeconds - actor.Samples[after - 1].TimeSeconds : double.MaxValue;
        double next = after < actor.Samples.Count ? actor.Samples[after].TimeSeconds - timeSeconds : double.MaxValue;
        if (Math.Min(before, next) > LongestSampleGap) return (false, true);
        return (IsLying(actor.Samples[before <= next ? after - 1 : after]), false);
    }

    /// <summary>
    /// Somebody to film instead of a player who is not there when the shot starts: the player closest to
    /// where the missing one was last (or is next) seen. Null when the shot can stay as it is.
    /// </summary>
    public static DirectorReplayActorTrack? StandIn(IReadOnlyList<DirectorReplayActorTrack> actors,
        DirectorReplayActorTrack actor, double start, double length)
    {
        if (string.IsNullOrEmpty(actor.PlayerUid) || !StateAt(actor, start).Absent) return null;
        int after = DirectorReplayTimeSearch.UpperBound(actor.Samples, start, static s => s.TimeSeconds);
        DirectorReplayActorSample? seen = after < actor.Samples.Count && actor.Samples[after].TimeSeconds < start + length
            ? actor.Samples[after] : after > 0 ? actor.Samples[after - 1] : null;
        DirectorReplayActorTrack? best = null;
        double nearest = double.MaxValue;
        foreach (DirectorReplayActorTrack other in actors)
        {
            if (string.IsNullOrEmpty(other.PlayerUid) || other.PlayerUid == actor.PlayerUid || !CanFilm(other, start, length)) continue;
            DirectorReplayActorSample at = other.Samples[Math.Max(0,
                DirectorReplayTimeSearch.UpperBound(other.Samples, start + 0.000001d, static s => s.TimeSeconds) - 1)];
            double distance = seen is null ? 0d : at.Dimension != seen.Dimension ? 1e18d
                : (at.X - seen.X) * (at.X - seen.X) + (at.Y - seen.Y) * (at.Y - seen.Y) + (at.Z - seen.Z) * (at.Z - seen.Z);
            if (distance >= nearest) continue;
            nearest = distance;
            best = other;
        }
        return best;
    }

    /// <summary>Standing and there for at least two thirds of the shot, start included.</summary>
    public static bool CanFilm(DirectorReplayActorTrack actor, double start, double length)
    {
        int good = 0;
        const int Checks = 6;
        for (int i = 0; i <= Checks; i++)
        {
            bool fine = StateAt(actor, start + length * i / Checks) == default;
            if (i == 0 && !fine) return false;
            if (fine) good++;
        }
        return good * 3 >= (Checks + 1) * 2;
    }
}
