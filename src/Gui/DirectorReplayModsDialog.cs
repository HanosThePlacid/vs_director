using System.Collections.Concurrent;
using ImGuiNET;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using VSImGui.API;
using VSDirector.Data;
using VSDirector.Runtime;

namespace VSDirector.Gui;

/// <summary>
/// Lists the mods a replay was recorded with that are not loaded now. Mods that
/// are installed but disabled can be enabled, missing ones downloaded from ModDB,
/// and "Enable and reload" switches the mod set and reopens the world with the
/// replay. The player's own mod set is backed up and can be restored.
/// </summary>
internal sealed class DirectorReplayModsDialog : DirectorImGuiDialog
{
    private enum RowState
    {
        Checking, Installed, Available, NotOnModDb, LookupFailed, Downloading, Downloaded, DownloadFailed
    }

    private sealed class Row
    {
        internal required string Id { get; init; }
        internal required string RecordedVersion { get; init; }
        internal volatile RowState State = RowState.Checking;
        internal DirectorModDbRelease? Release;
        internal bool ExactVersion;
        internal string InstalledVersion = string.Empty;
        internal string Error = string.Empty;
    }

    private readonly ICoreClientAPI capi;
    private readonly string replayName;
    private readonly string replaySelector;
    private readonly Action open;
    private readonly Row[] rows;
    private readonly CancellationTokenSource cancellation = new();
    private readonly ConcurrentQueue<string> log = new();
    private string statusLine = string.Empty;
    private bool visible;

    internal DirectorReplayModsDialog(ICoreClientAPI api, string replayName, string replaySelector,
        IEnumerable<DirectorReplayModEntry> missing, Action open)
        : base(api, ImGuiWindowFlags.AlwaysAutoResize, Lang.Get("vsdirector:replay-mods-missing-title"), "vsdirector-replay-mods", false)
    {
        capi = api;
        this.replayName = replayName;
        this.replaySelector = replaySelector;
        this.open = open;
        rows = missing.Select(mod => new Row { Id = mod.Id, RecordedVersion = mod.RecordedVersion }).ToArray();
        string gameVersion = GameVersion.ShortGameVersion;
        _ = Task.Run(() => Start(gameVersion));
    }

    internal bool IsVisible => visible;

    private async Task Start(string gameVersion)
    {
        IReadOnlyList<DirectorInstalledMod> installed = DirectorReplayModSwitcher.ScanInstalled();
        List<Task> lookups = new();
        foreach (Row row in rows)
        {
            if (DirectorReplayModSwitcher.FindInstalled(installed, row.Id, row.RecordedVersion) is { } mod)
            {
                row.InstalledVersion = mod.Version;
                row.State = RowState.Installed;
                continue;
            }
            lookups.Add(LookUp(row, gameVersion));
        }
        await Task.WhenAll(lookups).ConfigureAwait(false);
    }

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
            row.InstalledVersion = release.Version;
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

    private async Task DownloadAllThenReload()
    {
        await Task.WhenAll(rows.Where(row => row.State == RowState.Available).Select(Download).ToArray()).ConfigureAwait(false);
        capi.Event.EnqueueMainThreadTask(EnableAndReload, "vsdirector-replay-mods-reload");
    }

    private void EnableAndReload()
    {
        try
        {
            // Rescan: downloads added files.
            IReadOnlyList<DirectorInstalledMod> now = DirectorReplayModSwitcher.ScanInstalled(capi.Logger);
            var wanted = rows
                .Where(row => row.State is RowState.Installed or RowState.Downloaded)
                .Select(row => (row.Id, row.InstalledVersion.Length > 0 ? row.InstalledVersion : row.RecordedVersion))
                .ToArray();
            int changed = DirectorReplayModSwitcher.EnableForReplay(wanted, now);
            capi.Logger.Notification("VS Director: enabled {0} mod(s) for replay '{1}' ({2} setting change(s)).",
                wanted.Length, replayName, changed);
            if (DirectorReplayModSwitcher.ReloadWorld(capi, replaySelector, out string error))
            {
                Close();
                return;
            }
            statusLine = Lang.Get(error == "multiplayer"
                ? "vsdirector:replay-mods-reload-multiplayer"
                : "vsdirector:replay-mods-reload-failed");
        }
        catch (Exception exception)
        {
            capi.Logger.Error("VS Director: switching mods for replay '{0}' failed: {1}", replayName, exception);
            statusLine = Lang.Get("vsdirector:replay-mods-reload-failed");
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
        float wrap = 600 * scale;
        Wrapped(Lang.Get("vsdirector:replay-mods-download-intro", replayName, rows.Length), wrap);
        ImGui.Spacing();

        if (ImGui.BeginTable("##replay-mods", 3, ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.SizingFixedFit,
                new System.Numerics.Vector2(wrap, Math.Min(rows.Length + 1, 16) * ImGui.GetFrameHeightWithSpacing())))
        {
            ImGui.TableSetupColumn(Lang.Get("vsdirector:replay-mods-col-mod"), ImGuiTableColumnFlags.WidthFixed, 250 * scale);
            ImGui.TableSetupColumn(Lang.Get("vsdirector:replay-mods-col-status"), ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn(string.Empty, ImGuiTableColumnFlags.WidthFixed, 100 * scale);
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
                    using var tone = DirectorImGuiTheme.Button();
                    if (ImGui.Button(Lang.Get("vsdirector:replay-mods-download"), new System.Numerics.Vector2(90 * scale, 0)))
                    {
                        _ = Download(row);
                    }
                    ImGui.PopID();
                }
            }
            ImGui.EndTable();
        }

        bool busy = rows.Any(row => row.State is RowState.Checking or RowState.Downloading);
        int available = rows.Count(row => row.State == RowState.Available);
        int ready = rows.Count(row => row.State is RowState.Installed or RowState.Downloaded);
        int serverOnly = rows.Count(row => row.State == RowState.NotOnModDb);
        bool singleplayer = capi.IsSinglePlayer;
        ImGui.Spacing();
        if (serverOnly > 0) Wrapped(Lang.Get("vsdirector:replay-mods-server-only", serverOnly), wrap);
        if (!singleplayer) Wrapped(Lang.Get("vsdirector:replay-mods-reload-multiplayer"), wrap);
        if (statusLine.Length > 0) Wrapped(statusLine, wrap);
        if (busy) ImGui.TextDisabled(Lang.Get("vsdirector:replay-mods-working"));
        ImGui.Spacing();

        float width = 140 * scale;
        using (var cancelTone = DirectorImGuiTheme.Button())
        {
            if (ImGui.Button(Lang.Get("vsdirector:cancel"), new System.Numerics.Vector2(width, 0))) Close();
        }
        ImGui.SameLine();
        ImGui.BeginDisabled(available == 0 || busy);
        using (var allTone = DirectorImGuiTheme.Button())
        {
            if (ImGui.Button(Lang.Get("vsdirector:replay-mods-download-all", available), new System.Numerics.Vector2(width, 0)))
            {
                foreach (Row row in rows.Where(row => row.State == RowState.Available)) _ = Download(row);
            }
        }
        ImGui.EndDisabled();
        ImGui.SameLine();
        using (var openTone = DirectorImGuiTheme.Button())
        {
            if (ImGui.Button(Lang.Get("vsdirector:replay-mods-missing-open"), new System.Numerics.Vector2(width, 0)))
            {
                Close();
                open();
            }
        }

        ImGui.BeginDisabled(busy || !singleplayer || available + ready == 0);
        using (var reloadTone = DirectorImGuiTheme.Button("primary"))
        {
            if (ImGui.Button(Lang.Get("vsdirector:replay-mods-enable-reload", available + ready),
                    new System.Numerics.Vector2(width * 3 + ImGui.GetStyle().ItemSpacing.X * 2, 0)))
            {
                statusLine = Lang.Get("vsdirector:replay-mods-working");
                _ = DownloadAllThenReload();
            }
        }
        ImGui.EndDisabled();
        if (DirectorReplayModSwitcher.HasBackup)
        {
            ImGui.SameLine();
            using var restoreTone = DirectorImGuiTheme.Button();
            if (ImGui.Button(Lang.Get("vsdirector:replay-mods-restore"), new System.Numerics.Vector2(width, 0)))
            {
                statusLine = Lang.Get(DirectorReplayModSwitcher.Restore()
                    ? "vsdirector:replay-mods-restored"
                    : "vsdirector:replay-mods-reload-failed");
            }
        }
        return true;
    }

    private static void Wrapped(string text, float width)
    {
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width);
        ImGui.TextWrapped(text);
        ImGui.PopTextWrapPos();
    }

    private static string StatusText(Row row) => row.State switch
    {
        RowState.Checking => Lang.Get("vsdirector:replay-mods-status-checking"),
        RowState.Installed => Lang.Get("vsdirector:replay-mods-status-installed"),
        RowState.Available when row.ExactVersion => Lang.Get("vsdirector:replay-mods-status-exact", row.Release!.Version),
        RowState.Available => Lang.Get("vsdirector:replay-mods-status-other", row.Release!.Version),
        RowState.NotOnModDb => Lang.Get("vsdirector:replay-mods-status-server-only"),
        RowState.LookupFailed => Lang.Get("vsdirector:replay-mods-status-lookup-failed"),
        RowState.Downloading => Lang.Get("vsdirector:replay-mods-status-downloading"),
        RowState.Downloaded => Lang.Get("vsdirector:replay-mods-status-downloaded", row.InstalledVersion),
        RowState.DownloadFailed => Lang.Get("vsdirector:replay-mods-status-download-failed"),
        _ => string.Empty
    };
}
