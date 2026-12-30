namespace VSDirector;

public sealed class DirectorConfig
{
    // Hides the in-game HUD; an open Director workspace still renders in either input mode.
    public bool HideHudOnCamera { get; set; } = true;

    public bool LockPlayerInput { get; set; } = true;

    public bool ShowSwitchNotifications { get; set; } = true;

    /// <summary>Vanilla's cyan glow on players for a while after they are revived; off = hidden on this client.</summary>
    public bool ReviveGlow { get; set; } = true;

    public bool ShowWorkflowEditors { get; set; }

    // Retained for config compatibility. Preloading is now permission-driven.
    public bool ShowRemoteChunkPreload { get; set; } = true;

    public bool ShowCameraSequences { get; set; }

    public bool ShowPackageImportExport { get; set; }

    public bool EnableVsmc2Integration { get; set; }

    public string Vsmc2ExecutablePath { get; set; } = string.Empty;

    public bool Vsmc2AutoReload { get; set; }

    public int Vsmc2FileWatchDebounceMs { get; set; } = 400;

    public bool EnableModelOutlines { get; set; }

    public string ModelOutlineColor { get; set; } = "#00FF00";

    public float ModelOutlineThickness { get; set; } = 2f;

    public bool ModelOutlineThroughObstacles { get; set; }

    public List<string> ModelOutlineEntityCodes { get; set; } = new();

    public bool EnableGreenScreenSupport { get; set; }

    public bool EnableGreenScreenSky { get; set; }

    public bool GreenScreenSkyHideClouds { get; set; } = true;

    public bool EnableGreenScreenModels { get; set; }

    public DirectorRecordingBackend RecordingBackend { get; set; } = DirectorRecordingBackend.ObsWebSocket;

    public DirectorRecordingContainer RecordingContainer { get; set; } = DirectorRecordingContainer.Mp4;

    public int RecordingFrameRate { get; set; } = 30;

    public string RecordingOutputDirectory { get; set; } = string.Empty;

    public string FfmpegPath { get; set; } = "ffmpeg";

    public int FfmpegVideoCrf { get; set; } = 18;

    public string FfmpegVideoPreset { get; set; } = "medium";

    public int FfmpegAudioBitrateKbps { get; set; } = 192;

    // Retained so archived multi-view code and old config files remain compatible.
    public bool EnableExperimentalOffscreenMultiView { get; set; }

    public DirectorLiveOffscreenBackend LiveOffscreenBackend { get; set; }
        = DirectorLiveOffscreenBackend.Obs;

    public string OffscreenOutputDirectory { get; set; } = string.Empty;

    public int OffscreenWidth { get; set; } = 1920;

    public int OffscreenHeight { get; set; } = 1080;

    public int OffscreenFrameRate { get; set; } = 60;

    public DirectorOffscreenEncoder OffscreenEncoder { get; set; } = DirectorOffscreenEncoder.Auto;

    public int OffscreenVideoQuality { get; set; } = 18;

    public int OffscreenVideoBitrateKbps { get; set; }

    // Game audio and voice audio use separate mixer paths, but both are
    // enabled by default for a complete offscreen recording.
    public bool OffscreenCaptureDirectorAudio { get; set; } = true;

    public bool OffscreenCaptureVoiceModAudio { get; set; } = true;

    // Off (default): the offscreen camera hears from its own position.
    // On: it hears what the local player hears (player position and facing).
    public bool OffscreenAudioAtPlayer { get; set; }

    public bool OffscreenMuteOtherObsAudio { get; set; } = true;

    /// <summary>Held lanterns, torches and other moving lights in the offscreen (OBS) camera; off = only block light.</summary>
    public bool OffscreenDynamicLights { get; set; } = true;

    public bool OffscreenUseIndependentPlayerRenderer { get; set; }

    public bool DeleteIntermediateAudio { get; set; } = true;

    public bool NativeCaptureGameAudio { get; set; }

    public string NativeGameAudioDevice { get; set; } = string.Empty;

    public double NativeGameAudioVolume { get; set; } = 1d;

    public bool NativeCaptureMicrophone { get; set; }

    public string NativeMicrophoneDevice { get; set; } = string.Empty;

    public double NativeMicrophoneVolume { get; set; } = 1d;

    public int NativeAudioSampleRate { get; set; } = 48000;

    public int NativeAudioChannels { get; set; } = 2;

    public string ObsWebSocketUrl { get; set; } = "ws://127.0.0.1:4455";

    public string ObsWebSocketPassword { get; set; } = string.Empty;

    public bool LockInputWhileRecording { get; set; } = true;

    public bool RecordReplayWithVideo { get; set; } = true;

    public bool AutoRecordReplay { get; set; }

    /// <summary>
    /// Split long replay recordings: every this many minutes the replay is saved and a
    /// new one starts right away (manual and automatic recordings). 0 = never split.
    /// </summary>
    public int ReplaySegmentMinutes { get; set; } = 15;

    /// <summary>1 once the 15-minute split default was applied to an older config (which saved 0).</summary>
    public int ReplaySegmentDefaultApplied { get; set; }

    public Data.DirectorReplayCompressionProfile ReplayCompression { get; set; }
        = Data.DirectorReplayCompressionProfile.Balanced;

    public bool ReplayQuickMode { get; set; }

    public bool ReplayUseDedicatedRenderer { get; set; }

    public double ReplaySampleRate { get; set; } = 30d;

    public int ReplayMaxActors { get; set; } = 512;

    public bool ReplayIncludeNonCreatures { get; set; } = true;

    public bool ReplayCaptureWorld { get; set; } = true;

    public bool ReplayPauseWorld { get; set; }

    public int ReplaySnapshotRadiusChunks { get; set; } = 4;

    /// <summary>
    /// How far around the player and camera terrain is recorded: a fixed
    /// radius (<see cref="ReplaySnapshotRadiusChunks"/>), or every chunk the
    /// server sends within its approved view distance.
    /// </summary>
    public DirectorReplayTerrainCapture ReplayTerrainCapture { get; set; } = DirectorReplayTerrainCapture.ViewDistance;

    /// <summary>
    /// While a replay plays, hide loaded terrain the replay did not record
    /// (the theater world's own land, or live server terrain).
    /// </summary>
    public bool ReplayHideUnrecordedTerrain { get; set; } = true;

    /// <summary>
    /// On a server without VS Director, build client-only chunks from the replay's
    /// recorded terrain so replays watched far from where they were recorded still
    /// show it. Nothing is sent to the server.
    /// </summary>
    public bool ReplayShowFarTerrain { get; set; } = true;

    /// <summary>Show terrain and actors recorded in other dimensions (PvP arenas, minidimensions) in the dimension you are in.</summary>
    public bool ReplayFoldDimensions { get; set; } = true;

    /// <summary>When a replay starts with no timeline camera, put the free camera behind the recording player instead of where you stand.</summary>
    public bool ReplayStartCameraAtPlayer { get; set; } = true;

    /// <summary>How the replay world catches up after a jump on the timeline.</summary>
    public DirectorReplaySeekMode ReplaySeekMode { get; set; } = DirectorReplaySeekMode.Fast;

    /// <summary>Chunks around the camera and recorded player rebuilt before playback resumes (surface).</summary>
    public int ReplaySeekNearRadiusChunks { get; set; } = 2;

    /// <summary>Playback only: seeks skip full world rebuilds and restore far chunks in the background. Exports always rebuild fully.</summary>
    public bool ReplayFastSeek { get; set; } = true;

    /// <summary>Playback only: restore farmland blocks without their moisture/nutrient data. Exports restore it.</summary>
    public bool ReplaySkipFarmlandData { get; set; } = true;

    /// <summary>Test: restore and show only surface boxes, nothing else (no caves, no exceptions). Playback only.</summary>
    public bool ReplayStrictSurfaceOnly { get; set; } = true;

    /// <summary>Mod version that last switched strict surface on (it is switched on once per new version).</summary>
    public string ReplayStrictSurfaceForcedVersion { get; set; } = string.Empty;

    /// <summary>Show replay load numbers (chunks, entities, block changes) in the top right of the replay view.</summary>
    public bool ReplayDebugOverlay { get; set; }

    /// <summary>Chunks (radius) always kept restored around every recorded player, on top of the near radius.</summary>
    public int ReplayPlayerChunkRadius { get; set; } = 4;

    /// <summary>Restore only chunks with air open to the sky (surface, open caves) or recorded changes; buried rock waits until the camera goes underground.</summary>
    public bool ReplaySurfaceChunksOnly { get; set; } = true;

    /// <summary>One-time switch of existing configs to the 50 above / 20 below replay range (1.5.8).</summary>
    public bool ReplayRange5020Migrated { get; set; }

    /// <summary>One-time raise of existing configs from 256 to 512 recorded actors (1.5.8-pre.46).</summary>
    public bool ReplayMaxActors512Migrated { get; set; }

    /// <summary>Underground the area shrinks to this many chunks around the camera, and to its own height layers.</summary>
    public int ReplaySeekCaveRadiusChunks { get; set; } = 1;

    /// <summary>Shrink the rebuilt area automatically when the camera is underground.</summary>
    public bool ReplaySeekDynamicScope { get; set; } = true;

    /// <summary>Show the spectated player's hotbar (and backpack on request) during live spectate.</summary>
    public bool LiveSpectateShowInventory { get; set; } = true;

    /// <summary>
    /// Blocks below / above the recording spot kept in the world snapshot, both when
    /// recording and when a replay is opened. Tall worlds such as 2048-block servers would
    /// otherwise store and load every chunk to the sky. Set from the replay panel sliders.
    /// </summary>
    public int ReplayRangeBelowBlocks { get; set; } = 32;

    public int ReplayRangeAboveBlocks { get; set; } = 64;

    public const int ReplayRangeMaxBlocks = 512;

    /// <summary>Terrain is kept and restored in whole chunks (32x32x32 boxes), so the range moves in steps of 32 blocks.</summary>
    public const int ReplayRangeStepBlocks = 32;

    /// <summary>Rounds a range up to whole chunks (0, 32, 64 ...). 0 = only the player's own chunk on that side.</summary>
    public static int SnapReplayRange(int blocks)
        => Math.Clamp((int)Math.Ceiling(Math.Max(0, blocks) / (double)ReplayRangeStepBlocks) * ReplayRangeStepBlocks,
            0, ReplayRangeMaxBlocks);
    public string ReplayOutputDirectory { get; set; } = string.Empty;

    /// <summary>
    /// Store the recording world's block and item codes inside every replay,
    /// so it can be watched in another world without that world's file.
    /// </summary>
    public bool ReplayEmbedWorldIds { get; set; } = true;

    /// <summary>List replays recorded in other worlds next to this world's.</summary>
    public bool ReplayListOtherWorlds { get; set; } = true;

    /// <summary>
    /// When a replay from another world is opened in creative or spectator
    /// mode, move the player to where it was recorded so its chunks load.
    /// </summary>
    public bool ReplayTheaterTeleport { get; set; } = true;

    /// <summary>
    /// Radius of the moving chunk window used to collect third-party voice
    /// while a replay is recording. This is intentionally independent from
    /// the static world-snapshot radius.
    /// </summary>
    public int ReplayVoiceCaptureRadiusChunks { get; set; } = 16;

    public bool ReplayCaptureParticles { get; set; } = true;

    /// <summary>Butterflies are decoration with no gameplay, yet a big share of recorded movement.</summary>
    public bool ReplayCaptureButterflies { get; set; }

    /// <summary>Replace terrain nobody can see (buried in solid ground) with plain rock when saving. Smaller files; a free camera underground sees plain rock.</summary>
    public bool ReplayTrimHiddenTerrain { get; set; }



















































    /// <summary>One-time switch of every existing config to the Fast seek mode (1.5.7).</summary>
    public bool ReplaySeekFastMigrated { get; set; }


    public bool ReplayCaptureSounds { get; set; } = true;

    public bool ReplayCaptureVoiceModAudio { get; set; } = true;

    /// <summary>Record voice chat speakers the local player hears (Aegis Voice, RP Voice Chat, YHPVC) into replays.</summary>
    public bool ReplayCaptureAegisVoice { get; set; } = true;

    /// <summary>Record the local player's own voice while their voice chat mod transmits it.</summary>
    public bool ReplayCaptureOwnMicrophone { get; set; } = true;

    /// <summary>OpenAL capture device name; empty uses the system default microphone.</summary>
    public string ReplayMicrophoneDevice { get; set; } = string.Empty;

    public double ReplayEntityStateRate { get; set; } = 2d;

    public int ReplayMaxWorldEvents { get; set; } = 1000000;

    public bool ReplayApplyWorldSnapshot { get; set; } = true;

    public bool ReplaySpawnGhostActors { get; set; } = true;

    public int ReplayWorldOperationsPerFrame { get; set; } = 32768;

    public double ReplayFreeCameraSpeed { get; set; } = 12d;

    public double ReplayFreeCameraMouseSensitivity { get; set; } = 0.15d;

    public int ReplayExportWarmupFrames { get; set; } = 1;

    public bool ReplayExportUncapFrameRate { get; set; } = true;

    public bool LockInputDuringReplay { get; set; } = true;

    public void Normalize()
    {
        RecordingBackend = DirectorRecordingBackend.ObsWebSocket;
        ShowRemoteChunkPreload = true;
        EnableExperimentalOffscreenMultiView = false;
        // These fields remain readable so old config files migrate cleanly, but their
        // action/model-library UI and runtime entry points have been removed.
        EnableVsmc2Integration = false;
        EnableGreenScreenModels = false;
        Vsmc2ExecutablePath = Vsmc2ExecutablePath?.Trim() ?? string.Empty;
        Vsmc2FileWatchDebounceMs = Math.Clamp(Vsmc2FileWatchDebounceMs, 100, 5000);
        RecordingContainer = DirectorRecordingContainer.Mp4;
        RecordingFrameRate = Data.DirectorTimecode.NormalizeFrameRate(RecordingFrameRate);
        RecordingOutputDirectory = RecordingOutputDirectory?.Trim() ?? string.Empty;
        FfmpegPath = string.IsNullOrWhiteSpace(FfmpegPath) ? "ffmpeg" : FfmpegPath.Trim();
        FfmpegVideoCrf = Math.Clamp(FfmpegVideoCrf, 0, 51);
        FfmpegVideoPreset = NormalizeFfmpegPreset(FfmpegVideoPreset);
        FfmpegAudioBitrateKbps = Math.Clamp(FfmpegAudioBitrateKbps, 64, 512);
        LiveOffscreenBackend = Enum.IsDefined(LiveOffscreenBackend)
            ? LiveOffscreenBackend
            : DirectorLiveOffscreenBackend.Obs;
        OffscreenOutputDirectory = OffscreenOutputDirectory?.Trim() ?? string.Empty;
        OffscreenWidth = NormalizeEvenDimension(OffscreenWidth, 1920);
        OffscreenHeight = NormalizeEvenDimension(OffscreenHeight, 1080);
        OffscreenFrameRate = Math.Clamp(OffscreenFrameRate, 1, 240);
        OffscreenEncoder = Enum.IsDefined(OffscreenEncoder)
            ? OffscreenEncoder
            : DirectorOffscreenEncoder.Auto;
        OffscreenVideoQuality = Math.Clamp(OffscreenVideoQuality, 0, 51);
        OffscreenVideoBitrateKbps = Math.Clamp(OffscreenVideoBitrateKbps, 0, 1000000);
        NativeGameAudioDevice = NativeGameAudioDevice?.Trim() ?? string.Empty;
        NativeMicrophoneDevice = NativeMicrophoneDevice?.Trim() ?? string.Empty;
        ReplayMicrophoneDevice = ReplayMicrophoneDevice?.Trim() ?? string.Empty;
        NativeGameAudioVolume = NormalizeVolume(NativeGameAudioVolume);
        NativeMicrophoneVolume = NormalizeVolume(NativeMicrophoneVolume);
        NativeAudioSampleRate = Math.Clamp(NativeAudioSampleRate, 8000, 192000);
        NativeAudioChannels = Math.Clamp(NativeAudioChannels, 1, 2);
        NativeCaptureGameAudio = false;
        NativeCaptureMicrophone = false;
        ObsWebSocketUrl = string.IsNullOrWhiteSpace(ObsWebSocketUrl)
            ? "ws://127.0.0.1:4455"
            : ObsWebSocketUrl.Trim();
        ObsWebSocketPassword ??= string.Empty;
        ReplayCompression = Enum.IsDefined(ReplayCompression)
            ? ReplayCompression
            : Data.DirectorReplayCompressionProfile.Balanced;
        ReplaySampleRate = Data.DirectorReplayMath.NormalizeSampleRate(ReplaySampleRate);
        ReplayMaxActors = Math.Clamp(ReplayMaxActors, 1, 2048);
        ReplaySegmentMinutes = Math.Clamp(ReplaySegmentMinutes, 0, 1440);
        ReplaySnapshotRadiusChunks = Math.Clamp(ReplaySnapshotRadiusChunks, 0, 16);
        ReplayTerrainCapture = Enum.IsDefined(ReplayTerrainCapture)
            ? ReplayTerrainCapture
            : DirectorReplayTerrainCapture.ViewDistance;
        ReplayRangeBelowBlocks = SnapReplayRange(ReplayRangeBelowBlocks);
        ReplayRangeAboveBlocks = SnapReplayRange(ReplayRangeAboveBlocks);
        ReplaySeekMode = Enum.IsDefined(ReplaySeekMode) ? ReplaySeekMode : DirectorReplaySeekMode.Fast;
        ReplaySeekNearRadiusChunks = Math.Clamp(ReplaySeekNearRadiusChunks, 1, 32);
        ReplayPlayerChunkRadius = Math.Clamp(ReplayPlayerChunkRadius, 0, 8);
        if (!ReplayRange5020Migrated)
        {
            ReplayRangeAboveBlocks = 64;
            ReplayRangeBelowBlocks = 32;
            ReplayRange5020Migrated = true;
        }
        if (!ReplayMaxActors512Migrated)
        {
            if (ReplayMaxActors < 512) ReplayMaxActors = 512;
            ReplayMaxActors512Migrated = true;
        }
        ReplaySeekCaveRadiusChunks = Math.Clamp(ReplaySeekCaveRadiusChunks, 1, 4);
        ReplayOutputDirectory = ReplayOutputDirectory?.Trim().Trim('"') ?? string.Empty;
        ReplayVoiceCaptureRadiusChunks = Math.Clamp(ReplayVoiceCaptureRadiusChunks, 0, 16);
        ReplayEntityStateRate = double.IsFinite(ReplayEntityStateRate)
            ? Math.Clamp(ReplayEntityStateRate, 0.1d, 20d)
            : 2d;
        ReplayMaxWorldEvents = Math.Clamp(ReplayMaxWorldEvents, 1000, 5000000);
        ReplayWorldOperationsPerFrame = Math.Clamp(ReplayWorldOperationsPerFrame, 4096, 262144);
        if (!ReplaySeekFastMigrated)
        {
            ReplaySeekMode = DirectorReplaySeekMode.Fast;
            ReplaySeekFastMigrated = true;
        }
        ReplayFreeCameraSpeed = double.IsFinite(ReplayFreeCameraSpeed)
            ? Math.Clamp(ReplayFreeCameraSpeed, 0.1d, 256d)
            : 12d;
        ReplayFreeCameraMouseSensitivity = double.IsFinite(ReplayFreeCameraMouseSensitivity)
            ? Math.Clamp(ReplayFreeCameraMouseSensitivity, 0.01d, 2d)
            : 0.15d;
        ReplayExportWarmupFrames = Math.Clamp(ReplayExportWarmupFrames, 0, 8);
        ModelOutlineColor = NormalizeColorCode(ModelOutlineColor);
        ModelOutlineThickness = float.IsFinite(ModelOutlineThickness)
            ? Math.Clamp(ModelOutlineThickness, 0.5f, 16f)
            : 2f;
        ModelOutlineEntityCodes = (ModelOutlineEntityCodes ?? new List<string>())
            .Select(code => code?.Trim() ?? string.Empty)
            .Where(code => code.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void CopyFrom(DirectorConfig source)
    {
        ArgumentNullException.ThrowIfNull(source);
        HideHudOnCamera = source.HideHudOnCamera;
        LockPlayerInput = source.LockPlayerInput;
        ShowSwitchNotifications = source.ShowSwitchNotifications;
        ReviveGlow = source.ReviveGlow;
        ShowWorkflowEditors = source.ShowWorkflowEditors;
        ShowRemoteChunkPreload = source.ShowRemoteChunkPreload;
        ShowCameraSequences = source.ShowCameraSequences;
        ShowPackageImportExport = source.ShowPackageImportExport;
        EnableVsmc2Integration = source.EnableVsmc2Integration;
        Vsmc2ExecutablePath = source.Vsmc2ExecutablePath;
        Vsmc2AutoReload = source.Vsmc2AutoReload;
        Vsmc2FileWatchDebounceMs = source.Vsmc2FileWatchDebounceMs;
        EnableModelOutlines = source.EnableModelOutlines;
        ModelOutlineColor = source.ModelOutlineColor;
        ModelOutlineThickness = source.ModelOutlineThickness;
        ModelOutlineThroughObstacles = source.ModelOutlineThroughObstacles;
        ModelOutlineEntityCodes = source.ModelOutlineEntityCodes?.ToList() ?? new List<string>();
        EnableGreenScreenSupport = source.EnableGreenScreenSupport;
        EnableGreenScreenSky = source.EnableGreenScreenSky;
        GreenScreenSkyHideClouds = source.GreenScreenSkyHideClouds;
        EnableGreenScreenModels = source.EnableGreenScreenModels;
        RecordingBackend = source.RecordingBackend;
        RecordingContainer = source.RecordingContainer;
        RecordingFrameRate = source.RecordingFrameRate;
        RecordingOutputDirectory = source.RecordingOutputDirectory;
        FfmpegPath = source.FfmpegPath;
        FfmpegVideoCrf = source.FfmpegVideoCrf;
        FfmpegVideoPreset = source.FfmpegVideoPreset;
        FfmpegAudioBitrateKbps = source.FfmpegAudioBitrateKbps;
        EnableExperimentalOffscreenMultiView = source.EnableExperimentalOffscreenMultiView;
        LiveOffscreenBackend = source.LiveOffscreenBackend;
        OffscreenOutputDirectory = source.OffscreenOutputDirectory;
        OffscreenWidth = source.OffscreenWidth;
        OffscreenHeight = source.OffscreenHeight;
        OffscreenFrameRate = source.OffscreenFrameRate;
        OffscreenEncoder = source.OffscreenEncoder;
        OffscreenVideoQuality = source.OffscreenVideoQuality;
        OffscreenVideoBitrateKbps = source.OffscreenVideoBitrateKbps;
        OffscreenCaptureDirectorAudio = source.OffscreenCaptureDirectorAudio;
        OffscreenCaptureVoiceModAudio = source.OffscreenCaptureVoiceModAudio;
        OffscreenAudioAtPlayer = source.OffscreenAudioAtPlayer;
        OffscreenMuteOtherObsAudio = source.OffscreenMuteOtherObsAudio;
        OffscreenDynamicLights = source.OffscreenDynamicLights;
        OffscreenUseIndependentPlayerRenderer = source.OffscreenUseIndependentPlayerRenderer;
        DeleteIntermediateAudio = source.DeleteIntermediateAudio;
        NativeCaptureGameAudio = source.NativeCaptureGameAudio;
        NativeGameAudioDevice = source.NativeGameAudioDevice;
        NativeGameAudioVolume = source.NativeGameAudioVolume;
        NativeCaptureMicrophone = source.NativeCaptureMicrophone;
        NativeMicrophoneDevice = source.NativeMicrophoneDevice;
        NativeMicrophoneVolume = source.NativeMicrophoneVolume;
        NativeAudioSampleRate = source.NativeAudioSampleRate;
        NativeAudioChannels = source.NativeAudioChannels;
        ObsWebSocketUrl = source.ObsWebSocketUrl;
        ObsWebSocketPassword = source.ObsWebSocketPassword;
        LockInputWhileRecording = source.LockInputWhileRecording;
        RecordReplayWithVideo = source.RecordReplayWithVideo;
        AutoRecordReplay = source.AutoRecordReplay;
        ReplaySegmentMinutes = source.ReplaySegmentMinutes;
        ReplaySegmentDefaultApplied = source.ReplaySegmentDefaultApplied;
        ReplayCompression = source.ReplayCompression;
        ReplayQuickMode = source.ReplayQuickMode;
        ReplayUseDedicatedRenderer = source.ReplayUseDedicatedRenderer;
        ReplaySampleRate = source.ReplaySampleRate;
        ReplayMaxActors = source.ReplayMaxActors;
        ReplayIncludeNonCreatures = source.ReplayIncludeNonCreatures;
        ReplayCaptureWorld = source.ReplayCaptureWorld;
        ReplayPauseWorld = source.ReplayPauseWorld;
        ReplaySnapshotRadiusChunks = source.ReplaySnapshotRadiusChunks;
        ReplayTerrainCapture = source.ReplayTerrainCapture;
        ReplayHideUnrecordedTerrain = source.ReplayHideUnrecordedTerrain;
        ReplayShowFarTerrain = source.ReplayShowFarTerrain;
        ReplayFoldDimensions = source.ReplayFoldDimensions;
        ReplayStartCameraAtPlayer = source.ReplayStartCameraAtPlayer;
        ReplaySeekMode = source.ReplaySeekMode;
        ReplaySeekNearRadiusChunks = source.ReplaySeekNearRadiusChunks;
        ReplayFastSeek = source.ReplayFastSeek;
        ReplaySkipFarmlandData = source.ReplaySkipFarmlandData;
        ReplayStrictSurfaceOnly = source.ReplayStrictSurfaceOnly;
        ReplayStrictSurfaceForcedVersion = source.ReplayStrictSurfaceForcedVersion;
        ReplayDebugOverlay = source.ReplayDebugOverlay;
        ReplayPlayerChunkRadius = source.ReplayPlayerChunkRadius;
        ReplaySurfaceChunksOnly = source.ReplaySurfaceChunksOnly;
        ReplayRange5020Migrated = source.ReplayRange5020Migrated;
        ReplayMaxActors512Migrated = source.ReplayMaxActors512Migrated;
        ReplaySeekCaveRadiusChunks = source.ReplaySeekCaveRadiusChunks;
        ReplaySeekDynamicScope = source.ReplaySeekDynamicScope;
        ReplayRangeBelowBlocks = source.ReplayRangeBelowBlocks;
        ReplayRangeAboveBlocks = source.ReplayRangeAboveBlocks;
        ReplayOutputDirectory = source.ReplayOutputDirectory;
        ReplayEmbedWorldIds = source.ReplayEmbedWorldIds;
        ReplayListOtherWorlds = source.ReplayListOtherWorlds;
        ReplayTheaterTeleport = source.ReplayTheaterTeleport;
        ReplayVoiceCaptureRadiusChunks = source.ReplayVoiceCaptureRadiusChunks;
        ReplayCaptureParticles = source.ReplayCaptureParticles;
        ReplayCaptureButterflies = source.ReplayCaptureButterflies;
        ReplayTrimHiddenTerrain = source.ReplayTrimHiddenTerrain;
        ReplaySeekFastMigrated = source.ReplaySeekFastMigrated;
        ReplayCaptureSounds = source.ReplayCaptureSounds;
        ReplayCaptureVoiceModAudio = source.ReplayCaptureVoiceModAudio;
        ReplayCaptureAegisVoice = source.ReplayCaptureAegisVoice;
        ReplayCaptureOwnMicrophone = source.ReplayCaptureOwnMicrophone;
        ReplayMicrophoneDevice = source.ReplayMicrophoneDevice;
        ReplayEntityStateRate = source.ReplayEntityStateRate;
        ReplayMaxWorldEvents = source.ReplayMaxWorldEvents;
        ReplayApplyWorldSnapshot = source.ReplayApplyWorldSnapshot;
        ReplaySpawnGhostActors = source.ReplaySpawnGhostActors;
        ReplayWorldOperationsPerFrame = source.ReplayWorldOperationsPerFrame;
        ReplayFreeCameraSpeed = source.ReplayFreeCameraSpeed;
        ReplayFreeCameraMouseSensitivity = source.ReplayFreeCameraMouseSensitivity;
        ReplayExportWarmupFrames = source.ReplayExportWarmupFrames;
        ReplayExportUncapFrameRate = source.ReplayExportUncapFrameRate;
        LockInputDuringReplay = source.LockInputDuringReplay;
    }

    private static double NormalizeVolume(double value)
        => double.IsFinite(value) ? Math.Clamp(value, 0d, 2d) : 1d;

    private static int NormalizeEvenDimension(int value, int fallback)
    {
        int normalized = value is >= 16 and <= 8192 ? value : fallback;
        return normalized % 2 == 0 ? normalized : normalized - 1;
    }

    private static string NormalizeFfmpegPreset(string? value)
    {
        string preset = value?.Trim().ToLowerInvariant() ?? string.Empty;
        return preset is "ultrafast" or "superfast" or "veryfast" or "faster" or "fast"
            or "medium" or "slow" or "slower" or "veryslow"
                ? preset
                : "medium";
    }

    private static string NormalizeColorCode(string? value)
    {
        string code = value?.Trim().TrimStart('#') ?? string.Empty;
        if (code.Length == 3 && code.All(Uri.IsHexDigit))
        {
            code = string.Concat(code.Select(character => new string(character, 2)));
        }
        return code.Length == 6 && code.All(Uri.IsHexDigit)
            ? "#" + code.ToUpperInvariant()
            : "#00FF00";
    }
}

public enum DirectorReplaySeekMode
{
    /// <summary>Only blocks that changed between the two times are redone; nearby chunks first, the rest in the background.</summary>
    Fast,
    /// <summary>Like Fast, but chunks far from the camera are only redone when the camera comes close.</summary>
    NearOnly,
    /// <summary>Every recorded chunk is rebuilt before playback resumes (old behaviour, slow on big recordings).</summary>
    Full
}

public enum DirectorReplayTerrainCapture
{
    /// <summary>Chunks within the snapshot radius of the player and camera.</summary>
    Radius,
    /// <summary>Every chunk the server sends within its approved view distance.</summary>
    ViewDistance
}

public enum DirectorRecordingBackend
{
    ObsWebSocket
}

public enum DirectorRecordingContainer
{
    Mp4
}

public enum DirectorLiveOffscreenBackend
{
    Obs,
    Ffmpeg
}

public enum DirectorOffscreenEncoder
{
    Auto,
    NvidiaNvenc,
    IntelQuickSync,
    AmdAmf,
    Libx264
}
