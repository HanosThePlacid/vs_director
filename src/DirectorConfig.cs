namespace VSDirector;

public sealed class DirectorConfig
{
    // Hides the in-game HUD; an open Director workspace still renders in either input mode.
    public bool HideHudOnCamera { get; set; } = true;

    public bool LockPlayerInput { get; set; } = true;

    public bool ShowSwitchNotifications { get; set; } = true;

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
    public int ReplaySegmentMinutes { get; set; }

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

    // Locked weapon shots with Ricochet guns (blocks; tilt in degrees).
    public double GunCameraLongPast { get; set; } = -0.135d;

    public double GunCameraLongSide { get; set; } = 0.095d;

    public double GunCameraLongHeight { get; set; } = 0.055d;

    public double GunCameraSidearmPast { get; set; } = -0.09d;

    public double GunCameraSidearmSide { get; set; } = 0.1d;

    public double GunCameraSidearmHeight { get; set; } = 0.115d;

    public double GunCameraSidearmTopTilt { get; set; } = 30d;

    public double GunCameraFovShift { get; set; } = 0.002d;

    public double GunCamera90LongPast { get; set; } = -0.165d;

    public double GunCamera90LongSide { get; set; } = 0.115d;

    public double GunCamera90LongHeight { get; set; } = 0.06d;

    public double GunCamera90SidearmPast { get; set; } = -0.15d;

    public double GunCamera90SidearmSide { get; set; } = 0.17d;

    public double GunCamera90SidearmHeight { get; set; } = 0.02d;

    public double GunCamera90SidearmTopTilt { get; set; } = 40d;

    public double GunCamera115LongPast { get; set; } = -0.18d;

    public double GunCamera115LongSide { get; set; } = 0.13d;

    public double GunCamera115LongHeight { get; set; } = 0.06d;

    public double GunCamera115SidearmPast { get; set; } = -0.12d;

    public double GunCamera115SidearmSide { get; set; } = 0.1d;

    public double GunCamera115SidearmHeight { get; set; } = 0.22d;

    public double GunCamera115SidearmTopTilt { get; set; } = 30.035d;

    // Locked to blade (side) gun sets; the GunCamera/GunCamera90/GunCamera115 sets are locked on top.
    public double GunCameraBlade40LongPast { get; set; } = -0.07d;

    public double GunCameraBlade40LongSide { get; set; } = 0.05d;

    public double GunCameraBlade40LongHeight { get; set; } = 0.06d;

    public double GunCameraBlade40SidearmPast { get; set; } = -0.07d;

    public double GunCameraBlade40SidearmSide { get; set; } = 0.045d;

    public double GunCameraBlade40SidearmHeight { get; set; } = 0.2d;

    public double GunCameraBlade40SidearmTopTilt { get; set; } = -5d;

    public double GunCameraBlade90LongPast { get; set; } = 0.12d;

    public double GunCameraBlade90LongSide { get; set; } = 0.1d;

    public double GunCameraBlade90LongHeight { get; set; } = 0.06d;

    public double GunCameraBlade90SidearmPast { get; set; } = -0.12d;

    public double GunCameraBlade90SidearmSide { get; set; } = 0.1d;

    public double GunCameraBlade90SidearmHeight { get; set; } = -0.01d;

    public double GunCameraBlade90SidearmTopTilt { get; set; } = 0d;

    public double GunCameraBlade115LongPast { get; set; } = 0.1d;

    public double GunCameraBlade115LongSide { get; set; } = 0.1d;

    public double GunCameraBlade115LongHeight { get; set; } = 0.06d;

    public double GunCameraBlade115SidearmPast { get; set; } = -0.17d;

    public double GunCameraBlade115SidearmSide { get; set; } = 0.1d;

    public double GunCameraBlade115SidearmHeight { get; set; } = -0.01d;

    public double GunCameraBlade115SidearmTopTilt { get; set; } = 0d;

    // Locked to blade: turn the camera left/right (degrees).
    public double GunCameraBlade40LongYaw { get; set; }

    public double GunCameraBlade40SidearmYaw { get; set; }

    public double GunCameraBlade90LongYaw { get; set; }

    public double GunCameraBlade90SidearmYaw { get; set; }

    public double GunCameraBlade115LongYaw { get; set; }

    public double GunCameraBlade115SidearmYaw { get; set; }

    /// <summary>Set once the old FOV-shift was folded into the FOV 40 values.</summary>
    public bool GunCameraFov40Migrated { get; set; } = true;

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
        GunCameraLongPast = double.IsFinite(GunCameraLongPast) ? Math.Clamp(GunCameraLongPast, -2d, 2d) : -0.135d;
        GunCameraLongSide = double.IsFinite(GunCameraLongSide) ? Math.Clamp(GunCameraLongSide, -2d, 2d) : 0.095d;
        GunCameraLongHeight = double.IsFinite(GunCameraLongHeight) ? Math.Clamp(GunCameraLongHeight, -2d, 2d) : 0.055d;
        GunCameraSidearmPast = double.IsFinite(GunCameraSidearmPast) ? Math.Clamp(GunCameraSidearmPast, -2d, 2d) : -0.09d;
        GunCameraSidearmSide = double.IsFinite(GunCameraSidearmSide) ? Math.Clamp(GunCameraSidearmSide, -2d, 2d) : 0.1d;
        GunCameraSidearmHeight = double.IsFinite(GunCameraSidearmHeight) ? Math.Clamp(GunCameraSidearmHeight, -2d, 2d) : 0.115d;
        GunCameraSidearmTopTilt = double.IsFinite(GunCameraSidearmTopTilt) ? Math.Clamp(GunCameraSidearmTopTilt, -45d, 45d) : 30d;
        GunCameraFovShift = double.IsFinite(GunCameraFovShift) ? Math.Clamp(GunCameraFovShift, -2d, 2d) : 0.002d;
        GunCamera90LongPast = double.IsFinite(GunCamera90LongPast) ? Math.Clamp(GunCamera90LongPast, -2d, 2d) : -0.165d;
        GunCamera90LongSide = double.IsFinite(GunCamera90LongSide) ? Math.Clamp(GunCamera90LongSide, -2d, 2d) : 0.115d;
        GunCamera90LongHeight = double.IsFinite(GunCamera90LongHeight) ? Math.Clamp(GunCamera90LongHeight, -2d, 2d) : 0.06d;
        GunCamera90SidearmPast = double.IsFinite(GunCamera90SidearmPast) ? Math.Clamp(GunCamera90SidearmPast, -2d, 2d) : -0.15d;
        GunCamera90SidearmSide = double.IsFinite(GunCamera90SidearmSide) ? Math.Clamp(GunCamera90SidearmSide, -2d, 2d) : 0.17d;
        GunCamera90SidearmHeight = double.IsFinite(GunCamera90SidearmHeight) ? Math.Clamp(GunCamera90SidearmHeight, -2d, 2d) : 0.02d;
        GunCamera90SidearmTopTilt = double.IsFinite(GunCamera90SidearmTopTilt) ? Math.Clamp(GunCamera90SidearmTopTilt, -45d, 45d) : 40d;
        GunCamera115LongPast = double.IsFinite(GunCamera115LongPast) ? Math.Clamp(GunCamera115LongPast, -2d, 2d) : -0.18d;
        GunCamera115LongSide = double.IsFinite(GunCamera115LongSide) ? Math.Clamp(GunCamera115LongSide, -2d, 2d) : 0.13d;
        GunCamera115LongHeight = double.IsFinite(GunCamera115LongHeight) ? Math.Clamp(GunCamera115LongHeight, -2d, 2d) : 0.06d;
        GunCamera115SidearmPast = double.IsFinite(GunCamera115SidearmPast) ? Math.Clamp(GunCamera115SidearmPast, -2d, 2d) : -0.12d;
        GunCamera115SidearmSide = double.IsFinite(GunCamera115SidearmSide) ? Math.Clamp(GunCamera115SidearmSide, -2d, 2d) : 0.1d;
        GunCamera115SidearmHeight = double.IsFinite(GunCamera115SidearmHeight) ? Math.Clamp(GunCamera115SidearmHeight, -2d, 2d) : 0.22d;
        GunCamera115SidearmTopTilt = double.IsFinite(GunCamera115SidearmTopTilt) ? Math.Clamp(GunCamera115SidearmTopTilt, -45d, 45d) : 30.035d;
        GunCameraBlade40LongPast = double.IsFinite(GunCameraBlade40LongPast) ? Math.Clamp(GunCameraBlade40LongPast, -2d, 2d) : -0.07d;
        GunCameraBlade40LongSide = double.IsFinite(GunCameraBlade40LongSide) ? Math.Clamp(GunCameraBlade40LongSide, -2d, 2d) : 0.05d;
        GunCameraBlade40LongHeight = double.IsFinite(GunCameraBlade40LongHeight) ? Math.Clamp(GunCameraBlade40LongHeight, -2d, 2d) : 0.06d;
        GunCameraBlade40SidearmPast = double.IsFinite(GunCameraBlade40SidearmPast) ? Math.Clamp(GunCameraBlade40SidearmPast, -2d, 2d) : -0.07d;
        GunCameraBlade40SidearmSide = double.IsFinite(GunCameraBlade40SidearmSide) ? Math.Clamp(GunCameraBlade40SidearmSide, -2d, 2d) : 0.045d;
        GunCameraBlade40SidearmHeight = double.IsFinite(GunCameraBlade40SidearmHeight) ? Math.Clamp(GunCameraBlade40SidearmHeight, -2d, 2d) : 0.2d;
        GunCameraBlade40SidearmTopTilt = double.IsFinite(GunCameraBlade40SidearmTopTilt) ? Math.Clamp(GunCameraBlade40SidearmTopTilt, -45d, 45d) : -5d;
        GunCameraBlade90LongPast = double.IsFinite(GunCameraBlade90LongPast) ? Math.Clamp(GunCameraBlade90LongPast, -2d, 2d) : 0.12d;
        GunCameraBlade90LongSide = double.IsFinite(GunCameraBlade90LongSide) ? Math.Clamp(GunCameraBlade90LongSide, -2d, 2d) : 0.1d;
        GunCameraBlade90LongHeight = double.IsFinite(GunCameraBlade90LongHeight) ? Math.Clamp(GunCameraBlade90LongHeight, -2d, 2d) : 0.06d;
        GunCameraBlade90SidearmPast = double.IsFinite(GunCameraBlade90SidearmPast) ? Math.Clamp(GunCameraBlade90SidearmPast, -2d, 2d) : -0.12d;
        GunCameraBlade90SidearmSide = double.IsFinite(GunCameraBlade90SidearmSide) ? Math.Clamp(GunCameraBlade90SidearmSide, -2d, 2d) : 0.1d;
        GunCameraBlade90SidearmHeight = double.IsFinite(GunCameraBlade90SidearmHeight) ? Math.Clamp(GunCameraBlade90SidearmHeight, -2d, 2d) : -0.01d;
        GunCameraBlade90SidearmTopTilt = double.IsFinite(GunCameraBlade90SidearmTopTilt) ? Math.Clamp(GunCameraBlade90SidearmTopTilt, -45d, 45d) : 0d;
        GunCameraBlade115LongPast = double.IsFinite(GunCameraBlade115LongPast) ? Math.Clamp(GunCameraBlade115LongPast, -2d, 2d) : 0.1d;
        GunCameraBlade115LongSide = double.IsFinite(GunCameraBlade115LongSide) ? Math.Clamp(GunCameraBlade115LongSide, -2d, 2d) : 0.1d;
        GunCameraBlade115LongHeight = double.IsFinite(GunCameraBlade115LongHeight) ? Math.Clamp(GunCameraBlade115LongHeight, -2d, 2d) : 0.06d;
        GunCameraBlade115SidearmPast = double.IsFinite(GunCameraBlade115SidearmPast) ? Math.Clamp(GunCameraBlade115SidearmPast, -2d, 2d) : -0.17d;
        GunCameraBlade115SidearmSide = double.IsFinite(GunCameraBlade115SidearmSide) ? Math.Clamp(GunCameraBlade115SidearmSide, -2d, 2d) : 0.1d;
        GunCameraBlade115SidearmHeight = double.IsFinite(GunCameraBlade115SidearmHeight) ? Math.Clamp(GunCameraBlade115SidearmHeight, -2d, 2d) : -0.01d;
        GunCameraBlade115SidearmTopTilt = double.IsFinite(GunCameraBlade115SidearmTopTilt) ? Math.Clamp(GunCameraBlade115SidearmTopTilt, -45d, 45d) : 0d;
        GunCameraBlade40LongYaw = double.IsFinite(GunCameraBlade40LongYaw) ? Math.Clamp(GunCameraBlade40LongYaw, -90d, 90d) : 0d;
        GunCameraBlade40SidearmYaw = double.IsFinite(GunCameraBlade40SidearmYaw) ? Math.Clamp(GunCameraBlade40SidearmYaw, -90d, 90d) : 0d;
        GunCameraBlade90LongYaw = double.IsFinite(GunCameraBlade90LongYaw) ? Math.Clamp(GunCameraBlade90LongYaw, -90d, 90d) : 0d;
        GunCameraBlade90SidearmYaw = double.IsFinite(GunCameraBlade90SidearmYaw) ? Math.Clamp(GunCameraBlade90SidearmYaw, -90d, 90d) : 0d;
        GunCameraBlade115LongYaw = double.IsFinite(GunCameraBlade115LongYaw) ? Math.Clamp(GunCameraBlade115LongYaw, -90d, 90d) : 0d;
        GunCameraBlade115SidearmYaw = double.IsFinite(GunCameraBlade115SidearmYaw) ? Math.Clamp(GunCameraBlade115SidearmYaw, -90d, 90d) : 0d;
        if (!ReplaySeekFastMigrated)
        {
            ReplaySeekMode = DirectorReplaySeekMode.Fast;
            ReplaySeekFastMigrated = true;
        }
        if (!GunCameraFov40Migrated)
        {
            // The unprefixed values were tuned at FOV 40 with a per-degree shift added on top; keep that look.
            double shift = 50d * (double.IsFinite(GunCameraFovShift) ? GunCameraFovShift : 0.002d);
            GunCameraLongPast += shift;
            GunCameraSidearmPast += shift;
            GunCameraFov40Migrated = true;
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
        GunCameraLongPast = source.GunCameraLongPast;
        GunCameraLongSide = source.GunCameraLongSide;
        GunCameraLongHeight = source.GunCameraLongHeight;
        GunCameraSidearmPast = source.GunCameraSidearmPast;
        GunCameraSidearmSide = source.GunCameraSidearmSide;
        GunCameraSidearmHeight = source.GunCameraSidearmHeight;
        GunCameraSidearmTopTilt = source.GunCameraSidearmTopTilt;
        GunCameraFovShift = source.GunCameraFovShift;
        GunCamera90LongPast = source.GunCamera90LongPast;
        GunCamera90LongSide = source.GunCamera90LongSide;
        GunCamera90LongHeight = source.GunCamera90LongHeight;
        GunCamera90SidearmPast = source.GunCamera90SidearmPast;
        GunCamera90SidearmSide = source.GunCamera90SidearmSide;
        GunCamera90SidearmHeight = source.GunCamera90SidearmHeight;
        GunCamera90SidearmTopTilt = source.GunCamera90SidearmTopTilt;
        GunCamera115LongPast = source.GunCamera115LongPast;
        GunCamera115LongSide = source.GunCamera115LongSide;
        GunCamera115LongHeight = source.GunCamera115LongHeight;
        GunCamera115SidearmPast = source.GunCamera115SidearmPast;
        GunCamera115SidearmSide = source.GunCamera115SidearmSide;
        GunCamera115SidearmHeight = source.GunCamera115SidearmHeight;
        GunCamera115SidearmTopTilt = source.GunCamera115SidearmTopTilt;
        GunCameraFov40Migrated = source.GunCameraFov40Migrated;
        ReplaySeekFastMigrated = source.ReplaySeekFastMigrated;
        GunCameraBlade40LongYaw = source.GunCameraBlade40LongYaw;
        GunCameraBlade40SidearmYaw = source.GunCameraBlade40SidearmYaw;
        GunCameraBlade90LongYaw = source.GunCameraBlade90LongYaw;
        GunCameraBlade90SidearmYaw = source.GunCameraBlade90SidearmYaw;
        GunCameraBlade115LongYaw = source.GunCameraBlade115LongYaw;
        GunCameraBlade115SidearmYaw = source.GunCameraBlade115SidearmYaw;
        GunCameraBlade40LongPast = source.GunCameraBlade40LongPast;
        GunCameraBlade40LongSide = source.GunCameraBlade40LongSide;
        GunCameraBlade40LongHeight = source.GunCameraBlade40LongHeight;
        GunCameraBlade40SidearmPast = source.GunCameraBlade40SidearmPast;
        GunCameraBlade40SidearmSide = source.GunCameraBlade40SidearmSide;
        GunCameraBlade40SidearmHeight = source.GunCameraBlade40SidearmHeight;
        GunCameraBlade40SidearmTopTilt = source.GunCameraBlade40SidearmTopTilt;
        GunCameraBlade90LongPast = source.GunCameraBlade90LongPast;
        GunCameraBlade90LongSide = source.GunCameraBlade90LongSide;
        GunCameraBlade90LongHeight = source.GunCameraBlade90LongHeight;
        GunCameraBlade90SidearmPast = source.GunCameraBlade90SidearmPast;
        GunCameraBlade90SidearmSide = source.GunCameraBlade90SidearmSide;
        GunCameraBlade90SidearmHeight = source.GunCameraBlade90SidearmHeight;
        GunCameraBlade90SidearmTopTilt = source.GunCameraBlade90SidearmTopTilt;
        GunCameraBlade115LongPast = source.GunCameraBlade115LongPast;
        GunCameraBlade115LongSide = source.GunCameraBlade115LongSide;
        GunCameraBlade115LongHeight = source.GunCameraBlade115LongHeight;
        GunCameraBlade115SidearmPast = source.GunCameraBlade115SidearmPast;
        GunCameraBlade115SidearmSide = source.GunCameraBlade115SidearmSide;
        GunCameraBlade115SidearmHeight = source.GunCameraBlade115SidearmHeight;
        GunCameraBlade115SidearmTopTilt = source.GunCameraBlade115SidearmTopTilt;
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
