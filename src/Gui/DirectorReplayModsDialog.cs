using System.Collections.Concurrent;
using ImGuiNET;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using VSImGui.API;
using VSDirector.Data;

namespace VSDirector.Gui;

/// <summary>
/// Lists the mods a replay was recorded with that are not loaded now, looks each
/// one up on ModDB and offers to download it into the Mods folder.
/// </summary>
internal sealed class DirectorReplayModsDialog : DirectorImGuiDialog
{
    private enum RowState { Checking, Available, NotOnModDb, LookupFailed, Downloading, Downloaded, DownloadFailed }

    private sealed class Row
    {
        internal required string Id { get; init; }
        internal required string RecordedVersion { get; init; }
        internal volatile RowState State = RowState.Checking;
        internal DirectorModDbRelease? Release;
        internal bool ExactVersion;
        internal string Error = string.Empty;
    }

    private readonly ICoreClientAPI capi;
    private readonly string replayName;
    private readonly Action open;
    private readonly Row[] rows;
    private readonly CancellationTokenSource cancellation = new();
    private readonly ConcurrentQueue<string> log = new();
    private bool visible;

    internal DirectorReplayModsDialog(ICoreClientAPI api, string replayName,
        IEnumerable<DirectorReplayModEntry> missing, Action open)
        : base(api, ImGuiWindowFlags.AlwaysAutoResize, Lang.Get("vsdirector:replay-mods-missing-title"), "vsdirector-replay-mods", false)
    {
        capi = api;
        this.replayName = replayName;
        this.open = open;
        rows = missing.Select(mod => new Row { Id = mod.Id, RecordedVersion = mod.RecordedVersion }).ToArray();
        string gameVersion = GameVersion.ShortGameVersion;
        foreach (Row row in rows) _ = LookUp(row, gameVersion);
    }

    internal bool IsVisible => visible;

    private async Task LookUp(Row row, string gameVersion)
    {
        try
        {
            (row.Release, row.ExactVersion) = await DirectorModDbClient
                .FindAsync(row.Id, row.RecordedVersion, gameVersion, cancellation.Token).ConfigureAwait(false);
            row.State = row.Release is null ? RowState.NotOnModDb : RowState.Available;
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            row.Error = exception.Message;
            row.State = RowState.LookupFailed;
        }
    }

    private async Task Download(Row row)
    {
        if (row.Release is not { } release || row.State != RowState.Available) return;
        row.State = RowState.Downloading;
        try
        {
            string path = await DirectorModDbClient.DownloadAsync(release, GamePaths.DataPathMods, cancellation.Token)
                .ConfigureAwait(false);
            row.State = RowState.Downloaded;
            log.Enqueue($"VS Director: downloaded {release.ModId} {release.Version} to {path}");
        }
        catch (OperationCanceledException) { row.State = RowState.Available; }
        catch (Exception exception)
        {
            row.Error = exception.Message;
            row.State = RowState.DownloadFailed;
            log.Enqueue($"VS Director: download of {release.ModId} {release.Version} failed: {exception.Message}");
        }
    }

    protected override bool OnOpen()
    {
        visible = true;
        return true;
    }

    protected override bool OnClose()
    {
        visible = false;
        return true;
    }

    public new void Dispose()
    {
        cancellation.Cancel();
        base.Dispose();
    }

    protected override CallbackGUIStatus Draw(float deltaSeconds)
    {
        while (log.TryDequeue(out string? line)) capi.Logger.Notification(line);
        if (!Opened) return DrawStatus();
        using var font = DirectorImGuiRuntime.UseFont();
        bool opened = Opened;
        bool drawContents = ImGui.Begin($"{WindowTitle}###vsdirector-replay-mods", ref opened, Flags);
        try
        {
            if (drawContents) OnDraw();
        }
        finally
        {
            ImGui.End();
        }
        if (!opened) Close();
        return DrawStatus();
    }

    protected override bool OnDraw()
    {
        float scale = DirectorImGuiTheme.Scale;
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 560 * scale);
        ImGui.TextWrapped(Lang.Get("vsdirector:replay-mods-download-intro", replayName, rows.Length));
        ImGui.PopTextWrapPos();
        ImGui.Spacing();

        if (ImGui.BeginTable("##replay-mods", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit,
                new System.Numerics.Vector2(560 * scale, Math.Min(rows.Length + 1, 16) * ImGui.GetFrameHeightWithSpacing())))
        {
            ImGui.TableSetupColumn(Lang.Get("vsdirector:replay-mods-col-mod"), ImGuiTableColumnFlags.WidthFixed, 200 * scale);
            ImGui.TableSetupColumn(Lang.Get("vsdirector:replay-mods-col-status"), ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn(string.Empty, ImGuiTableColumnFlags.WidthFixed, 110 * scale);
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableHeadersRow();
            foreach (Row row in rows)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(row.RecordedVersion.Length > 0 ? $"{row.Id} {row.RecordedVersion}" : row.Id);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(StatusText(row));
                if (row.Error.Length > 0 && ImGui.IsItemHovered()) ImGui.SetTooltip(row.Error);
                ImGui.TableNextColumn();
                if (row.State == RowState.Available)
                {
                    ImGui.PushID(row.Id);
                    using var tone = DirectorImGuiTheme.Button("primary");
                    if (ImGui.Button(Lang.Get("vsdirector:replay-mods-download"), new System.Numerics.Vector2(100 * scale, 0)))
                    {
                        _ = Download(row);
                    }
                    ImGui.PopID();
                }
            }
            ImGui.EndTable();
        }

        int available = rows.Count(row => row.State == RowState.Available);
        int downloaded = rows.Count(row => row.State == RowState.Downloaded);
        bool checking = rows.Any(row => row.State is RowState.Checking or RowState.Downloading);
        int serverOnly = rows.Count(row => row.State == RowState.NotOnModDb);
        ImGui.Spacing();
        if (serverOnly > 0)
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 560 * scale);
            ImGui.TextWrapped(Lang.Get("vsdirector:replay-mods-server-only", serverOnly));
            ImGui.PopTextWrapPos();
        }
        if (downloaded > 0)
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 560 * scale);
            ImGui.TextWrapped(Lang.Get("vsdirector:replay-mods-restart", downloaded));
            ImGui.PopTextWrapPos();
        }
        if (checking) ImGui.TextDisabled(Lang.Get("vsdirector:replay-mods-working"));
        ImGui.Spacing();

        float width = 150 * scale;
        using (var cancelTone = DirectorImGuiTheme.Button())
        {
            if (ImGui.Button(Lang.Get("vsdirector:cancel"), new System.Numerics.Vector2(width, 0))) Close();
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(available == 0);
        using (var allTone = DirectorImGuiTheme.Button())
        {
            if (ImGui.Button(Lang.Get("vsdirector:replay-mods-download-all", available), new System.Numerics.Vector2(width + 40 * scale, 0)))
            {
                foreach (Row row in rows.Where(row => row.State == RowState.Available)) _ = Download(row);
            }
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        using (var openTone = DirectorImGuiTheme.Button("primary"))
        {
            if (ImGui.Button(Lang.Get("vsdirector:replay-mods-missing-open"), new System.Numerics.Vector2(width, 0)))
            {
                Close();
                open();
            }
        }
        return true;
    }

    private static string StatusText(Row row) => row.State switch
    {
        RowState.Checking => Lang.Get("vsdirector:replay-mods-status-checking"),
        RowState.Available when row.ExactVersion => Lang.Get("vsdirector:replay-mods-status-exact", row.Release!.Version),
        RowState.Available => Lang.Get("vsdirector:replay-mods-status-other", row.Release!.Version),
        RowState.NotOnModDb => Lang.Get("vsdirector:replay-mods-status-server-only"),
        RowState.LookupFailed => Lang.Get("vsdirector:replay-mods-status-lookup-failed"),
        RowState.Downloading => Lang.Get("vsdirector:replay-mods-status-downloading"),
        RowState.Downloaded => Lang.Get("vsdirector:replay-mods-status-downloaded", row.Release!.Version),
        RowState.DownloadFailed => Lang.Get("vsdirector:replay-mods-status-download-failed"),
        _ => string.Empty
    };
}
