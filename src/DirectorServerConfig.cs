namespace VSDirector;

public sealed class DirectorServerConfig
{
    public int MaxAnchorRadiusChunks { get; set; } = 4;

    public int AnchorTimeoutSeconds { get; set; } = 5;

    public int ResendIntervalMs { get; set; } = 1000;

    public bool AllowCrossDimensionAnchors { get; set; } = true;

    /// <summary>
    /// Players in spectator game mode get the camera tools (free camera, saved
    /// cameras, paths, follow cameras, live spectating, replays) without a
    /// privilege. Spectators can already fly through terrain, so this shows them
    /// nothing new; ordinary players still need the vsdirector.* privileges.
    /// </summary>
    public bool SpectatorModeCameraTools { get; set; } = true;

    // ----- Server-wide recording (off until an admin runs /serverreplay on) -----

    /// <summary>Kept across restarts: recording resumes when the server starts.</summary>
    public bool ServerRecordingEnabled { get; set; }

    public int ServerRecordingSampleRate { get; set; } = 10;

    /// <summary>Creatures and items within this many blocks of a player are recorded.</summary>
    public int ServerRecordingEntityRadius { get; set; } = 48;

    /// <summary>Terrain within this many chunks of a player is kept.</summary>
    public int ServerRecordingChunkRadius { get; set; } = 3;

    public int ServerRecordingMaxEntities { get; set; } = 3000;

    /// <summary>A recording is closed and a new one started after this many hours.</summary>
    public int ServerRecordingMaxHours { get; set; } = 4;

    /// <summary>Recordings older than this are deleted; 0 keeps them forever.</summary>
    public int ServerRecordingRetentionDays { get; set; } = 14;

    /// <summary>Butterflies are decoration only and cost a lot of recording space; off by default.</summary>
    public bool ReplayCaptureButterflies { get; set; }

    /// <summary>Oldest recordings are deleted beyond this total size; 0 means no cap.</summary>
    public int ServerRecordingMaxTotalGb { get; set; } = 20;

    /// <summary>Shown to every player who joins while recording is on.</summary>
    public string ServerRecordingJoinNotice { get; set; } = "This server records gameplay (positions, actions, building) for staff review with VS Director.";
}
