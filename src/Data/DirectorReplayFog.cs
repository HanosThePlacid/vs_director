namespace VSDirector.Data;

/// <summary>
/// The weather fog of the world a replay is watched in does not belong in the replay. Its mist fills
/// everything below that world's sea level, about y 883 in a 2048 block high world, so a recording
/// made at y 100 in a 256 block high world disappeared in it completely.
/// </summary>
public static class DirectorReplayFog
{
    /// <summary>Distance fog of the game's clear sky weather.</summary>
    public const float ClearSkyDensity = 0.001f;

    /// <summary>No mist, and no heavier distance fog than a clear sky when the replay weather is clear.</summary>
    public static (float Mist, float Fog) ForReplay(float viewerFog, bool clear)
        => (0f, clear ? Math.Min(viewerFog, ClearSkyDensity) : viewerFog);
}
