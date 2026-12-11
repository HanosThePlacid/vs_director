namespace VSDirector.Networking;

[Flags]
public enum DirectorPermission : long
{
    None = 0,
    OffscreenCurrentView = 1L << 0,
    OffscreenSavedSources = 1L << 1,
    FreeCamera = 1L << 2,
    CameraLibrary = 1L << 3,
    PathLibrary = 1L << 4,
    CameraSequences = 1L << 5,
    FollowCameras = 1L << 6,
    ReplayCapture = 1L << 7,
    ReplayPlayback = 1L << 8,
    StandardRecording = 1L << 9,
    Workflows = 1L << 11,
    PresetPackages = 1L << 13,
    RemoteChunkAccess = 1L << 15,
    ActorRecording = 1L << 16,
    ModelOutlines = 1L << 17,
    ThroughWallOutlines = 1L << 18,
    /// <summary>List and open server-wide recordings (staff).</summary>
    ServerReplays = 1L << 19,
    /// <summary>
    /// See underground terrain through director tools: without it, replays save only
    /// what the sky or a recorded player could see and the free camera cannot enter
    /// solid ground. Only enforced on servers running VS Director.
    /// </summary>
    SeeUnderground = 1L << 20,
    /// <summary>See a live-spectated player's hotbar and backpack (read-only).</summary>
    SpectateInventory = 1L << 21,
    All = OffscreenCurrentView
        | OffscreenSavedSources
        | FreeCamera
        | CameraLibrary
        | PathLibrary
        | FollowCameras
        | ReplayCapture
        | ReplayPlayback
        | RemoteChunkAccess
        | ActorRecording
        | ModelOutlines
        | ThroughWallOutlines
        | ServerReplays
        | SeeUnderground
        | SpectateInventory
}

public sealed record DirectorPermissionDefinition(
    DirectorPermission Permission,
    string Code,
    string NameLanguageKey,
    string DescriptionLanguageKey);

public static class DirectorPermissions
{
    public const string AdminRoleCode = "admin";

    public static readonly DirectorPermission DefaultPlayerPermissions
        = DirectorPermission.OffscreenCurrentView;

    /// <summary>Tools every ordinary player gets when the server's PlayerAccess is "Safe".</summary>
    public static readonly DirectorPermission SafePlayerPermissions
        = DirectorPermission.OffscreenCurrentView | DirectorPermission.OffscreenSavedSources
            | DirectorPermission.FreeCamera | DirectorPermission.CameraLibrary | DirectorPermission.PathLibrary
            | DirectorPermission.FollowCameras | DirectorPermission.ReplayCapture | DirectorPermission.ReplayPlayback;

    /// <summary>Camera tools granted to players in spectator game mode when the server allows it.</summary>
    public static readonly DirectorPermission SpectatorPermissions
        = DirectorPermission.FreeCamera | DirectorPermission.CameraLibrary | DirectorPermission.PathLibrary
            | DirectorPermission.FollowCameras | DirectorPermission.SeeUnderground | DirectorPermission.SpectateInventory | DirectorPermission.ReplayCapture
            | DirectorPermission.ReplayPlayback | DirectorPermission.OffscreenSavedSources | DirectorPermission.RemoteChunkAccess;

    // Local tools can operate on data already received by the client. These
    // permissions never authorize server-side chunk loading or player changes.
    public static readonly DirectorPermission ClientOnlyPermissions
        = DirectorPermission.All & ~(DirectorPermission.RemoteChunkAccess | DirectorPermission.ActorRecording);

    public static readonly IReadOnlyList<DirectorPermissionDefinition> Definitions =
        new[]
        {
            Define(DirectorPermission.OffscreenCurrentView, "offscreen-current"),
            Define(DirectorPermission.OffscreenSavedSources, "offscreen-sources"),
            Define(DirectorPermission.FreeCamera, "free-camera"),
            Define(DirectorPermission.CameraLibrary, "cameras"),
            Define(DirectorPermission.PathLibrary, "paths"),
            Define(DirectorPermission.FollowCameras, "follows"),
            Define(DirectorPermission.ReplayCapture, "replay-capture"),
            Define(DirectorPermission.ReplayPlayback, "replay-playback"),
            Define(DirectorPermission.RemoteChunkAccess, "remote-chunks"),
            Define(DirectorPermission.ActorRecording, "actor-recording"),
            Define(DirectorPermission.ModelOutlines, "model-outlines"),
            Define(DirectorPermission.ThroughWallOutlines, "through-wall-outlines"),
            Define(DirectorPermission.ServerReplays, "server-replays"),
            Define(DirectorPermission.SeeUnderground, "see-underground"),
            Define(DirectorPermission.SpectateInventory, "spectate-inventory"),
        };

    public static bool IsAdminRole(string? roleCode)
        => string.Equals(roleCode?.Trim(), AdminRoleCode, StringComparison.OrdinalIgnoreCase);

    public static DirectorPermission Sanitize(long mask)
        => (DirectorPermission)mask & DirectorPermission.All;

    public static string PrivilegeCode(DirectorPermission permission)
        => Definitions.First(definition => definition.Permission == permission).Code;

    private static DirectorPermissionDefinition Define(
        DirectorPermission permission,
        string suffix)
        => new(
            permission,
            "vsdirector." + suffix,
            "vsdirector:permission-" + suffix,
            "vsdirector:permission-" + suffix + "-description");
}
