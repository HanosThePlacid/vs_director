using ImGuiNET;
using Vintagestory.API.Client;
using VSDirector.Gui;
using VSImGui.API;

namespace VSDirector.ServerRecording;

/// <summary>
/// Staff window: server recordings, the players in each, and a time range.
/// "Watch" asks the server for a slice around one player, several players or everyone and opens it;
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
    private Mode mode = Mode.One;
    private readonly HashSet<string> selected = new(StringComparer.Ordinal);
    private string filter = string.Empty;

    private enum Mode { One, Several, Everyone }

    private bool settingsLoaded;
    private bool settingRecording;
    private int settingDays, settingGb;
    private string settingNotice = string.Empty;

    private void DrawSettings(ServerReplayList list, float scale)
    {
        string used = $"{list.TotalBytes / (1024d * 1024 * 1024):0.00} GB used";
        string keep = list.RetentionDays == 0 ? "kept forever" : $"kept {list.RetentionDays} days";
        string cap = list.MaxTotalGb == 0 ? "no size cap" : $"cap {list.MaxTotalGb} GB";
        if (!ImGui.CollapsingHeader($"Recording settings  ({used}, {keep}, {cap})###serverreplay-settings")) { settingsLoaded = false; return; }
        if (!list.MayManage)
        {
            ImGui.TextDisabled("Only admins (controlserver) can change these.");
            return;
        }
        if (!settingsLoaded)
        {
            settingsLoaded = true;
            settingRecording = list.Recording;
            settingDays = list.RetentionDays;
            settingGb = list.MaxTotalGb;
            settingNotice = list.JoinNotice;
        }
        ImGui.Checkbox("Record the server", ref settingRecording);
        Hint("Records every player's movement, actions, building, sounds and (RP Voice Chat) voice to the server's disk.");
        ImGui.SetNextItemWidth(120 * scale);
        ImGui.InputInt("Keep for days (0 = forever)", ref settingDays);
        settingDays = Math.Clamp(settingDays, 0, 3650);
        ImGui.SetNextItemWidth(120 * scale);
        ImGui.InputInt("Size cap in GB (0 = none)", ref settingGb);
        settingGb = Math.Clamp(settingGb, 0, 100_000);
        Hint("When all recordings together pass this size, the oldest are deleted first.");
        ImGui.SetNextItemWidth(460 * scale);
        ImGui.InputText("Notice players see", ref settingNotice, 300);
        Hint("Shown in chat to everyone who joins while recording is on, and to everyone when it starts.");
        if (ImGui.Button("Apply"))
            client.SendSettings(new ServerReplaySettings
                { Recording = settingRecording, RetentionDays = settingDays, MaxTotalGb = settingGb, JoinNotice = settingNotice });
        ImGui.SameLine();
        if (ImGui.Button("Apply and delete old now"))
            client.SendSettings(new ServerReplaySettings
                { Recording = settingRecording, RetentionDays = settingDays, MaxTotalGb = settingGb, JoinNotice = settingNotice, PruneNow = true });
        Hint("Deletes recordings past the age or size limit right away instead of within the hour.");
        ImGui.Separator();
    }

    private static void Hint(string text)
    {
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(text);
    }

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
        if (list is not null && list.Error.Length == 0) DrawSettings(list, scale);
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
        string Span(ServerReplayPlayerDto p)
            => $"{TimeSpan.FromSeconds(p.FirstSeconds):h\\:mm}–{TimeSpan.FromSeconds(p.LastSeconds):h\\:mm}";

        // ----- Who -------------------------------------------------------------
        ImGui.Separator();
        ImGui.TextUnformatted("Who to include");
        if (ImGui.RadioButton("One player", mode == Mode.One)) mode = Mode.One;
        Hint("Follow one player and everyone near them.");
        ImGui.SameLine();
        if (ImGui.RadioButton("Several players", mode == Mode.Several)) mode = Mode.Several;
        Hint("Pick players; everything near any of them goes into one replay, even if they are far apart or in other dimensions.");
        ImGui.SameLine();
        if (ImGui.RadioButton($"Everyone ({players.Count})", mode == Mode.Everyone)) mode = Mode.Everyone;
        Hint("Every player and everything the server recorded around them, in one replay.");

        List<ServerReplayPlayerDto> chosen;
        switch (mode)
        {
            case Mode.One:
            {
                playerIndex = Math.Clamp(playerIndex, 0, players.Count - 1);
                ImGui.SetNextItemWidth(460 * scale);
                if (ImGui.BeginCombo("Player", $"{players[playerIndex].Name}  ({Span(players[playerIndex])})"))
                {
                    for (int i = 0; i < players.Count; i++)
                        if (ImGui.Selectable($"{players[i].Name}  ({Span(players[i])})##player{i}", i == playerIndex)) playerIndex = i;
                    ImGui.EndCombo();
                }
                chosen = [players[playerIndex]];
                break;
            }
            case Mode.Several:
            {
                selected.IntersectWith(players.Select(p => p.Uid));
                ImGui.SetNextItemWidth(240 * scale);
                ImGui.InputTextWithHint("##filter", "Search players", ref filter, 64);
                ImGui.SameLine();
                var visible = players.Where(p => filter.Length == 0 || p.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
                if (ImGui.SmallButton("Select all")) foreach (var p in visible) selected.Add(p.Uid);
                ImGui.SameLine();
                if (ImGui.SmallButton("Clear")) selected.Clear();
                ImGui.SameLine();
                ImGui.TextDisabled($"{selected.Count} selected");
                float rows = Math.Min(8, Math.Max(1, visible.Count));
                if (ImGui.BeginChild("##players", new System.Numerics.Vector2(460 * scale, rows * ImGui.GetFrameHeightWithSpacing() + 4 * scale), true))
                {
                    foreach (var p in visible)
                    {
                        bool on = selected.Contains(p.Uid);
                        if (ImGui.Checkbox($"{p.Name}##sel{p.Uid}", ref on))
                        {
                            if (on) selected.Add(p.Uid); else selected.Remove(p.Uid);
                        }
                        ImGui.SameLine();
                        ImGui.TextDisabled(Span(p));
                    }
                    if (visible.Count == 0) ImGui.TextDisabled("No player matches.");
                }
                ImGui.EndChild();
                chosen = players.Where(p => selected.Contains(p.Uid)).ToList();
                break;
            }
            default:
                chosen = players;
                break;
        }

        // ----- When ------------------------------------------------------------
        ImGui.Separator();
        ImGui.TextUnformatted("When");
        float first = mode == Mode.Everyone ? 0f
            : chosen.Count == 0 ? 0f : (float)(chosen.Min(p => p.FirstSeconds) / 60d);
        float last = mode == Mode.Everyone ? (float)(recording.DurationSeconds / 60d)
            : chosen.Count == 0 ? first : (float)Math.Max(first, chosen.Max(p => p.LastSeconds) / 60d);
        fromMinutes = Math.Clamp(fromMinutes, first, last);
        ImGui.SetNextItemWidth(460 * scale);
        ImGui.SliderFloat("Start (minutes in)", ref fromMinutes, first, Math.Max(first + 0.01f, last), "%.1f");
        ImGui.SetNextItemWidth(160 * scale);
        ImGui.SliderInt("Length (minutes)", ref lengthMinutes, 1, 30);

        if (mode != Mode.Everyone)
        {
            ImGui.SetNextItemWidth(160 * scale);
            ImGui.SliderInt("Area around each player (blocks)", ref radiusBlocks, 32, 256);
        }

        double from = fromMinutes * 60d;
        double to = Math.Min(recording.DurationSeconds, from + lengthMinutes * 60d);
        bool live = recording.Status == "recording";
        if (live)
        {
            ImGui.TextColored(new System.Numerics.Vector4(1f, 0.35f, 0.35f, 1f), "● live");
            Hint("This recording is still running; a slice reaches up to the moment you ask for it.");
            foreach (int minutes in new[] { 5, 15, 30 })
            {
                ImGui.SameLine();
                if (ImGui.SmallButton($"Last {minutes} min"))
                {
                    client.RequestList();
                    lengthMinutes = minutes;
                    fromMinutes = (float)Math.Max(first, recording.DurationSeconds / 60d - minutes);
                    from = fromMinutes * 60d;
                    to = from + minutes * 60d; // ends near "now": the server moves it to the present
                    if (chosen.Count > 0 && !client.Busy)
                        client.RequestSlice(recording.SessionId, mode == Mode.Everyone ? Array.Empty<string>() : chosen.Select(p => p.Uid).ToList(),
                            from, to, radiusBlocks, open: true);
                }
                Hint($"Open what the chosen players did in the last {minutes} minutes, up to now.");
            }
        }

        // ----- Summary ---------------------------------------------------------
        ImGui.Separator();
        string who = mode == Mode.Everyone ? $"all {players.Count} players and everything recorded around them"
            : chosen.Count == 0 ? "nobody yet: tick at least one player"
            : (chosen.Count <= 3 ? string.Join(", ", chosen.Select(p => p.Name)) : $"{chosen.Count} players")
              + $" and everyone within {radiusBlocks} blocks of them";
        ImGui.TextWrapped($"Includes {who}, {TimeSpan.FromSeconds(from):h\\:mm\\:ss}–{TimeSpan.FromSeconds(to):h\\:mm\\:ss}.");
        if (mode != Mode.One)
            ImGui.TextDisabled("Players far apart or in other dimensions are all kept; jump between them with \"Move camera to a player\".");

        ImGui.BeginDisabled(client.Busy || to <= from || chosen.Count == 0);
        IReadOnlyList<string> uids = mode == Mode.Everyone ? Array.Empty<string>() : chosen.Select(p => p.Uid).ToList();
        if (ImGui.Button("Watch")) client.RequestSlice(recording.SessionId, uids, from, to, radiusBlocks, open: true);
        Hint("Cut the slice on the server and open it now.");
        ImGui.SameLine();
        if (ImGui.Button("Download")) client.RequestSlice(recording.SessionId, uids, from, to, radiusBlocks, open: false);
        Hint("Save it to the replay list (Server recordings) to open later.");
        ImGui.EndDisabled();
        if (client.Busy)
        {
            ImGui.SameLine();
            ImGui.ProgressBar(client.Progress, new System.Numerics.Vector2(160 * scale, 0));
        }
        return true;
    }
}
