namespace VSDirector.Data;

/// <summary>
/// Where replay terrain should load first, in chunk units: the recording player (X, Z)
/// and where they will be a few seconds later (AheadX, AheadZ).
/// </summary>
public readonly record struct DirectorReplayTerrainFocus(double X, double Z, double AheadX, double AheadZ)
{
    /// <summary>Extra rings a chunk at the look-ahead point counts as, so the player's own surroundings still win.</summary>
    public const double AheadPenaltyChunks = 1d;

    /// <summary>
    /// Distance in chunks used for ring order: the nearer of the player and the way ahead
    /// (plus <see cref="AheadPenaltyChunks"/>), so chunks along the direction of travel load
    /// before chunks behind the player.
    /// </summary>
    public double RingDistance(double chunkX, double chunkZ)
    {
        double dx = chunkX - X, dz = chunkZ - Z;
        double here = Math.Sqrt(dx * dx + dz * dz);
        double ax = chunkX - AheadX, az = chunkZ - AheadZ;
        double ahead = Math.Sqrt(ax * ax + az * az) + AheadPenaltyChunks;
        return Math.Min(here, ahead);
    }
}
