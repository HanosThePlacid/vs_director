namespace VSDirector.Data;

/// <summary>Picks the recorded player nearest to a point, for cameras that watch whoever is closest.</summary>
public static class DirectorReplayClosestActor
{
    /// <summary>Another player must be this much closer (share of the distance) before the camera changes over.</summary>
    public const double SwitchShare = 0.15d;

    /// <summary>The same in blocks, so two players standing next to each other do not make it flip.</summary>
    public const double SwitchBlocks = 0.5d;

    /// <param name="current">The player watched until now; kept while nobody is clearly closer.</param>
    /// <param name="exclude">A player who never counts, such as the one the camera looks past.</param>
    public static DirectorReplayActorTrack? Find(
        IEnumerable<DirectorReplayActorTrack> players,
        double timeSeconds,
        double x, double y, double z, int dimension,
        string current = "", string exclude = "")
    {
        ArgumentNullException.ThrowIfNull(players);
        DirectorReplayActorTrack? closest = null, kept = null;
        double closestDistance = double.MaxValue, keptDistance = 0d;
        foreach (var player in players)
        {
            if (exclude.Length > 0 && player.ActorKey == exclude) continue;
            if (!DirectorReplayMath.IsActorVisible(player, timeSeconds)
                || !DirectorReplayMath.TrySamplePosition(player, timeSeconds, out var at) || at.Dimension != dimension) continue;
            double dx = at.X - x, dy = at.Y - y, dz = at.Z - z;
            double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (!double.IsFinite(distance)) continue;
            if (current.Length > 0 && player.ActorKey == current) (kept, keptDistance) = (player, distance);
            if (distance < closestDistance) (closest, closestDistance) = (player, distance);
        }
        return kept is not null && closestDistance > keptDistance - Math.Max(SwitchBlocks, keptDistance * SwitchShare)
            ? kept : closest;
    }
}
