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

    /// <summary>
    /// What ordinary players (no vsdirector.* privileges, not admin) may do:
    /// "Off" = nothing, VS Director is closed to them;
    /// "Safe" = record and replay themselves, free/follow cameras and saved
    /// cameras/paths, but the camera can never enter blocks or go underground,
    /// stays within SafeCameraMaxDistance of the player, and replays keep only
    /// sky-visible terrain. Privileges granted per player or role add on top.
    /// </summary>
    public string PlayerAccess { get; set; } = "Off";

    /// <summary>Safe mode: blocks the camera may be from its player (0 = no limit).</summary>
    public int SafeCameraMaxDistance { get; set; } = 32;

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
