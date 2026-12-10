using ProtoBuf;
using Vintagestory.API.Common;

namespace VSDirector.ServerRecording;

/// <summary>
/// Own channel so that clients without this feature (or older builds) keep a
/// matching main "vsdirector" channel.
/// </summary>
public static class DirectorServerReplayNetwork
{
    public const string ChannelName = "vsdirector-serverreplays";
    public const int PieceBytes = 256 * 1024;

    public static void Register(ICoreAPI api)
    {
        api.Network.RegisterChannel(ChannelName)
            .RegisterMessageType<ServerReplayListRequest>()
            .RegisterMessageType<ServerReplayList>()
            .RegisterMessageType<ServerReplayRecordingDto>()
            .RegisterMessageType<ServerReplayPlayerDto>()
            .RegisterMessageType<ServerReplaySliceRequest>()
            .RegisterMessageType<ServerReplaySlicePiece>()
            .RegisterMessageType<ServerReplaySettings>();
    }
}

[ProtoContract]
public sealed class ServerReplayListRequest
{
    [ProtoMember(1)] public int Unused;
}

[ProtoContract]
public sealed class ServerReplayList
{
    [ProtoMember(1)] public string Error = string.Empty;
    [ProtoMember(2)] public bool Recording;
    [ProtoMember(3)] public List<ServerReplayRecordingDto> Recordings = new();
    [ProtoMember(4)] public int RetentionDays;
    [ProtoMember(5)] public int MaxTotalGb;
    [ProtoMember(6)] public string JoinNotice = string.Empty;
    [ProtoMember(7)] public long TotalBytes;
    /// <summary>The asking player may change retention, the notice and start/stop recording.</summary>
    [ProtoMember(8)] public bool MayManage;
}

/// <summary>Staff change: recording on/off, retention and the notice players see.</summary>
[ProtoContract]
public sealed class ServerReplaySettings
{
    [ProtoMember(1)] public bool Recording;
    [ProtoMember(2)] public int RetentionDays;
    [ProtoMember(3)] public int MaxTotalGb;
    [ProtoMember(4)] public string JoinNotice = string.Empty;
    [ProtoMember(5)] public bool PruneNow;
}

[ProtoContract]
public sealed class ServerReplayRecordingDto
{
    [ProtoMember(1)] public string SessionId = string.Empty;
    [ProtoMember(2)] public string Name = string.Empty;
    [ProtoMember(3)] public long StartedUnixSeconds;
    [ProtoMember(4)] public double DurationSeconds;
    [ProtoMember(5)] public string Status = string.Empty;
    [ProtoMember(6)] public long Bytes;
    [ProtoMember(7)] public List<ServerReplayPlayerDto> Players = new();
}

[ProtoContract]
public sealed class ServerReplayPlayerDto
{
    [ProtoMember(1)] public string Uid = string.Empty;
    [ProtoMember(2)] public string Name = string.Empty;
    [ProtoMember(3)] public double FirstSeconds;
    [ProtoMember(4)] public double LastSeconds;
}

[ProtoContract]
public sealed class ServerReplaySliceRequest
{
    [ProtoMember(1)] public int RequestId;
    [ProtoMember(2)] public string SessionId = string.Empty;
    [ProtoMember(3)] public string PlayerUid = string.Empty;
    [ProtoMember(4)] public double FromSeconds;
    [ProtoMember(5)] public double ToSeconds;
    [ProtoMember(6)] public int RadiusBlocks;
    /// <summary>Open the slice as soon as it arrives (watch); otherwise only save it (download).</summary>
    [ProtoMember(7)] public bool Open;
    /// <summary>Several players to follow at once; takes the place of PlayerUid when set.</summary>
    [ProtoMember(8)] public List<string> PlayerUids = new();
    /// <summary>Keep every player and every recorded chunk (no area filter).</summary>
    [ProtoMember(9)] public bool Everyone;
}

[ProtoContract]
public sealed class ServerReplaySlicePiece
{
    [ProtoMember(1)] public int RequestId;
    [ProtoMember(2)] public int Index;
    [ProtoMember(3)] public int Total;
    [ProtoMember(4)] public byte[] Data = Array.Empty<byte>();
    [ProtoMember(5)] public string Error = string.Empty;
    [ProtoMember(6)] public string FileName = string.Empty;
    [ProtoMember(7)] public bool Open;
    /// <summary>Set on the first piece while the server is still cutting the slice.</summary>
    [ProtoMember(8)] public string Status = string.Empty;
}
