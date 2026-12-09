using ImGuiNET;
using Vintagestory.API.Client;
using VSDirector.Gui;
using VSImGui.API;

namespace VSDirector.ServerRecording;

/// <summary>
/// Staff window: server recordings, the players in each, and a time range.
/// "Watch" asks the server for a slice around the chosen player and opens it;
/// "Download" keeps it in the replay list for later.
/// </summary>
internal sealed class DirectorServerReplaysDialog : DirectorImGuiDialog
{
    private readonly DirectorServerReplayClient client;
    private int recordingIndex;
    private int playerIndex;
    private float fromMinutes;
    private int lengthMinutes = 10;
    private int radiusBlocks = 96;

    public DirectorServerReplaysDialog(ICoreClientAPI api, DirectorServerReplayClient client)
        : base(api, ImGuiWindowFlags.AlwaysAutoResize, "Server recordings", "server-replays", false)
    {
        this.client = client;
    }

    /// <summary>Frees the mouse like holding Alt, so the view does not turn while picking.</summary>
    protected override CallbackGUIStatus Draw(float deltaSeconds)
    {
        CallbackGUIStatus status = base.Draw(deltaSeconds);
        return Opened ? CallbackGUIStatus.GrabMouse : status;
    }

    protected override bool OnOpen()
    {
        client.RequestList();
        return true;
    }

    protected override bool OnDraw()
    {
        float scale = DirectorImGuiTheme.Scale;
        var list = client.Latest;
        if (ImGui.Button("Refresh")) client.RequestList();
        if (list is { Recording: true })
        {
            ImGui.SameLine();
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.35f, 0.35f, 1f), "● recording now");
        }
        if (client.Status.Length > 0) ImGui.TextWrapped(client.Status);
        if (list is null || list.Recordings.Count == 0) return true;

        recordingIndex = Math.Clamp(recordingIndex, 0, list.Recordings.Count - 1);
        string Label(ServerReplayRecordingDto r)
            => $"{DateTimeOffset.FromUnixTimeSeconds(r.StartedUnixSeconds).ToLocalTime():yyyy-MM-dd HH:mm}  "
               + $"{TimeSpan.FromSeconds(r.DurationSeconds):h\\:mm\\:ss}  {r.Players.Count} players  {r.Bytes / (1024 * 1024)} MB"
               + (r.Status == "recording" ? "  (live)" : "");
        ImGui.SetNextItemWidth(460 * scale);
        if (ImGui.BeginCombo("Recording", Label(list.Recordings[recordingIndex])))
        {
            for (int i = 0; i < list.Recordings.Count; i++)
                if (ImGui.Selectable(Label(list.Recordings[i]) + "##rec" + i, i == recordingIndex))
                {
                    recordingIndex = i;
                    playerIndex = 0;
                }
            ImGui.EndCombo();
        }
        var recording = list.Recordings[recordingIndex];
        if (recording.Players.Count == 0)
        {
            ImGui.TextDisabled("No players in this recording yet.");
            return true;
        }

        var players = recording.Players.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        playerIndex = Math.Clamp(playerIndex, 0, players.Count - 1);
        string PlayerLabel(ServerReplayPlayerDto p)
            => $"{p.Name}  ({TimeSpan.FromSeconds(p.FirstSeconds):h\\:mm}–{TimeSpan.FromSeconds(p.LastSeconds):h\\:mm})";
        ImGui.SetNextItemWidth(460 * scale);
        if (ImGui.BeginCombo("Player", PlayerLabel(players[playerIndex])))
        {
            for (int i = 0; i < players.Count; i++)
                if (ImGui.Selectable(PlayerLabel(players[i]) + "##player" + i, i == playerIndex)) playerIndex = i;
            ImGui.EndCombo();
        }
        var player = players[playerIndex];

        float first = (float)(player.FirstSeconds / 60d), last = (float)Math.Max(player.FirstSeconds / 60d, player.LastSeconds / 60d);
        fromMinutes = Math.Clamp(fromMinutes, first, last);
        ImGui.SetNextItemWidth(460 * scale);
        ImGui.SliderFloat("Start (minutes in)", ref fromMinutes, first, Math.Max(first + 0.01f, last), "%.1f");
        ImGui.SetNextItemWidth(160 * scale);
        ImGui.SliderInt("Length (minutes)", ref lengthMinutes, 1, 30);
        ImGui.SetNextItemWidth(160 * scale);
        ImGui.SliderInt("Area radius (blocks)", ref radiusBlocks, 32, 256);
        ImGui.TextDisabled("Everyone within the area around the player is included; switch the camera between them in the replay.");

        double from = fromMinutes * 60d;
        double to = Math.Min(recording.DurationSeconds, from + lengthMinutes * 60d);
        ImGui.BeginDisabled(client.Busy || to <= from);
        if (ImGui.Button("Watch")) client.RequestSlice(recording.SessionId, player.Uid, from, to, radiusBlocks, open: true);
        ImGui.SameLine();
        if (ImGui.Button("Download")) client.RequestSlice(recording.SessionId, player.Uid, from, to, radiusBlocks, open: false);
        ImGui.EndDisabled();
        if (client.Busy)
        {
            ImGui.SameLine();
            ImGui.ProgressBar(client.Progress, new System.Numerics.Vector2(160 * scale, 0));
        }
        return true;
    }
}
