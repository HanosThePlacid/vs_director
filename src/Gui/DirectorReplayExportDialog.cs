using System.Globalization;
using System.Numerics;
using ImGuiNET;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using VSDirector.Data;
using VSDirector.Rendering;
using VSImGui.API;

namespace VSDirector.Gui;

internal sealed class DirectorReplayExportDialog : DirectorImGuiDialog
{
    private static readonly string[] EncoderNames = ["Auto", "NVIDIA NVENC", "Intel QSV", "AMD AMF", "libx264"];
    private static readonly string[] PresetCodes = ["ultrafast", "superfast", "veryfast", "faster", "fast", "medium", "slow", "slower", "veryslow"];
    private readonly VSDirectorModSystem owner;
    private readonly DirectorWorkspaceHud workspace;
    private DirectorOffscreenEncoder encoder = DirectorOffscreenEncoder.Auto;
    private string preset = "medium";
    private string startText = "0", endText = "0", scaleText = "1", fpsText = "30";
    private string widthText = "1920", heightText = "1080", qualityText = "18", bitrateText = "0";
    private bool includeAudio = true;
    private bool uncapFrameRate = true;
    private bool includePlayerNames = true;
    private string audioBitrateText = "192", settleText = "1", outputText = "", ffmpegText = "ffmpeg", fileNameText = "";
    private string validationText = "";
    private Task<string>? codecProbe;
    private CancellationTokenSource? probeCancellation;
    private int profile;
    private bool selectedProfile;
    private readonly DirectorReplayExportMemory memory;
    private DirectorReplayExportSettings? defaults;
    private DirectorReplayExportSettings? seenSettings;
    private (string Start, string End) seenRange;

    public DirectorReplayExportDialog(ICoreClientAPI capi, VSDirectorModSystem owner, DirectorWorkspaceHud workspace)
        : base(capi, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse, L("export"), "vsdirector-replay-export", false)
    {
        this.owner = owner;
        this.workspace = workspace;
        try { memory = capi.LoadModConfig<DirectorReplayExportMemory>(DirectorReplayExportMemory.FileName) ?? new(); }
        catch (Exception exception)
        {
            capi.Logger.Warning("VS Director: the last export settings could not be read: {0}", exception.Message);
            memory = new();
        }
    }

    internal bool OpenForCurrentScene()
    {
        if (!owner.IsReplayPlaying) return false;
        DirectorConfig config = owner.Config;
        DirectorReplayViewportTimeline timeline = owner.ReplayViewportTimeline;
        startText = N(timeline.ExportStartSeconds ?? 0);
        endText = N(timeline.ExportEndSeconds ?? owner.ReplayDurationSeconds);
        defaults = new DirectorReplayExportSettings
        {
            FramesPerSecond = config.RecordingFrameRate, Width = config.OffscreenWidth, Height = config.OffscreenHeight,
            VideoQuality = config.FfmpegVideoCrf, VideoBitrateKbps = config.OffscreenVideoBitrateKbps,
            AudioBitrateKbps = config.FfmpegAudioBitrateKbps, SettleFrames = config.ReplayExportWarmupFrames,
            UncapFrameRate = config.ReplayExportUncapFrameRate, OutputDirectory = config.RecordingOutputDirectory,
            FfmpegPath = config.FfmpegPath, Encoder = config.OffscreenEncoder, SoftwarePreset = config.FfmpegVideoPreset
        };
        DirectorReplayExportSettings use = memory.Resolve(defaults);
        scaleText = N(use.TimeScale); fpsText = N(use.FramesPerSecond);
        widthText = N(use.Width); heightText = N(use.Height);
        qualityText = N(use.VideoQuality); bitrateText = N(use.VideoBitrateKbps);
        includeAudio = use.IncludeAudio; audioBitrateText = N(use.AudioBitrateKbps);
        settleText = N(use.SettleFrames); uncapFrameRate = use.UncapFrameRate;
        includePlayerNames = use.IncludePlayerNames;
        outputText = use.OutputDirectory; ffmpegText = use.FfmpegPath;
        encoder = use.Encoder; preset = use.SoftwarePreset;
        seenSettings = CurrentSettings(); seenRange = (startText, endText);
        validationText = "";
        Open();
        return Opened;
    }

    internal bool TryClose() { Close(); return true; }
    private static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string L(string key) => Lang.Get("vsdirector:" + key);
    protected override void PrepareWindow()
        => DirectorImGuiLayout.WindowSize(new Vector2(560, 740), new Vector2(560, 340));

    protected override bool OnDraw()
    {
        if (owner.ReplayViewportTimeline.ActiveScene is { } scene) ImGui.TextWrapped(scene.Name);
        float footerHeight = ImGui.GetFrameHeightWithSpacing();
        ImGui.BeginChild("export-options", new Vector2(0, -footerHeight), true);
        Input(L("replay-export-start"), "##start", ref startText);
        Input(L("replay-export-end"), "##end", ref endText);
        Input(L("replay-export-scale-label"), "##scale", ref scaleText);
        Input(L("record-fps"), "##fps", ref fpsText);
        Input(L("replay-export-width"), "##width", ref widthText);
        Input(L("replay-export-height"), "##height", ref heightText);
        Combo(L("offscreen-encoder"), EncoderNames[(int)encoder], EncoderNames, value => encoder = (DirectorOffscreenEncoder)Array.IndexOf(EncoderNames, value));
        Input(L("offscreen-quality"), "##quality", ref qualityText);
        Input(L("offscreen-bitrate"), "##bitrate", ref bitrateText);
        Combo(L("settings-preset"), preset, PresetCodes, value => preset = value);
        Input(L("replay-export-output"), "##output", ref outputText);
        Input(L("replay-export-file-name"), "##filename", ref fileNameText);
        ImGui.TextDisabled(L("replay-export-file-name-hint"));
        Input(L("replay-export-ffmpeg-path"), "##ffmpeg", ref ffmpegText);
        ImGui.Checkbox(L("replay-export-audio"), ref includeAudio);
        DirectorOptionHelp.Marker(L("replay-export-audio"));
        ImGui.Checkbox(L("replay-export-player-names"), ref includePlayerNames);
        DirectorOptionHelp.Marker(L("replay-export-player-names"));
        ImGui.Checkbox(L("replay-export-uncap-fps"), ref uncapFrameRate);
        DirectorOptionHelp.Marker(L("replay-export-uncap-fps"));
        Input(L("replay-export-audio-bitrate"), "##audio-bitrate", ref audioBitrateText);
        Input(L("replay-export-settle"), "##settle", ref settleText);
        ImGui.Spacing();
        ImGui.TextWrapped(validationText.Length > 0 ? validationText : owner.ReplayExportStatusShortText());
        ImGui.EndChild();
        if (ImGui.Button(L("cancel"))) return false;
        ImGui.SameLine();
        ImGui.BeginDisabled(!owner.IsReplayExporting);
        if (ImGui.Button(L("replay-export-stop"))) StopExport();
        ImGui.EndDisabled();
        ImGui.SameLine();
        ImGui.BeginDisabled(!owner.IsReplayPlaying || owner.IsReplayExporting);
        string popup = L("export-recommend-title") + "###export-profile";
        if (ImGui.Button(L("export")))
        {
            CancelProbe();
            probeCancellation = new();
            var token = probeCancellation.Token;
            string executable = ffmpegText.Trim();
            codecProbe = Task.Run(() => DirectorOffscreenFfmpegSink.DetectCodec(executable, token), token);
            selectedProfile = false;
            ImGui.OpenPopup(popup);
        }
        ImGui.EndDisabled();
        DrawProfiles(popup);
        // Wait until a field is let go, so half-typed numbers are not saved.
        if (!ImGui.IsAnyItemActive()) RememberChanges();
        return true;
    }

    private DirectorReplayExportSettings? CurrentSettings()
        => TryBuildOptions(out DirectorReplayExportOptions options)
            && double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out double scale)
            ? new DirectorReplayExportSettings
            {
                TimeScale = scale, FramesPerSecond = options.FramesPerSecond, Width = options.Width, Height = options.Height,
                Encoder = options.Encoder, VideoQuality = options.VideoQuality, VideoBitrateKbps = options.VideoBitrateKbps,
                SoftwarePreset = options.SoftwarePreset, IncludeAudio = options.IncludeAudio, AudioBitrateKbps = options.AudioBitrateKbps,
                SettleFrames = options.SettleFrames, UncapFrameRate = options.UncapFrameRate,
                IncludePlayerNames = options.IncludePlayerNames,
                OutputDirectory = options.OutputDirectory, FfmpegPath = options.FfmpegPath
            }
            : null;

    private void RememberChanges()
    {
        if (defaults is null) return; // never opened
        if (CurrentSettings() is { } used && used != seenSettings)
        {
            seenSettings = used;
            if (memory.Remember(used, defaults))
            {
                try { ClientApi.StoreModConfig(memory, DirectorReplayExportMemory.FileName); }
                catch (Exception exception)
                {
                    ClientApi.Logger.Warning("VS Director: the export settings could not be saved: {0}", exception.Message);
                }
            }
        }

        // The range is part of the replay, so it is saved with that replay's timeline.
        if (seenRange == (startText, endText) || !owner.IsReplayPlaying || owner.IsReplayExporting) return;
        seenRange = (startText, endText);
        if (double.TryParse(startText, NumberStyles.Float, CultureInfo.InvariantCulture, out double start)
            && double.TryParse(endText, NumberStyles.Float, CultureInfo.InvariantCulture, out double end))
        {
            // The field shows three decimals, which can round just past the end.
            double duration = owner.ReplayDurationSeconds;
            workspace.TrySetReplayExportRange(start, end - duration is > 0d and < 0.001d ? duration : end);
        }
    }

    private void CancelProbe()
    {
        var cancellation = probeCancellation;
        probeCancellation = null;
        if (cancellation is null) return;
        cancellation.Cancel();
        _ = codecProbe!.ContinueWith(task => { _ = task.Exception; cancellation.Dispose(); }, TaskScheduler.Default);
        codecProbe = null;
    }

    protected override bool OnClose()
    {
        CancelProbe();
        RememberChanges();
        return base.OnClose();
    }

    private void DrawProfiles(string popup)
    {
        bool open = true;
        if (!ImGui.BeginPopupModal(popup, ref open, ImGuiWindowFlags.AlwaysAutoResize))
        {
            if (!open) CancelProbe();
            return;
        }
        bool start = false;
        ExportPreset? chosen = null;
        try
        {
            string? codec = codecProbe?.IsCompletedSuccessfully == true ? codecProbe.Result : null;
            bool hardware = codec is "h264_nvenc" or "h264_amf" or "h264_qsv";
            int recommended = hardware || Environment.ProcessorCount >= 8 ? 1 : 0;
            if (!selectedProfile) profile = recommended;
            string detected = codec ?? L(codecProbe?.IsCompleted == true ? "export-probe-unavailable" : "export-probe-running");
            ImGui.TextUnformatted(Lang.Get("vsdirector:export-device", Environment.ProcessorCount, detected));
            ImGui.Separator();
            ImGui.TextUnformatted(Lang.Get("vsdirector:export-own-settings", widthText, heightText, fpsText,
                EncoderNames[(int)encoder], qualityText, preset));
            if (ImGui.Button(L("export-use-current"))) start = true;
            ImGui.Separator();
            string[] keys = ["export-profile-low", "export-profile-medium", "export-profile-high", "export-profile-fast"];
            for (int i = 0; i < keys.Length; i++)
            {
                string label = codec != null && i == recommended ? Lang.Get("vsdirector:export-recommended", L(keys[i])) : L(keys[i]);
                if (ImGui.RadioButton(label + "###export-profile-" + i, profile == i)) { profile = i; selectedProfile = true; }
            }
            if (ImGui.Button(L("export-use-profile")))
            {
                int maxHeight = profile switch { 0 => 720, 2 => 2160, 3 => 540, _ => 1080 };
                var game = ClientApi.World as Vintagestory.Client.NoObf.ClientMain;
                int h = Math.Max(16, game?.Height ?? 1080), w = Math.Max(16, game?.Width ?? 1920);
                double ratio = Math.Min(1d, maxHeight / (double)h);
                // Used for this export only: the fields keep the user's own settings.
                chosen = new ExportPreset(
                    Math.Clamp((int)(ratio * w) & ~1, 16, 8192),
                    Math.Clamp((int)(ratio * h) & ~1, 16, 8192),
                    profile == 2 ? 60 : profile == 3 ? 24 : 30,
                    profile switch { 0 => 24, 2 => 17, 3 => 28, _ => 20 },
                    profile == 3 ? "ultrafast" : profile == 2 ? "medium" : "veryfast");
                start = true;
            }
            ImGui.SameLine();
            if (start || ImGui.Button(L("cancel"))) { CancelProbe(); ImGui.CloseCurrentPopup(); }
        }
        finally { ImGui.EndPopup(); }
        if (start) StartExport(chosen);
    }

    private sealed record ExportPreset(int Width, int Height, int FramesPerSecond, int Quality, string SoftwarePreset);

    private static void Input(string label, string id, ref string value, ImGuiInputTextFlags flags = ImGuiInputTextFlags.None)
    {
        if (!BeginField(label, id)) return;
        try
        {
            if (id is "##output" or "##ffmpeg" or "##filename") ImGui.InputText(id, ref value, 2048, flags);
            else
            {
                bool fractional = id is "##start" or "##end" or "##scale";
                double number = double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
                if (DirectorImGuiNumeric.Double(id, ref number, fractional ? .05f : 1, format: fractional ? "%.3f" : "%.0f"))
                    value = N(fractional ? number : Math.Round(number));
            }
        }
        finally { ImGui.EndTable(); }
    }

    private static void Combo(string label, string current, IReadOnlyList<string> values, Action<string> selected)
    {
        if (!BeginField(label, label)) return;
        try
        {
            if (!ImGui.BeginCombo("##" + label, current)) return;
            foreach (string value in values)
            {
                bool isSelected = value == current;
                if (ImGui.Selectable(value, isSelected)) selected(value);
                if (isSelected) ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        finally { ImGui.EndTable(); }
    }

    private static bool BeginField(string label, string id)
    {
        if (!ImGui.BeginTable("field-" + id, 2, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.NoSavedSettings)) return false;
        ImGui.TableSetupColumn("label", ImGuiTableColumnFlags.WidthFixed,
            Math.Min(280 * DirectorImGuiTheme.Scale, ImGui.GetContentRegionAvail().X * .42f));
        ImGui.TableSetupColumn("value", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableNextRow();
        ImGui.TableSetColumnIndex(0);
        ImGui.AlignTextToFramePadding();
        ImGui.TextWrapped(label);
        DirectorOptionHelp.Marker(label);
        ImGui.TableSetColumnIndex(1);
        ImGui.SetNextItemWidth(-1);
        return true;
    }

    private void StartExport(ExportPreset? chosen)
    {
        double scale = 1d;
        if (!TryBuildOptions(out DirectorReplayExportOptions options)
            || !double.TryParse(startText, NumberStyles.Float, CultureInfo.InvariantCulture, out double start)
            || !double.TryParse(endText, NumberStyles.Float, CultureInfo.InvariantCulture, out double end)
            || !double.IsFinite(start) || !double.IsFinite(end)
            || !double.TryParse(scaleText, NumberStyles.Float, CultureInfo.InvariantCulture, out scale)
            || !double.IsFinite(scale) || scale is < 0.05d or > 20d
            || !workspace.TrySetReplayExportRange(start, end))
        { validationText = L("replay-export-config-invalid"); return; }
        if (chosen is not null)
        {
            options.Width = chosen.Width; options.Height = chosen.Height;
            options.FramesPerSecond = chosen.FramesPerSecond; options.VideoQuality = chosen.Quality;
            options.VideoBitrateKbps = 0; options.SoftwarePreset = chosen.SoftwarePreset;
            options.Encoder = DirectorOffscreenEncoder.Auto;
        }
        DirectorReplayViewportTimeline timeline = owner.ReplayViewportTimeline;
        start = timeline.ExportStartSeconds ?? start; end = timeline.ExportEndSeconds ?? end;
        DirectorReplayElementScene? scene = timeline.ActiveScene;
        if (scene is null)
        { validationText = L("replay-export-scene-missing"); return; }
        if (!owner.TryStartReplaySceneExport(scene.Id, scene.Name, start, end, scale, options, out string message))
        { validationText = message; return; }
        Close();
    }

    private bool TryBuildOptions(out DirectorReplayExportOptions options)
    {
        options = new DirectorReplayExportOptions();
        if (!int.TryParse(fpsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps) || fps is < 1 or > 240) return false;
        if (!int.TryParse(widthText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int width)
                || !int.TryParse(heightText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int height)
                || !int.TryParse(qualityText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int quality)
                || !int.TryParse(bitrateText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bitrate)
                || !int.TryParse(audioBitrateText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int audioBitrate)
                || !int.TryParse(settleText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int settle)
                || width is < 16 or > 8192 || height is < 16 or > 8192 || (width & 1) != 0 || (height & 1) != 0
                || quality is < 0 or > 51 || bitrate is < 0 or > 1000000 || audioBitrate is < 64 or > 512 || settle is < 0 or > 8
                || string.IsNullOrWhiteSpace(ffmpegText)) return false;
        options = new DirectorReplayExportOptions
        {
            Backend = DirectorReplayExportBackend.Ffmpeg, FramesPerSecond = fps, Width = width, Height = height, Encoder = encoder,
            VideoQuality = quality, VideoBitrateKbps = bitrate, IncludeAudio = includeAudio, AudioBitrateKbps = audioBitrate,
            SoftwarePreset = preset, OutputDirectory = outputText.Trim(), FileName = fileNameText.Trim(), FfmpegPath = ffmpegText.Trim(),
            SettleFrames = settle, UncapFrameRate = uncapFrameRate, IncludePlayerNames = includePlayerNames
        };
        return true;
    }

    private void StopExport()
    {
        if (owner.IsReplayExporting) owner.TryStopReplayExport(out _);
        validationText = "";
    }
}
