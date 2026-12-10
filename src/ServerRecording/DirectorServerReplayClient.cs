using Vintagestory.API.Client;
using VSDirector.Data;
using VSDirector.Networking;

namespace VSDirector.ServerRecording;

/// <summary>
/// Client half of server-wide recordings: asks the server for its list,
/// requests a slice around one player, reassembles the pieces into an
/// ordinary replay file in this world's replay folder and (for "watch")
/// opens it as soon as the replay list has indexed it.
/// </summary>
internal sealed class DirectorServerReplayClient
{
    private readonly ICoreClientAPI capi;
    private readonly IClientNetworkChannel channel;
    private readonly Func<string?> replayFolder;
    private readonly Action refreshReplays;
    private readonly Func<string, (bool Found, string Error)> openReplay;
    private readonly Action<string> notify;
    private int nextRequestId = 1;
    private Incoming? incoming;
    private PendingOpen? pendingOpen;

    private sealed class Incoming
    {
        public int RequestId;
        public byte[][] Pieces = [];
        public int Received;
        public bool Open;
        public string FileName = string.Empty;
    }

    private sealed record PendingOpen(string Selector, long DeadlineMs);

    public DirectorServerReplayClient(ICoreClientAPI capi, Func<string?> replayFolder, Action refreshReplays,
        Func<string, (bool Found, string Error)> openReplay, Action<string> notify)
    {
        this.capi = capi;
        this.replayFolder = replayFolder;
        this.refreshReplays = refreshReplays;
        this.openReplay = openReplay;
        this.notify = notify;
        channel = capi.Network.GetChannel(DirectorServerReplayNetwork.ChannelName)
            .SetMessageHandler<ServerReplayList>(OnList)
            .SetMessageHandler<ServerReplaySlicePiece>(OnPiece);
        capi.Event.RegisterGameTickListener(_ => TryPendingOpen(), 250);
    }

    public ServerReplayList? Latest { get; private set; }
    public bool Available => channel.Connected;
    public string Status { get; private set; } = string.Empty;
    public bool Busy => incoming is not null;
    public float Progress => incoming is { Pieces.Length: > 0 } item ? item.Received / (float)item.Pieces.Length : 0f;

    public bool RequestList()
    {
        if (!channel.TrySendPacket(new ServerReplayListRequest()))
        {
            Status = "This server does not run VS Director Fork with server recordings.";
            return false;
        }
        Status = "Asking the server...";
        return true;
    }

    public void SendSettings(ServerReplaySettings settings)
    {
        if (channel.TrySendPacket(settings)) Status = "Saving server recording settings...";
        else Status = "This server does not run VS Director Fork with server recordings.";
    }

    /// <param name="playerUids">Players to follow; empty = everyone (no area filter).</param>
    public bool RequestSlice(string sessionId, IReadOnlyList<string> playerUids, double from, double to, int radiusBlocks, bool open)
    {
        if (incoming is not null)
        {
            Status = "Still receiving the previous slice.";
            return false;
        }
        int id = nextRequestId++;
        incoming = new Incoming { RequestId = id, Open = open };
        if (!channel.TrySendPacket(new ServerReplaySliceRequest
            {
                RequestId = id, SessionId = sessionId, PlayerUid = playerUids.Count > 0 ? playerUids[0] : string.Empty,
                PlayerUids = playerUids.ToList(), Everyone = playerUids.Count == 0, FromSeconds = from, ToSeconds = to,
                RadiusBlocks = radiusBlocks, Open = open
            }))
        {
            incoming = null;
            Status = "This server does not run VS Director Fork with server recordings.";
            return false;
        }
        Status = "Requested slice...";
        return true;
    }

    private void OnList(ServerReplayList list)
    {
        Latest = list;
        Status = list.Error switch
        {
            "" => list.Recordings.Count == 0 ? "The server has no recordings yet." : string.Empty,
            "no-permission" => "You need admin or the 'vsdirector.server-replays' permission.",
            _ => list.Error
        };
    }

    private void OnPiece(ServerReplaySlicePiece piece)
    {
        if (incoming is null || piece.RequestId != incoming.RequestId) return;
        if (piece.Error.Length > 0)
        {
            Status = "Server: " + piece.Error switch
            {
                "busy" => "already cutting slices for other staff, try again in a moment.",
                "no-permission" => "no permission.",
                "recording-not-found" => "that recording no longer exists.",
                "bad-range" => "pick a range between 1 second and 30 minutes.",
                _ => piece.Error
            };
            notify(Status);
            incoming = null;
            return;
        }
        if (piece.Status.Length > 0 && piece.Total == 0)
        {
            Status = "The server is cutting the slice...";
            return;
        }
        if (incoming.Pieces.Length == 0)
        {
            incoming.Pieces = new byte[Math.Clamp(piece.Total, 1, 100_000)][];
            incoming.FileName = piece.FileName;
            incoming.Open = piece.Open;
        }
        if (piece.Index < 0 || piece.Index >= incoming.Pieces.Length || incoming.Pieces[piece.Index] is not null) return;
        incoming.Pieces[piece.Index] = piece.Data;
        incoming.Received++;
        Status = $"Receiving {incoming.Received}/{incoming.Pieces.Length}";
        if (incoming.Received < incoming.Pieces.Length) return;
        Complete(incoming);
        incoming = null;
    }

    private void Complete(Incoming done)
    {
        string? folder = replayFolder();
        if (folder is null)
        {
            Status = "No replay folder for this world.";
            return;
        }
        try
        {
            string directory = Path.Combine(folder, "Server recordings");
            Directory.CreateDirectory(directory);
            // Servers older than 1.5.2 on Linux send names with ':'; clean them here too.
            string name = DirectorSafeFileName.Clean(Path.GetFileName(done.FileName.Replace('\\', '/')));
            if (!name.EndsWith(DirectorReplayPages.PrimaryExtension, StringComparison.OrdinalIgnoreCase)) name += DirectorReplayPages.PrimaryExtension;
            string path = Path.Combine(directory, name);
            using (FileStream file = File.Create(path))
                foreach (byte[] part in done.Pieces) file.Write(part);
            Guid id = DirectorReplayIO.Load(path).Id;
            refreshReplays();
            Status = "Saved " + name;
            if (done.Open) pendingOpen = new PendingOpen(id.ToString(), Environment.TickCount64 + 30_000);
            else notify("Server slice saved to your replays: " + name);
        }
        catch (Exception exception)
        {
            Status = "Could not save the slice: " + exception.Message;
            capi.Logger.Warning("VS Director: server slice save failed: {0}", exception);
        }
    }

    private void TryPendingOpen()
    {
        if (pendingOpen is null) return;
        var (found, error) = openReplay(pendingOpen.Selector);
        if (found)
        {
            pendingOpen = null;
            Status = error.Length == 0 ? "Opened." : error;
            return;
        }
        if (Environment.TickCount64 > pendingOpen.DeadlineMs)
        {
            pendingOpen = null;
            Status = "Saved, but the replay list did not pick it up; open it from the replay list.";
        }
    }
}
