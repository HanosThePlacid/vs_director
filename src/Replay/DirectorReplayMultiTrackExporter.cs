using System.Globalization;
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VSDirector.Data;
using VSDirector.Recording;
using VSDirector.Rendering;
using VSDirector.Runtime;

namespace VSDirector.Replay;

internal sealed class DirectorReplayMultiTrackExporter : IRenderer, IDisposable
{
    private const double TimeEpsilon = 0.000001d;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly ICoreClientAPI capi;
    private readonly ClientMain game;
    private readonly DirectorConfig config;
    private readonly DirectorCameraController controller;
    private readonly System.Func<double, bool> seekReplay;
    private readonly System.Func<bool> replayReady;
    private readonly System.Func<DirectorRecordingTrack, double, (bool Success, string Error)> applyTrack;
    private readonly object statusLock = new();
    private ExportSession? session;
    private string status = "idle";
    private string lastError = string.Empty;
    private string outputDirectory = string.Empty;
    private string currentTrackName = string.Empty;
    private string nextTrackName = string.Empty;
    private string currentOutputFile = string.Empty;
    private int currentTrackNumber;
    private int trackCount;
    private long currentTrackFrame;
    private long currentTrackFramesTotal;
    private bool disposed;

    public DirectorReplayMultiTrackExporter(
        ICoreClientAPI capi,
        DirectorConfig config,
        DirectorCameraController controller,
        System.Func<double, bool> seekReplay,
        System.Func<bool> replayReady,
        System.Func<DirectorRecordingTrack, double, (bool Success, string Error)> applyTrack)
    {
        this.capi = capi;
        this.config = config;
        this.controller = controller;
        this.seekReplay = seekReplay;
        this.replayReady = replayReady;
        this.applyTrack = applyTrack;
        game = capi.World as ClientMain
            ?? throw new InvalidOperationException("Replay export requires the desktop client.");
        capi.Event.RegisterRenderer(this, EnumRenderStage.Ortho, "vsdirector-replay-multitrack");
        capi.Event.RegisterRenderer(this, EnumRenderStage.Done, "vsdirector-replay-multitrack-no-overlays");
        nameRenderer = new PlayerNameRenderer(this);
        capi.Event.RegisterRenderer(nameRenderer, EnumRenderStage.Ortho, "vsdirector-replay-export-names");
    }

    // Titles and fades are drawn at 0.992; GuiManager draws ImGui and the HUD at 1.
    public double RenderOrder => 0.995d;
    private bool receivedOrtho;
    private readonly PlayerNameRenderer nameRenderer;

    public int RenderRange => int.MaxValue;

    public bool IsExporting => session is not null;


    internal bool CapturesUncapped => session is { Finalizing: false, UncapFrameRate: true };

    public string Status
    {
        get
        {
            lock (statusLock)
            {
                return status;
            }
        }
    }

    public string LastError
    {
        get
        {
            lock (statusLock)
            {
                return lastError;
            }
        }
    }

    public string OutputDirectory
    {
        get
        {
            lock (statusLock)
            {
                return outputDirectory;
            }
        }
    }

    public string CurrentTrackName
    {
        get
        {
            lock (statusLock)
            {
                return currentTrackName;
            }
        }
    }

    public string NextTrackName
    {
        get
        {
            lock (statusLock)
            {
                return nextTrackName;
            }
        }
    }

    public string CurrentOutputFile
    {
        get
        {
            lock (statusLock)
            {
                return currentOutputFile;
            }
        }
    }

    public int CurrentTrackNumber
    {
        get
        {
            lock (statusLock)
            {
                return currentTrackNumber;
            }
        }
    }

    public int TrackCount
    {
        get
        {
            lock (statusLock)
            {
                return trackCount;
            }
        }
    }

    public long CurrentTrackFrame
    {
        get
        {
            lock (statusLock)
            {
                return currentTrackFrame;
            }
        }
    }

    public long CurrentTrackFramesTotal
    {
        get
        {
            lock (statusLock)
            {
                return currentTrackFramesTotal;
            }
        }
    }

    public double Progress
    {
        get
        {
            ExportSession? active = session;
            return active is null || active.TotalOutputFrames <= 0
                ? Status switch { "complete" => 1d, "converting" => DirectorReplayExportProgress.BeforeDone, _ => 0d }
                : DirectorReplayExportProgress.Working(active.CompletedOutputFrames, active.TotalOutputFrames,
                    Volatile.Read(ref active.AudioProgress));
        }
    }

    public bool Start(
        string replayName,
        IReadOnlyList<DirectorRecordingTrack> requestedTracks,
        DirectorReplayViewportTimeline timeline,
        double startSeconds,
        double endSeconds,
        double timeScale,
        DirectorReplayExportOptions options,
        DirectorReplayDocument? audioDocument,
        string preferredPlayerUid,
        out string error)
        => StartCore(
            replayName,
            requestedTracks,
            timeline,
            startSeconds,
            endSeconds,
            timeScale,
            options,
            audioDocument,
            preferredPlayerUid,
            out error);

    private bool StartCore(
        string replayName,
        IReadOnlyList<DirectorRecordingTrack> requestedTracks,
        DirectorReplayViewportTimeline timeline,
        double startSeconds,
        double endSeconds,
        double timeScale,
        DirectorReplayExportOptions options,
        DirectorReplayDocument? audioDocument,
        string preferredPlayerUid,
        out string error)
    {
        error = string.Empty;
        if (disposed)
        {
            error = "exporter-disposed";
            return false;
        }

        if (session is not null)
        {
            error = "replay-export-active";
            return false;
        }

        if (requestedTracks.Count == 0
            || requestedTracks.Count > 32
            || requestedTracks.Any(track => !track.Enabled
                || track.SourceType == DirectorRecordingSourceType.Program
                || !DirectorRecordingTrack.RequiresSource(track.SourceType)
                || track.SourceId == Guid.Empty))
        {
            error = "replay-export-tracks";
            return false;
        }

        if (!double.IsFinite(startSeconds)
            || !double.IsFinite(endSeconds)
            || startSeconds < 0d
            || endSeconds <= startSeconds
            || !double.IsFinite(timeScale)
            || timeScale < 0.05d
            || timeScale > 1024d
            || options.Backend != DirectorReplayExportBackend.Ffmpeg)
        {
            error = "replay-export-range";
            return false;
        }

        ClearTrackStatus();
        int fps = DirectorTimecode.NormalizeFrameRate(options.FramesPerSecond);
        int outputWidth = NormalizeEvenDimension(options.Width, game.Width);
        int outputHeight = NormalizeEvenDimension(options.Height, game.Height);
        int captureWidth = game.Width;
        int captureHeight = game.Height;
        DirectorReplayViewportTimeline exportTimeline = timeline.DeepClone();
        DateTimeOffset startedUtc = DateTimeOffset.UtcNow;
        bool restoreCameraActive = controller.IsActive;
        CameraPreset? restorePose = controller.CurrentPose;
        string root = ResolveOutputRoot(options.OutputDirectory);
        string exportId = Guid.NewGuid().ToString("N")[..8];
        string chosenName = string.IsNullOrWhiteSpace(options.FileName) ? string.Empty
            : DirectorRecordingFiles.SanitizeFilePart(Path.GetFileNameWithoutExtension(options.FileName.Trim()), "Replay");
        string folderName = chosenName.Length > 0
            ? chosenName
            : $"{startedUtc.ToLocalTime():yyyy-MM-dd_HH-mm-ss-fff}_Replay_{DirectorRecordingFiles.SanitizeFilePart(replayName, "Replay")}_{exportId}";
        string folder = Path.Combine(root, folderName);
        // A chosen name never overwrites an earlier export: "name (2)", "name (3)", ...
        for (int copy = 2; chosenName.Length > 0 && Directory.Exists(folder); copy++)
            folder = Path.Combine(root, $"{chosenName} ({copy})");
        List<ExportTrack> tracks = new(requestedTracks.Count);
        DirectorReplayAudioExportPlan? audioPlan = null;
        try
        {
            if (options.IncludeAudio && audioDocument is not null)
            {
                audioPlan = DirectorReplayAudioExporter.Prepare(
                    game,
                    audioDocument,
                    preferredPlayerUid);
                if (audioPlan.MissingAssets > 0)
                {
                    capi.Logger.Warning(
                        "VS Director: {0} replay audio asset(s) could not be decoded for export.",
                        audioPlan.MissingAssets);
                }
            }
            Directory.CreateDirectory(folder);
            for (int index = 0; index < requestedTracks.Count; index++)
            {
                DirectorRecordingTrack track = requestedTracks[index].DeepClone();
                double trackStart = track.ExportStartSeconds ?? startSeconds;
                double trackEnd = track.ExportEndSeconds ?? endSeconds;
                if (!double.IsFinite(trackStart)
                    || !double.IsFinite(trackEnd)
                    || trackStart < startSeconds - TimeEpsilon
                    || trackEnd > endSeconds + TimeEpsilon
                    || trackEnd <= trackStart)
                {
                    throw new InvalidOperationException("replay-export-range");
                }
                long trackFrames = DirectorReplayElementExportClock.EstimateFrameCount(
                    exportTimeline,
                    trackStart,
                    trackEnd,
                    timeScale,
                    fps);
                track.ExportStartSeconds = trackStart;
                track.ExportEndSeconds = trackEnd;
                string stem = chosenName.Length == 0
                    ? $"{index + 1:00}_{DirectorRecordingFiles.SanitizeFilePart(track.Name, "Shot")}"
                    : requestedTracks.Count == 1 ? Path.GetFileName(folder) : $"{Path.GetFileName(folder)}_{index + 1:00}";
                string outputPath = Path.Combine(folder, stem + ".mp4");
                DirectorOffscreenFfmpegSink sink = new(capi, new DirectorOffscreenFfmpegOptions
                {
                    ViewId = track.Id,
                    OutputPath = outputPath,
                    Width = captureWidth,
                    Height = captureHeight,
                    OutputWidth = outputWidth,
                    OutputHeight = outputHeight,
                    FramesPerSecond = fps,
                    FfmpegPath = options.FfmpegPath,
                    Encoder = ToFfmpegEncoder(options.Encoder),
                    AllowSoftwareFallback = true,
                    VideoQuality = options.VideoQuality,
                    VideoBitrateKbps = options.VideoBitrateKbps,
                    SoftwarePreset = options.SoftwarePreset,
                    MaximumCatchUpFrames = 1,
                    RequireExactFrames = true
                });
                sink.Start();
                StreamWriter timecodes = new(
                    outputPath + ".timecode.csv",
                    append: false,
                    new UTF8Encoding(false));
                timecodes.WriteLine("frame,replaySeconds,sourceTimecode");
                tracks.Add(new ExportTrack(
                    track,
                    sink,
                    timecodes,
                    outputPath,
                    trackStart,
                    trackEnd,
                    trackFrames,
                    new DirectorReplayElementExportClock(
                        exportTimeline,
                        trackStart,
                        trackEnd,
                        timeScale,
                        fps)));
            }

            ExportSession created = new(
                replayName,
                tracks,
                startedUtc,
                folder,
                startSeconds,
                endSeconds,
                timeScale,
                fps,
                captureWidth,
                captureHeight,
                tracks.Count == 0 ? 0L : tracks[0].FramesTotal,
                Math.Max(
                    options.SettleFrames,
                    1),
                restoreCameraActive,
                restorePose,
                workflow: null,
                timelineOutputPath: string.Empty,
                audioPlan,
                options.FfmpegPath,
                options.AudioBitrateKbps);
            created.UncapFrameRate = options.UncapFrameRate;
            created.IncludePlayerNames = options.IncludePlayerNames;
            created.Boundaries = exportTimeline.Clips.SelectMany(c => new[] { c.TimelineStartSeconds, c.TimelineStartSeconds + c.DurationSeconds })
                .Concat(exportTimeline.ElementKeyframes.Select(k => k.TimeSeconds)).Distinct().Order().ToArray();
            created.HasRemappedContent = exportTimeline.ElementKeyframes.Any(k => k.TrackType == DirectorReplayElementTrackType.Freeze);
            if (!SeekTimed(created, created.Tracks[0].StartSeconds))
            {
                CloseTracks(created.Tracks);
                RestoreCameraAfterExport(created);
                if (error.Length == 0)
                {
                    error = "replay-seek-failed";
                }
                return false;
            }

            created.FrameGate.BeginSeek();

            session = created;
            SetStatus("rendering", string.Empty, folder);
            UpdateTrackStatus(created);
            WriteManifest(created, "rendering");
            return true;
        }
        catch (Exception exception)
        {
            CloseTracks(tracks);
            error = exception.GetBaseException().Message;
            capi.Logger.Error("VS Director: replay export initialization failed: {0}", exception);
            SetStatus("error", error, folder);
            return false;
        }
    }

    public void Stop()
    {
        ExportSession? active = session;
        if (active is null)
        {
            return;
        }
        session = null;

        if (active.Finalizing && active.AudioRunning)
        {
            // The video is complete and only audio is being added. That work
            // needs neither the replay nor the world, so let it finish instead
            // of throwing the audio away when playback stops or the player
            // leaves the world right after the export.
            active.Detached = true;
            capi.Logger.Notification(
                "VS Director: replay playback stopped while export audio was still being added; finishing it in the background ({0}).",
                active.OutputDirectory);
            return;
        }

        if (active.Finalizing)
        {
            // Audio finalization is already under way; only abort that work.
            active.Cancellation.Cancel();
            if (!active.SinksClosed)
            {
                CloseTracks(active.Tracks);
                active.SinksClosed = true;
            }
            active.Cancellation.Dispose();
            RestoreCameraAfterExport(active);
            SetStatus("stopped", string.Empty, active.OutputDirectory);
            WriteManifest(active, "stopped");
            return;
        }

        active.Finalizing = true;
        if (!active.SinksClosed)
        {
            CloseTracks(active.Tracks);
            active.SinksClosed = true;
        }
        RestoreCameraAfterExport(active);

        // A stopped export keeps the video frames already captured, so give it
        // the audio for those frames too. Otherwise every cancelled take is
        // silent, which looks exactly like "the audio never got recorded".
        if (active.AudioPlan is not { HasPlayableEvents: true }
            || active.Tracks.All(track => track.AudioFrames.Count == 0))
        {
            active.Cancellation.Dispose();
            SetStatus("stopped", string.Empty, active.OutputDirectory);
            WriteManifest(active, "stopped");
            return;
        }

        SetStatus("converting", string.Empty, active.OutputDirectory);
        StartAudioFinalization(active, stopped: true);
    }

    private void CompleteStoppedAudioFinalization(ExportSession active, string audioError)
    {
        // A new export may have started while the stopped one was muxing.
        if (session is null)
        {
            SetStatus("stopped", audioError, active.OutputDirectory);
        }
    }

    /// <summary>
    /// The game draws nametags after the exporter has captured the frame. This draws them
    /// before that, and before titles and fades (0.992) so those stay on top.
    /// </summary>
    private sealed class PlayerNameRenderer(DirectorReplayMultiTrackExporter exporter) : IRenderer
    {
        public double RenderOrder => 0.991d;

        public int RenderRange => int.MaxValue;

        public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
        {
            if (exporter.session is { Finalizing: false, IncludePlayerNames: true }) exporter.DrawPlayerNames(stage);
        }

        public void Dispose()
        {
        }
    }

    private void DrawPlayerNames(EnumRenderStage stage)
    {
        if (DirectorReplayRuntime.Manager is not { } manager) return;
        Vec3d? camera = controller.CurrentPose is CameraPreset pose ? new Vec3d(pose.X, pose.Y, pose.Z) : null;
        IReadOnlyList<EntityPlayer> players = manager.ReplayPlayersFarToNear(camera);
        if (players.Count == 0) return;
        if (stage == EnumRenderStage.Ortho)
        {
            DirectorReplayGhostNameTag.DrawForExport(capi, players, camera);
            return;
        }

        // Overlays are hidden, so the game skipped its 2D pass; set up the same state.
        game.guiShaderProg = ShaderPrograms.Gui;
        game.guiShaderProg.Use();
        game.OrthoMode(game.Platform.WindowSize.Width, game.Platform.WindowSize.Height);
        try
        {
            game.Platform.GlDisableDepthTest();
            game.Platform.GlToggleBlend(true);
            DirectorReplayGhostNameTag.DrawForExport(capi, players, camera);
        }
        finally
        {
            game.PerspectiveMode();
            game.guiShaderProg.Stop();
        }
    }

    public void OnRenderFrame(float deltaTime, EnumRenderStage stage)
    {
        // The game copies its FPS setting into Platform.MaxFps at the start of each
        // frame and sleeps on it before the next one; 241+ means no limit. Writing
        // it here, late in the frame, skips that sleep while frames are captured.
        // The setting itself is untouched, so the limit returns on its own.
        if (CapturesUncapped) game.Platform.MaxFps = 1000f;
        _ = deltaTime;
        if (stage == EnumRenderStage.Ortho) receivedOrtho = true;
        else if (stage == EnumRenderStage.Done)
        {
            bool alreadyHandled = receivedOrtho;
            receivedOrtho = false;
            if (alreadyHandled) return;
        }
        else return;
        ExportSession? active = session;
        if (active is null)
        {
            return;
        }
        if (active.Finalizing)
        {
            return;
        }

        try
        {
            bool ready = replayReady();
            long now = Stopwatch.GetTimestamp();
            if (active.WaitStarted != 0) active.WaitTicks += now - active.WaitStarted;
            active.WaitStarted = ready ? 0 : now;
            DirectorReplayExportFrameAction frameAction = active.FrameGate.Next(ready);
            if (frameAction is DirectorReplayExportFrameAction.WaitForReplay
                or DirectorReplayExportFrameAction.Settle)
            {
                return;
            }
            if (frameAction == DirectorReplayExportFrameAction.ApplyCamera)
            {
                string readyError = string.Empty;
                if (!SelectTrack(active, active.TrackIndex, out readyError))
                {
                    Fail(active, readyError);
                    return;
                }

                // The current framebuffer already exists. The frame gate waits for both a
                // fresh camera frame and the configured post-seek settle frames.
                return;
            }

            if (stage == EnumRenderStage.Done && active.IncludePlayerNames) DrawPlayerNames(stage);

            ExportTrack track = active.Tracks[active.TrackIndex];
            long scheduledBefore = track.Sink.Statistics.ScheduledFrames;
            long captureMilliseconds = (long)Math.Ceiling(
                track.FrameCount * 1000d / active.FramesPerSecond);
            DirectorOffscreenFrame frame = new(
                track.Track.Id,
                track.Track.Name,
                track.FrameCount + 1L,
                captureMilliseconds,
                active.OutputWidth,
                active.OutputHeight,
                0,
                0,
                0,
                DirectorOffscreenCapabilities.None);
            track.Sink.OnFrame(in frame);
            if (track.Sink.FailureMessage.Length > 0)
            {
                Fail(active, track.Sink.FailureMessage);
                return;
            }
            if (track.Sink.Statistics.ScheduledFrames <= scheduledBefore)
            {
                return;
            }
            long trackFrame = track.FrameCount++;
            DirectorTimecode sourceTimecode = DirectorTimecode.FromUtc(
                active.StartedUtc.AddSeconds(active.CurrentReplaySeconds),
                active.FramesPerSecond);
            track.Timecodes.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"{trackFrame},{active.CurrentReplaySeconds:0.000000},{sourceTimecode}"));
            if (active.AudioPlan is not null)
                track.AudioFrames.Add(new DirectorReplayAudioFrame(
                    active.CurrentReplaySeconds,
                    controller.CurrentPose is CameraPreset pose
                        ? DirectorReplayAudioListener.Apply(pose).DeepClone()
                        : new CameraPreset()));
            if (trackFrame % active.FramesPerSecond == 0)
            {
                track.Timecodes.Flush();
            }

            active.CompletedOutputFrames++;
            if (active.CompletedOutputFrames % (active.FramesPerSecond * 10) == 0)
            {
                var stats = track.Sink.Statistics;
                capi.Logger.Debug("VS Director export: {0}/{1} frames, {2} continuous, replay {3:0} ms, terrain/history {4:0} ms, GPU/writer backpressure {5}/{6}.",
                    active.CompletedOutputFrames, active.TotalOutputFrames, active.ContinuousFrames,
                    active.SeekTicks * 1000d / Stopwatch.Frequency, active.WaitTicks * 1000d / Stopwatch.Frequency,
                    stats.GpuBackpressureEvents, stats.WriterBackpressureEvents);
            }
            UpdateTrackStatus(active);
            // A client has one final framebuffer. Finish one complete camera
            // pass before selecting the next path so the window does not
            // flicker between views on every timeline frame.
            if (track.FrameCount >= track.FramesTotal)
            {
                int nextTrack = active.TrackIndex + 1;
                if (nextTrack >= active.Tracks.Count)
                {
                    CompleteCapture(active);
                    return;
                }

                active.TrackIndex = nextTrack;
                active.CurrentReplaySeconds = active.Tracks[nextTrack].StartSeconds;
                UpdateTrackStatus(active);
                if (!SeekTimed(active, active.CurrentReplaySeconds))
                {
                    Fail(active, "replay-seek-failed");
                    return;
                }
                active.FrameGate.BeginSeek();

                return;
            }

            double previous = active.CurrentReplaySeconds;
            active.CurrentReplaySeconds = track.Clock.Advance();
            if (!SeekTimed(active, active.CurrentReplaySeconds))
            {
                Fail(active, "replay-seek-failed");
                return;
            }
            // This framebuffer has already been submitted. Prepare the next pose before
            // the engine updates its camera matrices and renders the following world frame.
            double step = active.CurrentReplaySeconds - previous;
            int nextBoundary = Array.BinarySearch(active.Boundaries, previous);
            nextBoundary = nextBoundary >= 0 ? nextBoundary + 1 : ~nextBoundary;
            bool continuous = step > 0 && step <= 1 && !active.HasRemappedContent
                && (nextBoundary >= active.Boundaries.Length || active.Boundaries[nextBoundary] > active.CurrentReplaySeconds)
                && track.Track.SourceType is DirectorRecordingSourceType.ReplayScene or DirectorRecordingSourceType.StaticCamera or DirectorRecordingSourceType.Path
                && replayReady();
            if (continuous)
            {
                if (!SelectTrack(active, active.TrackIndex, out string prepareError)) { Fail(active, prepareError); return; }
                if (replayReady()) { active.ContinuousFrames++; return; }
            }
            active.FrameGate.BeginSeek();
        }
        catch (Exception exception)
        {
            Fail(active, exception.Message);
        }
    }

    private bool SeekTimed(ExportSession active, double seconds)
    {
        long start = Stopwatch.GetTimestamp();
        try { return seekReplay(seconds); }
        finally { active.SeekTicks += Stopwatch.GetTimestamp() - start; }
    }

    private bool SelectTrack(
        ExportSession active,
        int index,
        out string error)
    {
        error = string.Empty;
        DirectorRecordingTrack track = active.Tracks[index].Track;
        (bool success, string applyError) = applyTrack(track, active.CurrentReplaySeconds);
        if (!success)
        {
            error = string.IsNullOrWhiteSpace(applyError)
                ? $"Recording track '{track.Name}' could not be sampled at {active.CurrentReplaySeconds:0.###}s."
                : applyError;
            return false;
        }

        active.TrackIndex = index;
        UpdateTrackStatus(active);
        return true;
    }

    private void CompleteCapture(ExportSession active)
    {
        active.Finalizing = true;
        string closeError = CloseTracks(active.Tracks);
        active.SinksClosed = true;
        RestoreCameraAfterExport(active);
        if (closeError.Length > 0)
        {
            session = null;
            active.Cancellation.Dispose();
            SetStatus("error", closeError, active.OutputDirectory);
            WriteManifest(active, "error", closeError);
            return;
        }

        if (active.AudioPlan is not { HasPlayableEvents: true })
        {
            string noAudioError = active.AudioPlan is { MissingAssets: > 0 } missing
                ? $"No recorded replay sound assets could be decoded ({missing.MissingAssets} missing)."
                : string.Empty;
            session = null;
            active.Cancellation.Dispose();
            SetStatus(
                noAudioError.Length == 0 ? "complete" : "error",
                noAudioError,
                active.OutputDirectory);
            WriteManifest(
                active,
                noAudioError.Length == 0 ? "complete" : "error",
                noAudioError);
            return;
        }

        SetStatus("converting", string.Empty, active.OutputDirectory);
        WriteManifest(active, "converting");
        StartAudioFinalization(active, stopped: false);
    }

    /// <summary>
    /// Renders and muxes the export audio on a foreground thread. A foreground
    /// thread keeps the process alive after the game window closes, so quitting
    /// right after the video finished no longer leaves a silent MP4. The
    /// manifest is written from this thread, since the world (and its main
    /// thread task queue) may already be gone when it finishes.
    /// </summary>
    private void StartAudioFinalization(ExportSession active, bool stopped)
    {
        active.AudioRunning = true;
        CancellationToken cancellationToken = active.Cancellation.Token;
        Thread worker = new(() =>
        {
            string audioError;
            try
            {
                audioError = RenderAudio(active, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                audioError = "Replay audio export was canceled.";
            }
            catch (Exception exception)
            {
                audioError = exception.GetBaseException().Message;
            }

            active.AudioRunning = false;
            string phase = stopped ? "stopped" : audioError.Length > 0 ? "error" : "complete";
            try
            {
                WriteManifest(active, phase, audioError);
            }
            catch (Exception)
            {
                // The MP4 is already written; the manifest is informational.
            }

            try
            {
                active.Cancellation.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            if (active.Detached)
            {
                SetStatus(phase, audioError, active.OutputDirectory);
                try
                {
                    capi.Logger.Notification(
                        "VS Director: background export audio finished ({0}){1}.",
                        active.OutputDirectory,
                        audioError.Length > 0 ? ": " + audioError : string.Empty);
                }
                catch (Exception)
                {
                    // The client may already be shut down.
                }

                return;
            }

            capi.Event.EnqueueMainThreadTask(
                () =>
                {
                    if (stopped) CompleteStoppedAudioFinalization(active, audioError);
                    else CompleteAudioFinalization(active, audioError);
                },
                "vsdirector-replay-audio-finalized");
        })
        {
            IsBackground = false,
            Name = "VS Director export audio"
        };
        worker.Start();
    }

    private string RenderAudio(ExportSession active, CancellationToken cancellationToken)
    {
        if (active.AudioPlan is not { HasPlayableEvents: true } plan)
        {
            return string.Empty;
        }

        for (int index = 0; index < active.Tracks.Count; index++)
        {
            ExportTrack track = active.Tracks[index];
            int finished = index;
            cancellationToken.ThrowIfCancellationRequested();
            DirectorReplayAudioExportResult result = DirectorReplayAudioExporter.RenderAndMux(
                plan,
                track.AudioFrames,
                active.FramesPerSecond,
                track.OutputPath,
                active.FfmpegPath,
                active.AudioBitrateKbps,
                active.StartedUtc.AddSeconds(track.StartSeconds),
                cancellationToken,
                part => Volatile.Write(ref active.AudioProgress, (finished + part) / active.Tracks.Count));
            track.AudioSampleFrames = result.SampleFrames;
            track.AudioMuxed = result.HasAudio && result.Success;
            track.AudioError = result.Error;
            if (!result.Success)
            {
                return result.Error.Length == 0
                    ? "Replay audio could not be added to the FFmpeg export."
                    : result.Error;
            }
        }
        return string.Empty;
    }

    private void CompleteAudioFinalization(ExportSession active, string audioError)
    {
        if (!ReferenceEquals(session, active))
        {
            return;
        }

        session = null;
        if (audioError.Length > 0)
        {
            SetStatus("error", audioError, active.OutputDirectory);
            WriteManifest(active, "error", audioError);
            return;
        }
        SetStatus("complete", string.Empty, active.OutputDirectory);
        WriteManifest(active, "complete");
    }

    private void Fail(ExportSession active, string error)
    {
        if (!ReferenceEquals(session, active))
        {
            return;
        }

        session = null;
        active.Cancellation.Cancel();
        CloseTracks(active.Tracks);
        active.SinksClosed = true;
        active.Cancellation.Dispose();
        RestoreCameraAfterExport(active);
        SetStatus("error", error, active.OutputDirectory);
        WriteManifest(active, "error", error);
    }

    private void UpdateTrackStatus(ExportSession active)
    {
        int index = Math.Clamp(active.TrackIndex, 0, active.Tracks.Count - 1);
        ExportTrack current = active.Tracks[index];
        string next = index + 1 < active.Tracks.Count
            ? active.Tracks[index + 1].Track.Name
            : string.Empty;
        lock (statusLock)
        {
            currentTrackName = current.Track.Name;
            nextTrackName = next;
            currentOutputFile = current.OutputPath;
            currentTrackNumber = index + 1;
            trackCount = active.Tracks.Count;
            currentTrackFrame = current.FrameCount;
            currentTrackFramesTotal = current.FramesTotal;
        }
    }

    private void ClearTrackStatus()
    {
        lock (statusLock)
        {
            currentTrackName = string.Empty;
            nextTrackName = string.Empty;
            currentOutputFile = string.Empty;
            currentTrackNumber = 0;
            trackCount = 0;
            currentTrackFrame = 0L;
            currentTrackFramesTotal = 0L;
        }
    }

    private void SetCurrentOutputFile(string path)
    {
        lock (statusLock)
        {
            currentOutputFile = path;
        }
    }

    private void RestoreCameraAfterExport(ExportSession active)
    {
        if (active.CameraRestored)
        {
            return;
        }

        active.CameraRestored = true;
        try
        {
            if (active.RestoreCameraActive && active.RestorePose is not null)
            {
                if (!controller.TrySetReplayPose(active.RestorePose, out string error))
                {
                    capi.Logger.Warning("VS Director: could not restore the pre-export camera: {0}", error);
                }
            }
            else
            {
                controller.Deactivate();
            }
        }
        catch (Exception exception)
        {
            capi.Logger.Warning("VS Director: could not restore the pre-export camera: {0}", exception.Message);
        }
    }

    private void WriteManifest(ExportSession active, string phase, string error = "")
    {
        try
        {
            object manifest = new
            {
                schemaVersion = 3,
                phase,
                error,
                replay = active.ReplayName,
                performance = new
                {
                    elapsedMs = (DateTimeOffset.UtcNow - active.StartedUtc).TotalMilliseconds,
                    replayUpdateMs = active.SeekTicks * 1000d / Stopwatch.Frequency,
                    terrainAndHistoryWaitMs = active.WaitTicks * 1000d / Stopwatch.Frequency,
                    continuousFramesPrepared = active.ContinuousFrames
                },
                capture = new
                {
                    scope = "single-client-full-framebuffer-multipass",
                    independentViewCount = active.Tracks.Count,
                    sameFramebufferCopied = false,
                    shadersAndPostProcessing = true,
                    trackPassStrategy = "sequential-full-track",
                    restoresPreExportCamera = true,
                    preExportCameraRestored = active.CameraRestored,
                    physicalFramesCaptured = active.CompletedOutputFrames,
                    warmupFramesPerTrackSwitch = active.SettleFramesPerSeek,
                    settleFramesPerSeek = active.SettleFramesPerSeek
                },
                timeline = new
                {
                    startSeconds = active.StartSeconds,
                    endSeconds = active.EndSeconds,
                    active.TimeScale,
                    active.FramesPerSecond,
                    requestedFramesPerTrack = active.FramesPerTrack,
                    completedFramesPerTrack = active.Tracks.Min(track => track.FrameCount)
                },
                audio = new
                {
                    enabled = active.AudioPlan is not null,
                    recordedEvents = active.AudioPlan?.Events.Count ?? 0,
                    decodedAssets = active.AudioPlan?.Assets.Count ?? 0,
                    missingAssets = active.AudioPlan?.MissingAssets ?? 0,
                    sampleRate = DirectorReplayAudioExportPolicy.SampleRate,
                    channels = DirectorReplayAudioExportPolicy.Channels,
                    bitrateKbps = active.AudioBitrateKbps
                },
                edit = active.Workflow is null ? null : new
                {
                    workflowId = active.Workflow.Id,
                    workflowName = active.Workflow.Name,
                    outputPath = active.TimelineOutputPath,
                    completed = active.TimelineCompleted,
                    durationSeconds = active.TimelinePlan?.DurationSeconds ?? 0d,
                    startTimecode = active.TimelinePlan?.StartTimecode.ToString() ?? string.Empty,
                    videoClipCount = active.TimelinePlan?.Inputs.Count(input =>
                        input.Type == DirectorTimelineInputType.Video) ?? 0,
                    audioClipCount = active.TimelinePlan?.Inputs.Count(input =>
                        input.Type == DirectorTimelineInputType.Audio) ?? active.Workflow.AudioClips.Count,
                    videoClips = active.TimelineProject?.VideoClips.Select(clip => new
                    {
                        clip.Id,
                        clip.Name,
                        clip.InputPath,
                        clip.Track,
                        clip.TimelineStartSeconds,
                        clip.SourceStartSeconds,
                        clip.DurationSeconds,
                        transition = clip.TransitionIn.Type.ToString(),
                        transitionDurationSeconds = clip.TransitionIn.DurationSeconds
                    }),
                    audioClips = active.TimelineProject?.AudioClips.Select(clip => new
                    {
                        clip.Id,
                        clip.Name,
                        clip.InputPath,
                        clip.Track,
                        clip.TimelineStartSeconds,
                        clip.SourceStartSeconds,
                        clip.DurationSeconds,
                        clip.GainDecibels,
                        clip.FadeInSeconds,
                        clip.FadeOutSeconds,
                        clip.PlaybackRate
                    })
                },
                active.StartedUtc,
                tracks = active.Tracks.Select((track, index) => new
                {
                    index,
                    trackId = track.Track.Id,
                    trackName = track.Track.Name,
                    sourceType = track.Track.SourceType.ToString(),
                    sourceId = track.Track.SourceId,
                    startSeconds = track.StartSeconds,
                    endSeconds = track.EndSeconds,
                    requestedFrames = track.FramesTotal,
                    workflowSegments = track.Track.WorkflowSegments.Select(segment => new
                    {
                        segment.CardId,
                        segment.CardName,
                        sourceType = segment.SourceType.ToString(),
                        segment.SourceId,
                        segment.StartSeconds,
                        segment.EndSeconds
                    }),
                    frameCount = track.FrameCount,
                    audioMuxed = track.AudioMuxed,
                    audioSampleFrames = track.AudioSampleFrames,
                    audioError = track.AudioError,
                    outputPath = track.OutputPath,
                    encoder = track.Sink.SelectedEncoder.ToString(),
                    codec = track.Sink.SelectedCodec,
                    readbackAndEncoding = track.Sink.Timing,
                    frames = track.Sink.Statistics
                })
            };
            File.WriteAllText(
                Path.Combine(active.OutputDirectory, "multitrack.manifest.json"),
                JsonSerializer.Serialize(manifest, JsonOptions));
        }
        catch (Exception exception)
        {
            capi.Logger.Warning("VS Director: replay export manifest could not be written: {0}", exception.Message);
        }
    }

    private static string ResolveOutputRoot(string? configuredDirectory)
    {
        string configured = configuredDirectory?.Trim() ?? string.Empty;
        return configured.Length == 0
            ? Path.GetFullPath(Path.Combine(GamePaths.Videos, "VSDirector", "ReplayExports"))
            : Path.GetFullPath(Path.Combine(configured, "ReplayExports"));
    }

    private void SetStatus(string value, string error, string directory)
    {
        lock (statusLock)
        {
            status = value;
            lastError = error;
            outputDirectory = directory;
        }
    }

    private static string CloseTracks(IEnumerable<ExportTrack> tracks)
    {
        string error = string.Empty;
        foreach (ExportTrack track in tracks)
        {
            try
            {
                DirectorOffscreenFfmpegResult result = track.Sink.Stop();
                string integrity = DirectorReplayExportIntegrity.Validate(track.FrameCount, result.Statistics.EncodedFrames,
                    result.Statistics.DroppedFrames, result.Statistics.ReadbackFailures, result.Statistics.DuplicatedFrames);
                if (integrity.Length > 0 && error.Length == 0) error = integrity;
                if (!result.Success && error.Length == 0)
                {
                    error = result.Error;
                }
            }
            catch (Exception exception)
            {
                error = error.Length == 0 ? exception.GetBaseException().Message : error;
            }

            try
            {
                track.Timecodes.Flush();
                track.Timecodes.Dispose();
            }
            catch
            {
            }
        }
        return error;
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        Stop();
        capi.Event.UnregisterRenderer(this, EnumRenderStage.Done);
        capi.Event.UnregisterRenderer(this, EnumRenderStage.Ortho);
        capi.Event.UnregisterRenderer(nameRenderer, EnumRenderStage.Ortho);
    }

    private static int NormalizeEvenDimension(int value, int fallback)
    {
        int normalized = value > 0 ? value : fallback;
        normalized = Math.Clamp(normalized, 16, DirectorOffscreenMultiViewRenderer.MaximumDimension);
        return (normalized & 1) == 0 ? normalized : normalized - 1;
    }

    private static DirectorOffscreenVideoEncoder ToFfmpegEncoder(DirectorOffscreenEncoder encoder)
        => encoder switch
        {
            DirectorOffscreenEncoder.NvidiaNvenc => DirectorOffscreenVideoEncoder.NvidiaNvenc,
            DirectorOffscreenEncoder.IntelQuickSync => DirectorOffscreenVideoEncoder.IntelQuickSync,
            DirectorOffscreenEncoder.AmdAmf => DirectorOffscreenVideoEncoder.AmdAmf,
            DirectorOffscreenEncoder.Libx264 => DirectorOffscreenVideoEncoder.Libx264,
            _ => DirectorOffscreenVideoEncoder.Auto
        };

    private sealed class ExportSession
    {
        public ExportSession(
            string replayName,
            List<ExportTrack> tracks,
            DateTimeOffset startedUtc,
            string outputDirectory,
            double startSeconds,
            double endSeconds,
            double timeScale,
            int framesPerSecond,
            int outputWidth,
            int outputHeight,
            long framesPerTrack,
            int settleFramesPerSeek,
            bool restoreCameraActive,
            CameraPreset? restorePose,
            DirectorWorkflow? workflow,
            string timelineOutputPath,
            DirectorReplayAudioExportPlan? audioPlan,
            string ffmpegPath,
            int audioBitrateKbps)
        {
            ReplayName = replayName;
            Tracks = tracks;
            StartedUtc = startedUtc;
            OutputDirectory = outputDirectory;
            StartSeconds = startSeconds;
            EndSeconds = endSeconds;
            CurrentReplaySeconds = tracks.Count == 0 ? startSeconds : tracks[0].StartSeconds;
            TimeScale = timeScale;
            FramesPerSecond = framesPerSecond;
            OutputWidth = outputWidth;
            OutputHeight = outputHeight;
            FramesPerTrack = framesPerTrack;
            TotalOutputFrames = tracks.Aggregate(0L, (total, track) => checked(total + track.FramesTotal));
            SettleFramesPerSeek = settleFramesPerSeek;
            FrameGate = new DirectorReplayExportFrameGate(settleFramesPerSeek);
            RestoreCameraActive = restoreCameraActive;
            RestorePose = restorePose?.DeepClone();
            Workflow = workflow?.DeepClone();
            TimelineOutputPath = timelineOutputPath;
            AudioPlan = audioPlan;
            FfmpegPath = ffmpegPath;
            AudioBitrateKbps = Math.Clamp(audioBitrateKbps, 64, 512);
        }

        public string ReplayName { get; }

        public List<ExportTrack> Tracks { get; }

        public DateTimeOffset StartedUtc { get; }

        public string OutputDirectory { get; }

        public double StartSeconds { get; }

        public double EndSeconds { get; }

        public double CurrentReplaySeconds { get; set; }
        public double[] Boundaries { get; set; } = [];
        public bool HasRemappedContent { get; set; }
        public long WaitStarted, WaitTicks, SeekTicks, ContinuousFrames;

        public double TimeScale { get; }

        public int FramesPerSecond { get; }

        /// <summary>0 to 1, written by the audio thread.</summary>
        public double AudioProgress;

        public int OutputWidth { get; }

        public int OutputHeight { get; }

        public long FramesPerTrack { get; }

        public long TotalOutputFrames { get; }

        public int SettleFramesPerSeek { get; }

        public DirectorReplayExportFrameGate FrameGate { get; }

        public bool RestoreCameraActive { get; }

        public CameraPreset? RestorePose { get; }

        public DirectorWorkflow? Workflow { get; }

        public string TimelineOutputPath { get; }

        public DirectorReplayAudioExportPlan? AudioPlan { get; }

        public string FfmpegPath { get; }

        public int AudioBitrateKbps { get; }

        public DirectorTimelineExportPlan? TimelinePlan { get; set; }

        public DirectorTimelineProject? TimelineProject { get; set; }

        public bool TimelineCompleted { get; set; }

        public int TrackIndex { get; set; }

        public bool CameraRestored { get; set; }

        public long CompletedOutputFrames { get; set; }

        public CancellationTokenSource Cancellation { get; } = new();

        public bool Finalizing { get; set; }

        public bool UncapFrameRate { get; set; }

        public bool IncludePlayerNames { get; set; }

        /// <summary>Audio render + mux thread is running.</summary>
        public volatile bool AudioRunning;

        /// <summary>
        /// The export was stopped or the world was left while audio was being
        /// added; the audio thread finishes on its own and writes the manifest.
        /// </summary>
        public volatile bool Detached;

        public bool SinksClosed { get; set; }
    }

    private sealed class ExportTrack
    {
        public ExportTrack(
            DirectorRecordingTrack track,
            DirectorOffscreenFfmpegSink sink,
            StreamWriter timecodes,
            string outputPath,
            double startSeconds,
            double endSeconds,
            long framesTotal,
            DirectorReplayElementExportClock clock)
        {
            Track = track;
            Sink = sink;
            Timecodes = timecodes;
            OutputPath = outputPath;
            StartSeconds = startSeconds;
            EndSeconds = endSeconds;
            FramesTotal = framesTotal;
            Clock = clock;
        }

        public DirectorRecordingTrack Track { get; }

        public DirectorOffscreenFfmpegSink Sink { get; }

        public StreamWriter Timecodes { get; }

        public string OutputPath { get; }

        public double StartSeconds { get; }

        public double EndSeconds { get; }

        public long FramesTotal { get; }

        public DirectorReplayElementExportClock Clock { get; }

        public long FrameCount { get; set; }

        public List<DirectorReplayAudioFrame> AudioFrames { get; } = new();

        public bool AudioMuxed { get; set; }

        public long AudioSampleFrames { get; set; }

        public string AudioError { get; set; } = string.Empty;
    }
}
