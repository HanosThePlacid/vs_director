using VSDirector.Compatibility;
using System.IO;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using VSDirector.Data;
using VSDirector.Recording;
using VSDirector.Rendering;
using VSDirector.Runtime;

namespace VSDirector.Replay;

internal readonly record struct DirectorReplayActorPathSource(
    string ActorKey,
    string DisplayName,
    string PlayerUid,
    long EntityId,
    string EntityCode,
    int SampleCount,
    bool IsPlayer);

/// <summary>
/// Runtime information for a replay entity that can be selected in the game
/// viewport. The Entity reference is always the replay binding (a ghost when
/// the live world actor has been isolated), never an arbitrary live entity.
/// </summary>
internal readonly record struct DirectorReplayEntityInfo(
    string ActorKey,
    string DisplayName,
    string PlayerUid,
    long EntityId,
    long ReplayEntityId,
    string EntityCode,
    bool IsPlayer,
    bool IsCreature,
    bool IsGhost,
    Entity Entity);

internal readonly record struct DirectorReplayPreloadEditorState(
    int CenterChunkX,
    int CenterChunkZ,
    int Dimension,
    DirectorReplayPreloadPlan Plan,
    IReadOnlyList<DirectorReplayPreloadColumn> IncludedColumns,
    IReadOnlyList<DirectorReplayPreloadColumn> ExcludedColumns);

internal sealed partial class DirectorReplayManager : IDisposable
{
    private const double TimeEpsilon = 0.000001d;
    private const int PendingBlockChangesPerTick = 64;
    private const int EntityStateCapturesPerTick = 8;
    private const int BlockEntityChunksPerTick = 16;
    private const int PlaybackActorsPerFrame = 8;
    private const int IndependentActorLimitForDenseReplay = 64;
    private const int MaxReplayAnimationUpdatesPerFrame = 16;
    private const int DefaultReplayEquipmentSlots = 15;
    private const int DefaultReplayBackpackSlots = 4;
    private const int MaxParticleEventsPerPlaybackFrame = 128;
    private const int MaxReplayParticles = 2048;
    private const int ReservedPriorityReplayParticles = 512;
    // The dedicated renderer owns a separate pool.  Its larger budget is
    // deliberately scoped to the opt-in path so the proven preview defaults
    // remain unchanged.
    private const int DedicatedMaxParticleEventsPerPlaybackFrame = 512;
    private const int DedicatedMaxReplayParticles = 12288;
    private const int DedicatedReservedPriorityReplayParticles = 2048;
    private const double DedicatedParticlePlaybackWorkBudgetMilliseconds = 4d;
    private const double DedicatedMaxParticlePlaybackAgeSeconds = 0.5d;
    private const float MaxPlaybackFrameDeltaSeconds = 0.1f;
    private const double PlaybackActorWorkBudgetMilliseconds = 4d;
    private const double ParticlePlaybackWorkBudgetMilliseconds = 2d;
    private const double MaxParticlePlaybackAgeSeconds = 0.25d;
    private const int PlaybackReadyRadiusChunks = 0;
    // A replay recorded in a dimension that cannot be observed here waits for
    // chunks that will never load. Never let that wedge the loading panel.
    private const long PlaybackChunkWaitTimeoutMs = 30_000L;
    // During playback, stop waiting for a terrain area that has not arrived by then.
    private const long PlaybackChunkWindowGiveUpMs = 15_000L;
    private readonly HashSet<(int Dimension, int X, int Z)> unreachableChunkWindows = new();
    private readonly Dictionary<(int Dimension, int X, int Z), long> chunkWindowWaitStartedMs = new();
    // Mid-playback terrain wait, shown in the progress overlay so a long wait does not look frozen.
    private (int Ready, int Total) bufferingChunkCounts;
    private long playbackChunkBufferingStartedMs;
    private bool unreachableTerrainNoticeShown;
    // Add a small window when a detached camera moves beyond the planned route.
    private const int PlaybackPreloadWindowRadiusChunks = 1;
    // Keep integrated-server ticks responsive while a replay baseline is
    // applied.  Large batches can trip the host watchdog even though the
    // work is technically spread across frames.
    private const double DefaultReplayPrerollSeconds = 0.5d;
    private const int DefaultExportWarmupFrames = 1;
    internal const long ActionPreviewGhostEntityId = long.MinValue + 8192L;
    private const string FallingBlockEntityType = "Vintagestory.GameContent.EntityBlockFalling";
    private static readonly FieldInfo? EntityRenderersField = typeof(ClientMain).GetField(
        "EntityRenderers",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ParticleManagerField = typeof(ClientMain).GetField(
        "particleManager",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ParticleSystemField = typeof(ParticleManager).GetField(
        "particleSystem",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? MainThreadParticlePoolsField = typeof(SystemRenderParticles).GetField(
        "mainthreadpools",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly FieldInfo? ParticlePhysicsField = typeof(ParticlePoolQuads).GetField(
        "partPhysics",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo? MountedOnProperty = typeof(EntityAgent).GetProperty(
        nameof(EntityAgent.MountedOn),
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo? MountedOnSetter = MountedOnProperty?.GetSetMethod(nonPublic: true);

    [ThreadStatic]
    private static DirectorReplayManager? dedicatedAnimationWarmupOwner;

    [ThreadStatic]
    private static Entity? dedicatedAnimationWarmupEntity;

    private readonly ICoreClientAPI capi;
    private readonly ClientMain game;
    private readonly DirectorConfig config;
    private readonly DirectorCameraController controller;
    private readonly Action<bool> inputLockHandler;
    private readonly DirectorReplayMultiTrackExporter exporter;
    private readonly object independentVoiceExportGate = new();
    private ObsReplayExportSession? obsExport;
    private DirectorReplayStore? store;
    private DirectorReplayDocument? recording;
    private Dictionary<string, DirectorReplayActorTrack>? recordingActors;
    private readonly Dictionary<long, RecordingActorBinding> recordingEntityActors = new();
    private readonly Dictionary<string, string> recordingReusableActorTypes = new(StringComparer.Ordinal);
    private HashSet<string> recordingVisibleActors = new(StringComparer.Ordinal);
    private Dictionary<BlockKey, CachedBlockEntity> recordingBlockEntities = new();
    private Dictionary<BlockKey, CachedBlockState> recordingBlockStates = new();
    private readonly ConditionalWeakTable<object, ReplayLoadedSoundMarker> replayLoadedSounds = new();
    private readonly List<WeakReference<ILoadedSound>> replayLoadedSoundReferences = new();
    private readonly object soundCaptureSync = new();
    private readonly DirectorReplayVoiceTimestampTimeline voiceCaptureTimeline = new();
    private readonly HashSet<string> recordedVoiceSpeakers = new(StringComparer.Ordinal);
    private Guid voiceTrackRecordingId;
    private long nextReplayLoadedSoundId;
    private HashSet<BlockKey> pendingBlockChanges = new();
    private HashSet<BlockKey> pausedBlockChanges = new();
    private readonly Queue<PausedBlockResyncBatch> pausedBlockResyncBatches = new();
    private Dictionary<ChunkKey, DirectorReplayChunkSnapshot> recordingSnapshotChunks = new();
    private ChunkKey? decodedSnapshotChunkKey;
    private int[]? decodedSnapshotSolid;
    private int[]? decodedSnapshotFluid;
    private readonly Queue<long> pendingEntityStateCaptures = new();
    private BlockEntityCaptureRound? pendingBlockEntityCapture;
    private readonly HashSet<long> replayGhostIds = new();
    private readonly HashSet<long> replayThirdPersonIds = new();
    private readonly Dictionary<string, Func<IParticlePropertiesProvider?>> replayParticleProviderFactories =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> replayParticleFailureWarnings = new(StringComparer.Ordinal);
    private readonly Dictionary<Entity, SavedEntityVisibility> suppressedLiveEntities =
        new(ReferenceEqualityComparer.Instance);
    private readonly DirectorReplayParticleFrameClock<ParticlePoolQuads> replayParticleFrameClock = new();
    private readonly DirectorDedicatedReplayRenderer dedicatedReplayRenderer;
    private readonly DirectorReplayVisualEnvironmentController visualEnvironment;
    private readonly DirectorSingleplayerReplaySuspension singleplayerWorldSuspension;
    private long nextTerrainCheckMs;
    private bool waitingForTerrain;
    private long lastTerrainProgressMs;
    private int lastMissingTerrainColumns = -1;
    private bool terrainTimedOut;
    private readonly Dictionary<long, ReplayRenderedPose> renderedCapturePoses = new();
    private readonly object particleCaptureSync = new();
    private object? visualCalendar;
    private MethodInfo? visualCalendarUpdateMethod;
    private bool visualCalendarRefreshFailureLogged;
    private readonly Dictionary<double, HashSet<DirectorReplayParticleEvent>> capturedParticles = new();
    private double recordingElapsedSeconds;
    private double recordingAccumulator;
    private double entityStateAccumulator;
    private bool recordingPaused;
    // Terrain is captured once at recording start. Keep track of every other
    // dimension the player visits so its blocks can be captured too.
    private readonly HashSet<int> capturedWorldDimensions = new();
    private int recordingDimension;
    private double recordingDimensionChangedAt;
    private LiveActionCapture? liveActionCapture;
    private ActorBinding? actionPreviewBinding;
    private readonly Dictionary<string, ActorBinding> actionWorkflowPreviewBindings =
        new(StringComparer.Ordinal);
    private readonly Dictionary<Entity, string> actionWorkflowRecordingGhosts =
        new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Entity> actionWorkflowRecordingExcludedEntities =
        new(ReferenceEqualityComparer.Instance);
    private bool actionPreviewWorldVisible = true;
    private double actionPreviewDefaultDistance = 4d;
    private double actionPreviewDistance = 4d;
    private double actionPreviewYawOffset;
    private PendingReplaySave? pendingSave;
    private bool CaptureWorld => config.ReplayCaptureWorld;
    private bool CaptureParticles => config.ReplayCaptureParticles;
    private bool CaptureSounds => config.ReplayCaptureSounds;
    internal bool IsVoiceRecording => recording is not null && CaptureVoice;
    private bool CaptureVoice => config.ReplayCaptureVoiceModAudio;
    private int CaptureMaxActors => config.ReplayMaxActors;
    private volatile Playback? playback;
    private CancellationTokenSource? independentVoiceExportCancellation;
    private bool independentVoiceExportActive;
    private string independentVoiceExportStatus = "idle";
    private string independentVoiceExportError = string.Empty;
    private string independentVoiceExportDirectory = string.Empty;
    private string independentVoiceExportOutputFile = string.Empty;
    private int independentVoiceExportTrackCount;
    private PendingReplayLoad? pendingLoad;
    internal System.Func<bool>? CanPreloadRemoteTerrain { private get; set; }

    /// <summary>True when this player may not see underground (server running VS Director, no privilege).</summary>
    internal System.Func<bool>? RestrictUnderground { private get; set; }
    private DirectorReplayPreloadPlan? lastRoute, lastStreamingPlan;
    private List<DirectorReplayPreloadColumn>? lastObservationCenters;
    private int lastObservationRadius = -1;
    private List<DirectorReplayPreloadColumn> lastPlayerCenters = new();
    private int lastPlayerRadius = -1;

    // Dynamic world scope: underground the rebuilt area shrinks to a few chunks and the
    // camera's own height layers. Switches only after the state held for a second.
    private bool scopeUnderground;
    private long scopePendingSince = -1;
    private (int Min, int Max)? scopeChunkY;

    /// <summary>Radius (chunks) of the area rebuilt first after a jump, and the height layers when underground.</summary>
    private int UpdateWorldScope(DirectorReplayDocument document, double timeSeconds)
    {
        // Near only limits terrain horizontally (X/Z) only: every height layer in the radius is restored.
        if (!config.ReplaySeekDynamicScope || config.ReplaySeekMode == DirectorReplaySeekMode.NearOnly
            || !controller.IsActive || controller.CurrentPose is not { } pose)
        {
            scopeUnderground = false; scopePendingSince = -1; scopeChunkY = null;
            return Math.Max(PlaybackPreloadWindowRadiusChunks, config.ReplaySeekNearRadiusChunks);
        }
        bool under = IsUnderground(pose.X, pose.Y, pose.Z, pose.Dimension);
        long now = capi.World.ElapsedMilliseconds;
        if (under != scopeUnderground)
        {
            if (scopePendingSince < 0) scopePendingSince = now;
            if (now - scopePendingSince >= 1000) { scopeUnderground = under; scopePendingSince = -1; }
        }
        else scopePendingSince = -1;
        if (!scopeUnderground)
        {
            scopeChunkY = null;
            return Math.Max(PlaybackPreloadWindowRadiusChunks, config.ReplaySeekNearRadiusChunks);
        }
        int cameraY = (int)Math.Floor(pose.Y / GlobalConstants.ChunkSize);
        int min = cameraY - 1, max = cameraY + 1;
        if (DirectorReplayAnchorSelector.TrySelect(document, Math.Clamp(timeSeconds, 0d, document.DurationSeconds),
                capi.World.Player?.PlayerUID ?? string.Empty, out DirectorReplayAnchorPose anchor)
            && anchor.Dimension == pose.Dimension)
        {
            int anchorY = (int)Math.Floor(anchor.Y / GlobalConstants.ChunkSize);
            min = Math.Min(min, anchorY - 1); max = Math.Max(max, anchorY + 1);
        }
        scopeChunkY = (min, max);
        return config.ReplaySeekCaveRadiusChunks;
    }

    private bool IsUnderground(double x, double y, double z, int dimension)
    {
        int height = capi.World.BlockAccessor.GetRainMapHeightAt(
            new BlockPos((int)Math.Floor(x), 0, (int)Math.Floor(z), dimension));
        return height > 0 && height > y + 4d;
    }

    private void ApplyWorldScopeSettings(DirectorReplayWorldPlayback world)
    {
        // Exports never show half-restored far terrain: they always rebuild everything.
        world.SeekMode = IsExporting ? DirectorReplaySeekMode.Full : config.ReplaySeekMode;
        world.SkipBuriedBoxes = !IsExporting && config.ReplaySurfaceChunksOnly;
        world.FastSeek = !IsExporting && config.ReplayFastSeek;
        world.SkipFarmlandData = !IsExporting && config.ReplaySkipFarmlandData;
        world.StrictSurfaceOnly = !IsExporting && config.ReplayStrictSurfaceOnly;
        world.SetObservationChunkY(IsExporting ? null : scopeChunkY);
    }
    private DirectorReplayPreloadColumn? pendingCameraColumn;

    /// <summary>Position of the recording player (or the recording center) at a replay time.</summary>
    internal bool TryGetReplayAnchor(double timeSeconds, out DirectorReplayAnchorPose pose)
    {
        pose = default;
        return playback is { } active && DirectorReplayAnchorSelector.TrySelect(
            active.Document,
            Math.Clamp(timeSeconds, 0d, active.Document.DurationSeconds),
            capi.World.Player?.PlayerUID ?? string.Empty,
            out pose);
    }

    internal bool CanPresentCameraPose(CameraPreset pose)
    {
        if (playback is not { } active || !PreloadsRemoteTerrain(active.Document)) return true;
        var column = new DirectorReplayPreloadColumn((int)Math.Floor(pose.X / 32d), (int)Math.Floor(pose.Z / 32d), pose.Dimension);
        if (column.X < 0 || column.Z < 0 || column.X >= game.WorldMap.ChunkMapSizeX || column.Z >= game.WorldMap.ChunkMapSizeZ
            || active.Document.ExcludedPreloadColumns.Contains(column)) return true;
        if (IsTerrainColumnReceived(game.WorldMap, column) && active.WorldPlayback?.IsSynchronizing != true
            && active.WorldPlayback?.HasPendingColumn(column) != true)
        {
            pendingCameraColumn = null;
            return true;
        }
        pendingCameraColumn = column;
        active.WorldPlayback?.SetObservationColumns(BuildPlaybackPreloadWindow(active.Document, active.TimeSeconds, active.PreloadPlan).ObservationColumnSet);
        if (active.WorldPlayback is { } scoped) ApplyWorldScopeSettings(scoped);
        SetPlaybackChunkBuffering(true);
        return false;
    }
    private PendingPlaybackStart? pendingPlaybackStart;
    private PendingPreloadEditorLoad? pendingPreloadEditorLoad;
    private LoadedPreloadEditor? loadedPreloadEditor;
    private string playbackLoadError = string.Empty;
    private bool playbackChunkBuffering;
    private bool replayLoadOverlayVisible;
    private volatile bool applyingReplayState;
    private bool replayAllowsOffscreenActorRendering;
    private long hiddenTrackedReplayEntityId;
    private bool disposed;
    private long replayAnimationFrame;
    // Reused on the render thread so dense replays do not allocate a request
    // list and a hash set on every frame.
    private readonly List<DirectorReplayActorSchedulingRequest> replayActorSchedulingRequests = new();
    private readonly HashSet<int> scheduledReplayAnimationUpdates = new();

    public DirectorReplayManager(
        ICoreClientAPI capi,
        DirectorConfig config,
        DirectorCameraController controller,
        Action<bool> inputLockHandler,
        System.Func<DirectorRecordingTrack, double, (bool Success, string Error)> applyExportTrack)
    {
        this.capi = capi;
        this.config = config;
        this.controller = controller;
        this.inputLockHandler = inputLockHandler;
        game = capi.World as ClientMain
            ?? throw new InvalidOperationException("VS Director replay requires the desktop client.");
        dedicatedReplayRenderer = new DirectorDedicatedReplayRenderer(capi, game);
        visualEnvironment = new DirectorReplayVisualEnvironmentController(capi, game);
        singleplayerWorldSuspension = new DirectorSingleplayerReplaySuspension(capi, game);
        exporter = new DirectorReplayMultiTrackExporter(
            capi,
            config,
            controller,
            SeekForExport,
            () => pendingLoad is null && !IsSeekPending && playback is { } active
                && IsPlaybackObservationAreaReady(active.Document, active.TimeSeconds),
            applyExportTrack);
        capi.Event.BlockChanged += OnBlockChanged;
        capi.Event.OnEntitySpawn += OnEntitySpawn;
        capi.Event.OnEntityLoaded += OnEntityLoaded;
        capi.Event.OnEntityDespawn += OnEntityDespawn;
    }

    public bool IsRecording => recording is not null;

    /// <summary>Seconds recorded so far in the current replay (pauses excluded).</summary>
    public double RecordingElapsedSeconds => recording is null ? 0d : recordingElapsedSeconds;

    public bool IsRecordingPaused => recording is not null && recordingPaused;

    internal bool TryGetVoiceCaptureRegion(
        out DirectorVoicePosition center,
        out int radiusChunks)
    {
        DirectorReplayDocument? active = recording;
        if (active is null)
        {
            center = default;
            radiusChunks = 0;
            return false;
        }

        // Voice must follow the area the recording client currently has loaded.
        // The replay world snapshot is a fixed recording-start baseline and may
        // be much smaller than the live chunk window after the player moves.
        if (capi.World.Player?.Entity is EntityPlayer player)
        {
            center = new DirectorVoicePosition(
                player.Pos.X,
                player.Pos.Y,
                player.Pos.Z,
                player.Pos.Dimension);
            radiusChunks = Math.Clamp(config.ReplayVoiceCaptureRadiusChunks, 0, 16);
            return true;
        }

        if (controller.CurrentPose is CameraPreset camera)
        {
            center = new DirectorVoicePosition(camera.X, camera.Y, camera.Z, camera.Dimension);
            radiusChunks = Math.Clamp(config.ReplayVoiceCaptureRadiusChunks, 0, 16);
            return true;
        }

        DirectorReplayWorldSnapshot snapshot = active.WorldSnapshot;
        if (snapshot.Chunks.Count > 0)
        {
            center = new DirectorVoicePosition(
                (snapshot.CenterChunkX + 0.5d) * GlobalConstants.ChunkSize,
                0d,
                (snapshot.CenterChunkZ + 0.5d) * GlobalConstants.ChunkSize,
                snapshot.Dimension);
            radiusChunks = Math.Clamp(config.ReplayVoiceCaptureRadiusChunks, 0, 16);
            return true;
        }

        center = default;
        radiusChunks = 0;
        return false;
    }

    public bool IsLiveActionRecording => liveActionCapture is not null;

    public double LiveActionRecordingSeconds => liveActionCapture?.ElapsedSeconds ?? 0d;

    public bool IsSaving => pendingSave?.Operation.IsSaving == true;

    public bool HasPendingSave => pendingSave is not null;

    /// <summary>
    /// Set just before an automatic split starts the next part: that recording joins the same
    /// group (one entry in the replay list). Any other start begins a new group.
    /// </summary>
    internal DirectorReplaySegment? NextSegment { get; set; }

    /// <summary>The group and part of the recording in progress.</summary>
    internal DirectorReplaySegment? ActiveSegment => recording?.Segment;

    private DirectorReplaySegment TakeNextSegment()
    {
        DirectorReplaySegment next = NextSegment ?? new DirectorReplaySegment { GroupId = Guid.NewGuid(), Index = 0 };
        NextSegment = null;
        return next;
    }

    public bool HasFailedSave => pendingSave is { Operation.IsSaving: false };

    public string ReplaySaveError => pendingSave?.Error ?? string.Empty;

    public bool IsPlaying => playback is not null;

    /// <summary>
    /// Where held-item lights (lanterns, torches) are gathered from during playback: the
    /// director camera, not the live player body, which may be far from the replay.
    /// </summary>
    /// <summary>Replay ghost entities: they are not in chunk entity lists, so vanilla range searches never find them.</summary>
    internal IEnumerable<Entity> ReplayGhostEntities()
    {
        if (playback is null || capi.World is not ClientMain game) yield break;
        foreach (long id in replayGhostIds)
            if (game.LoadedEntities.TryGetValue(id, out Entity? entity)) yield return entity;
    }

    internal bool TryGetReplayLightCenter(out Vec3d center)
    {
        center = null!;
        if (playback is null || !controller.IsActive || controller.CurrentPose is not { } pose) return false;
        center = new Vec3d(pose.X, pose.Y + pose.Dimension * (double)GlobalConstants.DimensionSizeInChunks * GlobalConstants.ChunkSize, pose.Z);
        return true;
    }
    internal DirectorReplayPages? PlaybackPages => playback?.Document.Pages;
    internal IReadOnlyList<DirectorReplayVoiceFrame>? OpenTimelineVoiceView()
        => playback?.Document.Pages?.OpenVoiceView() ?? playback?.Document.VoiceFrames;
    internal object? TimelineDocumentIdentity => playback?.Document;
    internal DirectorReplayDocument? ActiveDocument => playback?.Document;
    internal bool IsWorldPlaybackActive => playback?.WorldPlayback is not null;
    internal bool IsServerRecordingWorldPlaybackActive => playback?.Document.HasHistoricalBaselines == true && playback.WorldPlayback is not null;
    internal void ObserveServerRecordingChunkLoad(int x, int y, int z)
    {
        playback?.WorldPlayback?.ObserveServerRecordingChunkLoad(x, y, z);
        if (recording is { } active)
        {
            int dimension = active.WorldSnapshot.Dimension;
            var key = new ChunkKey(x, y - dimension * GlobalConstants.DimensionSizeInChunks, z, dimension);
            if (WithinObservedCaptureWorld(active, new BlockPos(key.X * 32, key.Y * 32, key.Z * 32, dimension)))
                CaptureRecordingChunk(key);
        }
    }

    internal bool IsReplayBlockEntity(BlockEntity blockEntity)
        => playback?.WorldPlayback?.IsReplayBlockEntity(blockEntity) == true;

    internal void SetHiddenTrackedReplayEntity(long entityId)
        => hiddenTrackedReplayEntityId = entityId;

    /// <summary>
    /// True only while the currently loaded replay owns the experimental
    /// renderer.  The setting is sampled when playback starts; changing it
    /// while a replay is running takes effect on the next replay.
    /// </summary>
    public bool IsDedicatedRendererActive => dedicatedReplayRenderer.IsActive;

    internal long DedicatedReplayAnimationFrame => replayAnimationFrame;

    internal int DedicatedReplayAnimationWarmupBudget
        => playback is { } active && dedicatedReplayRenderer.IsActive
            ? DirectorReplayActorSchedulingPolicy.ResolveWarmupBudget(
                active.DedicatedAnimationBudget)
            : 0;

    internal Entity? ActionPreviewEntity => actionPreviewBinding?.Entity;

    internal IReadOnlyList<Entity> ReplayTrackingEntities
        => playback?.Bindings.Select(binding => binding.Entity).ToArray()
            ?? Array.Empty<Entity>();

    internal IReadOnlyDictionary<string, Entity> ActionWorkflowPreviewEntities
        => actionWorkflowPreviewBindings.ToDictionary(
            entry => entry.Key,
            entry => entry.Value.Entity,
            StringComparer.Ordinal);

    internal void ConfigureActionWorkflowRecordingCapture(Entity? ghost, Entity? excludedEntity)
    {
        actionWorkflowRecordingGhosts.Clear();
        actionWorkflowRecordingExcludedEntities.Clear();
        if (ghost is not null)
        {
            string actorKey = actionWorkflowPreviewBindings?.Values
                .FirstOrDefault(binding => ReferenceEquals(binding.Entity, ghost))?.Track.ActorKey
                ?? "workflow-ghost:" + ghost.EntityId.ToString(CultureInfo.InvariantCulture);
            actionWorkflowRecordingGhosts[ghost] = actorKey;
        }
        if (excludedEntity is not null)
        {
            actionWorkflowRecordingExcludedEntities.Add(excludedEntity);
        }
    }

    internal void ConfigureActionWorkflowRecordingCapture(
        IReadOnlyDictionary<string, Entity>? ghosts,
        IReadOnlyCollection<Entity>? excludedEntities)
    {
        actionWorkflowRecordingGhosts.Clear();
        actionWorkflowRecordingExcludedEntities.Clear();
        if (ghosts is not null)
        {
            foreach ((string actorKey, Entity entity) in ghosts)
            {
                if (entity is not null && !string.IsNullOrWhiteSpace(actorKey))
                {
                    actionWorkflowRecordingGhosts[entity] = actorKey.Trim();
                }
            }
        }
        if (excludedEntities is not null)
        {
            foreach (Entity entity in excludedEntities)
            {
                if (entity is not null)
                {
                    actionWorkflowRecordingExcludedEntities.Add(entity);
                }
            }
        }
    }

    public bool IsLoading
        => pendingLoad is not null
            || pendingPlaybackStart is not null
            || playbackChunkBuffering
            || playback?.WorldPlayback?.IsSynchronizing == true;

    public bool IsReplayLoadOverlayVisible => replayLoadOverlayVisible;

    public bool IsSeekPending
        => playbackChunkBuffering || playback?.WorldPlayback?.IsSynchronizing == true;

    public double LoadingProgress
    {
        get
        {
            PendingReplayLoad? loading = pendingLoad;
            if (loading is not null)
            {
                return Math.Clamp(loading.Progress * 0.35d, 0d, 0.35d);
            }

            PendingPlaybackStart? starting = pendingPlaybackStart;
            if (starting is not null)
            {
                if (!starting.ChunksReady)
                {
                    double chunkProgress = starting.StartupPlan.ObservationColumns.Count == 0
                        ? 1d
                        : starting.PreloadReadyColumns
                            / (double)starting.StartupPlan.ObservationColumns.Count;
                    return 0.35d + Math.Clamp(chunkProgress, 0d, 1d) * 0.15d;
                }

                double actorProgress = starting.Document.Actors.Count == 0
                    ? 1d
                    : starting.NextActorIndex / (double)starting.Document.Actors.Count;
                return 0.5d + Math.Clamp(actorProgress, 0d, 1d) * 0.05d;
            }

            DirectorReplayWorldPlayback? world = playback?.WorldPlayback;
            if (playbackChunkBuffering)
            {
                var (ready, total) = bufferingChunkCounts;
                return 0.55d + (total > 0 ? Math.Clamp(ready / (double)total, 0d, 1d) * 0.45d : 0d);
            }
            return world?.IsSynchronizing == true
                ? 0.55d + Math.Clamp(world.Progress, 0d, 1d) * 0.45d
                : playback is not null ? 1d : 0d;
        }
    }

    public string LoadingPhase
        => pendingLoad is not null
            ? "document"
            : pendingPlaybackStart is not null
                ? pendingPlaybackStart.ChunksReady ? "actors" : "chunks"
            : playbackChunkBuffering
                ? "chunks"
            : playback?.WorldPlayback?.IsSynchronizing == true
                ? playback.WorldPlayback.Phase
                : "ready";

    public string PlaybackLoadError => playbackLoadError;

    /// <summary>Seek catch-up counts for the loading text, or null when not seeking.</summary>
    internal (int ChunksDone, int ChunksTotal, int BlocksDone, int BlocksTotal)? SeekWork
        => pendingLoad is null && pendingPlaybackStart is null && !playbackChunkBuffering
            && playback?.WorldPlayback is { IsSynchronizing: true } world ? world.SyncWork() : null;

    public bool IsIndexing => store?.IsIndexing == true;

    public double IndexProgress => store?.IndexProgress ?? 1d;

    public bool IsPaused => playback?.Paused == true;

    public bool HasReachedEnd
        => playback is { } active
            && DirectorReplayPlaybackPolicy.ShouldRestartFromEnd(
                active.Paused,
                active.TimeSeconds,
                active.Document.DurationSeconds);

    public bool IsQuickMode
        => playback?.QuickMode == true
            || pendingPlaybackStart?.QuickMode == true
            || pendingLoad?.QuickMode == true;

    public bool IsApplyingReplayState => applyingReplayState;

    /// <summary>Optional director layer applied after replay interpolation and before Ghost animation sync.</summary>
    internal System.Func<bool>? ActionDecoratorsActive { get; set; }

    internal System.Func<bool>? RequiresFullActorSampling { get; set; }

    internal System.Func<DirectorReplayViewportTimeline, DirectorReplayActorTrack, double, bool>?
        RequiresActorPoseSampling { get; set; }

    internal Action<double>? ActionFrameDecorator { get; set; }

    internal System.Func<DirectorReplayActorTrack, double, DirectorReplayActorSample, DirectorReplayActorSample>?
        ActionSampleDecorator { get; set; }

    internal Action<DirectorReplayActorTrack, double, Entity, DirectorReplayActorSample>?
        ActionEntityDecorator { get; set; }

    public string? ActiveReplayName
        => playback?.Document.Name
            ?? pendingPlaybackStart?.Document.Name
            ?? pendingLoad?.Info.Name
            ?? recording?.Name
            ?? pendingSave?.Document.Name;

    public Guid ActiveReplayId
        => playback?.Document.Id
            ?? pendingPlaybackStart?.Document.Id
            ?? pendingLoad?.Info.Id
            ?? recording?.Id
            ?? pendingSave?.Document.Id
            ?? Guid.Empty;

    public double PlaybackTimeSeconds
        => playback?.TimeSeconds
            ?? (recording is null ? pendingSave?.Document.DurationSeconds ?? 0d : recordingElapsedSeconds);

    /// <summary>
    /// Content time used by the most recently prepared render frame. During a
    /// Freeze element this differs from the logical playback clock and keeps
    /// camera elements on the same sample as replay actors.
    /// </summary>
    internal double PreparedPlaybackTimeSeconds
        => playback is { PreparedTimeSeconds: >= 0d } active
            ? active.PreparedTimeSeconds
            : PlaybackTimeSeconds;

    /// <summary>
    /// Clock for camera elements: the content clock, except while a time effect
    /// (rewind, stutter, freeze with moving camera) keeps the camera on the logical timeline.
    /// </summary>
    internal double PreparedCameraTimeSeconds
        => playback is { PreparedCameraTimeSeconds: >= 0d } active
            ? active.PreparedCameraTimeSeconds
            : PreparedPlaybackTimeSeconds;

    internal double PreparedRewindAmount => playback?.PreparedRewindAmount ?? 0d;

    public double PlaybackDurationSeconds
        => playback?.Document.DurationSeconds
            ?? pendingPlaybackStart?.Document.DurationSeconds
            ?? pendingLoad?.Info.DurationSeconds
            ?? (recording is null ? pendingSave?.Document.DurationSeconds ?? 0d : recordingElapsedSeconds);

    public double PlaybackSpeed
    {
        get
        {
            if (playback is not Playback active)
            {
                return 1d;
            }
            DirectorReplayViewportTimeline timeline = active.Document.ViewportTimeline;
            double legacySpeed = DirectorReplayTimeline.SampleSpeed(
                active.Document.SpeedKeyframes,
                active.TimeSeconds,
                active.Speed);
            return DirectorReplayElementTimeline.SampleTimingRate(
                timeline,
                active.TimeSeconds,
                legacySpeed);
        }
    }

    public double BasePlaybackSpeed => playback?.Speed ?? 1d;

    public IReadOnlyList<DirectorReplayMarker> Markers
        => playback is not null
            ? playback.Document.Markers
            : recording is not null
                ? recording.Markers
                : Array.Empty<DirectorReplayMarker>();

    public IReadOnlyList<DirectorReplaySpeedKeyframe> SpeedKeyframes
        => playback is not null
            ? playback.Document.SpeedKeyframes
            : recording is not null
                ? recording.SpeedKeyframes
                : Array.Empty<DirectorReplaySpeedKeyframe>();

    public IReadOnlyList<DirectorReplayElementKeyframe> ElementKeyframes
        => playback is not null
            ? playback.Document.ViewportTimeline.ElementKeyframes
            : recording is not null
                ? recording.ViewportTimeline.ElementKeyframes
                : Array.Empty<DirectorReplayElementKeyframe>();

    public IReadOnlyList<DirectorReplayViewportClip> ViewportClips
        => playback is not null
            ? playback.Document.ViewportTimeline.Clips
            : recording is not null
                ? recording.ViewportTimeline.Clips
                : Array.Empty<DirectorReplayViewportClip>();

    public DirectorReplayViewportTimeline ViewportTimeline
        => (playback is not null
                ? playback.Document.ViewportTimeline
                : recording?.ViewportTimeline)
            ?.DeepClone()
            ?? new DirectorReplayViewportTimeline();

    public bool IsExporting => exporter.IsExporting || obsExport?.IsActive == true || IsIndependentVoiceExportActive;
    internal bool IsObsExporting => obsExport?.IsActive == true;

    public string ExportStatus => obsExport?.Status ?? (HasIndependentVoiceExportStatus
        ? IndependentVoiceExportStatus
        : exporter.Status);

    public string ExportError => obsExport?.Error ?? (HasIndependentVoiceExportStatus
        ? IndependentVoiceExportError
        : exporter.LastError);

    public string ExportOutputDirectory => obsExport?.OutputDirectory ?? (HasIndependentVoiceExportStatus
        ? IndependentVoiceExportDirectory
        : exporter.OutputDirectory);

    public double ExportProgress
        => obsExport is ObsReplayExportSession obs
            ? Math.Clamp((PlaybackTimeSeconds - obs.StartSeconds)
                / Math.Max(TimeEpsilon, obs.EndSeconds - obs.StartSeconds), 0d,
                obs.IsActive ? DirectorReplayExportProgress.BeforeDone : 1d)
            : HasIndependentVoiceExportStatus
                ? IndependentVoiceExportStatus is "complete" ? 1d : 0d
                : exporter.Progress;

    public string ExportCurrentTrackName => obsExport?.SceneName ?? (HasIndependentVoiceExportStatus
        ? "Voice audio"
        : exporter.CurrentTrackName);

    public string ExportNextTrackName => obsExport is null && !HasIndependentVoiceExportStatus
        ? exporter.NextTrackName
        : string.Empty;

    public string ExportCurrentOutputFile => obsExport?.OutputPath ?? (HasIndependentVoiceExportStatus
        ? IndependentVoiceExportOutputFile
        : exporter.CurrentOutputFile);

    public int ExportCurrentTrackNumber => obsExport is null
        ? HasIndependentVoiceExportStatus && IndependentVoiceExportTrackCount > 0
            ? IndependentVoiceExportTrackCount
            : exporter.CurrentTrackNumber
        : 1;

    public int ExportTrackCount => obsExport is null
        ? HasIndependentVoiceExportStatus
            ? IndependentVoiceExportTrackCount
            : exporter.TrackCount
        : 1;

    public long ExportCurrentTrackFrame => obsExport is null ? exporter.CurrentTrackFrame : 0L;

    public long ExportCurrentTrackFramesTotal => obsExport is null ? exporter.CurrentTrackFramesTotal : 0L;

    public IReadOnlyList<DirectorReplayActorPathSource> ActorPathSources
    {
        get
        {
            Playback? active = playback;
            if (active is null)
            {
                return Array.Empty<DirectorReplayActorPathSource>();
            }

            return active.Document.Actors
                .Where(actor => actor.Samples.Count > 0)
                .Select(actor => new DirectorReplayActorPathSource(
                    actor.ActorKey,
                    ActorDisplayName(actor),
                    actor.PlayerUid,
                    actor.EntityId,
                    actor.EntityCode,
                    actor.Samples.Count,
                    IsPlayerActor(actor)))
                .OrderByDescending(actor => actor.IsPlayer)
                .ThenBy(actor => actor.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(actor => actor.ActorKey, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public IReadOnlyList<DirectorReplayActorPathSource> LiveActionActorSources
    {
        get
        {
            IEnumerable<DirectorReplayActorPathSource> replayActors = ActorPathSources;
            IEnumerable<DirectorReplayActorPathSource> liveActors = capi.World.LoadedEntities.Values
                .Where(IsCaptureEntityEligible)
                .Select(entity => LiveActionSource(entity))
                .OrderByDescending(actor => actor.IsPlayer)
                .ThenBy(actor => actor.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(actor => actor.ActorKey, StringComparer.Ordinal);
            return replayActors.Concat(liveActors)
                .GroupBy(actor => actor.ActorKey, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToArray();
        }
    }

    public event Action? PlaybackStateChanged;

    public event Action<DirectorReplayInfo?, string>? RecordingSaveCompleted;

    internal bool IsReplayGhost(long entityId) => replayGhostIds.Contains(entityId);

    internal bool TryGetPlaybackAnchorPose(out CameraPreset pose)
    {
        DirectorReplayDocument? document = playback?.Document ?? pendingPlaybackStart?.Document;
        double timeSeconds = playback?.TimeSeconds ?? 0d;
        string preferredPlayerUid = capi.World.Player?.PlayerUID ?? string.Empty;
        if (!DirectorReplayAnchorSelector.TrySelect(
                document,
                timeSeconds,
                preferredPlayerUid,
                out DirectorReplayAnchorPose anchor))
        {
            pose = null!;
            return false;
        }

        pose = new CameraPreset
        {
            X = anchor.X,
            Y = anchor.Y,
            Z = anchor.Z,
            Dimension = anchor.Dimension
        };
        return true;
    }

    /// <summary>Seconds ahead used to find where the recording player is heading.</summary>
    private const double TerrainLookAheadSeconds = 5d;

    /// <summary>
    /// Terrain load focus: the recording player's chunk column, and the column they will be
    /// in a few seconds later (direction of travel). Terrain loads ring by ring from the
    /// player outward, with the way ahead counted as nearer. Falls back to the camera when
    /// the replay has no player position.
    /// </summary>
    internal DirectorReplayTerrainFocus? ReplayTerrainFocus(DirectorReplayDocument document, double timeSeconds)
    {
        string uid = capi.World.Player?.PlayerUID ?? string.Empty;
        double now = Math.Clamp(timeSeconds, 0d, document.DurationSeconds);
        if (DirectorReplayAnchorSelector.TrySelect(document, now, uid, out DirectorReplayAnchorPose anchor) && anchor.Y > 0d)
        {
            double ahead = Math.Min(document.DurationSeconds, now + TerrainLookAheadSeconds);
            DirectorReplayAnchorPose next = anchor;
            if (ahead > now && DirectorReplayAnchorSelector.TrySelect(document, ahead, uid, out DirectorReplayAnchorPose future)
                && future.Dimension == anchor.Dimension)
                next = future;
            return new DirectorReplayTerrainFocus(anchor.X / GlobalConstants.ChunkSize, anchor.Z / GlobalConstants.ChunkSize,
                next.X / GlobalConstants.ChunkSize, next.Z / GlobalConstants.ChunkSize);
        }
        if (controller.IsActive && controller.CurrentPose is { } pose && double.IsFinite(pose.X) && double.IsFinite(pose.Z))
        {
            double x = pose.X / GlobalConstants.ChunkSize, z = pose.Z / GlobalConstants.ChunkSize;
            return new DirectorReplayTerrainFocus(x, z, x, z);
        }
        return null;
    }

    /// <summary>Current terrain focus of the running replay (read by the mesh upload hook every frame).</summary>
    internal DirectorReplayTerrainFocus? CurrentTerrainFocus { get; private set; }

    internal bool UsesGhostTerrainNow()
        => (pendingPlaybackStart?.Document ?? playback?.Document) is { } document
            && IsSingleplayerOtherWorld(document) && UsesGhostTerrain(document);

    internal bool TryGetChunkPreloadPlan(out Guid replayId, out DirectorReplayPreloadPlan plan)
    {
        // Ghost-terrain replays (recorded in another world, watched in singleplayer)
        // build their terrain client-side. Streaming the area from the local server
        // only generates this world's land there, which then replaces ghost chunks
        // in the server's own (far-first) order.
        if (UsesGhostTerrainNow())
        {
            replayId = Guid.Empty;
            plan = null!;
            return false;
        }
        if (pendingPlaybackStart is { } starting)
        {
            replayId = starting.Document.Id;
            plan = starting.StartupPlan;
            return plan.ExpandedColumns.Count > 0;
        }
        if (playback is { } active)
        {
            replayId = active.Document.Id;
            plan = BuildPlaybackPreloadWindow(
                active.Document,
                active.TimeSeconds,
                active.PreloadPlan);
            return plan.ExpandedColumns.Count > 0;
        }

        replayId = Guid.Empty;
        plan = null!;
        return false;
    }

    private static DirectorReplayPreloadPlan CreatePlaybackPreloadWindowPlan(
        IReadOnlyList<DirectorReplayPreloadColumn> columns, IReadOnlyList<DirectorReplayPreloadColumn> observation)
    {
        DirectorReplayPreloadColumn[] snapshot = columns.ToArray();
        // The returned columns are already expanded around the observation
        // centers.  Sending RadiusChunks = 0 prevents the server from
        // multiplying the request again.
        return new DirectorReplayPreloadPlan(
            snapshot,
            snapshot,
            snapshot,
            radiusChunks: 0,
            truncated: false) { ObservationColumns = observation };
    }

    /// <summary>Lines for the replay debug overlay; empty when no replay is playing.</summary>
    internal List<string> DebugOverlayLines()
    {
        var lines = new List<string>();
        if (playback is not { } active) return lines;
        var doc = active.Document;
        double t = active.TimeSeconds;
        static string Clock(double s) => $"{(int)(s / 60)}:{s % 60:00.0}";
        lines.Add($"Time {Clock(t)} / {Clock(doc.DurationSeconds)}");
        if (active.WorldPlayback is { } world)
        {
            var s = world.DebugStats();
            int restorable = s.Recorded - s.Buried;
            lines.Add($"World applied {Clock(s.Applied)}  phase {s.Phase}");
            if (s.SyncReason.Length > 0 && world.IsSynchronizing) lines.Add($"Catching up: {s.SyncReason}");
            lines.Add($"Chunks done {restorable - s.Pending}/{restorable}  (queued {s.Pending}, near camera {s.PendingNear})");
            lines.Add($"Map squares 32x32 (top-down) done {s.ColumnsDone}/{s.ColumnsTotal}");
            lines.Add(s.Surface < 0 ? "Surface chunks: computing..."
                : $"Surface chunks done {s.Surface - s.SurfacePending}/{s.Surface}");
            lines.Add($"Buried chunks skipped {s.Buried}  recorded total {s.Recorded}");
            lines.Add($"Recorded chunks loaded on client {s.LoadedOnClient}/{s.Recorded}");
            lines.Add($"Observation columns {s.ObservationColumns}  server request columns {lastStreamingPlan?.ExpandedColumns.Count ?? 0}");
            if (s.UndergroundY is { } y) lines.Add($"Underground scope chunk Y {y.Min}..{y.Max}");
            lines.Add($"Chunk redraws queued {s.Redraws}");
            if (ReplayStrictSurfaceTessellationPatch.Active)
                lines.Add($"Strict surface: meshes skipped {ReplayStrictSurfaceTessellationPatch.SkippedCount}, chunks hidden {HiddenUnrecordedChunks}");
            lines.Add($"Block changes last 1 min {s.Changes1Min}  5 min {s.Changes5Min}  10 min {s.Changes10Min}  (total {s.ChangesTotal})");
        }
        else lines.Add("World snapshot not applied");
        int visible = 0, players = 0, playersVisible = 0, ghosts = 0;
        foreach (var binding in active.Bindings)
        {
            bool shown = DirectorReplayMath.IsActorVisible(binding.Track, t);
            if (shown) visible++;
            if (binding.IsGhost) ghosts++;
            if (!string.IsNullOrWhiteSpace(binding.Track.PlayerUid)) { players++; if (shown) playersVisible++; }
        }
        lines.Add($"Entities loaded {active.Bindings.Count} (visible now {visible}, ghosts {ghosts})  recorded tracks {doc.Actors.Count}");
        lines.Add($"Players loaded {players} (visible now {playersVisible})");
        lines.Add($"Client world entities {capi.World.LoadedEntities.Count}");
        if (active.ProfileFrames > 0)
            lines.Add($"Replay update avg {active.ProfileTotalMs / active.ProfileFrames:0.00} ms  peak {active.ProfilePeakMs:0.00} ms");
        lines.Add($"Seek mode {config.ReplaySeekMode}  fast seek {(config.ReplayFastSeek ? "on" : "off")}  surface only {(config.ReplaySurfaceChunksOnly ? "on" : "off")}  skip farmland data {(config.ReplaySkipFarmlandData ? "on" : "off")}");
        if (CurrentTerrainFocus is { } f)
            lines.Add($"Focus chunk {Math.Floor(f.X)},{Math.Floor(f.Z)}  ahead {Math.Floor(f.AheadX)},{Math.Floor(f.AheadZ)}");
        return lines;
    }

    private DirectorReplayDocument? recordedColumnsDocument;
    private DirectorReplayPreloadColumn[] recordedColumns = [];

    /// <summary>Every column the replay holds terrain for (computed once per replay).</summary>
    private DirectorReplayPreloadColumn[] RecordedColumns(DirectorReplayDocument document)
    {
        if (!ReferenceEquals(recordedColumnsDocument, document))
        {
            recordedColumnsDocument = document;
            recordedColumns = document.WorldSnapshot.Chunks
                .Where(c => c is not null)
                .Select(c => new DirectorReplayPreloadColumn(c.ChunkX, c.ChunkZ, c.Dimension))
                .Distinct().ToArray();
        }
        return recordedColumns;
    }

    private DirectorReplayPreloadPlan BuildPlaybackPreloadWindow(
        DirectorReplayDocument document,
        double timeSeconds,
        DirectorReplayPreloadPlan fallbackPlan,
        bool startup = false)
    {
        // At startup the camera is wherever the viewer stands, often far from the
        // recording. When it is going to be moved to the recording player, its
        // columns would only make the start wait for terrain nobody looks at.
        bool skipCamera = startup && config.ReplayStartCameraAtPlayer;
        List<DirectorReplayPreloadColumn> centers = new();
        void AddCenter(double x, double z, int dimension)
        {
            if (!double.IsFinite(x) || !double.IsFinite(z) || dimension < 0)
            {
                return;
            }

            DirectorReplayPreloadColumn center = new(
                (int)Math.Floor(x / 32d),
                (int)Math.Floor(z / 32d),
                dimension);
            if (!centers.Contains(center))
            {
                centers.Add(center);
            }
        }

        if (!skipCamera && pendingCameraColumn is { } destination) centers.Add(destination);
        if (!skipCamera && controller.IsActive && controller.CurrentPose is { } cameraPose)
        {
            AddCenter(cameraPose.X, cameraPose.Z, cameraPose.Dimension);
        }

        string preferredPlayerUid = capi.World.Player?.PlayerUID ?? string.Empty;
        if (DirectorReplayAnchorSelector.TrySelect(
                document,
                Math.Clamp(timeSeconds, 0d, document.DurationSeconds),
                preferredPlayerUid,
                out DirectorReplayAnchorPose replayPose))
        {
            AddCenter(replayPose.X, replayPose.Z, replayPose.Dimension);
        }

        if (centers.Count == 0)
        {
            DirectorReplayPreloadColumn fallback = fallbackPlan.SourceColumns.FirstOrDefault();
            if (fallbackPlan.SourceColumns.Count == 0)
            {
                fallback = fallbackPlan.ExpandedColumns.FirstOrDefault();
            }
            if (fallbackPlan.SourceColumns.Count > 0 || fallbackPlan.ExpandedColumns.Count > 0)
            {
                centers.Add(fallback);
            }
        }

        // The recording player keeps a fixed radius of chunks around them and along where they
        // go next (one point per second up to TerrainLookAheadSeconds). Other players get none:
        // a circle around each one restored far islands before the ground next to the player.
        int playerRadius = config.ReplayPlayerChunkRadius;
        List<DirectorReplayPreloadColumn> playerCenters = new();
        if (playerRadius > 0)
        {
            double now = Math.Clamp(timeSeconds, 0d, document.DurationSeconds);
            for (int step = 0; step <= (int)TerrainLookAheadSeconds; step++)
            {
                double at = Math.Min(document.DurationSeconds, now + step);
                if (!DirectorReplayAnchorSelector.TrySelect(document, at, preferredPlayerUid, out DirectorReplayAnchorPose pathPose)
                    || !double.IsFinite(pathPose.X) || !double.IsFinite(pathPose.Z) || pathPose.Dimension < 0) continue;
                var column = new DirectorReplayPreloadColumn((int)Math.Floor(pathPose.X / 32d), (int)Math.Floor(pathPose.Z / 32d), pathPose.Dimension);
                if (!playerCenters.Contains(column)) playerCenters.Add(column);
            }
        }

        int radius = UpdateWorldScope(document, timeSeconds);
        if (ReferenceEquals(lastRoute, fallbackPlan) && lastObservationCenters!.SequenceEqual(centers)
            && radius == lastObservationRadius && lastPlayerCenters.SequenceEqual(playerCenters)
            && playerRadius == lastPlayerRadius)
            return lastStreamingPlan!;
        lastPlayerCenters = playerCenters;
        lastPlayerRadius = playerRadius;
        lastObservationRadius = radius;
        List<DirectorReplayPreloadColumn> window = new();
        HashSet<DirectorReplayPreloadColumn> unique = new();
        int radiusSquared = radius * radius;
        foreach (DirectorReplayPreloadColumn center in centers)
        {
            for (int offsetX = -radius; offsetX <= radius; offsetX++)
            {
                for (int offsetZ = -radius; offsetZ <= radius; offsetZ++)
                {
                    if (offsetX * offsetX + offsetZ * offsetZ > radiusSquared)
                    {
                        continue;
                    }

                    DirectorReplayPreloadColumn column = new(
                        center.X + offsetX,
                        center.Z + offsetZ,
                        center.Dimension);
                    if (unique.Add(column))
                    {
                        window.Add(column);
                    }
                }
            }
        }
        int playerRadiusSquared = playerRadius * playerRadius;
        foreach (DirectorReplayPreloadColumn center in playerCenters)
        {
            for (int offsetX = -playerRadius; offsetX <= playerRadius; offsetX++)
            for (int offsetZ = -playerRadius; offsetZ <= playerRadius; offsetZ++)
            {
                if (offsetX * offsetX + offsetZ * offsetZ > playerRadiusSquared) continue;
                DirectorReplayPreloadColumn column = new(center.X + offsetX, center.Z + offsetZ, center.Dimension);
                if (unique.Add(column)) window.Add(column);
            }
        }

        var excluded = document.ExcludedPreloadColumns.ToHashSet();
        bool InPlan(DirectorReplayPreloadColumn column) => !excluded.Contains(column) && column.X >= 0 && column.Z >= 0
            && column.X < game.WorldMap.ChunkMapSizeX && column.Z < game.WorldMap.ChunkMapSizeZ;
        var observation = centers.Concat(window).Distinct().Where(InPlan).ToArray();
        // The server sends columns in list order. After the observation window, every recorded
        // column follows ring by ring out from the recording player (the way ahead counts as
        // nearer), then the rest of the route. The route used to come straight after the
        // window, so far spots along the player's later path loaded as islands before the
        // ground next to the player.
        DirectorReplayTerrainFocus? focus = ReplayTerrainFocus(document, timeSeconds);
        var rest = DirectorReplayPreloadPlanner.NormalizeOverrideColumns(document.IncludedPreloadColumns)
            .Concat(RecordedColumns(document))
            .Concat(fallbackPlan.ExpandedColumns).Where(InPlan).Distinct();
        if (focus is { } ringFocus)
            rest = rest.OrderBy(c => Math.Floor(ringFocus.RingDistance(c.X + 0.5d, c.Z + 0.5d)));
        var columns = observation.Concat(rest)
            .Distinct().Take(DirectorReplayPreloadPlanner.MaxExpandedColumns).ToArray();
        lastRoute = fallbackPlan;
        lastObservationCenters = centers;
        return lastStreamingPlan = CreatePlaybackPreloadWindowPlan(columns, observation);
    }

    internal void RequestPreloadEditor(Guid replayId)
    {
        if (replayId == Guid.Empty
            || pendingPlaybackStart?.Document.Id == replayId
            || playback?.Document.Id == replayId
            || loadedPreloadEditor?.Document.Id == replayId
            || pendingPreloadEditorLoad?.Info.Id == replayId)
        {
            return;
        }

        CancelPreloadEditorLoad();
        DirectorReplayInfo? info = store?.Resolve(replayId.ToString("D"));
        if (info is null)
        {
            return;
        }

        PendingPreloadEditorLoad loading = new(info);
        pendingPreloadEditorLoad = loading;
        loading.Task = LoadReplayWithServerCompanionAsync(
            info.Path,
            progress: null,
            loading.Cancellation.Token);
    }

    internal bool IsPreloadEditorLoading(Guid replayId)
        => pendingPreloadEditorLoad?.Info.Id == replayId;

    internal bool TryGetPreloadEditorState(
        Guid replayId,
        double timeSeconds,
        out DirectorReplayPreloadEditorState state)
    {
        DirectorReplayDocument? document = null;
        if (pendingPlaybackStart?.Document.Id == replayId)
        {
            document = pendingPlaybackStart.Document;
        }
        else if (playback?.Document.Id == replayId)
        {
            document = playback.Document;
        }
        else if (loadedPreloadEditor?.Document.Id == replayId)
        {
            document = loadedPreloadEditor.Document;
        }

        if (document is null)
        {
            state = default;
            return false;
        }

        string preferredPlayerUid = capi.World.Player?.PlayerUID ?? string.Empty;
        if (loadedPreloadEditor?.Document != document)
        {
            string sourcePath = pendingPlaybackStart?.Document == document ? pendingPlaybackStart.SourcePath
                : playback?.Document == document ? playback.SourcePath : string.Empty;
            loadedPreloadEditor = new LoadedPreloadEditor(document, sourcePath,
                DirectorReplayPreloadPlanner.Build(document, preferredPlayerUid, includeWorldSnapshotColumns: true));
        }
        DirectorReplayPreloadPlan plan = loadedPreloadEditor.PreloadPlan;
        int centerX;
        int centerZ;
        int dimension;
        if (DirectorReplayAnchorSelector.TrySelect(
                document,
                Math.Clamp(timeSeconds, 0d, document.DurationSeconds),
                preferredPlayerUid,
                out DirectorReplayAnchorPose pose))
        {
            centerX = (int)Math.Floor(pose.X / 32d);
            centerZ = (int)Math.Floor(pose.Z / 32d);
            dimension = pose.Dimension;
        }
        else
        {
            DirectorReplayPreloadColumn fallback = plan.SourceColumns.FirstOrDefault();
            centerX = fallback.X;
            centerZ = fallback.Z;
            dimension = fallback.Dimension;
        }

        state = new DirectorReplayPreloadEditorState(
            centerX,
            centerZ,
            dimension,
            plan,
            document.IncludedPreloadColumns.ToArray(),
            document.ExcludedPreloadColumns.ToArray());
        return true;
    }

    internal bool SavePreloadOverrides(
        Guid replayId,
        IEnumerable<DirectorReplayPreloadColumn> includedColumns,
        IEnumerable<DirectorReplayPreloadColumn> excludedColumns,
        out string error)
    {
        error = string.Empty;
        DirectorReplayDocument? document = null;
        string sourcePath = string.Empty;
        if (pendingPlaybackStart?.Document.Id == replayId)
        {
            document = pendingPlaybackStart.Document;
            sourcePath = pendingPlaybackStart.SourcePath;
        }
        else if (playback?.Document.Id == replayId)
        {
            document = playback.Document;
            sourcePath = playback.SourcePath;
        }
        else if (loadedPreloadEditor?.Document.Id == replayId)
        {
            document = loadedPreloadEditor.Document;
            sourcePath = loadedPreloadEditor.SourcePath;
        }

        if (document is null || sourcePath.Length == 0 || store is null)
        {
            error = "replay-not-loaded";
            return false;
        }

        document.IncludedPreloadColumns = DirectorReplayPreloadPlanner.NormalizeOverrideColumns(includedColumns);
        document.ExcludedPreloadColumns = DirectorReplayPreloadPlanner.NormalizeOverrideColumns(excludedColumns);
        try
        {
            store.SaveTimelineEdits(sourcePath, document);
        }
        catch (Exception exception)
        {
            error = exception.Message;
            capi.Logger.Warning("VS Director: replay preload overrides could not be saved: {0}", exception.Message);
            return false;
        }

        bool quickMode = pendingPlaybackStart?.Document.Id == replayId
            ? pendingPlaybackStart.QuickMode
            : playback?.Document.Id == replayId && playback.QuickMode;
        DirectorReplayPreloadPlan plan = DirectorReplayPreloadPlanner.Build(
            document,
            capi.World.Player?.PlayerUID,
            DirectorReplayPlaybackPolicy.ShouldRebuildWorld(
                document,
                quickMode,
                config.ReplayApplyWorldSnapshot));
        if (pendingPlaybackStart?.Document.Id == replayId)
        {
            pendingPlaybackStart.PreloadPlan = plan;
            pendingPlaybackStart.StartupPlan = BuildPlaybackPreloadWindow(
                pendingPlaybackStart.Document,
                timeSeconds: 0d,
                plan,
                startup: true);
            pendingPlaybackStart.ChunksReady = false;
            pendingPlaybackStart.PreloadReadyColumns = 0;
            pendingPlaybackStart.LastPreloadCheckMs = 0;
            pendingPlaybackStart.LastTerrainProgressMs = 0;
        }
        if (playback?.Document.Id == replayId)
        {
            playback.PreloadPlan = plan;
        }
        if (loadedPreloadEditor?.Document.Id == replayId)
        {
            loadedPreloadEditor.PreloadPlan = plan;
        }

        PlaybackStateChanged?.Invoke();
        return true;
    }

    internal bool ShouldPrioritizePreloadedChunk(int chunkX, int chunkY, int chunkZ)
    {
        DirectorReplayPreloadPlan? plan = pendingPlaybackStart?.PreloadPlan ?? playback?.PreloadPlan;
        if (plan is null)
        {
            return false;
        }

        int dimension = Math.Max(0, chunkY / (DirectorChunkWindow.DimensionHeight / 32));
        return plan.ExpandedColumnSet.Contains(new DirectorReplayPreloadColumn(chunkX, chunkZ, dimension));
    }

    internal bool ShouldDriveReplayAnimation(long entityId)
    {
        ActorBinding? binding = FindReplayBinding(entityId);
        return binding?.HasAppliedSample == true
            && (binding.InterpolatedSample.AnimationStates.Count > 0
                || binding.InterpolatedSample.Animations.Count > 0);
    }

    internal void DetachReplayEntitiesForTick(List<KeyValuePair<long, Entity>> detached)
    {
        detached.Clear();
        foreach (long entityId in replayGhostIds)
        {
            if (!game.LoadedEntities.TryGetValue(entityId, out Entity? entity))
            {
                continue;
            }

            detached.Add(new KeyValuePair<long, Entity>(entityId, entity));
            game.LoadedEntities.Remove(entityId);
        }

        foreach (Entity entity in suppressedLiveEntities.Keys)
        {
            if (ReferenceEquals(entity, game.EntityPlayer)
                || !game.LoadedEntities.TryGetValue(entity.EntityId, out Entity? loaded)
                || !ReferenceEquals(entity, loaded))
            {
                continue;
            }

            detached.Add(new KeyValuePair<long, Entity>(entity.EntityId, entity));
            game.LoadedEntities.Remove(entity.EntityId);
        }

        IReadOnlyList<ActorBinding>? activeBindings = playback?.Bindings
            ?? pendingPlaybackStart?.Bindings;
        if (activeBindings is not null)
        {
            foreach (ActorBinding binding in activeBindings)
            {
                Entity entity = binding.Entity;
                if (binding.IsGhost
                    || ReferenceEquals(entity, game.EntityPlayer)
                    || !game.LoadedEntities.TryGetValue(entity.EntityId, out Entity? loaded)
                    || !ReferenceEquals(entity, loaded))
                {
                    continue;
                }

                detached.Add(new KeyValuePair<long, Entity>(entity.EntityId, entity));
                game.LoadedEntities.Remove(entity.EntityId);
            }
        }
    }

    internal void RestoreReplayGhostsAfterTick(List<KeyValuePair<long, Entity>> detached)
    {
        foreach ((long entityId, Entity entity) in detached)
        {
            game.LoadedEntities.TryAdd(entityId, entity);
        }
        detached.Clear();
    }

    internal bool IsReplayThirdPerson(long entityId)
        => replayGhostIds.Contains(entityId) || replayThirdPersonIds.Contains(entityId);

    internal bool TryGetReplayHandSlot(long entityId, bool rightHand, out ItemSlot? slot)
    {
        slot = null;
        ActorBinding? binding = FindReplayBinding(entityId);
        if (binding is null
            || !binding.HasAppliedSample
            || !binding.InterpolatedSample.HasPlayerState)
        {
            return false;
        }

        slot = rightHand ? binding.RightHandSlot : binding.LeftHandSlot;
        return true;
    }

    internal void CaptureRenderedPose(Entity entity)
    {
        if (recording is null
            || recordingPaused
            || applyingReplayState
            || entity.EntityId < 0
            || !IsCaptureEntityEligible(entity))
        {
            return;
        }

        renderedCapturePoses[entity.EntityId] = new ReplayRenderedPose(
            entity.Pos.X,
            entity.Pos.Y,
            entity.Pos.Z,
            entity.Pos.Dimension,
            entity.Pos.Yaw,
            entity.Pos.Pitch,
            entity.Pos.Roll,
            entity.Pos.HeadYaw,
            entity.Pos.HeadPitch,
            entity is EntityAgent agent ? agent.BodyYaw : entity.Pos.Yaw);
    }

    internal bool TryGetReplayItemRenderElapsedMilliseconds(long entityId, out long elapsedMilliseconds)
    {
        elapsedMilliseconds = 0L;
        ActorBinding? binding = FindReplayBinding(entityId);
        if (binding is null
            || !binding.HasAppliedSample
            || !binding.InterpolatedSample.HasItemRenderState)
        {
            return false;
        }

        elapsedMilliseconds = binding.InterpolatedSample.ItemRenderElapsedMilliseconds;
        return true;
    }

    internal bool PrepareReplayItemRenderState(Entity entity, object renderer)
    {
        ActorBinding? binding = FindReplayBinding(entity.EntityId);
        if (binding is null
            || !ReferenceEquals(binding.Entity, entity)
            || !binding.HasAppliedSample
            || !binding.InterpolatedSample.HasItemRenderState)
        {
            return false;
        }

        ApplyReplayItemRenderState(renderer, entity, binding.InterpolatedSample);
        return true;
    }

    internal bool TryGetReplayPlayerInventory(
        long entityId,
        string inventoryClassName,
        out IInventory? inventory)
    {
        inventory = null;
        ActorBinding? binding = FindReplayBinding(entityId);
        if (binding is null)
        {
            return false;
        }

        inventory = inventoryClassName switch
        {
            "character" => binding.ReplayEquipmentInventory,
            "backpack" => binding.ReplayBackpackInventory,
            _ => null
        };
        return inventory is not null;
    }

    internal bool TryGetReplayThirdPersonBodyYaw(long entityId, out float bodyYaw)
    {
        bodyYaw = 0f;
        ActorBinding? binding = FindReplayBinding(entityId);
        if (binding is null || !binding.HasAppliedSample)
        {
            return false;
        }

        DirectorReplayActorSample sample = binding.InterpolatedSample;
        bodyYaw = sample.HasThirdPersonPose
            ? sample.ThirdPersonBodyYaw
            : sample.BodyYaw;
        return true;
    }

    private ActorBinding? FindReplayBinding(long entityId)
    {
        if (playback?.BindingsByEntityId.TryGetValue(entityId, out ActorBinding? playbackBinding) == true)
        {
            return playbackBinding;
        }
        if (pendingPlaybackStart is { } pendingStart)
        {
            ActorBinding? pendingBinding = pendingStart.Bindings.FirstOrDefault(
                binding => binding.Entity.EntityId == entityId);
            if (pendingBinding is not null)
            {
                return pendingBinding;
            }
        }
        if (actionPreviewBinding?.Entity.EntityId == entityId)
        {
            return actionPreviewBinding;
        }
        foreach (ActorBinding binding in actionWorkflowPreviewBindings.Values)
        {
            if (binding.Entity.EntityId == entityId)
            {
                return binding;
            }
        }
        return null;
    }

    internal float ReplayParticleDeltaTime(float fallback)
    {
        if (DirectorOffscreenRenderRuntime.IsRendering) return 0f;
        DirectorReplayParticleFrameDelta frame = replayParticleFrameClock.Read(fallback);
        float delta = frame.UsesReplayClock ? frame.DeltaSeconds : fallback;
        return delta;
    }

    internal bool ShouldSuppressLiveParticleSpawns
        => playback is { } active
            && UsesDeterministicParticleTimeline(active)
            && !dedicatedReplayRenderer.IsActive;

    internal void BeginReplayParticleRenderFrame()
    {
        Playback? active = playback;
        bool deterministic = active is not null && UsesDeterministicParticleTimeline(active);
        if (deterministic && DirectorOffscreenRenderRuntime.IsRendering)
        {
            // Offscreen views are rendered after the primary frame. They must
            // see the same particle pose, but must not consume the primary
            // frame's replay delta or publish another advancing frame.
            return;
        }

        float deltaSeconds = deterministic
            && DirectorReplayPlaybackPolicy.ShouldAdvanceParticleClock(
                active!.Paused,
                exporter.IsExporting
                    || obsExport?.StartGate.RecordingStarted == true,
                IsCreationSession && creationPlaybackAdvancing)
            ? Math.Max(0f, active.PendingParticleDeltaSeconds)
            : 0f;
        if (deterministic)
        {
            active!.PendingParticleDeltaSeconds = 0f;
        }
        replayParticleFrameClock.Publish(deterministic, deltaSeconds);
    }

    internal float ReplayParticlePoolDeltaTime(
        ParticlePoolQuads pool,
        bool offthread,
        float fallback)
    {
        if (DirectorOffscreenRenderRuntime.IsRendering) return 0f;
        if (dedicatedReplayRenderer.IsActive
            && !dedicatedReplayRenderer.OwnsParticlePool(pool))
        {
            return fallback;
        }

        // SystemRenderParticles renders the cube pool in the opaque pass and
        // the quad pool in the OIT pass. The same pool can be reached by more
        // than one renderer in custom clients, so consume the replay clock at
        // most once per pool and frame.
        DirectorReplayParticleFrameDelta frameDelta = replayParticleFrameClock.Consume(pool, fallback);
        if (!frameDelta.UsesReplayClock)
        {
            return frameDelta.DeltaSeconds;
        }

        float deltaSeconds = frameDelta.DeltaSeconds;
        if (offthread)
        {
            return deltaSeconds;
        }

        // ParticlePoolQuads multiplies main-thread dt by the calendar speed.
        // Undo that multiplier so the pool receives the exact replay-time
        // delta even when the recorded world clock is accelerated.
        float calendarSpeed = capi.World.Calendar.SpeedOfTime / 60f;
        return calendarSpeed > 0.0001f ? deltaSeconds / calendarSpeed : 0f;
    }

    internal void CompleteReplayParticleFrame()
    {
        // Async pools can finish after the OIT pass. The immutable frame
        // snapshot remains published until the next opaque particle frame.
    }

    private void ResetReplayParticleFrameState()
        => replayParticleFrameClock.Reset();

    internal bool IsLiveEntitySuppressed(Entity entity)
    {
        if (IsDedicatedReplayAnimationWarmup(entity))
        {
            return false;
        }

        if (suppressedLiveEntities.ContainsKey(entity))
        {
            return true;
        }

        Playback? active = playback;
        if (active is null)
        {
            return false;
        }

        if (replayGhostIds.Contains(entity.EntityId))
        {
            return false;
        }

        if ((entity is EntityItem || IsFallingBlockEntity(entity))
            && entity.EntityId >= 0
            && !active.Bindings.Any(binding => !binding.IsGhost && ReferenceEquals(binding.Entity, entity))
            && WithinCapturedWorld(active.Document, entity.Pos.AsBlockPos))
        {
            return true;
        }

        return false;
    }

    /// <summary>The bodies of recorded players, farthest first, so nearer names are drawn on top.</summary>
    internal IReadOnlyList<EntityPlayer> ReplayPlayersFarToNear(Vec3d? camera)
    {
        IEnumerable<EntityPlayer> players = playback?.Bindings.Select(binding => binding.Entity).OfType<EntityPlayer>()
            ?? Enumerable.Empty<EntityPlayer>();
        return camera is null
            ? players.ToArray()
            : players.OrderByDescending(player => player.Pos.SquareDistanceTo(camera)).ToArray();
    }

    internal bool ShouldRenderReplayEntity(long entityId)
    {
        if (IsReplacedByCreation(entityId)) return false;
        if (IsDedicatedReplayAnimationWarmup(entityId))
        {
            return true;
        }

        Playback? active = playback;
        if (active is null)
        {
            return true;
        }

        return !active.BindingsByEntityId.TryGetValue(entityId, out ActorBinding? binding)
            || ShouldRenderBinding(active, binding);
    }

    internal void EnforceEntityVisibilityAfterCulling()
    {
        Playback? active = playback;
        if (active is null)
        {
            return;
        }

        // Vanilla culling resets IsRendered before each render pass. Keep
        // every live entity in the suppression ledger hidden after that
        // reset, including custom renderers that do not use our renderer
        // patches.
        foreach (Entity entity in suppressedLiveEntities.Keys)
        {
            if (game.LoadedEntities.TryGetValue(entity.EntityId, out Entity? loaded)
                && ReferenceEquals(loaded, entity))
            {
                entity.IsRendered = false;
                entity.IsShadowRendered = false;
            }
        }

        CameraPreset? camera = controller.IsActive ? controller.CurrentPose : null;
        double cameraX = camera?.X ?? game.MainCamera.CameraEyePos.X;
        double cameraZ = camera?.Z ?? game.MainCamera.CameraEyePos.Z;
        int cameraDimension = camera?.Dimension ?? game.EntityPlayer.Pos.Dimension;
        double maxDistanceSquared = ClientSettings.ViewDistance * ClientSettings.ViewDistance;

        foreach (ActorBinding binding in active.Bindings)
        {
            if (binding.IsGhost)
            {
                Entity? live = binding.HiddenLiveEntity;
                if (!string.IsNullOrWhiteSpace(binding.Track.PlayerUid))
                {
                    live = capi.World.PlayerByUid(binding.Track.PlayerUid)?.Entity
                        ?? capi.World.AllOnlinePlayers.FirstOrDefault(player => string.Equals(
                            player.PlayerUID,
                            binding.Track.PlayerUid,
                            StringComparison.Ordinal))?.Entity
                        ?? live;
                }

                if (live is not null && !ReferenceEquals(live, binding.Entity))
                {
                    SuppressLiveEntity(live);
                }
            }

            bool visible = ShouldRenderBinding(active, binding)
                && IsInCurrentReplayView(
                    binding.Entity,
                    cameraX,
                    cameraZ,
                    cameraDimension,
                    maxDistanceSquared);
            if (visible && binding.HasAppliedSample && binding.AnimationPoseDirty)
            {
                ApplyPendingReplayAnimationPose(active, binding);
            }
            SetReplayEntityVisibility(binding.Entity, visible);
        }
    }

    internal void PrepareReplayEntityAnimationForOffscreenRender(Entity entity)
    {
        Playback? active = playback;
        if (active is null
            || !active.BindingsByEntityId.TryGetValue(entity.EntityId, out ActorBinding? binding)
            || !ReferenceEquals(binding.Entity, entity)
            || !binding.HasAppliedSample
            || !binding.AnimationPoseDirty)
        {
            return;
        }

        ApplyPendingReplayAnimationPose(active, binding);
    }

    internal bool NeedsDedicatedReplayAnimationWarmup(Entity entity)
    {
        Playback? active = playback;
        return dedicatedReplayRenderer.IsActive
            && active is not null
            && active.WorldPlayback?.IsSynchronizing != true
            && active.BindingsByEntityId.TryGetValue(entity.EntityId, out ActorBinding? binding)
            && ReferenceEquals(binding.Entity, entity)
            && binding.HasAppliedSample
            && binding.DedicatedAnimationWarmupPending
            && !binding.DedicatedAnimationPoseReady
            && binding.DedicatedAnimationViewEligible
            && binding.DedicatedAnimationWarmupLastAttemptFrame != replayAnimationFrame
            && replayAnimationFrame >= binding.DedicatedAnimationWarmupNextFrame;
    }

    internal bool BeginDedicatedReplayAnimationWarmup(Entity entity)
    {
        if (!NeedsDedicatedReplayAnimationWarmup(entity)
            || playback is not { } active
            || !active.BindingsByEntityId.TryGetValue(entity.EntityId, out ActorBinding? binding)
            || !ReferenceEquals(binding.Entity, entity)
            || dedicatedAnimationWarmupOwner is not null)
        {
            return false;
        }

        // Claim the attempt before invoking mod or engine renderer code. An
        // exception must not make another stage retry the same actor again in
        // the same physical replay frame.
        binding.DedicatedAnimationWarmupLastAttemptFrame = replayAnimationFrame;
        dedicatedAnimationWarmupOwner = this;
        dedicatedAnimationWarmupEntity = entity;
        return true;
    }

    internal void EndDedicatedReplayAnimationWarmup(Entity entity)
    {
        if (!ReferenceEquals(dedicatedAnimationWarmupOwner, this)
            || !ReferenceEquals(dedicatedAnimationWarmupEntity, entity))
        {
            return;
        }

        dedicatedAnimationWarmupEntity = null;
        dedicatedAnimationWarmupOwner = null;
    }

    internal bool CompleteDedicatedReplayAnimationWarmup(Entity entity)
    {
        Playback? active = playback;
        if (active is null
            || !dedicatedReplayRenderer.IsActive
            || !active.BindingsByEntityId.TryGetValue(entity.EntityId, out ActorBinding? binding)
            || !ReferenceEquals(binding.Entity, entity)
            || !binding.DedicatedAnimationWarmupPending
            || binding.DedicatedAnimationWarmupLastAttemptFrame != replayAnimationFrame)
        {
            return false;
        }

        if (entity.AnimManager?.Animator is null)
        {
            return RegisterDedicatedReplayAnimationWarmupFailure(active, binding);
        }

        try
        {
            ApplySample(
                entity,
                binding.InterpolatedSample,
                binding,
                forceAnimations: true,
                updateAnimations: true,
                poseAlreadyApplied: true);
            bool poseReady = true;
            if (binding.InterpolatedSample.AnimationStates.Count > 0)
            {
                binding.AnimationPoseDirty = true;
                poseReady = ApplyPendingReplayAnimationPose(active, binding);
            }

            if (!poseReady)
            {
                return RegisterDedicatedReplayAnimationWarmupFailure(active, binding);
            }

            binding.DedicatedAnimationPoseReady = true;
            binding.DedicatedAnimationWarmupPending = false;
            binding.DedicatedAnimationWarmupFallbackActive = false;
            binding.DedicatedAnimationWarmupAttempts = 0;
            binding.DedicatedAnimationWarmupNextFrame = -1L;
            CompleteDedicatedReplayAnimationVisibility(binding);
            return true;
        }
        catch (Exception exception)
        {
            capi.Logger.Debug(
                "VS Director: replay actor {0} animation pose warm-up failed: {1}",
                entity.EntityId,
                exception.GetBaseException().Message);
            return RegisterDedicatedReplayAnimationWarmupFailure(active, binding);
        }
    }

    internal bool FailDedicatedReplayAnimationWarmup(Entity entity)
    {
        Playback? active = playback;
        return active is not null
            && active.BindingsByEntityId.TryGetValue(entity.EntityId, out ActorBinding? binding)
            && ReferenceEquals(binding.Entity, entity)
            && binding.DedicatedAnimationWarmupPending
            && binding.DedicatedAnimationWarmupLastAttemptFrame == replayAnimationFrame
            && RegisterDedicatedReplayAnimationWarmupFailure(active, binding);
    }

    internal void RecordDedicatedReplayAnimationWarmupWork(
        long elapsedTicks,
        int attemptedCount)
    {
        Playback? active = playback;
        if (active is null
            || !dedicatedReplayRenderer.IsActive
            || elapsedTicks <= 0L
            || attemptedCount <= 0)
        {
            return;
        }

        double elapsedMilliseconds = elapsedTicks * 1000d / Stopwatch.Frequency;
        active.DedicatedAnimationBudget =
            DirectorReplayActorSchedulingPolicy.AdaptAnimationBudget(
                active.DedicatedAnimationBudget,
                elapsedMilliseconds,
                attemptedCount,
                targetMilliseconds:
                    DirectorReplayActorSchedulingPolicy.DedicatedWarmupWorkBudgetMilliseconds);
    }

    private bool RegisterDedicatedReplayAnimationWarmupFailure(
        Playback active,
        ActorBinding binding)
    {
        binding.DedicatedAnimationWarmupAttempts++;
        if (DirectorReplayActorSchedulingPolicy.ShouldFallbackAfterWarmupFailure(
                binding.DedicatedAnimationWarmupAttempts))
        {
            // Leave the actor visible so the native renderer can complete lazy
            // model and animator creation. A stale/static pose is preferable
            // to making the replay model disappear indefinitely.
            binding.DedicatedAnimationPoseReady = false;
            binding.DedicatedAnimationWarmupPending = true;
            binding.DedicatedAnimationWarmupFallbackActive = true;
            binding.DedicatedAnimationWarmupNextFrame = replayAnimationFrame
                + DirectorReplayActorSchedulingPolicy.DedicatedMaximumWarmupRetryDelayFrames;
            binding.AnimationPoseDirty = true;
            if (!binding.DedicatedAnimationWarmupFallbackLogged)
            {
                binding.DedicatedAnimationWarmupFallbackLogged = true;
                capi.Logger.Warning(
                    "VS Director: replay actor {0} did not create an animator after {1} attempts; rendering its current pose and retrying at a low rate.",
                    binding.Entity.EntityId,
                    binding.DedicatedAnimationWarmupAttempts);
            }
            return false;
        }

        binding.DedicatedAnimationPoseReady = false;
        binding.DedicatedAnimationWarmupPending = true;
        binding.DedicatedAnimationWarmupNextFrame = replayAnimationFrame
            + DirectorReplayActorSchedulingPolicy.WarmupRetryDelayFrames(
                binding.DedicatedAnimationWarmupAttempts);
        return false;
    }

    private void CompleteDedicatedReplayAnimationVisibility(ActorBinding binding)
    {
        binding.LastAnimationUpdateFrame = replayAnimationFrame;
        // ApplyPlaybackFrame owns the main-view visibility snapshot. Render
        // stages may currently hold a shadow or offscreen frustum, so they
        // must not recalculate this value while completing a warm-up.
        binding.WasInCurrentView = binding.DedicatedAnimationMainViewVisible;
        SetReplayEntityVisibility(binding.Entity, binding.WasInCurrentView);
    }

    private bool IsDedicatedReplayAnimationWarmup(Entity entity)
        => dedicatedReplayRenderer.IsActive
            && playback is not null
            && ReferenceEquals(dedicatedAnimationWarmupOwner, this)
            && ReferenceEquals(dedicatedAnimationWarmupEntity, entity);

    private bool IsDedicatedReplayAnimationWarmup(long entityId)
    {
        if (!dedicatedReplayRenderer.IsActive
            || playback is not { } active
            || !ReferenceEquals(dedicatedAnimationWarmupOwner, this)
            || dedicatedAnimationWarmupEntity?.EntityId != entityId
            || !active.BindingsByEntityId.TryGetValue(entityId, out ActorBinding? binding))
        {
            return false;
        }

        return ReferenceEquals(binding.Entity, dedicatedAnimationWarmupEntity);
    }

    private static bool ApplyPendingReplayAnimationPose(
        Playback active,
        ActorBinding binding,
        float? advanceSeconds = null)
    {
        IAnimationManager? animationManager = binding.Entity.AnimManager;
        if (animationManager?.Animator is null)
        {
            return false;
        }

        float deltaSeconds = advanceSeconds ?? active.PendingParticleDeltaSeconds;
        // Far actors are posed every 2nd or 4th frame; wheels and gun barrels turn by elapsed time.
        deltaSeconds += binding.SkippedPoseSeconds;
        binding.SkippedPoseSeconds = 0f;
        if (binding.Entity is EntityPlayer)
        {
            AdvanceReplayPlayerAnimationPose(animationManager, deltaSeconds);
        }
        else
        {
            ApplyRecordedAnimationState(
                animationManager,
                binding.InterpolatedSample.AnimationStates,
                recalculatePose: true,
                onlyActive: true,
                advanceSeconds: deltaSeconds,
                applyRecordedRenderMetadata: true);
            binding.ModPose.Capture(animationManager);
        }
        binding.AnimationPoseDirty = false;
        return true;
    }

    /// <summary>Undoes what a mod's animation manager added to the pose on the last drawn frame.</summary>
    internal void ResetReplayModPose(Entity entity)
    {
        if (playback?.BindingsByEntityId.TryGetValue(entity.EntityId, out ActorBinding? binding) == true
            && ReferenceEquals(binding.Entity, entity))
        {
            binding.ModPose.Reset(entity.AnimManager);
        }
    }

    private static void AdvanceReplayPlayerAnimationPose(
        IAnimationManager animationManager,
        float advanceSeconds)
    {
        float deltaSeconds = float.IsFinite(advanceSeconds) ? Math.Max(0f, advanceSeconds) : 0f;
        animationManager.HeadController?.OnFrame(deltaSeconds);
        animationManager.Animator?.OnFrame(
            animationManager.ActiveAnimationsByAnimCode,
            deltaSeconds);
    }

    private bool IsInCurrentReplayView(
        Entity entity,
        double cameraX,
        double cameraZ,
        int cameraDimension,
        double maxDistanceSquared)
    {
        if (entity.Pos.Dimension != cameraDimension)
        {
            return false;
        }

        double dx = entity.Pos.X - cameraX;
        double dz = entity.Pos.Z - cameraZ;
        return (entity.AllowOutsideLoadedRange
                || (dx * dx + dz * dz <= maxDistanceSquared
                    && game.WorldMap.IsChunkRendered(entity.Pos)))
            && capi.Render.DefaultFrustumCuller.SphereInFrustum(
                entity.Pos.X,
                entity.Pos.InternalY,
                entity.Pos.Z,
                entity.FrustumSphereRadius);
    }

    public void RefreshConfiguration()
    {
        if (!config.ReplayPauseWorld && singleplayerWorldSuspension.IsActive)
        {
            singleplayerWorldSuspension.Release();
        }
        inputLockHandler(
            playback is not null
            && (config.LockInputDuringReplay || singleplayerWorldSuspension.IsActive));
        if (playback is not null
            && config.ReplayUseDedicatedRenderer != dedicatedReplayRenderer.IsActive)
        {
            capi.Logger.Debug(
                "VS Director: dedicated replay renderer setting will apply when the next replay starts.");
        }
    }

    public void InitializeWorld(string worldId)
    {
        ClearPreloadEditor();
        StopActionWorkflowPreviewActors();
        StopActionPreviewActor();
        StopPlayback();
        if (recording is not null && !RequestStopRecording(out string error))
        {
            capi.Logger.Warning("VS Director: replay could not be saved before switching worlds: {0}", error);
        }

        RetireStore(store);
        currentWorld = null;
        try { store = new DirectorReplayStore(capi, worldId, config.ReplayOutputDirectory, config.ReplayListOtherWorlds, DescribeWorldFolderLabel()); }
        catch (Exception e) { store = null; capi.Logger.Error("VS Director replay directory: {0}", e.Message); capi.ShowChatMessage(Lang.Get("vsdirector:replay-directory-error", e.Message)); }
        EnsureCurrentWorld(forceWrite: false, out _);
    }

    public void LeaveWorld()
    {
        CancelLiveActionRecording();
        ClearPreloadEditor();
        StopActionWorkflowPreviewActors();
        StopActionPreviewActor();
        StopPlayback();
        if (recording is not null && !RequestStopRecording(out string error))
        {
            capi.Logger.Warning("VS Director: replay could not be saved while leaving world: {0}", error);
        }

        RetireStore(store);
        store = null;
        inputLockHandler(false);
    }
    internal void RefreshReplayDirectory(string directory)
    {
        if (string.IsNullOrEmpty(capi.World?.SavegameIdentifier)) return;
        if (IsRecording || HasPendingSave || IsPlaying || IsLoading || IsExporting)
            throw new InvalidOperationException("Stop recording, playback and export, and finish saving before changing the replay directory.");
        var next = new DirectorReplayStore(capi, capi.World.SavegameIdentifier, directory, config.ReplayListOtherWorlds, DescribeWorldFolderLabel());
        RetireStore(store); store = next;
        currentWorld = null;
        EnsureCurrentWorld(forceWrite: false, out _);
    }

    public bool StartRecording(string requestedName, out string error)
        => StartRecordingCore(requestedName, out error);

    private bool StartRecordingCore(string requestedName, out string error)
    {
        PollPendingSave();
        error = string.Empty;
        if (CreationOwnsWorld)
        {
            error = "creation-recording-unavailable";
            return false;
        }
        if (store is null)
        {
            error = "world-not-ready";
            return false;
        }

        if (recording is not null)
        {
            error = "replay-recording-active";
            return false;
        }

        if (pendingSave is not null)
        {
            error = pendingSave.Operation.IsSaving
                ? "replay-save-in-progress"
                : "replay-save-retry-required";
            return false;
        }

        StopPlayback();
        string name = string.IsNullOrWhiteSpace(requestedName) ? "Replay" : requestedName.Trim();
        DirectorReplayDocument document = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            WorldId = capi.World.SavegameIdentifier ?? string.Empty,
            RecordedGameVersion = Vintagestory.API.Config.GameVersion.LongGameVersion,
            RecorderPlayerUid = capi.World.Player?.PlayerUID ?? string.Empty,
            NativePayloadVersion = DirectorReplayDocument.CurrentNativePayloadVersion,
            CreatedUtc = DateTimeOffset.UtcNow,
            Segment = TakeNextSegment(),
            SampleRate = DirectorReplayMath.NormalizeSampleRate(config.ReplaySampleRate),
            ParticleCaptureVersion = config.ReplayCaptureParticles
                ? DirectorReplayDocument.CurrentParticleCaptureVersion
                : 0,
            WeatherCaptureVersion = DirectorReplayWeatherVisualPatch.CanReadLiveWeather(capi)
                ? DirectorReplayDocument.CurrentWeatherCaptureVersion
                : 0,
            AmbientCaptureVersion = DirectorReplayAmbientParticlePatch.IsAvailable
                ? DirectorReplayDocument.CurrentAmbientCaptureVersion
                : 0
        };
        StampRecordingWorld(document);
        if (config.ReplayCaptureWorld)
        {
            var snapshotTimer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                document.WorldSnapshot = DirectorReplayWorldCapture.Capture(
                    capi,
                    game,
                    config.ReplaySnapshotRadiusChunks,
                    controller.CurrentPose,
                    config.ReplayRangeBelowBlocks,
                    config.ReplayRangeAboveBlocks);
                document.IncludesWorldSnapshot = document.WorldSnapshot.Chunks.Count > 0;
                document.CaptureScope = document.IncludesWorldSnapshot
                    ? DirectorReplayDocument.ClientWorldCaptureScope
                    : DirectorReplayDocument.ClientActorCaptureScope;
            }
            catch (Exception exception)
            {
                capi.Logger.Error("VS Director: client world snapshot failed; actor capture will continue: {0}", exception);
            }
            finally
            {
                capi.Logger.Notification("VS Director: recording initial world snapshot captured {0} chunks in {1} ms.",
                    document.WorldSnapshot.Chunks.Count, snapshotTimer.ElapsedMilliseconds);
            }
        }

        recordingActors = new Dictionary<string, DirectorReplayActorTrack>(StringComparer.Ordinal);
        recordingEntityActors.Clear();
        recordingReusableActorTypes.Clear();
        recordingVisibleActors = new HashSet<string>(StringComparer.Ordinal);
        recordingBlockEntities = document.WorldSnapshot.BlockEntities.ToDictionary(
            snapshot => BlockKey.From(snapshot),
            snapshot => new CachedBlockEntity(snapshot.ClassName, CloneBytes(snapshot.Data)));
        recordingBlockStates = new Dictionary<BlockKey, CachedBlockState>();
        pendingBlockChanges = new HashSet<BlockKey>();
        pausedBlockChanges = new HashSet<BlockKey>();
        pausedBlockResyncBatches.Clear();
        recordingSnapshotChunks = document.WorldSnapshot.Chunks
            .GroupBy(chunk => new ChunkKey(
                chunk.ChunkX,
                chunk.ChunkY,
                chunk.ChunkZ,
                chunk.Dimension))
            .ToDictionary(group => group.Key, group => group.Last());
        decodedSnapshotChunkKey = null;
        decodedSnapshotSolid = null;
        decodedSnapshotFluid = null;
        recordingElapsedSeconds = 0d;
        pendingWorldCapture.Clear();
        nextWorldCaptureScan = 0;
        recordingAccumulator = 0d;
        entityStateAccumulator = 0d;
        recordingPaused = false;
        capturedWorldDimensions.Clear();
        capturedWorldDimensions.Add(document.WorldSnapshot.Dimension);
        recordingDimension = document.WorldSnapshot.Dimension;
        recordingDimensionChangedAt = 0d;
        lock (particleCaptureSync)
        {
            capturedParticles.Clear();
            recording = document;
        }
        CaptureAlreadyPlayingLoadedSounds();
        RicochetReplayEffects.Current?.RecordActive();
        pendingEntityStateCaptures.Clear();
        pendingBlockEntityCapture = null;
        CaptureFrame(0d);
        CaptureFullEntityStates(0d);
        return true;
    }

    public bool StopRecording(out DirectorReplayInfo? info, out string error)
    {
        PollPendingSave();
        info = null;
        error = string.Empty;
        if (pendingSave?.Operation.IsSaving == true)
        {
            error = "replay-save-in-progress";
            return false;
        }

        if (pendingSave is null && !TryFreezeRecording(out error))
        {
            return false;
        }

        PendingReplaySave active = pendingSave!;
        try
        {
            active.TrimTerrain();
            string path = active.Store.Save(active.Document, active.Compression);
            info = CompletePendingSave(active, path);
            return true;
        }
        catch (Exception exception)
        {
            capi.Logger.Error("VS Director: replay save failed: {0}", exception);
            error = exception.Message;
            FailPendingSave(active, error);
            return false;
        }
    }

    public bool RequestStopRecording(out string error)
    {
        PollPendingSave();
        error = string.Empty;
        if (pendingSave?.Operation.IsSaving == true)
        {
            error = "replay-save-in-progress";
            return false;
        }

        if (pendingSave is null && !TryFreezeRecording(out error))
        {
            return false;
        }

        PendingReplaySave active = pendingSave!;
        active.Error = string.Empty;
        active.Operation.Start();
        SchedulePendingSaveCompletion(active);
        PlaybackStateChanged?.Invoke();
        return true;
    }

    private void SchedulePendingSaveCompletion(PendingReplaySave active)
    {
        Task? completion = active.Operation.Completion;
        if (completion is null)
        {
            return;
        }

        _ = completion.ContinueWith(
            _ =>
            {
                if (disposed)
                {
                    active.Store.Dispose();
                    return;
                }

                try
                {
                    capi.Event.EnqueueMainThreadTask(
                        () =>
                        {
                            if (disposed)
                            {
                                active.Store.Dispose();
                            }
                            else if (ReferenceEquals(pendingSave, active))
                            {
                                PollPendingSave();
                            }
                        },
                        "vsdirector-replay-save-completed");
                }
                catch (Exception exception)
                {
                    capi.Logger.Warning(
                        "VS Director: replay save completion could not be queued on the main thread: {0}",
                        exception.Message);
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private bool[] OpaqueBlockTable()
    {
        var blocks = capi.World.Blocks;
        bool[] opaque = new bool[blocks.Count];
        for (int i = 0; i < blocks.Count; i++)
        {
            Block? block = blocks[i];
            opaque[i] = block is not null && block.Id == i && block.AllSidesOpaque;
        }
        return opaque;
    }

    private bool TryFreezeRecording(out string error)
    {
        error = string.Empty;
        DirectorReplayDocument? active = recording;
        DirectorReplayStore? activeStore = store;
        if (active is null || activeStore is null)
        {
            error = "replay-not-recording";
            return false;
        }

        try
        {
            bool wasPaused = recordingPaused;
            if (!wasPaused)
            {
                ProcessPausedBlockResync(int.MaxValue);
                FlushPendingBlockChanges();
                CaptureFrame(recordingElapsedSeconds);
                CaptureFullEntityStates(recordingElapsedSeconds);
                CaptureBlockEntityChanges();
            }
            lock (soundCaptureSync)
            {
                lock (particleCaptureSync)
                {
                    active.DurationSeconds = recordingElapsedSeconds;
                    pendingSave = new PendingReplaySave(
                        active,
                        activeStore,
                        config.ReplayCompression,
                        wasPaused,
                        config.ReplayTrimHiddenTerrain ? OpaqueBlockTable() : null,
                        RestrictUnderground?.Invoke() == true ? OpaqueBlockTable() : null)
                    {
                        RecorderUid = capi.World.Player?.PlayerUID
                    };
                    ClearRecordingState();
                }
            }
            return true;
        }
        catch (Exception exception)
        {
            capi.Logger.Error("VS Director: replay could not be frozen for saving: {0}", exception);
            error = exception.Message;
            return false;
        }
    }

    public bool ToggleRecordingPause(out bool paused)
    {
        if (recording is null)
        {
            paused = false;
            return false;
        }

        if (!recordingPaused)
        {
            ProcessPausedBlockResync(int.MaxValue);
            FlushPendingBlockChanges();
            CaptureFrame(recordingElapsedSeconds);
            CaptureFullEntityStates(recordingElapsedSeconds);
            CaptureBlockEntityChanges();
            pendingEntityStateCaptures.Clear();
            pendingBlockEntityCapture = null;
            recordingPaused = true;
        }
        else
        {
            recordingPaused = false;
            ResynchronizeLoadedSounds();
            if (pausedBlockChanges.Count > 0)
            {
                pausedBlockResyncBatches.Enqueue(new PausedBlockResyncBatch(
                    pausedBlockChanges.ToArray(),
                    recordingElapsedSeconds));
                pausedBlockChanges.Clear();
            }
            QueueBlockEntityCapture();
            CaptureFrame(recordingElapsedSeconds);
            CaptureFullEntityStates(recordingElapsedSeconds);
        }

        paused = recordingPaused;
        PlaybackStateChanged?.Invoke();
        return true;
    }

    public IReadOnlyList<DirectorReplayInfo> List() => store?.List() ?? Array.Empty<DirectorReplayInfo>();

    public DirectorReplayInfo? Resolve(string selector) => store?.Resolve(selector);

    internal string? ReplayWorldDirectory => store?.WorldDirectory;

    public bool UpdateMetadata(
        Guid id,
        string name,
        IEnumerable<string>? tags,
        string? description,
        out DirectorReplayInfo? updated,
        out string error)
    {
        updated = null;
        error = string.Empty;
        if (store is null)
        {
            error = "world-not-ready";
            return false;
        }

        if (!store.UpdateMetadata(id, name, tags, description, out updated, out error)
            || updated is null)
        {
            return false;
        }

        if (playback?.Document.Id == id)
        {
            playback.Document.Name = updated.Name;
        }
        if (pendingLoad?.Info.Id == id)
        {
            pendingLoad.Info = updated;
        }
        if (pendingPlaybackStart?.Document.Id == id)
        {
            pendingPlaybackStart.Document.Name = updated.Name;
        }
        if (pendingPreloadEditorLoad?.Info.Id == id)
        {
            pendingPreloadEditorLoad.Info = updated;
        }
        if (loadedPreloadEditor?.Document.Id == id)
        {
            loadedPreloadEditor.Document.Name = updated.Name;
        }
        return true;
    }

    public bool Delete(Guid id, out string deletedName, out string error)
    {
        deletedName = string.Empty;
        error = string.Empty;
        if (store is null)
        {
            error = "world-not-ready";
            return false;
        }

        if (recording?.Id == id || pendingSave?.Document.Id == id)
        {
            error = "replay-recording-active";
            return false;
        }

        if (playback?.Document.Id == id || pendingLoad?.Info.Id == id)
        {
            StopPlayback();
        }

        bool deleted = store.Delete(id, out deletedName, out error);
        if (deleted)
        {
            if (pendingPreloadEditorLoad?.Info.Id == id)
            {
                CancelPreloadEditorLoad();
            }
            if (loadedPreloadEditor?.Document.Id == id)
            {
                loadedPreloadEditor = null;
            }
        }
        return deleted;
    }

    public void RefreshIndex() => store?.BeginIndexRefresh(force: true);

    public bool StartPlayback(
        string selector,
        out int missingActors,
        out string error,
        bool pauseAfterLoad = false)
    {
        missingActors = 0;
        error = string.Empty;
        if (CreationOwnsWorld)
        {
            error = "creation-recording-unavailable";
            return false;
        }
        DirectorReplayStore? activeStore = store;
        if (activeStore is null)
        {
            error = "world-not-ready";
            return false;
        }

        if (recording is not null || pendingSave is not null)
        {
            error = recording is not null
                ? "replay-recording-active"
                : pendingSave!.Operation.IsSaving
                    ? "replay-save-in-progress"
                    : "replay-save-retry-required";
            return false;
        }

        DirectorReplayInfo? info = activeStore.Resolve(selector);
        if (info is null)
        {
            error = activeStore.IsIndexing ? "replay-indexing" : "replay-not-found";
            return false;
        }

        StopActionWorkflowPreviewActors();
        StopActionPreviewActor();
        StopPlayback();
        playbackLoadError = string.Empty;
        PendingReplayLoad loading = new(info, config.ReplayQuickMode, pauseAfterLoad);
        pendingLoad = loading;
        replayLoadOverlayVisible = pauseAfterLoad;
        BeginPlaybackLoad(loading);
        return true;
    }

    private ActorBinding? CreatePlaybackBinding(
        DirectorReplayActorTrack actor,
        bool preferLiveActor,
        HashSet<long> claimedEntityIds,
        out bool missing)
    {
        missing = false;
        Entity? liveEntity = ResolveLiveActor(actor);
        Entity? replayEntity = null;
        bool liveActorAlreadyClaimed = liveEntity is not null
            && claimedEntityIds.Contains(liveEntity.EntityId);
        bool ghost = actor.ForceGhost
            || liveActorAlreadyClaimed
            || (!preferLiveActor || liveEntity is null || liveEntity is EntityPlayer);
        if (ghost)
        {
            replayEntity = TryCreateGhost(
                actor,
                liveActorAlreadyClaimed ? null : liveEntity);
            if (actor.ForceGhost && replayEntity is null)
            {
                missing = true;
                return null;
            }
            ghost = replayEntity is not null;
        }

        // Never drive a live player with replay samples: on a server the local
        // player's controls and hand use would be sent as real input.
        if (replayEntity is null && liveEntity is EntityPlayer)
        {
            missing = true;
            return null;
        }
        replayEntity ??= liveEntity;
        if (replayEntity is null)
        {
            missing = true;
            return null;
        }
        if (!claimedEntityIds.Add(replayEntity.EntityId))
        {
            if (ghost)
            {
                RemoveGhost(replayEntity);
            }
            missing = true;
            return null;
        }

        byte[] savedState = ghost || liveEntity is null
            ? Array.Empty<byte>()
            : TrySerializeEntity(liveEntity, liveEntity.EntityId);
        bool hiddenLiveRendered = liveEntity?.IsRendered == true;
        bool? savedTpUseFpAnimations = null;
        bool? savedSelfUseFpAnimations = null;
        if (replayEntity is EntityPlayer replayPlayer)
        {
            savedTpUseFpAnimations = replayPlayer.TpAnimManager.UseFpAnmations;
            savedSelfUseFpAnimations = replayPlayer.SelfFpAnimManager.UseFpAnmations;
        }

        ActorBinding binding = new(
            actor,
            replayEntity,
            CaptureSample(replayEntity, 0d),
            savedState,
            replayEntity.IsRendered,
            replayEntity.IsShadowRendered,
            replayEntity is EntityItem savedItem ? savedItem.itemSpawnedMilliseconds : null,
            ghost,
            ghost && !liveActorAlreadyClaimed ? liveEntity : null,
            hiddenLiveRendered,
            savedTpUseFpAnimations,
            savedSelfUseFpAnimations);
        return binding;
    }

    private void InitializePlaybackBinding(ActorBinding binding)
    {
        EntityPlayer? replayPlayer = binding.Entity as EntityPlayer;
        if (replayPlayer is not null)
        {
            replayThirdPersonIds.Add(binding.Entity.EntityId);
            ConfigureReplayPlayer(replayPlayer, markShapeModified: true);
        }
        InitializePlaybackBindingState(binding);
        if (replayPlayer is not null)
        {
            // EntityPlayer.FromBytes restores the source actor's active
            // animation manager. A local first-person snapshot can therefore
            // seed TpAnimManager with idle-fp/walk-fp layers before the replay
            // samples run. Clear that imported state once, then let recorded
            // controls and explicit actions rebuild the observer animation set.
            ResetReplayAnimations(binding, replayPlayer.TpAnimManager);
        }
        PrepareReplayHandItems(binding);
        if (replayPlayer is not null)
        {
            // The renderer may have tessellated the ghost while it was being
            // created, before the binding and replay inventory existed. Force
            // one more pass after the recorded equipment slots are ready.
            replayPlayer.MarkShapeModified();
        }
        if (binding.IsGhost && binding.HiddenLiveEntity is not null)
        {
            SuppressLiveEntity(binding.HiddenLiveEntity);
        }
        if (binding.IsGhost)
        {
            ParkReplayEntity(binding.Entity);
        }
        else
        {
            SetReplayEntityVisibility(binding.Entity, false);
        }
    }

    private void InitializePlaybackBindingState(ActorBinding binding)
    {
        if (!DirectorReplayMath.IsActorVisible(binding.Track, 0d))
        {
            return;
        }

        DirectorReplayActorState? state = DirectorReplayMath.FindActorState(binding.Track, 0d);
        if (state is null)
        {
            return;
        }

        if (CanRestoreFullEntityState(binding))
        {
            bool wasApplyingReplayState = applyingReplayState;
            SetApplyingReplayState(true);
            try
            {
                ApplyEntityState(binding.Entity, state.Data);
                if (binding.Entity is EntityPlayer replayPlayer)
                {
                    ConfigureReplayPlayer(replayPlayer, markShapeModified: true);
                }
            }
            finally
            {
                SetApplyingReplayState(wasApplyingReplayState);
            }
        }

        binding.LastAppliedState = state;
        binding.FullStateRestorePending = false;
    }

    private bool FinishLoadedPlayback(
        DirectorReplayDocument document,
        string sourcePath,
        bool quickMode,
        DirectorReplayPreloadPlan preloadPlan,
        List<ActorBinding> bindings,
        bool pauseAfterLoad,
        out int missingActors,
        out string error)
    {
        missingActors = document.Actors.Count - bindings.Count;
        error = string.Empty;
        bool hasWorldContent = DirectorReplayPlaybackPolicy.HasNonActorContent(document, quickMode);
        if (bindings.Count == 0 && !hasWorldContent)
        {
            error = "replay-no-actors";
            return false;
        }

        DirectorReplayWorldPlayback? worldPlayback = null;
        if (DirectorReplayPlaybackPolicy.ShouldRebuildWorld(
                document,
                quickMode,
                config.ReplayApplyWorldSnapshot))
        {
            worldPlayback = new DirectorReplayWorldPlayback(
                capi,
                game,
                document,
                SetApplyingReplayState,
                () => applyingReplayState);
            try
            {
                worldPlayback.Focus = CurrentTerrainFocus = ReplayTerrainFocus(document, 0d);
                if (PreloadsRemoteTerrain(document))
                    worldPlayback.SetObservationColumns(BuildPlaybackPreloadWindow(document, 0d, preloadPlan).ObservationColumnSet);
                    ApplyWorldScopeSettings(worldPlayback);
                worldPlayback.Start();
            }
            catch (Exception exception)
            {
                capi.Logger.Error("VS Director: replay world baseline could not be applied: {0}", exception);
                worldPlayback.Dispose();
                worldPlayback = null;
            }
        }

        playback = new Playback(
            document,
            sourcePath,
            quickMode,
            preloadPlan,
            bindings,
            worldPlayback,
            game.timelapse,
            game.timelapsedCurrent,
            game.timelapseEnd,
            capi.World.Calendar.Timelapse,
            capi.World.Calendar.CalendarSpeedMul,
            capi.World.Calendar.SeasonOverride);
        // Selecting a replay is a load/inspection action. Leave the first
        // frame paused so a large replay cannot begin advancing while the
        // player is still waiting for the loading overlay to finish.
        playback.Paused = pauseAfterLoad;
        bool shouldSuspendSingleplayer = config.ReplayPauseWorld
            && DirectorSingleplayerReplaySuspension.IsEligible(
                capi.IsSinglePlayer,
                capi.OpenedToLan,
                game.BlocksReceivedAndLoaded);
        if (shouldSuspendSingleplayer && !singleplayerWorldSuspension.TryAcquire())
        {
            error = "replay-world-suspend-failed";
            return false;
        }
        SuppressLoadedRealityEntities(playback);
        SuppressLiveSpatialSounds(playback);
        if (config.ReplayUseDedicatedRenderer)
        {
            try
            {
                dedicatedReplayRenderer.Start(
                    bindings
                        .Select(binding => binding.Entity),
                    document.ParticleEvents.Count);
                foreach (ActorBinding binding in bindings)
                {
                    if (!ReferenceEquals(binding.Entity, game.EntityPlayer))
                    {
                        binding.DedicatedAnimationPoseReady = false;
                        ResetDedicatedReplayAnimationWarmup(binding);
                    }
                }
                capi.Logger.Notification(
                    "VS Director: experimental dedicated replay renderer enabled for '{0}' ({1} actors).",
                    document.Name,
                    dedicatedReplayRenderer.ActorCount);
            }
            catch (Exception exception)
            {
                capi.Logger.Warning(
                    "VS Director: dedicated replay renderer could not be enabled; using the preview renderer: {0}",
                    exception.GetBaseException().Message);
                dedicatedReplayRenderer.Stop();
            }
        }
        SetPlaybackChunkBuffering(false);
        ClearReplayParticles();
        replayParticleFailureWarnings.Clear();
        inputLockHandler(config.LockInputDuringReplay || singleplayerWorldSuspension.IsActive);
        ApplyPlaybackFrame(playback);
        return true;
    }

    public bool TogglePause(out bool paused)
    {
        if (playback is null)
        {
            paused = false;
            return false;
        }

        if (DirectorReplayPlaybackPolicy.ShouldRestartFromEnd(
                playback.Paused,
                playback.TimeSeconds,
                playback.Document.DurationSeconds))
        {
            playback.TimeSeconds = 0d;
            playback.TimedEventSeekPending = true;
            ApplyPlaybackFrame(playback);
        }
        playback.Paused = !playback.Paused;
        paused = playback.Paused;
        if (!paused)
        {
            replayLoadOverlayVisible = false;
        }
        UpdateReplaySoundPauseState(playback);
        PlaybackStateChanged?.Invoke();
        return true;
    }

    public bool SetPaused(bool paused)
    {
        if (playback is null)
        {
            return false;
        }

        playback.Paused = paused;
        if (!paused)
        {
            replayLoadOverlayVisible = false;
        }
        UpdateReplaySoundPauseState(playback);
        PlaybackStateChanged?.Invoke();
        return true;
    }

    internal void DriveCreationBackground(double timeSeconds, bool advancing)
    {
        if (playback is not { } active || !double.IsFinite(timeSeconds)) return;
        // The creation clock owns playback. Do not notify/rebuild the legacy
        // workspace or reset transient world state on every forward frame.
        if (!active.Paused) SetPaused(true);
        double next = Math.Clamp(timeSeconds, 0, active.Document.DurationSeconds);
        if (Math.Abs(next - active.TimeSeconds) < 1e-6) return;
        // Creation's export transport advances exactly one output frame at a
        // time. Keep both normal playback and deterministic video export on
        // the continuous event path so particles retain their live age and
        // do not get cleared/rebuilt for every rendered frame.
        bool continuous = advancing && next >= active.TimeSeconds && next - active.TimeSeconds <= .5;
        if (!continuous && advancing)
            capi.Logger.Notification("VS Director: timeline playback jumped {0:0.###}s to {1:0.###}s; treated as a seek.",
                active.TimeSeconds, next);
        active.TimeSeconds = next;
        if (!continuous) active.TimedEventSeekPending = true;
        ApplyPlaybackFrame(active);
    }

    public bool Seek(double timeSeconds, out double applied)
    {
        if (playback is null || !double.IsFinite(timeSeconds))
        {
            applied = 0d;
            return false;
        }

        pendingCameraColumn = null;
        playback.TimeSeconds = Math.Clamp(timeSeconds, 0d, playback.Document.DurationSeconds);
        playback.TimedEventSeekPending = true;
        applied = playback.TimeSeconds;
        ApplyPlaybackFrame(playback);
        return true;
    }

    public bool SetSpeed(double speed, out double applied)
    {
        if (playback is null
            || !double.IsFinite(speed)
            || speed < DirectorReplayTimeline.MinSpeed
            || speed > DirectorReplayTimeline.MaxSpeed)
        {
            applied = playback?.Speed ?? 1d;
            return false;
        }

        playback.Speed = speed;
        applied = speed;
        return true;
    }

    /// <summary>Drops a marker at the current recording time; false when not recording.</summary>
    public bool AddRecordingMarker(string label)
        => recording is not null && AddMarker(label, recordingElapsedSeconds, out _, out _);

    public bool AddMarker(
        string label,
        double? requestedTime,
        out DirectorReplayMarker marker,
        out string error)
    {
        marker = new DirectorReplayMarker();
        error = string.Empty;
        DirectorReplayDocument? document = EditableTimelineDocument();
        if (document is null)
        {
            error = "replay-not-active";
            return false;
        }

        string normalizedLabel = label?.Trim() ?? string.Empty;
        if (normalizedLabel.Length == 0)
        {
            error = "replay-marker-name";
            return false;
        }

        double time = requestedTime ?? PlaybackTimeSeconds;
        double duration = recording is null ? document.DurationSeconds : recordingElapsedSeconds;
        if (!double.IsFinite(time) || time < 0d || time > duration + TimeEpsilon)
        {
            error = "replay-marker-time";
            return false;
        }

        marker = new DirectorReplayMarker
        {
            Id = Guid.NewGuid(),
            TimeSeconds = Math.Clamp(time, 0d, duration),
            Label = normalizedLabel.Length <= 80 ? normalizedLabel : normalizedLabel[..80]
        };
        document.Markers.Add(marker);
        document.Markers.Sort((left, right) => left.TimeSeconds.CompareTo(right.TimeSeconds));
        if (!PersistTimelineEdit(document, out error))
        {
            Guid markerId = marker.Id;
            document.Markers.RemoveAll(item => item.Id == markerId);
            marker = new DirectorReplayMarker();
            return false;
        }

        PlaybackStateChanged?.Invoke();
        return true;
    }

    public bool DeleteMarker(string selector, out DirectorReplayMarker marker, out string error)
    {
        marker = new DirectorReplayMarker();
        error = string.Empty;
        DirectorReplayDocument? document = EditableTimelineDocument();
        if (document is null)
        {
            error = "replay-not-active";
            return false;
        }

        DirectorReplayMarker? found = ResolveMarker(document.Markers, selector);
        if (found is null)
        {
            error = "replay-marker-not-found";
            return false;
        }

        int index = document.Markers.IndexOf(found);
        document.Markers.RemoveAt(index);
        if (!PersistTimelineEdit(document, out error))
        {
            document.Markers.Insert(index, found);
            return false;
        }

        marker = found.DeepClone();
        PlaybackStateChanged?.Invoke();
        return true;
    }

    public bool UpdateMarker(
        string selector,
        string label,
        double requestedTime,
        out DirectorReplayMarker marker,
        out string error)
    {
        marker = new DirectorReplayMarker();
        error = string.Empty;
        DirectorReplayDocument? document = EditableTimelineDocument();
        if (document is null)
        {
            error = "replay-not-active";
            return false;
        }

        DirectorReplayMarker? found = ResolveMarker(document.Markers, selector);
        if (found is null)
        {
            error = "replay-marker-not-found";
            return false;
        }

        string normalizedLabel = label?.Trim() ?? string.Empty;
        double duration = recording is null ? document.DurationSeconds : recordingElapsedSeconds;
        if (normalizedLabel.Length == 0)
        {
            error = "replay-marker-name";
            return false;
        }
        if (!double.IsFinite(requestedTime)
            || requestedTime < 0d
            || requestedTime > duration + TimeEpsilon)
        {
            error = "replay-marker-time";
            return false;
        }

        DirectorReplayMarker previous = found.DeepClone();
        found.Label = normalizedLabel.Length <= 80 ? normalizedLabel : normalizedLabel[..80];
        found.TimeSeconds = Math.Clamp(requestedTime, 0d, duration);
        document.Markers.Sort((left, right) => left.TimeSeconds.CompareTo(right.TimeSeconds));
        if (!PersistTimelineEdit(document, out error))
        {
            found.Label = previous.Label;
            found.TimeSeconds = previous.TimeSeconds;
            document.Markers.Sort((left, right) => left.TimeSeconds.CompareTo(right.TimeSeconds));
            return false;
        }

        marker = found.DeepClone();
        PlaybackStateChanged?.Invoke();
        return true;
    }

    public bool JumpToMarker(string selector, out DirectorReplayMarker marker)
    {
        marker = new DirectorReplayMarker();
        Playback? active = playback;
        DirectorReplayMarker? found = active is null ? null : ResolveMarker(active.Document.Markers, selector);
        if (found is null || !Seek(found.TimeSeconds, out _))
        {
            return false;
        }

        marker = found.DeepClone();
        return true;
    }

    public bool AddSpeedKeyframe(
        double speed,
        double? requestedTime,
        DirectorReplaySpeedInterpolation interpolation,
        out DirectorReplaySpeedKeyframe keyframe,
        out string error)
    {
        keyframe = new DirectorReplaySpeedKeyframe();
        error = string.Empty;
        DirectorReplayDocument? document = EditableTimelineDocument();
        if (document is null)
        {
            error = "replay-not-active";
            return false;
        }

        double time = requestedTime ?? PlaybackTimeSeconds;
        double duration = recording is null ? document.DurationSeconds : recordingElapsedSeconds;
        if (!double.IsFinite(time) || time < 0d || time > duration + TimeEpsilon)
        {
            error = "replay-speed-key-time";
            return false;
        }
        if (!double.IsFinite(speed)
            || speed < DirectorReplayTimeline.MinSpeed
            || speed > DirectorReplayTimeline.MaxSpeed
            || !Enum.IsDefined(interpolation))
        {
            error = "replay-invalid-speed";
            return false;
        }

        time = Math.Clamp(time, 0d, duration);
        DirectorReplaySpeedKeyframe? existing = document.SpeedKeyframes
            .FirstOrDefault(item => Math.Abs(item.TimeSeconds - time) <= TimeEpsilon);
        DirectorReplaySpeedKeyframe? previous = existing?.DeepClone();
        if (existing is null)
        {
            existing = new DirectorReplaySpeedKeyframe { Id = Guid.NewGuid(), TimeSeconds = time };
            document.SpeedKeyframes.Add(existing);
        }
        existing.Speed = speed;
        existing.InterpolationToNext = interpolation;
        document.SpeedKeyframes.Sort((left, right) => left.TimeSeconds.CompareTo(right.TimeSeconds));
        if (!PersistTimelineEdit(document, out error))
        {
            if (previous is null)
            {
                document.SpeedKeyframes.Remove(existing);
            }
            else
            {
                existing.Speed = previous.Speed;
                existing.InterpolationToNext = previous.InterpolationToNext;
            }
            keyframe = new DirectorReplaySpeedKeyframe();
            return false;
        }

        keyframe = existing.DeepClone();
        PlaybackStateChanged?.Invoke();
        return true;
    }

    public bool DeleteSpeedKeyframe(
        string selector,
        out DirectorReplaySpeedKeyframe keyframe,
        out string error)
    {
        keyframe = new DirectorReplaySpeedKeyframe();
        error = string.Empty;
        DirectorReplayDocument? document = EditableTimelineDocument();
        if (document is null)
        {
            error = "replay-not-active";
            return false;
        }

        DirectorReplaySpeedKeyframe? found = ResolveSpeedKeyframe(document.SpeedKeyframes, selector);
        if (found is null)
        {
            error = "replay-speed-key-not-found";
            return false;
        }

        int index = document.SpeedKeyframes.IndexOf(found);
        document.SpeedKeyframes.RemoveAt(index);
        if (!PersistTimelineEdit(document, out error))
        {
            document.SpeedKeyframes.Insert(index, found);
            return false;
        }

        keyframe = found.DeepClone();
        PlaybackStateChanged?.Invoke();
        return true;
    }

    public bool UpdateSpeedKeyframe(
        string selector,
        double requestedTime,
        double speed,
        DirectorReplaySpeedInterpolation interpolation,
        out DirectorReplaySpeedKeyframe keyframe,
        out string error)
    {
        keyframe = new DirectorReplaySpeedKeyframe();
        error = string.Empty;
        DirectorReplayDocument? document = EditableTimelineDocument();
        if (document is null)
        {
            error = "replay-not-active";
            return false;
        }

        DirectorReplaySpeedKeyframe? found = ResolveSpeedKeyframe(document.SpeedKeyframes, selector);
        if (found is null)
        {
            error = "replay-speed-key-not-found";
            return false;
        }

        double duration = recording is null ? document.DurationSeconds : recordingElapsedSeconds;
        if (!double.IsFinite(requestedTime)
            || requestedTime < 0d
            || requestedTime > duration + TimeEpsilon)
        {
            error = "replay-speed-key-time";
            return false;
        }
        if (!double.IsFinite(speed)
            || speed < DirectorReplayTimeline.MinSpeed
            || speed > DirectorReplayTimeline.MaxSpeed
            || !Enum.IsDefined(interpolation))
        {
            error = "replay-invalid-speed";
            return false;
        }

        double time = Math.Clamp(requestedTime, 0d, duration);
        if (document.SpeedKeyframes.Any(item => item.Id != found.Id
            && Math.Abs(item.TimeSeconds - time) <= TimeEpsilon))
        {
            error = "replay-speed-key-conflict";
            return false;
        }

        DirectorReplaySpeedKeyframe previous = found.DeepClone();
        found.TimeSeconds = time;
        found.Speed = speed;
        found.InterpolationToNext = interpolation;
        document.SpeedKeyframes.Sort((left, right) => left.TimeSeconds.CompareTo(right.TimeSeconds));
        if (!PersistTimelineEdit(document, out error))
        {
            found.TimeSeconds = previous.TimeSeconds;
            found.Speed = previous.Speed;
            found.InterpolationToNext = previous.InterpolationToNext;
            document.SpeedKeyframes.Sort((left, right) => left.TimeSeconds.CompareTo(right.TimeSeconds));
            return false;
        }

        keyframe = found.DeepClone();
        PlaybackStateChanged?.Invoke();
        return true;
    }

    private DirectorReplayDocument? EditableTimelineDocument()
        => recording ?? playback?.Document;

    public bool ReplaceViewportTimeline(
        DirectorReplayViewportTimeline timeline,
        out string error,
        bool notify = true,
        IReadOnlyList<DirectorReplayMarker>? addedMarkers = null)
    {
        ArgumentNullException.ThrowIfNull(timeline);
        error = string.Empty;
        DirectorReplayDocument? document = EditableTimelineDocument();
        if (document is null)
        {
            error = "replay-not-active";
            return false;
        }

        DirectorReplayViewportTimeline previous = document.ViewportTimeline?.DeepClone()
            ?? new DirectorReplayViewportTimeline();
        var previousMarkers = document.Markers;
        List<DirectorReplaySpeedKeyframe> previousLegacySpeedKeyframes = document.SpeedKeyframes
            .Select(keyframe => keyframe.DeepClone())
            .ToList();
        DirectorReplayViewportTimeline normalized = DirectorReplayViewportTimeline.Normalize(
            timeline,
            recording is null ? document.DurationSeconds : recordingElapsedSeconds);
        bool removedLastSpeedTrack = previous.Tracks.Any(track =>
                track.TrackType == DirectorReplayElementTrackType.Speed)
            && !normalized.Tracks.Any(track =>
                track.TrackType == DirectorReplayElementTrackType.Speed);
        document.ViewportTimeline = normalized;
        if (addedMarkers is { Count: > 0 })
            document.Markers = DirectorReplayTimeline.NormalizeMarkers(document.Markers.Concat(addedMarkers), document.DurationSeconds);
        if (removedLastSpeedTrack)
        {
            // Legacy speed keys are migration input only. Leaving them behind
            // would recreate a Speed row the next time the sidecar is loaded.
            document.SpeedKeyframes.Clear();
        }
        if (!PersistTimelineEdit(document, out error))
        {
            document.ViewportTimeline = previous;
            document.Markers = previousMarkers;
            document.SpeedKeyframes = previousLegacySpeedKeyframes;
            return false;
        }

        if (ReferenceEquals(document, playback?.Document))
        {
            ResetReplayVoiceSounds(playback!);
            RefreshPlaybackForVisualChanges(playback!, previous.Visuals, normalized.Visuals);
        }

        if (notify)
        {
            PlaybackStateChanged?.Invoke();
        }
        return true;
    }

    internal bool ReplaceTimelineEdit(DirectorReplayTimelineEditDocument edits, out string error)
    {
        error = "replay-not-active";
        var document = EditableTimelineDocument();
        if (document is null || document.Id != edits.ReplayId || IsExporting) return false;
        var previous = DirectorReplayTimelineEditIO.Create(document);
        DirectorReplayTimelineEditIO.Apply(document, edits);
        if (!PersistTimelineEdit(document, out error))
        {
            DirectorReplayTimelineEditIO.Apply(document, previous);
            return false;
        }
        if (ReferenceEquals(document, playback?.Document))
        {
            ResetReplayVoiceSounds(playback!);
            RefreshPlaybackForVisualChanges(playback!, previous.ViewportTimeline.Visuals, document.ViewportTimeline.Visuals);
        }
        return true;
    }

    private void RefreshPlaybackForVisualChanges(
        Playback active,
        DirectorReplayVisualSettings previous,
        DirectorReplayVisualSettings current)
    {
        if (RequiresWorldVisualRebuild(previous, current))
        {
            RebuildPlaybackWorld(active);
        }

        active.VisualClockDirty = true;
        // Actor binding behavior is fixed; visual changes only affect rendering.
    }

    private static bool RequiresWorldVisualRebuild(
        DirectorReplayVisualSettings previous,
        DirectorReplayVisualSettings current)
    {
        return previous.World.ShowTerrain != current.World.ShowTerrain;
    }

    private void RebuildPlaybackWorld(Playback active)
    {
        active.WorldPlayback?.Dispose();
        active.WorldPlayback = null;
        if (!DirectorReplayPlaybackPolicy.ShouldRebuildWorld(
                active.Document,
                active.QuickMode,
                config.ReplayApplyWorldSnapshot)
            || active.Document.WorldSnapshot.Chunks.Count == 0)
        {
            return;
        }

        DirectorReplayWorldPlayback rebuilt = new(
            capi,
            game,
            active.Document,
            SetApplyingReplayState,
            () => applyingReplayState);
        try
        {
            rebuilt.Start();
            rebuilt.ApplyAt(active.TimeSeconds, synchronize: true);
            active.WorldPlayback = rebuilt;
        }
        catch (Exception exception)
        {
            rebuilt.Dispose();
            capi.Logger.Error(
                "VS Director: replay world could not be refreshed after a visual setting changed: {0}",
                exception);
        }
    }

    private void RebuildPlaybackActors(Playback active)
    {
        bool restartDedicatedRenderer = dedicatedReplayRenderer.IsActive;
        if (restartDedicatedRenderer)
        {
            dedicatedReplayRenderer.Stop();
        }

        RestorePendingBindings(active.Bindings);
        active.Bindings.Clear();
        active.BindingsByEntityId.Clear();
        HashSet<long> claimedEntityIds = new();
        bool preferLiveActors = !config.ReplayUseDedicatedRenderer
            && active.Document.Actors.Count > IndependentActorLimitForDenseReplay;
        foreach (DirectorReplayActorTrack actor in active.Document.Actors)
        {
            ActorBinding? binding = CreatePlaybackBinding(
                actor,
                preferLiveActors,
                claimedEntityIds,
                out _);
            if (binding is null)
            {
                continue;
            }

            active.Bindings.Add(binding);
            active.BindingsByEntityId[binding.Entity.EntityId] = binding;
            InitializePlaybackBinding(binding);
        }

        SuppressLoadedRealityEntities(active);
        if (restartDedicatedRenderer)
        {
            try
            {
                dedicatedReplayRenderer.Start(
                    active.Bindings.Select(binding => binding.Entity),
                    active.Document.ParticleEvents.Count);
                foreach (ActorBinding binding in active.Bindings)
                {
                    if (!ReferenceEquals(binding.Entity, game.EntityPlayer))
                    {
                        binding.DedicatedAnimationPoseReady = false;
                        ResetDedicatedReplayAnimationWarmup(binding);
                    }
                }
            }
            catch (Exception exception)
            {
                capi.Logger.Warning(
                    "VS Director: dedicated replay renderer could not be refreshed after actor settings changed: {0}",
                    exception.GetBaseException().Message);
                dedicatedReplayRenderer.Stop();
            }
        }

        active.TimedEventSeekPending = true;
        active.AppliedTimeSeconds = -1d;
        ApplyPlaybackFrame(active);
    }

    private bool PersistTimelineEdit(DirectorReplayDocument document, out string error)
    {
        error = string.Empty;
        if (ReferenceEquals(document, recording))
        {
            return true;
        }

        DirectorReplayStore? activeStore = store;
        if (!ReferenceEquals(document, playback?.Document) || activeStore is null)
        {
            error = "replay-not-active";
            return false;
        }

        try
        {
            activeStore.SaveTimelineEdits(playback!.SourcePath, document);
            return true;
        }
        catch (Exception exception)
        {
            capi.Logger.Error("VS Director: replay timeline edit could not be saved: {0}", exception);
            error = exception.Message;
            return false;
        }
    }

    private static DirectorReplayMarker? ResolveMarker(
        IReadOnlyList<DirectorReplayMarker> markers,
        string selector)
    {
        string value = selector?.Trim() ?? string.Empty;
        if (int.TryParse(value, out int index) && index >= 1 && index <= markers.Count)
        {
            return markers[index - 1];
        }
        if (Guid.TryParse(value, out Guid id))
        {
            return markers.FirstOrDefault(item => item.Id == id);
        }
        return markers.FirstOrDefault(
            item => string.Equals(item.Label, value, StringComparison.OrdinalIgnoreCase));
    }

    private static DirectorReplaySpeedKeyframe? ResolveSpeedKeyframe(
        IReadOnlyList<DirectorReplaySpeedKeyframe> keyframes,
        string selector)
    {
        string value = selector?.Trim() ?? string.Empty;
        if (int.TryParse(value, out int index) && index >= 1 && index <= keyframes.Count)
        {
            return keyframes[index - 1];
        }
        return Guid.TryParse(value, out Guid id)
            ? keyframes.FirstOrDefault(item => item.Id == id)
            : null;
    }

    public Entity? ResolveReplayActor(string? playerUid, long entityId)
        => ResolveReplayActor(null, playerUid, entityId);

    public Entity? ResolveReplayActor(
        string? actorKey,
        string? playerUid,
        long entityId)
    {
        Playback? active = playback;
        if (active is null)
        {
            return null;
        }

        ActorBinding? binding = null;
        if (!string.IsNullOrWhiteSpace(actorKey))
        {
            binding = active.Bindings.FirstOrDefault(candidate =>
                string.Equals(candidate.Track.ActorKey, actorKey, StringComparison.Ordinal));
        }
        if (binding is null && !string.IsNullOrWhiteSpace(playerUid))
        {
            binding = active.Bindings.FirstOrDefault(candidate =>
                string.Equals(candidate.Track.PlayerUid, playerUid, StringComparison.Ordinal));
        }
        if (binding is null && entityId != 0L)
        {
            binding = active.Bindings.FirstOrDefault(candidate =>
                candidate.Track.EntityId == entityId
                || candidate.Track.ReplayEntityId == entityId);
        }
        return binding?.Entity;
    }

    public bool TryResolveActor(
        string actorSelector,
        out DirectorReplayActorPathSource source,
        out Entity? entity)
    {
        source = default;
        entity = null;
        Playback? active = playback;
        DirectorReplayActorTrack? actor = active is null
            ? null
            : ResolveActorTrack(active.Document, actorSelector);
        if (actor is null || active is null)
        {
            return false;
        }

        ActorBinding? binding = active.Bindings.FirstOrDefault(
            candidate => string.Equals(candidate.Track.ActorKey, actor.ActorKey, StringComparison.Ordinal));
        if (binding is null)
        {
            return false;
        }

        source = new DirectorReplayActorPathSource(
            actor.ActorKey,
            ActorDisplayName(actor),
            actor.PlayerUid,
            actor.EntityId,
            actor.EntityCode,
            actor.Samples.Count,
            IsPlayerActor(actor));
        entity = binding.Entity;
        return true;
    }

    public bool TryBuildActorPerformance(
        string actorSelector,
        string requestedName,
        out DirectorActorPerformance performance,
        out DirectorReplayActorPathSource source,
        out string error)
    {
        performance = new DirectorActorPerformance();
        source = default;
        error = string.Empty;
        Playback? active = playback;
        if (active is null)
        {
            error = "replay-not-playing";
            return false;
        }

        DirectorReplayActorTrack? actor = ResolveActorTrack(active.Document, actorSelector);
        if (actor is null)
        {
            error = "actor-path-actor-not-found";
            return false;
        }

        source = new DirectorReplayActorPathSource(
            actor.ActorKey,
            ActorDisplayName(actor),
            actor.PlayerUid,
            actor.EntityId,
            actor.EntityCode,
            actor.Samples.Count,
            IsPlayerActor(actor));
        return DirectorActorPerformanceImporter.TryCreate(
            actor,
            requestedName,
            out performance,
            out error,
            active.Document.Id);
    }

    public bool TryBuildAction(
        string actorSelector,
        double startSeconds,
        double endSeconds,
        string requestedName,
        out DirectorActionAsset action,
        out DirectorReplayActorPathSource source,
        out string error)
    {
        action = new DirectorActionAsset();
        source = default;
        error = string.Empty;
        Playback? active = playback;
        if (active is null)
        {
            error = "replay-not-playing";
            return false;
        }
        DirectorReplayActorTrack? actor = ResolveActorTrack(active.Document, actorSelector);
        if (actor is null)
        {
            error = "actor-path-actor-not-found";
            return false;
        }
        source = new DirectorReplayActorPathSource(
            actor.ActorKey,
            ActorDisplayName(actor),
            actor.PlayerUid,
            actor.EntityId,
            actor.EntityCode,
            actor.Samples.Count,
            IsPlayerActor(actor));
        return DirectorActionImporter.TryCreateFromReplay(
            actor,
            startSeconds,
            endSeconds,
            requestedName,
            out action,
            out error,
            active.Document.Id);
    }

    public bool StartLiveActionRecording(
        string actorSelector,
        string requestedName,
        out DirectorReplayActorPathSource source,
        out string error)
    {
        source = default;
        error = string.Empty;
        if (CreationOwnsWorld)
        {
            error = "creation-recording-unavailable";
            return false;
        }
        if (liveActionCapture is not null)
        {
            error = "action-live-recording-active";
            return false;
        }
        Entity? entity = ResolveLiveActionEntity(actorSelector, out source);
        if (entity is null)
        {
            error = "actor-path-actor-not-found";
            return false;
        }
        string name = string.IsNullOrWhiteSpace(requestedName)
            ? source.DisplayName + " Action"
            : requestedName.Trim();
        DirectorReplayActorTrack track = new()
        {
            ActorKey = source.ActorKey,
            EntityId = source.EntityId,
            PlayerUid = source.PlayerUid,
            EntityCode = source.EntityCode,
            DisplayName = source.DisplayName,
            ReplayEntityId = long.MinValue + 1L,
            SimulationRange = entity.SimulationRange,
            InitialState = TrySerializeEntity(
                entity,
                long.MinValue + 1L,
                useThirdPersonPlayerAnimations: true),
            Samples = new List<DirectorReplayActorSample> { CaptureSample(entity, 0d) }
        };
        liveActionCapture = new LiveActionCapture(name, source, entity, track);
        PlaybackStateChanged?.Invoke();
        return true;
    }

    public bool StopLiveActionRecording(
        out DirectorActionAsset action,
        out DirectorReplayActorPathSource source,
        out string error)
    {
        action = new DirectorActionAsset();
        source = default;
        error = string.Empty;
        LiveActionCapture? capture = liveActionCapture;
        if (capture is null)
        {
            error = "action-live-not-recording";
            return false;
        }
        liveActionCapture = null;
        source = capture.Source;
        double duration = Math.Max(capture.ElapsedSeconds, capture.Track.Samples.LastOrDefault()?.TimeSeconds ?? 0d);
        try
        {
            AddOrReplaceSample(capture.Track, CaptureSample(capture.Entity, duration));
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: final live action frame could not be sampled: {0}", exception.Message);
        }
        PlaybackStateChanged?.Invoke();
        if (duration <= TimeEpsilon || capture.Track.Samples.Count < 2)
        {
            error = "action-live-too-short";
            return false;
        }
        return DirectorActionImporter.TryCreateFromReplay(
            capture.Track,
            0d,
            duration,
            capture.Name,
            out action,
            out error);
    }

    public bool CancelLiveActionRecording()
    {
        if (liveActionCapture is null)
        {
            return false;
        }
        liveActionCapture = null;
        PlaybackStateChanged?.Invoke();
        return true;
    }

    private Entity? ResolveLiveActionEntity(
        string? actorSelector,
        out DirectorReplayActorPathSource source)
    {
        source = default;
        string selector = actorSelector?.Trim() ?? string.Empty;
        if (playback is { } active && selector.Length > 0)
        {
            DirectorReplayActorTrack? replayTrack = ResolveActorTrack(active.Document, selector);
            ActorBinding? binding = replayTrack is null
                ? null
                : active.Bindings.FirstOrDefault(candidate => string.Equals(
                    candidate.Track.ActorKey,
                    replayTrack.ActorKey,
                    StringComparison.Ordinal));
            if (binding is not null)
            {
                source = LiveActionSource(binding.Entity, replayTrack);
                return binding.Entity;
            }
        }

        Entity[] entities = capi.World.LoadedEntities.Values.Where(IsCaptureEntityEligible).ToArray();
        Entity? entity = selector.Length == 0
            ? capi.World.Player?.Entity
            : entities.FirstOrDefault(candidate => LiveActionSelectorMatches(candidate, selector));
        if (entity is null)
        {
            return null;
        }
        source = LiveActionSource(entity);
        return entity;
    }

    private static bool LiveActionSelectorMatches(Entity entity, string selector)
    {
        DirectorReplayActorPathSource source = LiveActionSource(entity);
        return string.Equals(source.ActorKey, selector, StringComparison.Ordinal)
            || string.Equals(source.PlayerUid, selector, StringComparison.Ordinal)
            || string.Equals(source.DisplayName, selector, StringComparison.OrdinalIgnoreCase)
            || string.Equals(source.EntityCode, selector, StringComparison.OrdinalIgnoreCase)
            || string.Equals(source.EntityId.ToString(CultureInfo.InvariantCulture), selector, StringComparison.Ordinal);
    }

    private static DirectorReplayActorPathSource LiveActionSource(
        Entity entity,
        DirectorReplayActorTrack? replayTrack = null)
    {
        string playerUid = replayTrack?.PlayerUid
            ?? (entity as EntityPlayer)?.PlayerUID
            ?? string.Empty;
        string actorKey = replayTrack?.ActorKey
            ?? (playerUid.Length > 0 ? "player:" + playerUid : "entity:" + entity.EntityId);
        string entityCode = replayTrack?.EntityCode ?? entity.Code?.ToShortString() ?? string.Empty;
        string displayName = replayTrack is null
            ? entity is EntityPlayer player
                ? player.Player?.PlayerName ?? player.PlayerUID ?? actorKey
                : entity.Code?.ToShortString() ?? actorKey
            : ActorDisplayName(replayTrack);
        return new DirectorReplayActorPathSource(
            actorKey,
            displayName,
            playerUid,
            replayTrack?.EntityId ?? entity.EntityId,
            entityCode,
            replayTrack?.Samples.Count ?? 0,
            entity is EntityPlayer || replayTrack is not null && IsPlayerActor(replayTrack));
    }

    private static DirectorReplayActorTrack? ResolveActorTrack(
        DirectorReplayDocument document,
        string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            return null;
        }

        string trimmed = selector.Trim();
        DirectorReplayActorTrack[] actors = document.Actors
            .Where(actor => actor.Samples.Count > 0)
            .OrderByDescending(IsPlayerActor)
            .ThenBy(ActorDisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(actor => actor.ActorKey, StringComparer.Ordinal)
            .ToArray();
        if (int.TryParse(trimmed, out int index) && index >= 1 && index <= actors.Length)
        {
            return actors[index - 1];
        }

        return actors.FirstOrDefault(actor => string.Equals(
                actor.ActorKey,
                trimmed,
                StringComparison.Ordinal))
            ?? actors.FirstOrDefault(actor => !string.IsNullOrWhiteSpace(actor.PlayerUid)
                && string.Equals(actor.PlayerUid, trimmed, StringComparison.Ordinal))
            ?? actors.FirstOrDefault(actor => actor.EntityId.ToString(
                    System.Globalization.CultureInfo.InvariantCulture) == trimmed)
            ?? actors.FirstOrDefault(actor => string.Equals(
                actor.DisplayName,
                trimmed,
                StringComparison.OrdinalIgnoreCase));
    }

    // Only real players: a player UID, or the vanilla player entity. Codes that merely
    // contain "player" are NPCs or corpses (aegisclient:npc-player, dead:playercorpse).
    /// <summary>The recorded player nearest to a point at the prepared playback time.</summary>
    internal DirectorReplayActorTrack? ClosestPlayer(double x, double y, double z, int dimension, string current, string exclude)
        => playback is { } active
            ? DirectorReplayClosestActor.Find(active.Document.Actors.Where(IsPlayerActor), PreparedPlaybackTimeSeconds,
                x, y, z, dimension, current, exclude)
            : null;

    private static bool IsPlayerActor(DirectorReplayActorTrack actor)
        => !string.IsNullOrWhiteSpace(actor.PlayerUid)
            || actor.ActorKey.StartsWith("player:", StringComparison.OrdinalIgnoreCase)
            || string.Equals(actor.EntityCode, "game:player", StringComparison.OrdinalIgnoreCase)
            || string.Equals(actor.EntityCode, "player", StringComparison.OrdinalIgnoreCase);

    private static string ActorDisplayName(DirectorReplayActorTrack actor)
    {
        if (!string.IsNullOrWhiteSpace(actor.DisplayName))
        {
            return actor.DisplayName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(actor.PlayerUid))
        {
            return actor.PlayerUid.Trim();
        }

        if (!string.IsNullOrWhiteSpace(actor.EntityCode))
        {
            return actor.EntityCode.Trim();
        }

        return actor.ActorKey;
    }

    public bool StartExport(
        IReadOnlyList<CameraPath> paths,
        double startSeconds,
        double endSeconds,
        double timeScale,
        out string error)
    {
        DirectorRecordingTrack[] tracks = paths.Select(path => new DirectorRecordingTrack
        {
            Id = path.Id,
            Name = path.Name,
            SourceType = DirectorRecordingSourceType.Path,
            SourceId = path.Id,
            Enabled = true
        }).ToArray();
        return StartTrackExport(tracks, startSeconds, endSeconds, timeScale, out error);
    }

    public bool StartTrackExport(
        IReadOnlyList<DirectorRecordingTrack> tracks,
        double startSeconds,
        double endSeconds,
        double timeScale,
        out string error)
        => StartTrackExport(
            tracks,
            startSeconds,
            endSeconds,
            timeScale,
            new DirectorReplayExportOptions
            {
                FramesPerSecond = config.RecordingFrameRate,
                Width = game.Width,
                Height = game.Height,
                Encoder = config.OffscreenEncoder,
                VideoQuality = config.FfmpegVideoCrf,
                VideoBitrateKbps = config.OffscreenVideoBitrateKbps,
                IncludeAudio = true,
                AudioBitrateKbps = config.FfmpegAudioBitrateKbps,
                SoftwarePreset = config.FfmpegVideoPreset,
                OutputDirectory = config.RecordingOutputDirectory,
                FfmpegPath = config.FfmpegPath,
                SettleFrames = config.ReplayExportWarmupFrames
            },
            out error);

    public bool StartTrackExport(
        IReadOnlyList<DirectorRecordingTrack> tracks,
        double startSeconds,
        double endSeconds,
        double timeScale,
        DirectorReplayExportOptions options,
        out string error)
    {
        Playback? active = playback;
        if (active is null || IsLoading)
        {
            error = "replay-not-playing";
            return false;
        }

        if (endSeconds > active.Document.DurationSeconds + TimeEpsilon)
        {
            error = "replay-export-range";
            return false;
        }

        if (IsExporting)
        {
            error = "replay-export-active";
            return false;
        }

        ClearIndependentVoiceExportStatus();

        if (options.Backend == DirectorReplayExportBackend.IndependentAudio)
        {
            return StartIndependentVoiceExport(active, startSeconds, endSeconds, out error);
        }

        if (options.Backend == DirectorReplayExportBackend.Obs)
        {
            return StartObsExport(
                active,
                tracks.FirstOrDefault()?.Name ?? active.Document.Name,
                startSeconds,
                endSeconds,
                timeScale,
                options,
                out error);
        }

        active.Paused = true;
        return exporter.Start(
            active.Document.Name,
            tracks,
            active.Document.ViewportTimeline,
            startSeconds,
            endSeconds,
            timeScale,
            options,
            active.Document,
            capi.World.Player?.PlayerUID ?? string.Empty,
            out error);
    }

    public bool StopExport()
    {
        if (StopIndependentVoiceExport())
        {
            return true;
        }
        if (obsExport is { IsActive: true } obs)
        {
            BeginObsExportStop(obs, completed: false);
            return true;
        }

        bool active = exporter.IsExporting;
        exporter.Stop();
        return active;
    }

    private bool StartIndependentVoiceExport(
        Playback active,
        double startSeconds,
        double endSeconds,
        out string error)
    {
        error = string.Empty;
        if (!double.IsFinite(startSeconds)
            || !double.IsFinite(endSeconds)
            || startSeconds < 0d
            || endSeconds <= startSeconds
            || endSeconds > active.Document.DurationSeconds + TimeEpsilon)
        {
            error = "replay-export-range";
            return false;
        }

        // Recorded lists are immutable during playback. Snapshot only the
        // editable timeline; never expand actors or world payloads for audio.
        DirectorReplayDocument document = DirectorReplayAudioExporter.CreateVoiceSource(active.Document);
        if (document.VoiceFrames.Count == 0)
        {
            error = "replay-voice-export-empty";
            return false;
        }

        string sourceDirectory = Path.GetDirectoryName(active.SourcePath) ?? string.Empty;
        if (sourceDirectory.Length == 0)
        {
            error = "replay-voice-export-path";
            return false;
        }
        string replayFileName = Path.GetFileNameWithoutExtension(active.SourcePath);
        if (!DirectorReplayPages.IsPrimary(active.SourcePath))
            replayFileName = Path.GetFileNameWithoutExtension(replayFileName);
        string folderName = DirectorRecordingFiles.SanitizeFilePart(replayFileName, "Replay")
            + "-voice-" + DateTimeOffset.UtcNow.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss-fff");
        string outputDirectory = Path.Combine(sourceDirectory, folderName);
        CancellationTokenSource cancellation = new();
        lock (independentVoiceExportGate)
        {
            if (independentVoiceExportActive)
            {
                cancellation.Dispose();
                error = "replay-export-active";
                return false;
            }
            independentVoiceExportCancellation?.Dispose();
            independentVoiceExportCancellation = cancellation;
            independentVoiceExportActive = true;
            independentVoiceExportStatus = "exporting-audio";
            independentVoiceExportError = string.Empty;
            independentVoiceExportDirectory = outputDirectory;
            independentVoiceExportOutputFile = string.Empty;
            independentVoiceExportTrackCount = 0;
        }

        _ = Task.Run(() => RunIndependentVoiceExport(
            document,
            startSeconds,
            endSeconds,
            outputDirectory,
            cancellation));
        return true;
    }

    private void RunIndependentVoiceExport(
        DirectorReplayDocument document,
        double startSeconds,
        double endSeconds,
        string outputDirectory,
        CancellationTokenSource cancellation)
    {
        try
        {
            IReadOnlyList<string> paths = DirectorReplayAudioExporter.ExportIndependentVoiceTracks(
                document,
                startSeconds,
                endSeconds,
                outputDirectory,
                cancellation.Token);
            if (paths.Count == 0) throw new InvalidOperationException("replay-voice-export-empty");
            lock (independentVoiceExportGate)
            {
                if (!ReferenceEquals(independentVoiceExportCancellation, cancellation))
                {
                    return;
                }
                independentVoiceExportActive = false;
                independentVoiceExportStatus = "complete";
                independentVoiceExportTrackCount = paths.Count;
                independentVoiceExportOutputFile = paths.FirstOrDefault() ?? string.Empty;
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteIndependentVoiceExport(outputDirectory);
            lock (independentVoiceExportGate)
            {
                if (ReferenceEquals(independentVoiceExportCancellation, cancellation))
                {
                    independentVoiceExportActive = false;
                    independentVoiceExportStatus = "stopped";
                }
            }
        }
        catch (Exception exception)
        {
            lock (independentVoiceExportGate)
            {
                if (ReferenceEquals(independentVoiceExportCancellation, cancellation))
                {
                    independentVoiceExportActive = false;
                    independentVoiceExportStatus = "error";
                    independentVoiceExportError = exception.GetBaseException().Message;
                }
            }
            capi.Logger.Error("VS Director: independent voice export failed: {0}", exception);
        }
    }

    private static void TryDeleteIndependentVoiceExport(string outputDirectory)
    {
        try
        {
            if (Directory.Exists(outputDirectory))
            {
                Directory.Delete(outputDirectory, recursive: true);
            }
        }
        catch
        {
        }
    }

    private bool StopIndependentVoiceExport()
    {
        lock (independentVoiceExportGate)
        {
            if (!independentVoiceExportActive || independentVoiceExportCancellation is null)
            {
                return false;
            }
            independentVoiceExportStatus = "stopping";
            independentVoiceExportCancellation.Cancel();
            return true;
        }
    }

    private void ClearIndependentVoiceExportStatus()
    {
        lock (independentVoiceExportGate)
        {
            if (independentVoiceExportActive)
            {
                return;
            }
            independentVoiceExportCancellation?.Dispose();
            independentVoiceExportCancellation = null;
            independentVoiceExportStatus = "idle";
            independentVoiceExportError = string.Empty;
            independentVoiceExportDirectory = string.Empty;
            independentVoiceExportOutputFile = string.Empty;
            independentVoiceExportTrackCount = 0;
        }
    }

    private bool IsIndependentVoiceExportActive
    {
        get
        {
            lock (independentVoiceExportGate)
            {
                return independentVoiceExportActive;
            }
        }
    }

    private bool HasIndependentVoiceExportStatus
    {
        get
        {
            lock (independentVoiceExportGate)
            {
                return independentVoiceExportActive || independentVoiceExportStatus != "idle";
            }
        }
    }

    private string IndependentVoiceExportStatus
    {
        get
        {
            lock (independentVoiceExportGate)
            {
                return independentVoiceExportStatus;
            }
        }
    }

    private string IndependentVoiceExportError
    {
        get
        {
            lock (independentVoiceExportGate)
            {
                return independentVoiceExportError;
            }
        }
    }

    private string IndependentVoiceExportDirectory
    {
        get
        {
            lock (independentVoiceExportGate)
            {
                return independentVoiceExportDirectory;
            }
        }
    }

    private string IndependentVoiceExportOutputFile
    {
        get
        {
            lock (independentVoiceExportGate)
            {
                return independentVoiceExportOutputFile;
            }
        }
    }

    private int IndependentVoiceExportTrackCount
    {
        get
        {
            lock (independentVoiceExportGate)
            {
                return independentVoiceExportTrackCount;
            }
        }
    }

    private bool StartObsExport(
        Playback active,
        string sceneName,
        double startSeconds,
        double endSeconds,
        double timeScale,
        DirectorReplayExportOptions options,
        out string error)
    {
        error = string.Empty;
        if (!double.IsFinite(startSeconds)
            || !double.IsFinite(endSeconds)
            || endSeconds <= startSeconds
            || !double.IsFinite(timeScale)
            || timeScale < DirectorReplayTimeline.MinSpeed
            || timeScale > DirectorReplayTimeline.MaxSpeed
            || options.FramesPerSecond is < 1 or > 240)
        {
            error = "replay-export-range";
            return false;
        }

        ObsReplayExportSession session = new(
            sceneName,
            startSeconds,
            endSeconds,
            active.TimeSeconds,
            active.Speed,
            active.Paused,
            timeScale,
            options.FramesPerSecond,
            Math.Max(
                options.SettleFrames,
                DefaultExportWarmupFrames),
            active.Document.ViewportTimeline);
        active.Paused = true;
        active.TimeSeconds = startSeconds;
        active.TimedEventSeekPending = true;
        ApplyPlaybackFrame(active);
        obsExport?.Cancellation.Dispose();
        obsExport = session;
        _ = Task.Run(() => PrepareObsExportAsync(session, options.DeepClone()));
        return true;
    }

    private async Task PrepareObsExportAsync(
        ObsReplayExportSession session,
        DirectorReplayExportOptions options)
    {
        DirectorObsWebSocketClient? client = null;
        try
        {
            client = new DirectorObsWebSocketClient(
                options.ObsWebSocketUrl,
                options.ObsWebSocketPassword);
            await client.PrepareAsync(session.Cancellation.Token).ConfigureAwait(false);
            DirectorObsWebSocketClient connected = client;
            client = null;
            capi.Event.EnqueueMainThreadTask(
                () => CompleteObsExportConnection(session, connected),
                "vsdirector-replay-obs-connected");
        }
        catch (Exception exception)
        {
            client?.Dispose();
            string failure = exception.GetBaseException().Message;
            capi.Event.EnqueueMainThreadTask(
                () => FailObsExport(session, failure),
                "vsdirector-replay-obs-connect-failed");
        }
    }

    private void CompleteObsExportConnection(
        ObsReplayExportSession session,
        DirectorObsWebSocketClient client)
    {
        if (!ReferenceEquals(obsExport, session) || session.Cancellation.IsCancellationRequested)
        {
            _ = DisconnectStaleObsClientAsync(client);
            return;
        }
        if (playback is not Playback active)
        {
            _ = DisconnectStaleObsClientAsync(client);
            FailObsExport(session, "replay-not-playing");
            return;
        }

        session.Client = client;
        session.StartGate.MarkConnected();
        active.Paused = true;
        UpdateReplaySoundPauseState(active);
        PlaybackStateChanged?.Invoke();
    }

    private void UpdateObsExportStart(Playback active, bool replayReady)
    {
        ObsReplayExportSession? session = obsExport;
        if (session is not { IsActive: true, Client: not null }
            || !session.StartGate.TryBeginRecording(replayReady))
        {
            return;
        }

        DirectorObsWebSocketClient client = session.Client;
        _ = Task.Run(() => StartObsRecordingAsync(session, client));
    }

    private async Task StartObsRecordingAsync(
        ObsReplayExportSession session,
        DirectorObsWebSocketClient client)
    {
        try
        {
            await client.StartRecordingAsync(session.Cancellation.Token).ConfigureAwait(false);
            capi.Event.EnqueueMainThreadTask(
                () => CompleteObsRecordingStart(session, client),
                "vsdirector-replay-obs-recording-started");
        }
        catch (Exception exception)
        {
            string failure = exception.GetBaseException().Message;
            capi.Event.EnqueueMainThreadTask(
                () => FailObsRecordingStart(session, client, failure),
                "vsdirector-replay-obs-recording-start-failed");
        }
    }

    private void CompleteObsRecordingStart(
        ObsReplayExportSession session,
        DirectorObsWebSocketClient client)
    {
        if (!ReferenceEquals(obsExport, session)
            || session.Status == "stopping"
            || !ReferenceEquals(session.Client, client))
        {
            if (session.Status != "stopping")
            {
                _ = StopStaleObsExportAsync(client);
            }
            return;
        }
        if (playback is not Playback active)
        {
            session.Client = null;
            _ = StopStaleObsExportAsync(client);
            FailObsExport(session, "replay-not-playing");
            return;
        }

        session.StartGate.CompleteRecordingStart();
        session.Status = "rendering";
        active.Paused = true;
        active.TimeSeconds = session.StartSeconds;
        UpdateReplaySoundPauseState(active);
        PlaybackStateChanged?.Invoke();
    }

    private void FailObsRecordingStart(
        ObsReplayExportSession session,
        DirectorObsWebSocketClient client,
        string failure)
    {
        session.StartGate.FailRecordingStart();
        if (!ReferenceEquals(obsExport, session)
            || session.Status == "stopping"
            || !ReferenceEquals(session.Client, client))
        {
            return;
        }

        session.Client = null;
        _ = DisconnectStaleObsClientAsync(client);
        FailObsExport(session, failure);
    }

    private void UpdateObsExport(Playback active)
    {
        ObsReplayExportSession? session = obsExport;
        if (session is not { IsActive: true, Client: not null }
            || !session.StartGate.RecordingStarted
            || active.TimeSeconds < session.EndSeconds - TimeEpsilon)
        {
            return;
        }
        active.TimeSeconds = session.EndSeconds;
        ApplyPlaybackFrame(active);
        BeginObsExportStop(session, completed: true);
    }

    private void BeginObsExportStop(ObsReplayExportSession session, bool completed)
    {
        if (!ReferenceEquals(obsExport, session) || session.Status == "stopping")
        {
            return;
        }
        session.Status = "stopping";
        bool recordingMayHaveStarted = session.StartGate.RecordingStarted
            || session.StartGate.RecordingStartPending;
        session.Cancellation.Cancel();
        if (playback is Playback active)
        {
            active.Paused = true;
        }
        if (session.Client is not DirectorObsWebSocketClient client)
        {
            session.Status = completed ? "complete" : "stopped";
            RestoreAfterObsExport(session);
            return;
        }
        session.Client = null;
        _ = Task.Run(async () =>
        {
            string outputPath = string.Empty;
            string failure = string.Empty;
            try
            {
                if (recordingMayHaveStarted)
                {
                    try
                    {
                        outputPath = await client.StopRecordingAsync().ConfigureAwait(false);
                    }
                    catch when (!session.StartGate.RecordingStarted)
                    {
                        // A canceled StartRecord request may not have reached OBS.
                    }
                }
                await client.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failure = exception.GetBaseException().Message;
            }
            finally
            {
                client.Dispose();
            }
            capi.Event.EnqueueMainThreadTask(
                () => CompleteObsExportStop(session, completed, outputPath, failure),
                "vsdirector-replay-obs-stop");
        });
    }

    private void CompleteObsExportStop(
        ObsReplayExportSession session,
        bool completed,
        string outputPath,
        string failure)
    {
        if (!ReferenceEquals(obsExport, session))
        {
            return;
        }
        session.OutputPath = outputPath;
        session.OutputDirectory = string.IsNullOrWhiteSpace(outputPath)
            ? string.Empty
            : Path.GetDirectoryName(outputPath) ?? string.Empty;
        session.Error = failure;
        session.Status = failure.Length > 0 ? "error" : completed ? "complete" : "stopped";
        RestoreAfterObsExport(session);
    }

    private void FailObsExport(ObsReplayExportSession session, string failure)
    {
        if (!ReferenceEquals(obsExport, session))
        {
            return;
        }
        session.Error = failure;
        session.Status = session.Cancellation.IsCancellationRequested ? "stopped" : "error";
        RestoreAfterObsExport(session);
    }

    private void RestoreAfterObsExport(ObsReplayExportSession session)
    {
        if (session.Restored || playback is not Playback active)
        {
            return;
        }
        session.Restored = true;
        active.Speed = session.RestoreSpeed;
        active.TimeSeconds = Math.Clamp(
            session.RestoreTimeSeconds,
            0d,
            active.Document.DurationSeconds);
        active.Paused = session.RestorePaused;
        active.TimedEventSeekPending = true;
        ApplyPlaybackFrame(active);
        UpdateReplaySoundPauseState(active);
        PlaybackStateChanged?.Invoke();
    }

    private static async Task StopStaleObsExportAsync(DirectorObsWebSocketClient client)
    {
        try
        {
            _ = await client.StopRecordingAsync().ConfigureAwait(false);
            await client.DisconnectAsync().ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            client.Dispose();
        }
    }

    private static async Task DisconnectStaleObsClientAsync(DirectorObsWebSocketClient client)
    {
        try
        {
            await client.DisconnectAsync().ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            client.Dispose();
        }
    }

    public void StopPlayback()
    {
        StopTerrainHider();
        StopGhostTerrain();
        ResetUnreachableChunkWindows();
        lastRoute = lastStreamingPlan = null;
        lastObservationCenters = null;
        lastObservationRadius = -1;
        scopeUnderground = false; scopePendingSince = -1; scopeChunkY = null;
        pendingCameraColumn = null;
        replayLoadOverlayVisible = false;
        StopIndependentVoiceExport();
        if (obsExport is { IsActive: true } obs)
        {
            BeginObsExportStop(obs, completed: false);
        }
        exporter.Stop();
        PendingReplayLoad? loading = pendingLoad;
        pendingLoad = null;
        if (loading is not null)
        {
            loading.Cancellation.Cancel();
            loading.Cancellation.Dispose();
        }

        PendingPlaybackStart? starting = pendingPlaybackStart;
        pendingPlaybackStart = null;
        if (starting is not null)
        {
            RestorePendingBindings(starting.Bindings);
        }

        Playback? active = playback;
        bool dedicatedWasActive = dedicatedReplayRenderer.IsActive;
        if (ReferenceEquals(dedicatedAnimationWarmupOwner, this))
        {
            dedicatedAnimationWarmupEntity = null;
            dedicatedAnimationWarmupOwner = null;
        }
        try
        {
            // Restore detached entity renderers before RemoveGhost.  The
            // engine's despawn path owns disposal once the registry is back.
            dedicatedReplayRenderer.Stop();
        }
        catch (Exception exception)
        {
            capi.Logger.Warning(
                "VS Director: dedicated replay renderer cleanup failed: {0}",
                exception.GetBaseException().Message);
        }
        playback = null;
        if (capi.World is ClientMain ambientGame)
        {
            DirectorReplayAmbientParticlePatch.Release(ambientGame);
        }
        visualEnvironment.Restore();
        ResetReplayParticleFrameState();
        SetPlaybackChunkBuffering(false);
        try
        {
            if (active is not null)
            {
                ResetReplaySounds(active, restoreAtCurrentTime: false);
                SetApplyingReplayState(true);
                foreach (ActorBinding binding in active.Bindings)
                {
                    try
                    {
                        if (binding.IsGhost)
                        {
                            RemoveGhost(binding.Entity);
                            continue;
                        }

                        replayThirdPersonIds.Remove(binding.Entity.EntityId);

                        if (binding.SavedFullState.Length > 0)
                        {
                            ApplyEntityState(binding.Entity, binding.SavedFullState);
                        }

                        ApplySample(binding.Entity, binding.SavedState, binding, forceAnimations: true);
                        if (binding.SavedItemSpawnedMilliseconds is long spawned
                            && binding.Entity is EntityItem item)
                        {
                            item.itemSpawnedMilliseconds = spawned;
                        }
                        if (binding.Entity is EntityPlayer restoredPlayer)
                        {
                            if (binding.SavedTpUseFpAnimations is bool tpUseFp)
                            {
                                restoredPlayer.TpAnimManager.UseFpAnmations = tpUseFp;
                            }
                            if (binding.SavedSelfUseFpAnimations is bool selfUseFp)
                            {
                                restoredPlayer.SelfFpAnimManager.UseFpAnmations = selfUseFp;
                            }
                            restoredPlayer.MarkShapeModified();
                        }
                        binding.Entity.IsRendered = binding.SavedRendered;
                        binding.Entity.IsShadowRendered = binding.SavedShadowRendered;
                    }
                    catch (Exception exception)
                    {
                        capi.Logger.Warning(
                            "VS Director: replay actor '{0}' could not be restored cleanly: {1}",
                            binding.Track.DisplayName,
                            exception.Message);
                    }
                }

                active.WorldPlayback?.Dispose();
                DisposeReplayWorldOwnedSounds(active);
                EndActorLoops(active);
                RestoreSuppressedLiveSpatialSounds(active);
                game.timelapse = active.SavedTimelapseStep;
                game.timelapsedCurrent = active.SavedTimelapseCurrent;
                game.timelapseEnd = active.SavedTimelapseEnd;
                capi.World.Calendar.Timelapse = active.SavedCalendarTimelapse;
                capi.World.Calendar.CalendarSpeedMul = active.SavedCalendarSpeedMultiplier;
                capi.World.Calendar.SeasonOverride = active.SavedSeasonOverride;
                RefreshVisualCalendar();
                if (!dedicatedWasActive)
                {
                    ClearReplayParticles();
                }
            }
        }
        finally
        {
            RestoreSuppressedLiveEntities();
            replayThirdPersonIds.Clear();
            SetApplyingReplayState(false);
            singleplayerWorldSuspension.Release();
            inputLockHandler(false);
        }
    }

    private void RestorePendingBindings(IEnumerable<ActorBinding> bindings)
    {
        bool wasApplyingReplayState = applyingReplayState;
        SetApplyingReplayState(true);
        try
        {
            foreach (ActorBinding binding in bindings)
            {
                try
                {
                    if (binding.IsGhost)
                    {
                        RemoveGhost(binding.Entity);
                        continue;
                    }

                    replayThirdPersonIds.Remove(binding.Entity.EntityId);
                    if (binding.SavedFullState.Length > 0)
                    {
                        ApplyEntityState(binding.Entity, binding.SavedFullState);
                    }
                    ApplySample(binding.Entity, binding.SavedState, binding, forceAnimations: true);
                    if (binding.SavedItemSpawnedMilliseconds is long spawned
                        && binding.Entity is EntityItem item)
                    {
                        item.itemSpawnedMilliseconds = spawned;
                    }
                    if (binding.Entity is EntityPlayer restoredPlayer)
                    {
                        if (binding.SavedTpUseFpAnimations is bool tpUseFp)
                        {
                            restoredPlayer.TpAnimManager.UseFpAnmations = tpUseFp;
                        }
                        if (binding.SavedSelfUseFpAnimations is bool selfUseFp)
                        {
                            restoredPlayer.SelfFpAnimManager.UseFpAnmations = selfUseFp;
                        }
                        restoredPlayer.MarkShapeModified();
                    }
                    binding.Entity.IsRendered = binding.SavedRendered;
                    binding.Entity.IsShadowRendered = binding.SavedShadowRendered;
                }
                catch (Exception exception)
                {
                    capi.Logger.Debug(
                        "VS Director: partially initialized replay actor could not be restored: {0}",
                        exception.Message);
                }
            }
        }
        finally
        {
            SetApplyingReplayState(wasApplyingReplayState);
        }

        RestoreSuppressedLiveEntities();
        replayThirdPersonIds.Clear();
    }

    // Give the server time to stream chunks after a teleport before snapshotting.
    private const double DimensionCaptureDelaySeconds = 1.5d;

    private void TrackRecordingDimension(DirectorReplayDocument document)
    {
        if (!CaptureWorld)
        {
            return;
        }

        int dimension = capi.World.Player?.Entity?.Pos.Dimension ?? recordingDimension;
        if (dimension != recordingDimension)
        {
            recordingDimension = dimension;
            recordingDimensionChangedAt = recordingElapsedSeconds;
        }
        if (capturedWorldDimensions.Contains(dimension)
            || recordingElapsedSeconds - recordingDimensionChangedAt < DimensionCaptureDelaySeconds)
        {
            return;
        }
        CaptureVisitedDimension(document, dimension);
    }

    private void CaptureVisitedDimension(DirectorReplayDocument document, int dimension)
    {
        capturedWorldDimensions.Add(dimension);
        try
        {
            DirectorReplayWorldSnapshot captured = DirectorReplayWorldCapture.Capture(
                capi,
                game,
                config.ReplaySnapshotRadiusChunks,
                cameraCenter: null,
                config.ReplayRangeBelowBlocks,
                config.ReplayRangeAboveBlocks);
            if (captured.Chunks.Count == 0)
            {
                capi.Logger.Warning(
                    "VS Director: no chunks were loaded in dimension {0}; its terrain cannot be included in this replay.",
                    dimension);
                return;
            }

            DirectorReplayWorldSnapshot target = document.WorldSnapshot;
            HashSet<(int, int, int, int)> known = new(target.Chunks
                .Select(chunk => (chunk.Dimension, chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ)));
            int added = 0;
            foreach (DirectorReplayChunkSnapshot chunk in captured.Chunks)
            {
                chunk.Dimension = dimension;
                chunk.PreserveOnTrim = true;
                if (!known.Add((chunk.Dimension, chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ)))
                {
                    continue;
                }
                target.Chunks.Add(chunk);
                recordingSnapshotChunks[new ChunkKey(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension)] = chunk;
                added++;
            }
            foreach (DirectorReplayBlockEntitySnapshot entity in captured.BlockEntities)
            {
                target.BlockEntities.Add(entity);
            }
            capi.Logger.Notification(
                "VS Director: captured {0} terrain chunks in dimension {1} for this replay.",
                added,
                dimension);
        }
        catch (Exception exception)
        {
            capi.Logger.Warning(
                "VS Director: terrain capture failed in dimension {0}: {1}",
                dimension,
                exception.Message);
        }
    }

    private DirectorReplayTerrainHider? terrainHider;

    private void SendStrictSurface(HashSet<(int X, int Y, int Z)>? boxes)
    {
        if (capi.Network.GetChannel(VSDirector.Networking.DirectorNetwork.ChannelName) is not IClientNetworkChannel channel) return;
        var request = new VSDirector.Networking.DirectorStrictSurfaceRequest { Active = boxes is not null };
        if (boxes is not null)
        {
            request.Xs = boxes.Select(b => b.X).ToArray();
            request.Ys = boxes.Select(b => b.Y).ToArray();
            request.Zs = boxes.Select(b => b.Z).ToArray();
        }
        try { VSDirector.Networking.DirectorNetwork.TrySendPacket(channel, request); }
        catch (Exception exception) { capi.Logger.Warning("VS Director: strict surface request failed: {0}", exception.Message); }
    }

    /// <summary>Loaded chunks hidden because the playing replay did not record them.</summary>
    public int HiddenUnrecordedChunks => terrainHider?.HiddenCount ?? 0;

    private void UpdateTerrainHider()
    {
        DirectorReplayDocument? document = playback?.Document;
        bool strict = config.ReplayStrictSurfaceOnly && !IsExporting;
        if (document is null || !(config.ReplayHideUnrecordedTerrain || strict) || document.WorldSnapshot.Chunks.Count == 0)
        {
            StopTerrainHider();
            return;
        }

        if (!ReferenceEquals(terrainHider?.Document, document))
        {
            StopTerrainHider();
            terrainHider = new DirectorReplayTerrainHider(game, document);
        }
        // Strict surface test: hide every box that is not surface, live or recorded.
        if (strict && !terrainHider.HasAllowList && playback?.WorldPlayback?.SurfaceBoxes is { } surface)
        {
            terrainHider.SetAllowed(surface);
            // Never build meshes for anything else either.
            var internalBoxes = surface
                .Select(b => (b.X, b.Y + b.Dimension * GlobalConstants.DimensionSizeInChunks, b.Z)).ToHashSet();
            ReplayStrictSurfaceTessellationPatch.SetAllowed(internalBoxes, game);
            // And ask the server (when it runs VS Director) not to send anything else.
            SendStrictSurface(internalBoxes);
        }
        else if (!strict && terrainHider.HasAllowList)
        {
            terrainHider.SetAllowed(null);
            ReplayStrictSurfaceTessellationPatch.SetAllowed(null, game);
            SendStrictSurface(null);
        }

        // Real time, not game time: exports and the singleplayer pause menu
        // stop the game clock while chunks keep loading and meshing.
        terrainHider.Update(Environment.TickCount64 / 1000d);
    }

    private DirectorReplayGhostTerrain? ghostTerrain;

    /// <summary>Client-only chunks built from the playing replay's recorded terrain.</summary>
    public int GhostTerrainChunks => ghostTerrain?.GhostCount ?? 0;

    /// <summary>
    /// True when recorded terrain the server will not send is built on the client
    /// instead: multiplayer, and the server does not stream terrain for replays.
    /// </summary>
    private const int GhostObservationRadiusChunks = 2;

    private HashSet<DirectorReplayPreloadColumn>? GhostObservationColumns(Playback active)
    {
        var columns = new HashSet<DirectorReplayPreloadColumn>();
        void Around(double x, double z, int dimension)
        {
            if (!double.IsFinite(x) || !double.IsFinite(z)) return;
            int cx = (int)Math.Floor(x / GlobalConstants.ChunkSize), cz = (int)Math.Floor(z / GlobalConstants.ChunkSize);
            for (int dx = -GhostObservationRadiusChunks; dx <= GhostObservationRadiusChunks; dx++)
            for (int dz = -GhostObservationRadiusChunks; dz <= GhostObservationRadiusChunks; dz++)
                columns.Add(new DirectorReplayPreloadColumn(cx + dx, cz + dz, dimension));
        }
        if (controller.IsActive && controller.CurrentPose is { } pose) Around(pose.X, pose.Z, pose.Dimension);
        if (DirectorReplayAnchorSelector.TrySelect(active.Document, active.TimeSeconds,
                capi.World.Player?.PlayerUID ?? string.Empty, out DirectorReplayAnchorPose anchor))
            Around(anchor.X, anchor.Z, anchor.Dimension);
        // Nothing to anchor to (yet): keep the old rule, every chunk holds playback.
        return columns.Count == 0 ? null : columns;
    }

    /// <summary>
    /// Where replay terrain matters right now, in block coordinates: [0] the recording
    /// player, [1] where they are heading, then the camera.
    /// </summary>
    private IReadOnlyList<(double X, double Z)> GhostFocusPoints()
    {
        var points = new List<(double X, double Z)>(3);
        // While the start is pending there is no playback yet: use the starting replay at 0 s.
        DirectorReplayDocument? document = playback?.Document ?? pendingPlaybackStart?.Document;
        double time = playback?.TimeSeconds ?? 0d;
        if (document is not null && ReplayTerrainFocus(document, time) is { } focus)
        {
            points.Add((focus.X * GlobalConstants.ChunkSize, focus.Z * GlobalConstants.ChunkSize));
            points.Add((focus.AheadX * GlobalConstants.ChunkSize, focus.AheadZ * GlobalConstants.ChunkSize));
        }
        if (controller.IsActive && controller.CurrentPose is { } pose) points.Add((pose.X, pose.Z));
        return points;
    }

    private bool UsesGhostTerrain(DirectorReplayDocument document)
        => config.ReplayShowFarTerrain
            && document.WorldSnapshot.Chunks.Count > 0
            && (IsSingleplayerOtherWorld(document)
                || !capi.IsSinglePlayer && CanPreloadRemoteTerrain?.Invoke() != true);

    /// <summary>
    /// A replay recorded in another world, watched in singleplayer. Asking the local
    /// server for that terrain makes it generate this world's land there (slow, and
    /// not what was recorded), so the recorded terrain is built client-side instead.
    /// </summary>
    private bool IsSingleplayerOtherWorld(DirectorReplayDocument? document)
        => capi.IsSinglePlayer
            && document is not null
            && document.WorldId.Length > 0
            && !string.Equals(document.WorldId, capi.World.SavegameIdentifier, StringComparison.Ordinal);

    /// <summary>Remote chunks come from the server for this replay (VS Director server, not a ghost-terrain replay).</summary>
    private bool PreloadsRemoteTerrain(DirectorReplayDocument? document)
        => CanPreloadRemoteTerrain?.Invoke() == true
            && !(document is not null && config.ReplayShowFarTerrain && document.WorldSnapshot.Chunks.Count > 0
                && IsSingleplayerOtherWorld(document));

    private void UpdateGhostTerrain()
    {
        DirectorReplayDocument? document = playback?.Document;
        if (document is null || !UsesGhostTerrain(document))
        {
            StopGhostTerrain();
            return;
        }

        if (!ReferenceEquals(ghostTerrain?.Document, document))
        {
            StopGhostTerrain();
            ghostTerrain = new DirectorReplayGhostTerrain(capi, game, document, ObserveServerRecordingChunkLoad, GhostFocusPoints);
        }

        ghostTerrain.Update(Environment.TickCount64 / 1000d);
    }

    private void StopGhostTerrain()
    {
        DirectorReplayGhostTerrain? ghosts = ghostTerrain;
        ghostTerrain = null;
        try
        {
            ghosts?.Remove();
        }
        catch (Exception exception)
        {
            capi.Logger.Warning("VS Director: could not remove replay-only terrain: {0}", exception.Message);
        }
    }

    private void StopTerrainHider()
    {
        DirectorReplayTerrainHider? hider = terrainHider;
        terrainHider = null;
        // Replay closed or hiding off: build the meshes the strict surface test skipped.
        if (ReplayStrictSurfaceTessellationPatch.Active)
        {
            ReplayStrictSurfaceTessellationPatch.SetAllowed(null, game);
            SendStrictSurface(null);
        }
        try
        {
            hider?.Restore();
        }
        catch (Exception exception)
        {
            capi.Logger.Warning("VS Director: could not show hidden terrain again: {0}", exception.Message);
        }
    }

    public void OnGameTick(float deltaTime)
    {
        DrainOffThreadBlockWork();
        UpdateGhostTerrain();
        UpdateTerrainHider();
        PollPendingSave();
        PollPendingPreloadEditorLoad();
        UpdateLiveActionCapture(deltaTime);
        DirectorReplayDocument? active = recording;
        if (active is null || recordingPaused)
        {
            return;
        }

        TrackRecordingDimension(active);

        ProcessPausedBlockResync(PendingBlockChangesPerTick);
        CaptureAdditionalWorldChunks();
        FlushPendingBlockChanges(PendingBlockChangesPerTick);
        ProcessEntityStateCaptures(EntityStateCapturesPerTick, recordingElapsedSeconds);
        ProcessBlockEntityCapture(BlockEntityChunksPerTick);
        if (game.IsPaused)
        {
            return;
        }

        double dt = float.IsFinite(deltaTime) && deltaTime > 0f ? Math.Min(deltaTime, 1f) : 0d;
        recordingElapsedSeconds += dt;
        recordingAccumulator += dt;
        entityStateAccumulator += dt;

        double sampleInterval = 1d / active.SampleRate;
        if (recordingAccumulator + TimeEpsilon >= sampleInterval)
        {
            recordingAccumulator %= sampleInterval;
            CaptureFrame(recordingElapsedSeconds);
        }

        double stateInterval = 1d / config.ReplayEntityStateRate;
        if (entityStateAccumulator + TimeEpsilon >= stateInterval)
        {
            entityStateAccumulator %= stateInterval;
            CaptureClock(recordingElapsedSeconds);
            QueueEntityStateCapture();
            QueueBlockEntityCapture();
        }
    }

    private void UpdateLiveActionCapture(float deltaTime)
    {
        LiveActionCapture? capture = liveActionCapture;
        if (capture is null || game.IsPaused)
        {
            return;
        }
        double dt = float.IsFinite(deltaTime) && deltaTime > 0f ? Math.Min(deltaTime, 1f) : 0d;
        capture.ElapsedSeconds += dt;
        capture.Accumulator += dt;
        double interval = 1d / DirectorReplayMath.NormalizeSampleRate(config.ReplaySampleRate);
        int maximumCatchUpFrames = 8;
        while (capture.Accumulator + TimeEpsilon >= interval && maximumCatchUpFrames-- > 0)
        {
            capture.Accumulator -= interval;
            double sampleTime = Math.Max(0d, capture.ElapsedSeconds - capture.Accumulator);
            try
            {
                AddOrReplaceSample(capture.Track, CaptureSample(capture.Entity, sampleTime));
            }
            catch (Exception exception)
            {
                capi.Logger.Debug("VS Director: live action frame could not be sampled: {0}", exception.Message);
                liveActionCapture = null;
                PlaybackStateChanged?.Invoke();
                return;
            }
        }
        if (maximumCatchUpFrames < 0)
        {
            capture.Accumulator %= interval;
        }
    }

    public void PrepareFrame(float deltaTime)
    {
        PollPendingSave();
        PollPendingPreloadEditorLoad();
        PollPendingLoad();
        ProcessPendingPlaybackStart();
        UpdateActionPreviewActors(deltaTime);
        replayAllowsOffscreenActorRendering = false;
        Playback? active = playback;
        if (active is null)
        {
            return;
        }

        if (!singleplayerWorldSuspension.Maintain())
        {
            capi.Logger.Warning(
                "VS Director: replay playback stopped because singleplayer suspension is no longer eligible.");
            StopPlayback();
            return;
        }

        if (active.WorldPlayback?.IsSynchronizing == true)
        {
            UpdateObsExportStart(active, replayReady: false);
            ApplyPlaybackFrame(active);
            UpdateReplaySoundPauseState(active);
            return;
        }

        if (!IsPlaybackObservationAreaReady(active.Document, active.TimeSeconds))
        {
            SetPlaybackChunkBuffering(true);
            UpdateObsExportStart(active, replayReady: false);
            ApplyPlaybackFrame(active);
            UpdateReplaySoundPauseState(active);
            return;
        }
        bool resumingCamera = pendingCameraColumn.HasValue;
        SetPlaybackChunkBuffering(false);
        if (resumingCamera)
        {
            pendingCameraColumn = null;
            ApplyPlaybackFrame(active);
            return;
        }

        UpdateObsExportStart(active, IsObsExportStartReady(active));
        if (obsExport is { IsActive: true, Client: not null } obs
            && obs.StartGate.CanAdvanceReplayClock)
        {
            double outputDelta = DirectorReplayPlaybackPolicy.ClampPlaybackDelta(
                deltaTime,
                MaxPlaybackFrameDeltaSeconds);
            active.TimeSeconds = obs.Clock.AdvanceByOutputSeconds(outputDelta);
        }
        bool reachedEnd = false;
        DirectorReplayViewportTimeline elementTimeline = active.Document.ViewportTimeline;
        if (!active.Paused && !game.IsPaused)
        {
            double dt = DirectorReplayPlaybackPolicy.ClampPlaybackDelta(
                deltaTime,
                MaxPlaybackFrameDeltaSeconds);
            double legacySpeed = DirectorReplayTimeline.SampleSpeed(
                active.Document.SpeedKeyframes,
                active.TimeSeconds,
                active.Speed);
            double sampledSpeed = DirectorReplayElementTimeline.SampleTimingRate(
                elementTimeline,
                active.TimeSeconds,
                legacySpeed);
            active.TimeSeconds += dt * sampledSpeed;
            if (active.TimeSeconds >= active.Document.DurationSeconds)
            {
                active.TimeSeconds = active.Document.DurationSeconds;
                active.Paused = true;
                reachedEnd = true;
            }
        }
        ApplyPlaybackFrame(active);
        UpdateReplaySoundPauseState(active);
        UpdateObsExport(active);
        if (reachedEnd)
        {
            PlaybackStateChanged?.Invoke();
        }
    }

    private bool IsObsExportStartReady(Playback active)
        => ReferenceEquals(playback, active)
            && pendingLoad is null
            && pendingPlaybackStart is null
            && !IsSeekPending
            && active.WorldPlayback?.IsSynchronizing != true
            && IsPlaybackObservationAreaReady(active.Document, active.TimeSeconds)
            && IsActiveCameraAreaReady();

    public bool TryStartActionPreviewActor(
        DirectorActionAsset action,
        string actorSelector,
        out string actorKey,
        out string error,
        bool worldVisible = true,
        string entityCode = "",
        double previewDistance = 4d,
        string previewActorKey = "")
    {
        ArgumentNullException.ThrowIfNull(action);
        StopActionPreviewActor();
        actionPreviewDefaultDistance = double.IsFinite(previewDistance)
            ? Math.Clamp(previewDistance, 0.75d, 12d)
            : 4d;
        actionPreviewDistance = actionPreviewDefaultDistance;
        actionPreviewYawOffset = 0d;
        if (!TryCreateActionPreviewBinding(
                action,
                actorSelector,
                ActionPreviewGhostEntityId,
                entityCode,
                previewActorKey,
                out actorKey,
                out error,
                out ActorBinding? binding))
        {
            return false;
        }
        actionPreviewBinding = binding;
        actionPreviewWorldVisible = worldVisible;
        SetReplayEntityVisibility(binding.Entity, worldVisible);
        return true;
    }

    internal bool TryStartActionWorkflowPreviewActor(
        DirectorActionAsset action,
        string sourceActorSelector,
        string workflowActorKey,
        string entityCode,
        out Entity? ghost,
        out string error)
    {
        ghost = null;
        error = string.Empty;
        string actorKey = workflowActorKey?.Trim() ?? string.Empty;
        if (actorKey.Length == 0)
        {
            error = "action-preview-no-model-source";
            return false;
        }
        if (actionWorkflowPreviewBindings.Remove(actorKey, out ActorBinding? existing))
        {
            RemoveActionPreviewBinding(existing);
        }

        long ghostEntityId = ActionPreviewGhostEntityId - 1L - actionWorkflowPreviewBindings.Count;
        while (game.LoadedEntities.ContainsKey(ghostEntityId))
        {
            ghostEntityId--;
        }
        if (!TryCreateActionPreviewBinding(
                action,
                sourceActorSelector,
                ghostEntityId,
                entityCode,
                actorKey,
                out _,
                out error,
                out ActorBinding binding))
        {
            return false;
        }
        actionWorkflowPreviewBindings[actorKey] = binding;
        SetReplayEntityVisibility(binding.Entity, true);
        ghost = binding.Entity;
        return true;
    }

    public bool RotateActionPreview(double deltaYaw)
    {
        if (actionPreviewBinding is null || !double.IsFinite(deltaYaw))
        {
            return false;
        }
        actionPreviewYawOffset = NormalizeRadians(actionPreviewYawOffset + deltaYaw);
        RepositionActionPreview();
        return true;
    }

    public bool ScaleActionPreviewDistance(double scale)
    {
        if (actionPreviewBinding is null || !double.IsFinite(scale) || scale <= 0d)
        {
            return false;
        }
        actionPreviewDistance = Math.Clamp(actionPreviewDistance * scale, 0.75d, 12d);
        RepositionActionPreview();
        return true;
    }

    public bool ResetActionPreviewTransform()
    {
        if (actionPreviewBinding is null)
        {
            return false;
        }
        actionPreviewDistance = actionPreviewDefaultDistance;
        actionPreviewYawOffset = 0d;
        RepositionActionPreview();
        return true;
    }

    private void RepositionActionPreview()
    {
        if (actionPreviewBinding?.Track.Samples.FirstOrDefault() is { } sample)
        {
            PositionActionPreview(sample);
        }
    }

    private static double NormalizeRadians(double value)
    {
        double normalized = value % (Math.PI * 2d);
        return normalized > Math.PI
            ? normalized - Math.PI * 2d
            : normalized < -Math.PI
                ? normalized + Math.PI * 2d
                : normalized;
    }

    private bool TryCreateActionPreviewBinding(
        DirectorActionAsset action,
        string actorSelector,
        long ghostEntityId,
        string entityCodeOverride,
        string actorKeyOverride,
        out string actorKey,
        out string error,
        out ActorBinding binding)
    {
        actorKey = string.Empty;
        error = string.Empty;
        binding = null!;
        if (pendingLoad is not null || pendingPlaybackStart is not null)
        {
            error = "replay-playing";
            return false;
        }
        Entity? sourceEntity = ResolveLiveActionEntity(actorSelector, out _);
        string requestedEntityCode = entityCodeOverride?.Trim() ?? string.Empty;
        Entity? previewSourceEntity = sourceEntity;
        if (requestedEntityCode.Length > 0
            && !string.Equals(
                previewSourceEntity?.Code?.ToShortString(),
                requestedEntityCode,
                StringComparison.OrdinalIgnoreCase))
        {
            previewSourceEntity = capi.World.LoadedEntities.Values.FirstOrDefault(entity =>
                entity.EntityId >= 0L
                && string.Equals(
                    entity.Code?.ToShortString(),
                    requestedEntityCode,
                    StringComparison.OrdinalIgnoreCase));
        }
        string storedEntityCode = action.CompatibleEntityCodes
            .FirstOrDefault(code => !string.IsNullOrWhiteSpace(code)) ?? string.Empty;
        bool usePreviewModel = action.PreviewEntityState is { Length: > 0 }
            && !string.IsNullOrWhiteSpace(action.PreviewEntityCode);
        bool useStoredModel = !usePreviewModel
            && action.InitialEntityState is { Length: > 0 }
            && storedEntityCode.Length > 0;
        string entityCode = requestedEntityCode.Length > 0
            ? requestedEntityCode
            : usePreviewModel
                ? action.PreviewEntityCode
                : useStoredModel
                    ? storedEntityCode
                    : sourceEntity?.Code?.ToShortString() ?? string.Empty;
        byte[] initialState = requestedEntityCode.Length > 0
            ? previewSourceEntity is not null
                ? TrySerializeEntity(
                    previewSourceEntity,
                    ghostEntityId,
                    useThirdPersonPlayerAnimations: true)
                : TryCreatePreviewEntityState(requestedEntityCode, ghostEntityId)
            : usePreviewModel
                ? CloneBytes(action.PreviewEntityState)
                : useStoredModel
                    ? CloneBytes(action.InitialEntityState)
                    : sourceEntity is null
                        ? Array.Empty<byte>()
                        : TrySerializeEntity(
                            sourceEntity,
                            ghostEntityId,
                            useThirdPersonPlayerAnimations: true);
        if (initialState.Length == 0 || entityCode.Length == 0)
        {
            error = "action-preview-no-model-source";
            return false;
        }

        actorKey = string.IsNullOrWhiteSpace(actorKeyOverride)
            ? "action-preview:" + action.Id.ToString("N") + ":"
                + ghostEntityId.ToString(CultureInfo.InvariantCulture)
            : actorKeyOverride.Trim();
        DirectorReplayActorTrack track = new()
        {
            ActorKey = actorKey,
            EntityId = ghostEntityId,
            PlayerUid = string.Empty,
            ForceGhost = true,
            EntityCode = entityCode,
            DisplayName = action.Name,
            ReplayEntityId = ghostEntityId,
            SimulationRange = previewSourceEntity?.SimulationRange ?? 9999,
            InitialState = initialState
        };
        Entity? ghost = TryCreateGhost(track, previewSourceEntity);
        if (ghost is null)
        {
            actorKey = string.Empty;
            error = "action-preview-ghost-failed";
            return false;
        }

        StopAllAnimationsImmediately(ghost.AnimManager);
        DirectorReplayActorSample baseSample = CaptureSample(ghost, 0d);
        PositionActionPreview(baseSample);
        NormalizeActionPreviewBaseSample(baseSample);
        track.Samples.Add(baseSample.DeepClone());
        bool? savedTpUseFpAnimations = null;
        bool? savedSelfUseFpAnimations = null;
        if (ghost is EntityPlayer player)
        {
            savedTpUseFpAnimations = player.TpAnimManager.UseFpAnmations;
            savedSelfUseFpAnimations = player.SelfFpAnimManager.UseFpAnmations;
            ConfigureReplayPlayer(player, markShapeModified: true);
        }
        binding = new ActorBinding(
            track,
            ghost,
            baseSample.DeepClone(),
            Array.Empty<byte>(),
            savedRendered: false,
            savedShadowRendered: false,
            savedItemSpawnedMilliseconds: null,
            isGhost: true,
            hiddenLiveEntity: null,
            hiddenLiveRendered: false,
            savedTpUseFpAnimations,
            savedSelfUseFpAnimations);
        PrepareReplayHandItems(binding);
        ApplyReplayPose(ghost, baseSample);
        if (ghost is EntityAgent agent)
        {
            agent.BodyYaw = ReplayBodyYaw(ghost, baseSample);
            agent.BodyYawServer = ghost is EntityPlayer && baseSample.HasThirdPersonPose
                ? NonZeroPlayerBodyYaw(agent.BodyYaw)
                : baseSample.BodyYawServer;
        }
        SetReplayEntityVisibility(ghost, false);
        return true;
    }

    private byte[] TryCreatePreviewEntityState(string entityCode, long entityId)
    {
        Entity? temporary = null;
        try
        {
            EntityProperties? properties = capi.World.GetEntityType(AssetLocation.Create(entityCode));
            if (properties?.Client is null)
            {
                return Array.Empty<byte>();
            }

            temporary = capi.ClassRegistry.CreateEntity(properties);
            temporary.EntityId = entityId;
            temporary.SimulationRange = 9999;
            temporary.Initialize(properties.Clone(), capi, 0L);
            temporary.AfterInitialized(onFirstSpawn: false);
            temporary.State = EnumEntityState.Inactive;
            temporary.IdleSoundChanceModifier = 0f;
            return TrySerializeEntity(temporary, entityId);
        }
        catch (Exception exception)
        {
            capi.Logger.Debug(
                "VS Director: GUI preview entity type {0} could not be initialized: {1}",
                entityCode,
                exception.Message);
            return Array.Empty<byte>();
        }
        finally
        {
            if (temporary is not null)
            {
                try
                {
                    DespawnReplayEntity(temporary);
                }
                catch
                {
                    // A temporary preview source is never added to the world.
                }
            }
        }
    }

    public bool TryCaptureActionPreviewModel(
        string actorSelector,
        out string entityCode,
        out string displayName,
        out byte[] entityState,
        out string error)
    {
        entityCode = string.Empty;
        displayName = string.Empty;
        entityState = Array.Empty<byte>();
        error = string.Empty;
        Entity? entity = ResolveLiveActionEntity(actorSelector, out DirectorReplayActorPathSource source);
        if (entity is null)
        {
            error = "action-preview-no-model-source";
            return false;
        }
        entityCode = entity.Code?.ToShortString() ?? source.EntityCode;
        displayName = source.DisplayName;
        entityState = TrySerializeEntity(
            entity,
            ActionPreviewGhostEntityId,
            useThirdPersonPlayerAnimations: true);
        if (entityCode.Length == 0 || entityState.Length == 0)
        {
            entityCode = string.Empty;
            displayName = string.Empty;
            entityState = Array.Empty<byte>();
            error = "action-preview-model-store-failed";
            return false;
        }
        return true;
    }

    public void StopActionPreviewActor()
    {
        ActorBinding? binding = actionPreviewBinding;
        actionPreviewBinding = null;
        actionPreviewWorldVisible = true;
        actionPreviewDefaultDistance = 4d;
        actionPreviewDistance = 4d;
        actionPreviewYawOffset = 0d;
        if (binding is null)
        {
            return;
        }
        RemoveActionPreviewBinding(binding);
    }

    internal void StopActionWorkflowPreviewActors()
    {
        ActorBinding[] bindings = actionWorkflowPreviewBindings.Values.ToArray();
        actionWorkflowPreviewBindings.Clear();
        foreach (ActorBinding binding in bindings)
        {
            RemoveActionPreviewBinding(binding);
        }
        actionWorkflowRecordingGhosts.Clear();
        actionWorkflowRecordingExcludedEntities.Clear();
    }

    private void RemoveActionPreviewBinding(ActorBinding binding)
    {
        try
        {
            StopAllAnimationsImmediately(binding.Entity.AnimManager);
            RemoveGhost(binding.Entity);
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: action preview Ghost could not be removed: {0}", exception.Message);
        }
    }

    private void UpdateActionPreviewActors(float deltaTime)
    {
        if (actionPreviewBinding is { } primary
            && !UpdateActionPreviewActor(primary, actionPreviewWorldVisible, deltaTime))
        {
            actionPreviewBinding = null;
        }
        foreach ((string actorKey, ActorBinding binding) in actionWorkflowPreviewBindings.ToArray())
        {
            if (!UpdateActionPreviewActor(binding, worldVisible: true, deltaTime: deltaTime))
            {
                actionWorkflowPreviewBindings.Remove(actorKey);
            }
        }
    }

    private bool UpdateActionPreviewActor(
        ActorBinding binding,
        bool worldVisible,
        float deltaTime)
    {
        if (!game.LoadedEntities.TryGetValue(binding.Entity.EntityId, out Entity? loaded)
            || !ReferenceEquals(loaded, binding.Entity))
        {
            return false;
        }

        DirectorReplayActorSample sample = binding.Track.Samples[0].DeepClone();
        if (ActionSampleDecorator is not null)
        {
            sample = ActionSampleDecorator(binding.Track, 0d, sample);
        }
        object? animator = binding.Entity.AnimManager?.Animator;
        bool animatorReplaced = !ReferenceEquals(binding.LastAnimator, animator);
        ApplySample(
            binding.Entity,
            sample,
            binding,
            forceAnimations: !binding.HasAppliedSample || animatorReplaced);
        binding.InterpolatedSample = sample;
        binding.HasAppliedSample = true;
        binding.WasVisible = true;
        binding.LastAnimator = binding.Entity.AnimManager?.Animator;
        ActionEntityDecorator?.Invoke(binding.Track, 0d, binding.Entity, sample);
        if (!ReferenceEquals(binding.LastAnimator, binding.Entity.AnimManager?.Animator))
        {
            binding.LastAnimator = null;
        }
        if (binding.Entity is EntityPlayer player)
        {
            ConfigureReplayPlayer(player, markShapeModified: false);
        }
        binding.Entity.State = EnumEntityState.Inactive;
        binding.Entity.IdleSoundChanceModifier = 0f;
        SetReplayEntityVisibility(binding.Entity, worldVisible);
        ApplyRecordedAnimationState(
            binding.Entity.AnimManager,
            sample.AnimationStates,
            recalculatePose: true,
            onlyActive: true,
            advanceSeconds: float.IsFinite(deltaTime) ? Math.Max(0f, deltaTime) : 0f,
            applyRecordedRenderMetadata: ShouldApplyRecordedAnimationRenderMetadata(binding.Entity));
        return true;
    }

    private void PositionActionPreview(DirectorReplayActorSample sample)
    {
        IClientPlayer? clientPlayer = capi.World.Player;
        EntityPlayer? player = clientPlayer?.Entity;
        if (clientPlayer is null || player is null)
        {
            return;
        }
        double cameraYaw = game.MainCamera.Yaw;
        Vec3d eye = game.MainCamera.CameraEyePos;
        Vec3d forward = game.MainCamera.forwardVec;
        if (!double.IsFinite(eye.X)
            || !double.IsFinite(eye.Y)
            || !double.IsFinite(eye.Z)
            || !double.IsFinite(forward.X)
            || !double.IsFinite(forward.Y)
            || !double.IsFinite(forward.Z)
            || forward.LengthSq() < 0.25d)
        {
            cameraYaw = clientPlayer.CameraYaw;
            Vec3f fallback = EntityPos.GetViewVector(clientPlayer.CameraPitch, clientPlayer.CameraYaw);
            eye = new Vec3d(
                player.CameraPos.X + player.LocalEyePos.X,
                player.CameraPos.Y + player.LocalEyePos.Y,
                player.CameraPos.Z + player.LocalEyePos.Z);
            forward = new Vec3d(fallback.X, fallback.Y, fallback.Z);
        }
        double distance = actionPreviewDistance;
        double dimensionOffset = player.Pos.Dimension * 32768d;
        double modelHeightOffset = Math.Clamp(sample.SelectionBoxY2 * 0.55d, 0.45d, 1.25d);
        sample.X = eye.X + forward.X * distance;
        sample.Y = eye.Y - dimensionOffset + forward.Y * distance - modelHeightOffset;
        sample.Z = eye.Z + forward.Z * distance;
        sample.Dimension = player.Pos.Dimension;
        float facingYaw = GameMath.Mod(
            (float)(cameraYaw + Math.PI + actionPreviewYawOffset),
            GameMath.TWOPI);
        sample.Yaw = facingYaw;
        sample.Pitch = 0f;
        sample.Roll = 0f;
        sample.HeadYaw = 0f;
        sample.HeadPitch = 0f;
        sample.BodyYaw = facingYaw;
        sample.HasThirdPersonPose = true;
        sample.ThirdPersonBodyYaw = facingYaw;
        sample.ThirdPersonHeadYaw = 0f;
        sample.ThirdPersonHeadPitch = 0f;
        sample.BodyYawServer = facingYaw;
        sample.WalkYaw = facingYaw;
        sample.WalkPitch = 0f;
        sample.MotionX = 0d;
        sample.MotionY = 0d;
        sample.MotionZ = 0d;
        sample.HasMotion = false;
    }

    private static void NormalizeActionPreviewBaseSample(DirectorReplayActorSample sample)
    {
        sample.Animations.Clear();
        sample.AnimationStates.Clear();
        sample.Controls = 0;
        sample.ServerControls = 0;
        sample.HandUse = (int)EnumHandInteract.None;
        sample.ServerHandUse = (int)EnumHandInteract.None;
        sample.OnGround = true;
        sample.FeetInLiquid = false;
        sample.Swimming = false;
        sample.ClimbingOnFace = string.Empty;
        sample.CanStandUp = true;
    }

    public void CaptureParticle(IParticlePropertiesProvider provider)
    {
        DirectorReplayDocument? active = recording;
        if (active is null || applyingReplayState || !CaptureParticles || !CanCaptureEvent(active))
        {
            return;
        }
        // Weather is stored as clock data and rain/snow are spawned live on playback.
        if (active.WeatherCaptureVersion > 0 && DirectorReplayWeatherVisualPatch.IsWeatherParticleSpawnScope)
        {
            return;
        }
        // Block ambient emitters are regenerated from terrain on playback.
        if (active.AmbientCaptureVersion > 0 && DirectorReplayAmbientParticlePatch.IsAmbientParticleSpawnScope)
        {
            return;
        }

        try
        {
            DirectorReplayParticleEvent particle = new()
            {
                TimeSeconds = recordingElapsedSeconds,
                Kind = DirectorReplayParticleKind.Provider,
                IsWeatherParticle = DirectorReplayWeatherVisualPatch.IsWeatherParticleSpawnScope,
                ProviderType = provider.GetType().AssemblyQualifiedName ?? provider.GetType().FullName ?? string.Empty,
                ProviderData = DirectorReplaySerialization.SerializeParticle(provider)
            };
            lock (particleCaptureSync)
            {
                if (ReferenceEquals(recording, active)
                    && !applyingReplayState
                    && CaptureParticles
                    && CanCaptureEvent(active))
                {
                    if (TryAddCapturedParticle(particle))
                    {
                        active.ParticleEvents.Add(particle);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: particle provider could not be captured: {0}", exception.Message);
        }
    }

    public void CaptureParticle(
        float quantity,
        int color,
        Vec3d minPos,
        Vec3d maxPos,
        Vec3f minVelocity,
        Vec3f maxVelocity,
        float lifeLength,
        float gravityEffect,
        float scale,
        EnumParticleModel model)
    {
        DirectorReplayDocument? active = recording;
        if (active is null || applyingReplayState || !CaptureParticles || !CanCaptureEvent(active))
        {
            return;
        }
        if (active.WeatherCaptureVersion > 0 && DirectorReplayWeatherVisualPatch.IsWeatherParticleSpawnScope)
        {
            return;
        }
        // Block ambient emitters are regenerated from terrain on playback.
        if (active.AmbientCaptureVersion > 0 && DirectorReplayAmbientParticlePatch.IsAmbientParticleSpawnScope)
        {
            return;
        }

        DirectorReplayParticleEvent particle = new()
        {
            TimeSeconds = recordingElapsedSeconds,
            Kind = DirectorReplayParticleKind.Simple,
            Quantity = quantity,
            Color = color,
            MinX = minPos.X,
            MinY = minPos.Y,
            MinZ = minPos.Z,
            MaxX = maxPos.X,
            MaxY = maxPos.Y,
            MaxZ = maxPos.Z,
            MinVelocityX = minVelocity.X,
            MinVelocityY = minVelocity.Y,
            MinVelocityZ = minVelocity.Z,
            MaxVelocityX = maxVelocity.X,
            MaxVelocityY = maxVelocity.Y,
            MaxVelocityZ = maxVelocity.Z,
            LifeLength = lifeLength,
            GravityEffect = gravityEffect,
            Scale = scale,
            ParticleModel = (int)model
        };
        lock (particleCaptureSync)
        {
            if (ReferenceEquals(recording, active)
                && !applyingReplayState
                && CaptureParticles
                && CanCaptureEvent(active))
            {
                if (TryAddCapturedParticle(particle))
                {
                    active.ParticleEvents.Add(particle);
                }
            }
        }
    }

    internal bool IsCapturingModEffects
        => recording is { } active && !applyingReplayState && CaptureParticles && CanCaptureEvent(active);

    /// <summary>Records an effect another mod draws with its own renderer.</summary>
    internal void CaptureModEffect(DirectorReplayModEffect effect)
    {
        if (!IsCapturingModEffects || recording is not { } active)
        {
            return;
        }
        DirectorReplayParticleEvent particle = effect.ToEvent(recordingElapsedSeconds);
        lock (particleCaptureSync)
        {
            if (ReferenceEquals(recording, active) && TryAddCapturedParticle(particle))
            {
                active.ParticleEvents.Add(particle);
            }
        }
    }

    /// <summary>What <see cref="RicochetReplayEffects"/> has to show; false when no replay is open.</summary>
    internal bool TryGetModEffectView(out DirectorReplayDocument? document, out double timeSeconds, out bool show, out bool exporting)
    {
        Playback? active = playback;
        document = active?.Document;
        timeSeconds = Math.Max(0d, active?.AppliedTimeSeconds ?? 0d);
        show = active?.Document.ViewportTimeline.Visuals.Particles.ShowParticles == true;
        exporting = exporter.IsExporting || obsExport?.IsActive == true;
        return active is not null;
    }

    /// <summary>The entity that plays a recorded entity in the open replay.</summary>
    internal long? ReplayEntityIdOf(long recordedEntityId)
        => playback?.Bindings.FirstOrDefault(binding => binding.Track.EntityId == recordedEntityId)?.Entity.EntityId;

    /// <summary>The recorded entity that this entity plays in the open replay.</summary>
    internal long? RecordedEntityIdOf(long replayEntityId)
        => playback?.Bindings.FirstOrDefault(binding => binding.Entity.EntityId == replayEntityId)?.Track.EntityId;

    /// <summary>Players and Ricochet entities of the open replay.</summary>
    internal List<(Entity Entity, long RecordedId, bool Visible, bool Ghost)> ModEffectActors()
        => playback is not { } active ? [] : active.Bindings
            .Where(binding => binding.Entity is EntityPlayer || ReplayModEntityState.IsModEntity(binding.Entity))
            .Select(binding => (binding.Entity, binding.Track.EntityId,
                DirectorReplayMath.IsActorVisible(binding.Track, active.TimeSeconds), binding.IsGhost))
            .ToList();

    /// <summary>
    /// The recording has the engine and gun loops of vehicles, so the ones the replay copies play
    /// themselves are kept silent. They are not stopped: a live vehicle may own one of them.
    /// </summary>
    internal void SilenceActorLoops()
    {
        if (playback is not { } active) return;
        foreach (ILoadedSound sound in active.ActorLoops)
            if (!sound.IsDisposed && sound.Params.Volume > 0f) sound.SetVolume(0f);
    }

    private bool TryAddCapturedParticle(DirectorReplayParticleEvent particle)
    {
        if (!capturedParticles.TryGetValue(
            particle.TimeSeconds,
            out HashSet<DirectorReplayParticleEvent>? capturedAtTime))
        {
            capturedAtTime = new HashSet<DirectorReplayParticleEvent>(
                DirectorReplayMath.ParticlePayloadComparer);
            capturedParticles.Add(particle.TimeSeconds, capturedAtTime);
        }
        return capturedAtTime.Add(particle);
    }

    internal void CaptureClientSoundStart(ILoadedSound? sound)
    {
        if (sound is null)
        {
            return;
        }

        if (replayLoadedSounds.TryGetValue(sound, out ReplayLoadedSoundMarker? marker))
        {
            if (ReferenceEquals(marker.CaptureDocument, recording) && marker.CapturedActive)
            {
                return;
            }
            CaptureSound(
                sound.Params,
                marker,
                DirectorReplaySoundAction.Play,
                ReadSoundPlaybackPosition(sound),
                ReadSoundLength(sound));
            return;
        }

        CaptureSound(
            sound.Params,
            marker: null,
            DirectorReplaySoundAction.Play,
            playbackPosition: 0f,
            ReadSoundLength(sound));
    }

    internal void RegisterReplayLoadedSound(ILoadedSound? sound, SoundParams? parameters)
    {
        if (sound is null || parameters is null)
        {
            return;
        }

        if (replayLoadedSounds.TryGetValue(sound, out _))
        {
            return;
        }

        ReplayLoadedSoundMarker marker = new(Interlocked.Increment(ref nextReplayLoadedSoundId));
        replayLoadedSounds.Add(sound, marker);
        replayLoadedSoundReferences.Add(new WeakReference<ILoadedSound>(sound));
        if (replayLoadedSoundReferences.Count >= 256)
        {
            PruneReplayLoadedSoundReferences();
        }
    }

    internal bool ShouldAllowLoadedSoundStart(ILoadedSound sound)
    {
        Playback? active = playback;
        if (active is null || active.PlaybackOwnedSounds.Contains(sound) || active.ActorLoops.Contains(sound))
        {
            return true;
        }

        SoundParams parameters = sound.Params;
        if (parameters is { ShouldLoop: true, RelativePosition: false, Position: null }
            && parameters.SoundType is not (EnumSoundType.Music or EnumSoundType.MusicGlitchunaffected))
        {
            // A mod's entity plays its own loop and places it right after starting it (Ricochet gun
            // barrels, engines). It has to pause and end with the replay.
            active.ActorLoops.Add(sound);
        }
        bool spatial = !parameters.RelativePosition && parameters.Position is not null;
        if (spatial
            && parameters.Position is { } position
            && active.WorldPlayback?.OwnsReplayBlockEntitySound(position) == true)
        {
            active.ReplayWorldOwnedSounds.Add(sound);
            return false;
        }
        if (spatial && parameters.ShouldLoop)
        {
            active.SuppressedLiveSoundStarts.Add(sound);
        }
        return !spatial;
    }

    internal bool ShouldApplyLoadedSoundVolume(ILoadedSound sound, float volume)
    {
        Playback? active = playback;
        if (active is null || active.PlaybackOwnedSounds.Contains(sound))
        {
            return true;
        }
        if (active.ReplayWorldOwnedSounds.Contains(sound))
        {
            return false;
        }
        if (volume > 0f && active.ActorLoops.Contains(sound) && RicochetReplayEffects.Current?.HasRecordedLoops == true)
        {
            return false;
        }
        if (!active.SuppressedLiveSoundVolumes.ContainsKey(sound))
        {
            return true;
        }

        active.SuppressedLiveSoundVolumes[sound] = volume;
        return false;
    }

    private void SuppressLiveSpatialSounds(Playback active)
    {
        for (int index = replayLoadedSoundReferences.Count - 1; index >= 0; index--)
        {
            if (!replayLoadedSoundReferences[index].TryGetTarget(out ILoadedSound? sound)
                || sound.IsDisposed)
            {
                replayLoadedSoundReferences.RemoveAt(index);
                continue;
            }

            SoundParams parameters = sound.Params;
            if (!parameters.RelativePosition
                && parameters.Position is not null
                && parameters.ShouldLoop
                && (sound.IsPlaying || sound.IsPaused))
            {
                float volume = parameters.Volume;
                sound.SetVolume(0f);
                active.SuppressedLiveSoundVolumes.TryAdd(sound, volume);
            }
        }
    }

    private void RestoreSuppressedLiveSpatialSounds(Playback active)
    {
        foreach ((ILoadedSound sound, float volume) in active.SuppressedLiveSoundVolumes)
        {
            try
            {
                if (CanRestoreLiveSpatialSound(sound))
                {
                    sound.SetVolume(volume);
                }
                else
                {
                    DisposeReplaySound(sound);
                }
            }
            catch (Exception exception)
            {
                DisposeReplaySound(sound);
                capi.Logger.Debug(
                    "VS Director: suppressed live loop could not be restored: {0}",
                    exception.Message);
            }
        }

        foreach (ILoadedSound sound in active.SuppressedLiveSoundStarts)
        {
            try
            {
                if (active.SuppressedLiveSoundVolumes.ContainsKey(sound) || sound.IsDisposed)
                {
                    continue;
                }
                if (CanRestoreLiveSpatialSound(sound))
                {
                    sound.Start();
                }
                else
                {
                    DisposeReplaySound(sound);
                }
            }
            catch (Exception exception)
            {
                DisposeReplaySound(sound);
                capi.Logger.Debug(
                    "VS Director: deferred live loop could not be restored: {0}",
                    exception.Message);
            }
        }

        active.SuppressedLiveSoundVolumes.Clear();
        active.SuppressedLiveSoundStarts.Clear();
    }

    private static void DisposeReplayWorldOwnedSounds(Playback active)
    {
        foreach (ILoadedSound sound in active.ReplayWorldOwnedSounds)
        {
            DisposeReplaySound(sound);
        }
        active.ReplayWorldOwnedSounds.Clear();
    }

    private bool CanRestoreLiveSpatialSound(ILoadedSound sound)
    {
        if (sound.IsDisposed || sound.Params.Position is not { } position)
        {
            return false;
        }

        BlockPos blockPosition = new(
            (int)Math.Floor(position.X),
            (int)Math.Floor(position.Y),
            (int)Math.Floor(position.Z),
            game.EntityPlayer.Pos.Dimension);
        if (capi.World.BlockAccessor.GetBlockEntity(blockPosition) is not null)
        {
            return true;
        }

        return game.LoadedEntities.Values.Any(entity =>
            !replayGhostIds.Contains(entity.EntityId)
            && entity.Pos.Dimension == blockPosition.dimension
            && Math.Abs(entity.Pos.X - position.X) <= 2d
            && Math.Abs(entity.Pos.Y - position.Y) <= 2d
            && Math.Abs(entity.Pos.Z - position.Z) <= 2d);
    }

    internal void CaptureReplayLoadedSoundStart(ILoadedSound? sound)
    {
        if (sound is null || !replayLoadedSounds.TryGetValue(sound, out ReplayLoadedSoundMarker? marker))
        {
            return;
        }

        if (sound.Params is { ShouldLoop: true, RelativePosition: false, Position: null })
        {
            // Placed right after it starts (engines, gun barrels): recorded once it has a place.
            marker.ActorLoop = marker.AwaitsPosition = true;
        }

        CaptureSound(
            sound.Params,
            marker,
            DirectorReplaySoundAction.Play,
            ReadSoundPlaybackPosition(sound),
            ReadSoundLength(sound));
    }

    internal void CaptureReplayLoadedSoundState(
        ILoadedSound? sound,
        DirectorReplaySoundAction action,
        float? pitchOffset = null)
    {
        if (sound is null
            || !replayLoadedSounds.TryGetValue(sound, out ReplayLoadedSoundMarker? marker))
        {
            return;
        }

        if (pitchOffset is float offset && float.IsFinite(offset))
        {
            marker.PitchOffset = offset;
        }
        if (marker.AwaitsPosition && action == DirectorReplaySoundAction.Update && sound.Params.Position is not null)
        {
            marker.AwaitsPosition = false;
            if (sound.IsPlaying)
            {
                CaptureReplayLoadedSoundStart(sound);
                return;
            }
        }
        CaptureSound(
            sound.Params,
            marker,
            action,
            ReadSoundPlaybackPosition(sound),
            ReadSoundLength(sound));
    }

    private void CaptureAlreadyPlayingLoadedSounds()
    {
        for (int index = replayLoadedSoundReferences.Count - 1; index >= 0; index--)
        {
            if (!replayLoadedSoundReferences[index].TryGetTarget(out ILoadedSound? sound)
                || sound.IsDisposed)
            {
                replayLoadedSoundReferences.RemoveAt(index);
                continue;
            }

            if (sound.IsPlaying)
            {
                CaptureReplayLoadedSoundStart(sound);
            }
            else if (sound.IsPaused)
            {
                CaptureReplayLoadedSoundStart(sound);
                CaptureReplayLoadedSoundState(sound, DirectorReplaySoundAction.Pause);
            }
        }
    }

    private void PruneReplayLoadedSoundReferences()
    {
        for (int index = replayLoadedSoundReferences.Count - 1; index >= 0; index--)
        {
            if (!replayLoadedSoundReferences[index].TryGetTarget(out ILoadedSound? sound)
                || sound.IsDisposed)
            {
                replayLoadedSoundReferences.RemoveAt(index);
            }
        }
    }

    private void ResynchronizeLoadedSounds()
    {
        for (int index = replayLoadedSoundReferences.Count - 1; index >= 0; index--)
        {
            if (!replayLoadedSoundReferences[index].TryGetTarget(out ILoadedSound? sound)
                || sound.IsDisposed)
            {
                replayLoadedSoundReferences.RemoveAt(index);
                continue;
            }

            if (!replayLoadedSounds.TryGetValue(sound, out ReplayLoadedSoundMarker? marker))
            {
                continue;
            }
            bool capturedActive = ReferenceEquals(marker.CaptureDocument, recording)
                && marker.CapturedActive;
            if (sound.IsPlaying)
            {
                if (capturedActive)
                {
                    CaptureReplayLoadedSoundState(sound, DirectorReplaySoundAction.Update);
                }
                else
                {
                    CaptureReplayLoadedSoundStart(sound);
                }
            }
            else if (sound.IsPaused)
            {
                if (!capturedActive)
                {
                    CaptureReplayLoadedSoundStart(sound);
                }
                CaptureReplayLoadedSoundState(sound, DirectorReplaySoundAction.Pause);
            }
            else if (capturedActive)
            {
                CaptureReplayLoadedSoundState(sound, DirectorReplaySoundAction.Stop);
            }
        }
    }

    /// <summary>
    /// Records a sound from the raw PlaySoundAt arguments. Used for sounds that
    /// the follow camera silences before they ever start a LoadedSoundNative,
    /// so they would otherwise never reach <see cref="CaptureSound"/>.
    /// </summary>
    internal void CaptureSoundAt(
        AssetLocation? location,
        double x,
        double y,
        double z,
        float volume,
        float pitch,
        float range,
        EnumSoundType soundType)
    {
        if (location is null)
        {
            return;
        }
        SoundParams parameters = new()
        {
            Location = location,
            Position = new Vec3f((float)x, (float)y, (float)z),
            RelativePosition = x == 0d && y == 0d && z == 0d,
            Volume = volume,
            Pitch = pitch,
            Range = range,
            SoundType = soundType
        };
        CaptureSound(parameters, marker: null, DirectorReplaySoundAction.Play,
            playbackPosition: 0f, soundLengthSeconds: 0f);
    }

    /// <summary>
    /// Records the hurt sound for a damaged entity. The generic sound hooks
    /// only see sounds that actually start on the observing client, which is
    /// not guaranteed for damage dealt away from the camera.
    /// </summary>
    internal void CaptureHurtSound(Entity entity, float damage)
    {
        if (entity is null || recording is null || applyingReplayState || !CaptureSounds
            || entity.World.Side != EnumAppSide.Client)
        {
            return;
        }

        AssetLocation? location = ResolveHurtSound(entity);
        if (location is null)
        {
            return;
        }
        double x = entity.Pos.X;
        double y = entity.Pos.Y;
        double z = entity.Pos.Z;
        if (!DirectorReplayPlaybackPolicy.IsValidSoundPosition(x, y, z))
        {
            return;
        }

        lock (soundCaptureSync)
        {
            // A hurt sound can also reach the generic LoadedSound hook; avoid
            // storing the same sound twice from the same moment.
            if (recording.SoundEvents.LastOrDefault() is { } previous
                && string.Equals(previous.Location, location.ToString(), StringComparison.Ordinal)
                && Math.Abs(previous.TimeSeconds - recordingElapsedSeconds) < 0.12d)
            {
                return;
            }
            recording.SoundEvents.Add(new DirectorReplaySoundEvent
            {
                TimeSeconds = recordingElapsedSeconds,
                Location = location.ToString(),
                InstanceId = 0L,
                Action = DirectorReplaySoundAction.Play,
                X = x,
                Y = y,
                Z = z,
                RelativePosition = false,
                ShouldLoop = false,
                PlaybackPosition = 0f,
                SoundLengthSeconds = 0f,
                Volume = Math.Clamp(0.6f + damage / 25f, 0.4f, 1f),
                Pitch = 1f + (float)(entity.World.Rand.NextDouble() - 0.5d) * 0.12f,
                Range = 16f,
                ReferenceDistance = 2f,
                SoundType = 0
            });
        }
    }

    /// <summary>A replay actor's hurt or death sound choices, from its entity type.
    /// Called off the main thread; only reads the loaded entity types.</summary>
    private IReadOnlyList<string>? ResolveReplayCombatSounds(DirectorReplayActorTrack actor, string kind)
    {
        bool player = actor.PlayerUid.Length > 0
            || actor.EntityCode.Equals("game:player", StringComparison.OrdinalIgnoreCase)
            || actor.EntityCode.Equals("player", StringComparison.OrdinalIgnoreCase);
        if (player)
        {
            return kind == "hurt"
                ? ["game:sounds/player/hurt1.ogg", "game:sounds/player/hurt2.ogg",
                    "game:sounds/player/hurt3.ogg", "game:sounds/player/hurt4.ogg"]
                : ["game:sounds/player/death1.ogg", "game:sounds/player/death2.ogg"];
        }
        if (actor.EntityCode.Length == 0) return null;
        try
        {
            EntityProperties? type = capi.World.GetEntityType(new AssetLocation(actor.EntityCode));
            if (type?.ResolvedSounds is { } resolved
                && resolved.TryGetValue(kind, out AssetLocation[]? sounds)
                && sounds is { Length: > 0 })
            {
                return sounds.Select(sound => sound.ToString()).ToArray();
            }
        }
        catch (Exception)
        {
        }
        return null;
    }

    private AssetLocation? ResolveHurtSound(Entity entity)
    {
        if (entity is EntityPlayer)
        {
            int index = 1 + Math.Abs(entity.EntityId.GetHashCode()) % 4;
            return new AssetLocation($"game:sounds/player/hurt{index}.ogg");
        }
        if (entity.Properties?.ResolvedSounds is { } resolved
            && resolved.TryGetValue("hurt", out AssetLocation[]? sounds)
            && sounds is { Length: > 0 })
        {
            return sounds[entity.World.Rand.Next(sounds.Length)];
        }
        return null;
    }

    private void CaptureSound(
        SoundParams? parameters,
        ReplayLoadedSoundMarker? marker,
        DirectorReplaySoundAction action,
        float playbackPosition,
        float soundLengthSeconds)
    {
        if (parameters?.Location is not { } location)
        {
            return;
        }

        Vec3f? position = parameters.Position;
        if (!parameters.RelativePosition && position is null)
        {
            return;
        }

        double x = position?.X ?? 0d;
        double y = position?.Y ?? 0d;
        double z = position?.Z ?? 0d;
        lock (soundCaptureSync)
        {
            DirectorReplayDocument? active = recording;
            if (active is null
                || applyingReplayState
                || !CaptureSounds
                || !DirectorReplayPlaybackPolicy.IsValidSoundPosition(x, y, z)
                || !CanCaptureEvent(active))
            {
                return;
            }

            // The same sound can reach both the entity-damage hook and the
            // generic sound hook. Drop the second copy when it is the same
            // asset at the same place in the same instant.
            if (action == DirectorReplaySoundAction.Play
                && active.SoundEvents.LastOrDefault() is { } lastSound
                && lastSound.Action == DirectorReplaySoundAction.Play
                && string.Equals(lastSound.Location, location.ToString(), StringComparison.Ordinal)
                && Math.Abs(lastSound.TimeSeconds - recordingElapsedSeconds) < 0.12d
                && Math.Abs(lastSound.X - x) < 0.5d
                && Math.Abs(lastSound.Y - y) < 0.5d
                && Math.Abs(lastSound.Z - z) < 0.5d)
            {
                return;
            }

            if (marker is not null)
            {
                if (!ReferenceEquals(marker.CaptureDocument, active))
                {
                    marker.CaptureDocument = active;
                    marker.CapturedActive = false;
                }
                if (action != DirectorReplaySoundAction.Play && !marker.CapturedActive)
                {
                    return;
                }
                marker.CapturedActive = action is DirectorReplaySoundAction.Play
                    or DirectorReplaySoundAction.Update;
            }

            DirectorReplaySoundEvent captured = new()
            {
                TimeSeconds = recordingElapsedSeconds,
                Location = location.ToString(),
                InstanceId = marker?.InstanceId ?? 0L,
                Action = action,
                X = x,
                Y = y,
                Z = z,
                RelativePosition = parameters.RelativePosition,
                ShouldLoop = parameters.ShouldLoop,
                PlaybackPosition = Math.Max(0f, playbackPosition),
                SoundLengthSeconds = Math.Max(0f, soundLengthSeconds),
                Volume = parameters.Volume,
                Pitch = parameters.Pitch,
                PitchOffset = marker?.PitchOffset ?? 0f,
                Range = parameters.Range,
                ReferenceDistance = parameters.ReferenceDistance,
                LowPassFilter = parameters.LowPassFilter,
                ReverbDecayTime = parameters.ReverbDecayTime,
                SoundType = (int)parameters.SoundType
            };
            // Ambient loops (creek, waves, waterfall) report an update every tick
            // with almost nothing changed: 119k of 128k sound events in a 100 s
            // take. Keep an update only when it moves or sounds different, or
            // half a second after the last one kept for that sound.
            if (action == DirectorReplaySoundAction.Update && captured.InstanceId != 0)
            {
                if (lastCapturedSoundUpdate.TryGetValue(captured.InstanceId, out DirectorReplaySoundEvent? kept)
                    && ReferenceEquals(lastCapturedSoundUpdateDocument, active))
                {
                    double since = captured.TimeSeconds - kept.TimeSeconds;
                    bool audible = captured.Volume > 0f, sameAudibility = audible == kept.Volume > 0f;
                    // A vehicle has several engine layers, each changed on every frame.
                    bool tooSoon = marker?.ActorLoop == true && sameAudibility && since < (audible ? 0.1d : 0.5d);
                    if (tooSoon || (since < 0.5d && !SoundUpdateDiffers(kept, captured)))
                    {
                        return;
                    }
                }
                if (!ReferenceEquals(lastCapturedSoundUpdateDocument, active))
                {
                    lastCapturedSoundUpdate.Clear();
                    lastCapturedSoundUpdateDocument = active;
                }
                lastCapturedSoundUpdate[captured.InstanceId] = captured;
            }
            if (action == DirectorReplaySoundAction.Update
                && active.SoundEvents.LastOrDefault() is DirectorReplaySoundEvent previous
                && previous.Action == DirectorReplaySoundAction.Update
                && previous.InstanceId == captured.InstanceId
                && captured.TimeSeconds - previous.TimeSeconds < 1d / Math.Max(1d, active.SampleRate))
            {
                active.SoundEvents[^1] = captured;
            }
            else
            {
                active.SoundEvents.Add(captured);
            }
        }
    }

    private readonly Dictionary<long, DirectorReplaySoundEvent> lastCapturedSoundUpdate = new();
    private DirectorReplayDocument? lastCapturedSoundUpdateDocument;

    private static bool SoundUpdateDiffers(DirectorReplaySoundEvent kept, DirectorReplaySoundEvent next)
    {
        static bool Far(double a, double b, double tolerance) => Math.Abs(a - b) > tolerance;
        static bool Relative(float a, float b) => Math.Abs(a - b) > 0.02f * Math.Max(0.05f, Math.Max(Math.Abs(a), Math.Abs(b)));
        return Far(kept.X, next.X, 0.25) || Far(kept.Y, next.Y, 0.25) || Far(kept.Z, next.Z, 0.25)
            || kept.RelativePosition != next.RelativePosition || kept.ShouldLoop != next.ShouldLoop
            || Relative(kept.Volume, next.Volume) || Relative(kept.Pitch, next.Pitch)
            || Far(kept.PitchOffset, next.PitchOffset, 0.01) || Relative(kept.LowPassFilter, next.LowPassFilter)
            || Far(kept.ReverbDecayTime, next.ReverbDecayTime, 0.05) || kept.Range != next.Range
            || kept.Location != next.Location;
    }

    private static float ReadSoundPlaybackPosition(ILoadedSound sound)
    {
        try
        {
            return Math.Max(0f, sound.PlaybackPosition);
        }
        catch (Exception)
        {
            return 0f;
        }
    }

    private static float ReadSoundLength(ILoadedSound sound)
    {
        try
        {
            return Math.Max(0f, sound.SoundLengthSeconds);
        }
        catch (Exception)
        {
            return 0f;
        }
    }

    private void CaptureFrame(double timeSeconds)
    {
        DirectorReplayDocument? active = recording;
        Dictionary<string, DirectorReplayActorTrack>? actors = recordingActors;
        if (active is null || actors is null)
        {
            return;
        }

        Entity[] loadedEntities = LoadedCaptureEntities(applyCapacity: false);
        HashSet<long> loadedEntityIds = loadedEntities
            .Select(entity => entity.EntityId)
            .ToHashSet();
        string[] previouslyVisible = recordingVisibleActors.ToArray();
        HashSet<string> visible = new(StringComparer.Ordinal);
        foreach (Entity entity in ApplyCaptureCapacity(loadedEntities))
        {
            DirectorReplayActorTrack? track = EnsureActor(entity, timeSeconds);
            if (track is null)
            {
                continue;
            }

            visible.Add(track.ActorKey);
            if (!recordingVisibleActors.Contains(track.ActorKey))
            {
                track.Lifetimes.Add(new DirectorReplayActorLifetime
                {
                    StartSeconds = timeSeconds,
                    EndSeconds = timeSeconds
                });
            }

            track.Lifetimes[^1].EndSeconds = timeSeconds;
            AddOrReplaceSample(track, CaptureSample(entity, timeSeconds));
        }

        foreach (string actorKey in previouslyVisible.Where(actorKey => !visible.Contains(actorKey)))
        {
            if (actors.TryGetValue(actorKey, out DirectorReplayActorTrack? disappeared)
                && disappeared.Lifetimes.Count > 0)
            {
                if (IsRecordingActorStillLoaded(disappeared, loadedEntityIds))
                {
                    continue;
                }

                disappeared.Lifetimes[^1].EndedByDespawn = true;
                RemoveRecordingActorBinding(actorKey);
            }
        }

        recordingVisibleActors = visible;
        active.DurationSeconds = timeSeconds;
    }

    private void CaptureFullEntityStates(double timeSeconds)
    {
        CaptureClock(timeSeconds);
        foreach (Entity entity in LoadedCaptureEntities())
        {
            DirectorReplayActorTrack? track = EnsureActor(entity, timeSeconds);
            if (track is null)
            {
                continue;
            }

            CaptureEntityState(entity, track, timeSeconds);
        }
    }

    private void QueueEntityStateCapture()
    {
        if (pendingEntityStateCaptures.Count > 0)
        {
            return;
        }

        foreach (Entity entity in LoadedCaptureEntities())
        {
            pendingEntityStateCaptures.Enqueue(entity.EntityId);
        }
    }

    private void ProcessEntityStateCaptures(int maximum, double timeSeconds)
    {
        if (recording is null || recordingActors is null || maximum <= 0)
        {
            return;
        }

        for (int captured = 0; captured < maximum && pendingEntityStateCaptures.Count > 0; captured++)
        {
            long entityId = pendingEntityStateCaptures.Dequeue();
            Entity? entity = actionWorkflowRecordingGhosts.Keys.FirstOrDefault(candidate =>
                    candidate.EntityId == entityId)
                ?? capi.World.GetEntityById(entityId);
            if (!IsRecordingCaptureEntityEligible(entity))
            {
                continue;
            }

            DirectorReplayActorTrack? track = EnsureActor(entity!, timeSeconds);
            if (track is not null)
            {
                CaptureEntityState(entity!, track, timeSeconds);
            }
        }
    }

    private void CaptureEntityState(
        Entity entity,
        DirectorReplayActorTrack track,
        double timeSeconds)
    {
        byte[] data = TrySerializeEntity(
            entity,
            track.ReplayEntityId,
            useThirdPersonPlayerAnimations: true);
        if (data.Length == 0)
        {
            return;
        }

        if (track.InitialState.Length == 0)
        {
            track.InitialState = CloneBytes(data);
        }

        if (track.States.Count == 0
            || Math.Abs(track.States[^1].TimeSeconds - timeSeconds) > TimeEpsilon
            || !track.States[^1].Data.AsSpan().SequenceEqual(data))
        {
            track.States.Add(new DirectorReplayActorState
            {
                TimeSeconds = timeSeconds,
                Data = data
            });
        }
    }

    private void CaptureClock(double timeSeconds)
    {
        DirectorReplayDocument? active = recording;
        if (active is null)
        {
            return;
        }

        double visualTotalHours = capi.World.Calendar.TotalHours
            + capi.World.Calendar.Timelapse * capi.World.Calendar.HoursPerDay;
        DirectorReplayClockSample sample = new()
        {
            TimeSeconds = timeSeconds,
            TotalHours = visualTotalHours,
            CalendarSpeedMul = capi.World.Calendar.CalendarSpeedMul,
            SeasonOverride = capi.World.Calendar.SeasonOverride,
            HoursPerDay = capi.World.Calendar.HoursPerDay,
            DaysPerMonth = capi.World.Calendar.DaysPerMonth,
            SeasonRel = capi.World.Player?.Entity is { } recorder
                ? capi.World.Calendar.GetSeasonRel(recorder.Pos.AsBlockPos)
                : null
        };
        if (active.WeatherCaptureVersion > 0
            && DirectorReplayWeatherVisualPatch.TryReadLiveWeather(capi, out int precipitationType, out float intensity, out float lightning))
        {
            sample.PrecipitationType = precipitationType;
            sample.PrecipitationIntensity = intensity;
            sample.LightningRate = lightning;
        }
        if (active.ClockSamples.Count > 0
            && Math.Abs(active.ClockSamples[^1].TimeSeconds - timeSeconds) <= TimeEpsilon)
        {
            active.ClockSamples[^1] = sample;
        }
        else
        {
            active.ClockSamples.Add(sample);
        }
    }

    private Entity[] LoadedCaptureEntities(bool applyCapacity = true)
    {
        Entity[] loaded = capi.World.LoadedEntities.Values
            .Where(IsRecordingCaptureEntityEligible)
            .OrderByDescending(entity => actionWorkflowRecordingGhosts.ContainsKey(entity))
            .ThenByDescending(entity => entity is EntityPlayer)
            // Vehicles, boats, carts and other non-creature entities (e.g. Ricochet trucks
            // and tanks) before creatures; dropped items and falling blocks last. They used
            // to rank above everything else and pushed vehicles past the actor limit.
            .ThenBy(entity => IsReusableTransientCaptureEntity(entity) ? 2 : entity.IsCreature ? 1 : 0)
            .ThenBy(CaptureDistanceSquared)
            .ThenBy(entity => entity.EntityId)
            .ToArray();
        return applyCapacity ? ApplyCaptureCapacity(loaded) : loaded;
    }

    private Entity[] ApplyCaptureCapacity(IEnumerable<Entity> entities)
        => entities
            .Take(Math.Clamp(CaptureMaxActors, 1, 2048))
            .ToArray();

    private bool IsRecordingActorStillLoaded(
        DirectorReplayActorTrack track,
        HashSet<long> loadedEntityIds)
    {
        if (!string.IsNullOrWhiteSpace(track.PlayerUid))
        {
            return loadedEntityIds.Contains(track.EntityId);
        }

        return recordingEntityActors.Values.Any(binding =>
            string.Equals(binding.ActorKey, track.ActorKey, StringComparison.Ordinal)
            && loadedEntityIds.Contains(binding.Entity.EntityId));
    }

    private void RemoveRecordingActorBinding(string actorKey)
    {
        foreach (long entityId in recordingEntityActors
            .Where(pair => string.Equals(pair.Value.ActorKey, actorKey, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .ToArray())
        {
            recordingEntityActors.Remove(entityId);
        }
    }

    private bool IsCaptureEntityEligible(Entity? entity)
    {
        if (entity is null
            || entity.EntityId < 0
            || (!config.ReplayIncludeNonCreatures && !entity.IsCreature && entity is not EntityPlayer)
            || (!config.ReplayCaptureButterflies && DirectorReplayMath.IsButterfly(entity.Code?.Path)))
        {
            return false;
        }

        // BlockPlaceOnDrop removes an EntityItem before the client entity table
        // necessarily drops it. Recording that dead entry extends its lifetime
        // over the newly placed block and renders both states at once.
        if (entity is EntityItem item && !IsItemEntityAlive(item))
        {
            return false;
        }

        // EntityBlockFalling lingers for roughly one second after it has put
        // the block back into the world. Its dedicated renderer has already
        // switched DoRender off at that point, so the lingering entity must not
        // extend the recorded visual lifetime over the placed block.
        return !IsFallingBlockEntity(entity) || IsFallingBlockRenderActive(entity);
    }

    private bool IsRecordingCaptureEntityEligible(Entity? entity)
    {
        if (entity is null || actionWorkflowRecordingExcludedEntities.Contains(entity))
        {
            return false;
        }
        return actionWorkflowRecordingGhosts.ContainsKey(entity) || IsCaptureEntityEligible(entity);
    }

    /// <summary>Squared distance to the recording player, so the nearest entities win when the actor limit is hit.</summary>
    private double CaptureDistanceSquared(Entity entity)
    {
        EntityPos? self = capi.World.Player?.Entity?.Pos;
        if (self is null || entity.Pos is null || entity.Pos.Dimension != self.Dimension) return double.MaxValue;
        double dx = entity.Pos.X - self.X, dy = entity.Pos.Y - self.Y, dz = entity.Pos.Z - self.Z;
        return dx * dx + dy * dy + dz * dz;
    }

    private static bool IsReusableTransientCaptureEntity(Entity entity)
        => entity is EntityItem || IsFallingBlockEntity(entity);

    private DirectorReplayActorTrack? EnsureActor(Entity entity, double timeSeconds)
    {
        DirectorReplayDocument? active = recording;
        Dictionary<string, DirectorReplayActorTrack>? actors = recordingActors;
        if (active is null || actors is null)
        {
            return null;
        }

        bool workflowGhost = actionWorkflowRecordingGhosts.TryGetValue(entity, out string? workflowActorKey);
        string playerUid = workflowGhost
            ? string.Empty
            : entity is EntityPlayer player ? player.PlayerUID ?? string.Empty : string.Empty;
        string baseActorKey = workflowGhost
            ? workflowActorKey!
            : playerUid.Length > 0 ? "player:" + playerUid : "entity:" + entity.EntityId;
        string actorKey = baseActorKey;
        if (playerUid.Length > 0
            && actors.TryGetValue(actorKey, out DirectorReplayActorTrack? existingPlayer))
        {
            return existingPlayer;
        }
        if (playerUid.Length == 0
            && recordingEntityActors.TryGetValue(entity.EntityId, out RecordingActorBinding mapped))
        {
            if (ReferenceEquals(mapped.Entity, entity)
                && actors.TryGetValue(mapped.ActorKey, out DirectorReplayActorTrack? existingEntity))
            {
                return existingEntity;
            }

            if (actors.TryGetValue(mapped.ActorKey, out DirectorReplayActorTrack? replaced)
                && replaced.Lifetimes.Count > 0)
            {
                replaced.Lifetimes[^1].EndSeconds = Math.Min(
                    replaced.Lifetimes[^1].EndSeconds,
                    timeSeconds);
                replaced.Lifetimes[^1].EndedByDespawn = true;
                recordingVisibleActors.Remove(mapped.ActorKey);
            }

            recordingEntityActors.Remove(entity.EntityId);
        }

        bool reusableTransient = IsReusableTransientCaptureEntity(entity);
        bool canUseTransientReserve = workflowGhost
            || playerUid.Length > 0
            || reusableTransient;
        // The document accumulates history for the whole recording. Counting
        // actors.Count here permanently stopped new creature capture after
        // 192 historical tracks with the default 256-actor budget.
        if (!DirectorReplayActorSchedulingPolicy.CanAllocateRecordingActor(
            recordingVisibleActors,
            recordingReusableActorTypes,
            CaptureMaxActors,
            canUseTransientReserve))
        {
            return null;
        }

        if (reusableTransient
            && TryReuseRecordingActor(entity, actors, out DirectorReplayActorTrack? reusableTrack)
            && reusableTrack is not null)
        {
            recordingEntityActors[entity.EntityId] = new RecordingActorBinding(
                reusableTrack.ActorKey,
                entity);
            CaptureEntityState(entity, reusableTrack, timeSeconds);
            return reusableTrack;
        }

        if (actors.ContainsKey(actorKey))
        {
            for (int generation = 2; ; generation++)
            {
                string candidate = $"{baseActorKey}#{generation}";
                if (!actors.ContainsKey(candidate))
                {
                    actorKey = candidate;
                    break;
                }
            }
        }

        long replayEntityId = long.MinValue + actors.Count + 1L;
        string displayName = entity is EntityPlayer entityPlayer
            ? entityPlayer.Player?.PlayerName ?? entityPlayer.PlayerUID ?? actorKey
            : entity.Code?.ToShortString() ?? actorKey;
        byte[] initialState = TrySerializeEntity(
            entity,
            replayEntityId,
            useThirdPersonPlayerAnimations: true);
        DirectorReplayActorTrack track = new()
        {
            ActorKey = actorKey,
            EntityId = entity.EntityId,
            PlayerUid = playerUid,
            ForceGhost = workflowGhost,
            EntityCode = entity.Code?.ToShortString() ?? string.Empty,
            DisplayName = displayName,
            ReplayEntityId = replayEntityId,
            SimulationRange = entity.SimulationRange,
            InitialState = CloneBytes(initialState),
            Lifetimes = new List<DirectorReplayActorLifetime>
            {
                new() { StartSeconds = timeSeconds, EndSeconds = timeSeconds }
            }
        };
        if (initialState.Length > 0)
        {
            track.States.Add(new DirectorReplayActorState
            {
                TimeSeconds = timeSeconds,
                Data = initialState
            });
        }

        actors.Add(actorKey, track);
        if (reusableTransient)
        {
            recordingReusableActorTypes[actorKey] = entity.GetType().FullName ?? entity.GetType().Name;
        }
        if (playerUid.Length == 0)
        {
            recordingEntityActors[entity.EntityId] = new RecordingActorBinding(actorKey, entity);
        }
        active.Actors.Add(track);
        recordingVisibleActors.Add(actorKey);
        return track;
    }

    private bool TryReuseRecordingActor(
        Entity entity,
        Dictionary<string, DirectorReplayActorTrack> actors,
        out DirectorReplayActorTrack? track)
    {
        string runtimeType = entity.GetType().FullName ?? entity.GetType().Name;
        HashSet<string> boundActorKeys = recordingEntityActors.Values
            .Select(binding => binding.ActorKey)
            .ToHashSet(StringComparer.Ordinal);
        foreach ((string actorKey, string recordedType) in recordingReusableActorTypes)
        {
            if (!string.Equals(recordedType, runtimeType, StringComparison.Ordinal)
                || recordingVisibleActors.Contains(actorKey)
                || boundActorKeys.Contains(actorKey)
                || !actors.TryGetValue(actorKey, out track))
            {
                continue;
            }

            return true;
        }

        track = null;
        return false;
    }

    private void OnEntitySpawn(Entity entity)
    {
        Playback? activePlayback = playback;
        if (!applyingReplayState
            && activePlayback is not null
            && ShouldSuppressLiveReality(activePlayback)
            && !IsReplayControlledEntity(activePlayback, entity))
        {
            SuppressLiveEntity(entity);
        }

        if (recording is null || recordingPaused || applyingReplayState || !IsCaptureEntityEligible(entity))
        {
            return;
        }

        DirectorReplayActorTrack? track = EnsureActor(entity, recordingElapsedSeconds);
        if (track is null)
        {
            return;
        }

        if (!recordingVisibleActors.Contains(track.ActorKey))
        {
            track.Lifetimes.Add(new DirectorReplayActorLifetime
            {
                StartSeconds = recordingElapsedSeconds,
                EndSeconds = recordingElapsedSeconds
            });
            recordingVisibleActors.Add(track.ActorKey);
        }

        AddOrReplaceSample(track, CaptureSample(entity, recordingElapsedSeconds));
        CaptureEntityState(entity, track, recordingElapsedSeconds);
    }

    internal IReadOnlyList<DirectorReplayEntityInfo> ReplayEntityInfos
    {
        get
        {
            Playback? active = playback;
            if (active is null)
            {
                return Array.Empty<DirectorReplayEntityInfo>();
            }

            double time = active.TimeSeconds;
            return active.Bindings
                .Where(binding => DirectorReplayMath.IsActorVisible(binding.Track, time)
                    && IsReplayEntityRenderable(binding.Entity)
                    && binding.Entity.IsRendered)
                .Select(binding => new DirectorReplayEntityInfo(
                    binding.Track.ActorKey,
                    ActorDisplayName(binding.Track),
                    binding.Track.PlayerUid,
                    binding.Track.EntityId,
                    binding.Track.ReplayEntityId,
                    binding.Track.EntityCode.Length > 0
                        ? binding.Track.EntityCode
                        : binding.Entity.Code?.ToShortString() ?? string.Empty,
                    IsPlayerActor(binding.Track),
                    binding.Entity.IsCreature,
                    binding.IsGhost,
                    binding.Entity))
                .OrderBy(info => info.Entity.EntityId)
                .ThenBy(info => info.ActorKey, StringComparer.Ordinal)
                .ToArray();
        }
    }

    internal void CaptureVoiceFrame(DirectorVoicePcmFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (!CaptureVoice
            || frame.Samples is not { Length: > 0 }
            || !DirectorReplayPlaybackPolicy.IsValidSoundPosition(
                frame.Spatialization.Position.X,
                frame.Spatialization.Position.Y,
                frame.Spatialization.Position.Z))
        {
            return;
        }

        lock (soundCaptureSync)
        {
            DirectorReplayDocument? active = recording;
            if (active is null || applyingReplayState || !CanCaptureEvent(active))
            {
                return;
            }

            DirectorVoicePosition voicePosition = frame.Spatialization.Position;
            if (TryGetVoiceCaptureRegion(out DirectorVoicePosition center, out int radiusChunks)
                && !DirectorVoiceCaptureRegion.Contains(voicePosition, center, radiusChunks))
            {
                return;
            }

            long nowMilliseconds = capi.World.ElapsedMilliseconds;
            double ageSeconds = frame.TimestampMilliseconds > 0L && nowMilliseconds > frame.TimestampMilliseconds
                ? Math.Min(2d, (nowMilliseconds - frame.TimestampMilliseconds) / 1000d)
                : 0d;
            double requestedTimeSeconds = Math.Max(0d, recordingElapsedSeconds - ageSeconds);
            DirectorVoiceSpatialization spatialization = frame.Spatialization;
            DirectorVoicePosition position = spatialization.Position;
            active.VoiceFrames.Add(new DirectorReplayVoiceFrame
            {
                TimeSeconds = voiceCaptureTimeline.Resolve(
                    active.Id,
                    frame.SourceId,
                    requestedTimeSeconds,
                    frame.Samples.Length),
                SourceId = frame.SourceId,
                SpeakerId = frame.SpeakerId,
                SpeakerName = frame.SpeakerName,
                X = position.X,
                Y = position.Y,
                Z = position.Z,
                Dimension = position.Dimension,
                Volume = frame.Volume,
                MaxDistance = spatialization.MaxDistance,
                ReferenceDistance = spatialization.ReferenceDistance,
                RolloffFactor = spatialization.RolloffFactor,
                Spatialized = spatialization.IsSpatialized,
                Pcm16 = DirectorVoicePcm.ToLittleEndianBytes(frame.Samples)
            });
            if (voiceTrackRecordingId != active.Id)
            { voiceTrackRecordingId = active.Id; recordedVoiceSpeakers.Clear(); }
            string speakerKey = string.IsNullOrWhiteSpace(frame.SpeakerId) ? frame.SourceId : frame.SpeakerId;
            if (recordedVoiceSpeakers.Add(speakerKey))
                DirectorReplayVoiceTrackPolicy.EnsureTracks(active.ViewportTimeline, new[] { active.VoiceFrames[^1] });
        }
    }

    internal void CaptureLocalMicrophoneFrame(ReadOnlySpan<short> samples)
    {
        DirectorReplayDocument? active = recording;
        if (active is null || recordingPaused || applyingReplayState || samples.IsEmpty)
        {
            return;
        }

        EntityPlayer? player = capi.World.Player?.Entity;
        double x = player?.Pos.X ?? 0d;
        double y = player?.Pos.Y ?? 0d;
        double z = player?.Pos.Z ?? 0d;
        int dimension = player?.Pos.Dimension ?? 0;
        byte[] pcm = DirectorVoicePcm.ToLittleEndianBytes(samples);
        active.VoiceFrames.Add(new DirectorReplayVoiceFrame
        {
            TimeSeconds = Math.Max(0d, recordingElapsedSeconds - samples.Length / (double)DirectorReplayVoiceFrame.SampleRate),
            SourceId = "vsdirector:local-microphone",
            SpeakerId = "vsdirector:local-microphone",
            SpeakerName = capi.World.Player?.PlayerName ?? "Microphone",
            X = x,
            Y = y,
            Z = z,
            Dimension = dimension,
            Spatialized = false,
            Volume = 1f,
            Pcm16 = pcm
        });
        if (voiceTrackRecordingId != active.Id)
        {
            voiceTrackRecordingId = active.Id;
            recordedVoiceSpeakers.Clear();
        }
        if (recordedVoiceSpeakers.Add("vsdirector:local-microphone"))
            DirectorReplayVoiceTrackPolicy.EnsureTracks(active.ViewportTimeline, new[] { active.VoiceFrames[^1] });
    }

    internal bool TryPickReplayEntity(
        Vec3d rayStart,
        Vec3d rayEnd,
        out DirectorReplayEntityInfo selected)
    {
        selected = default;
        Vec3d direction = rayEnd - rayStart;
        double lengthSquared = direction.LengthSq();
        if (!double.IsFinite(lengthSquared) || lengthSquared <= 0.0000000001d)
        {
            return false;
        }

        double nearest = double.PositiveInfinity;
        foreach (DirectorReplayEntityInfo candidate in ReplayEntityInfos)
        {
            Entity entity = candidate.Entity;
            Cuboidf box = entity.SelectionBox is Cuboidf selectedBox
                ? selectedBox
                : new Cuboidf(-0.3f, 0f, -0.3f, 0.3f, 1.8f, 0.3f);
            double minX = entity.Pos.X + Math.Min(box.X1, box.X2);
            double minY = entity.Pos.Y + Math.Min(box.Y1, box.Y2);
            double minZ = entity.Pos.Z + Math.Min(box.Z1, box.Z2);
            double maxX = entity.Pos.X + Math.Max(box.X1, box.X2);
            double maxY = entity.Pos.Y + Math.Max(box.Y1, box.Y2);
            double maxZ = entity.Pos.Z + Math.Max(box.Z1, box.Z2);
            if (!TryIntersectRayAabb(
                    rayStart,
                    direction,
                    lengthSquared,
                    minX,
                    minY,
                    minZ,
                    maxX,
                    maxY,
                    maxZ,
                    out double distance))
            {
                continue;
            }

            if (distance < nearest)
            {
                nearest = distance;
                selected = candidate;
            }
        }

        if (!double.IsFinite(nearest))
        {
            return false;
        }

        // Reject actors occluded by terrain. Query only blocks because live
        // entities are separate from the recorded actors being selected.
        BlockSelection? blockSelection = null;
        EntitySelection? ignoredEntitySelection = null;
        try
        {
            capi.World.RayTraceForSelection(
                rayStart,
                rayEnd,
                ref blockSelection,
                ref ignoredEntitySelection,
                efilter: _ => false);
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: replay entity block picking failed: {0}", exception.Message);
            blockSelection = null;
        }

        if (blockSelection?.Position is BlockPos blockPosition
            && TryIntersectRayAabb(
                rayStart,
                direction,
                lengthSquared,
                blockPosition.X,
                blockPosition.Y,
                blockPosition.Z,
                blockPosition.X + 1d,
                blockPosition.Y + 1d,
                blockPosition.Z + 1d,
                out double blockDistance)
            && blockDistance + 0.0001d < nearest)
        {
            selected = default;
            return false;
        }

        return true;
    }

    private static bool TryIntersectRayAabb(
        Vec3d origin,
        Vec3d direction,
        double directionLengthSquared,
        double minX,
        double minY,
        double minZ,
        double maxX,
        double maxY,
        double maxZ,
        out double distance)
    {
        double tMin = 0d;
        double tMax = 1d;
        if (!ClipRayAxis(origin.X, direction.X, minX, maxX, ref tMin, ref tMax)
            || !ClipRayAxis(origin.Y, direction.Y, minY, maxY, ref tMin, ref tMax)
            || !ClipRayAxis(origin.Z, direction.Z, minZ, maxZ, ref tMin, ref tMax))
        {
            distance = 0d;
            return false;
        }

        distance = tMin * Math.Sqrt(directionLengthSquared);
        return double.IsFinite(distance) && distance >= 0d;
    }

    private static bool ClipRayAxis(
        double origin,
        double direction,
        double minimum,
        double maximum,
        ref double tMin,
        ref double tMax)
    {
        if (Math.Abs(direction) <= 0.0000000001d)
        {
            return origin >= minimum && origin <= maximum;
        }

        double inverse = 1d / direction;
        double first = (minimum - origin) * inverse;
        double second = (maximum - origin) * inverse;
        if (first > second)
        {
            (first, second) = (second, first);
        }
        tMin = Math.Max(tMin, first);
        tMax = Math.Min(tMax, second);
        return tMin <= tMax && tMax >= 0d && tMin <= 1d;
    }

    private void OnEntityLoaded(Entity entity)
    {
        Playback? activePlayback = playback;
        if (!applyingReplayState
            && activePlayback is not null
            && ShouldSuppressLiveReality(activePlayback)
            && !IsReplayControlledEntity(activePlayback, entity))
        {
            // EntityLoaded covers chunk/bulk loads and the client's deferred
            // load queue. Those paths do not emit OnEntitySpawn, but the
            // entities still enter the live renderer registry immediately.
            SuppressLiveEntity(entity);
        }
    }

    private void OnEntityDespawn(Entity entity, EntityDespawnData reason)
    {
        _ = reason;
        suppressedLiveEntities.Remove(entity);
        renderedCapturePoses.Remove(entity.EntityId);
        if (recording is null || recordingPaused || applyingReplayState || entity.EntityId < 0)
        {
            return;
        }

        string uid = entity is EntityPlayer player ? player.PlayerUID ?? string.Empty : string.Empty;
        string key;
        if (uid.Length > 0)
        {
            key = "player:" + uid;
        }
        else if (recordingEntityActors.TryGetValue(entity.EntityId, out RecordingActorBinding mapped)
            && ReferenceEquals(mapped.Entity, entity))
        {
            key = mapped.ActorKey;
        }
        else
        {
            return;
        }

        if (recordingActors?.TryGetValue(key, out DirectorReplayActorTrack? track) != true || track is null)
        {
            return;
        }

        bool renderableAtDespawn = IsCaptureEntityEligible(entity);
        if (renderableAtDespawn)
        {
            AddOrReplaceSample(track, CaptureSample(entity, recordingElapsedSeconds));
        }
        if (track.Lifetimes.Count > 0)
        {
            if (renderableAtDespawn)
            {
                track.Lifetimes[^1].EndSeconds = recordingElapsedSeconds;
            }
            track.Lifetimes[^1].EndedByDespawn = true;
        }

        recordingVisibleActors.Remove(key);
        if (uid.Length == 0)
        {
            recordingEntityActors.Remove(entity.EntityId);
        }
    }

    private void OnBlockChanged(BlockPos position, Block oldBlock)
    {
        if (Environment.CurrentManagedThreadId != mainThreadId)
        {
            BlockPos deferred = position.Copy();
            bool suppress = SuppressLiveObservationHere;
            DeferOffMainThread(() => RunDeferred(suppress, () => OnBlockChanged(deferred, oldBlock)));
            return;
        }
        if (!applyingReplayState
            && !ReplayBlockEntityStateCapturePatch.IsLiveBlockEntityPacket
            && !ReplayBlockEntityStateCapturePatch.IsReplayAnimationRedraw
            && !deferredSuppressObservation)
        {
            playback?.WorldPlayback?.ObserveLiveBlockChange(position);
        }

        DirectorReplayDocument? active = recording;
        if (active is null
            || applyingReplayState
            || !CaptureWorld
            || !WithinCapturedWorld(active, position))
        {
            return;
        }

        if (recordingPaused)
        {
            QueueBlockNeighborhood(position, pausedBlockChanges);
            return;
        }

        BlockKey key = BlockKey.From(position);
        if (!recordingBlockStates.ContainsKey(key))
        {
            if (oldBlock is not null)
            {
                int fluidId = capi.World.BlockAccessor.GetBlock(position, BlockLayersAccess.Fluid).BlockId;
                recordingBlockStates[key] = new CachedBlockState(
                    oldBlock.BlockId,
                    fluidId,
                    string.Empty,
                    Array.Empty<byte>(),
                    HasBlockEntityState: false);
            }
            else if (TryGetSnapshotBlockState(key, out CachedBlockState snapshotState))
            {
                recordingBlockStates[key] = snapshotState;
            }
        }

        QueueBlockNeighborhood(position);
    }

    public bool ShouldTrackDirectBlockChanges
        => !applyingReplayState
            && !ReplayBlockEntityStateCapturePatch.IsLiveBlockEntityPacket
            && !ReplayBlockEntityStateCapturePatch.IsReplayAnimationRedraw
            && !deferredSuppressObservation
            && ((recording is not null && CaptureWorld)
                || playback?.WorldPlayback is not null);

    public void QueueBlockChanged(BlockPos position)
    {
        if (Environment.CurrentManagedThreadId != mainThreadId)
        {
            BlockPos deferred = position.Copy();
            bool suppress = SuppressLiveObservationHere;
            DeferOffMainThread(() => RunDeferred(suppress, () => QueueBlockChanged(deferred)));
            return;
        }
        if (!applyingReplayState
            && !ReplayBlockEntityStateCapturePatch.IsLiveBlockEntityPacket
            && !ReplayBlockEntityStateCapturePatch.IsReplayAnimationRedraw
            && !deferredSuppressObservation)
        {
            playback?.WorldPlayback?.ObserveLiveBlockChange(position);
        }

        DirectorReplayDocument? active = recording;
        if (active is null
            || applyingReplayState
            || !CaptureWorld
            || !WithinCapturedWorld(active, position))
        {
            return;
        }

        if (recordingPaused)
        {
            QueueBlockPosition(
                position.X,
                position.Y,
                position.Z,
                position.dimension,
                pausedBlockChanges);
            return;
        }

        QueueBlockPosition(
            position.X,
            position.Y,
            position.Z,
            position.dimension,
            pendingBlockChanges);
    }

    // Thread-static "this change is not a real world edit" markers do not
    // travel with work deferred to the main thread; carry them explicitly.
    private bool deferredSuppressObservation;

    private static bool SuppressLiveObservationHere
        => ReplayBlockEntityStateCapturePatch.IsLiveBlockEntityPacket
            || ReplayBlockEntityStateCapturePatch.IsReplayAnimationRedraw;

    private void RunDeferred(bool suppressObservation, Action work)
    {
        bool previous = deferredSuppressObservation;
        deferredSuppressObservation = suppressObservation;
        try
        {
            work();
        }
        finally
        {
            deferredSuppressObservation = previous;
        }
    }

    public void QueueBlockChanges(IReadOnlyList<BlockPos> positions)
    {
        for (int index = 0; index < positions.Count; index++)
        {
            QueueBlockChanged(positions[index]);
        }
    }

    internal void CaptureObservedBlockEntityState(BlockEntity blockEntity, bool baseline)
    {
        if (DirectorReplaySerialization.IsSerializingBlockEntity(blockEntity))
        {
            return;
        }

        if (DeferOffMainThread(() => CaptureObservedBlockEntityState(blockEntity, baseline))) return;

        BlockPos? position = blockEntity.Pos;
        if (applyingReplayState || position is null)
        {
            return;
        }

        DirectorReplayWorldPlayback? worldPlayback = playback?.WorldPlayback;
        if (worldPlayback is not null)
        {
            if (!baseline)
            {
                worldPlayback.ObserveLiveBlockEntityState(position);
            }
            return;
        }

        DirectorReplayDocument? active = recording;
        if (active is null
            || !CaptureWorld
            || !WithinObservedCaptureWorld(active, position))
        {
            return;
        }

        BlockKey key = BlockKey.From(position);
        if (recordingPaused)
        {
            QueueBlockPosition(
                position.X,
                position.Y,
                position.Z,
                position.dimension,
                pausedBlockChanges);
            return;
        }

        if (!recordingSnapshotChunks.ContainsKey(ChunkKey.FromBlock(key)))
        {
            // Register the chunk at the observation time so later removals are
            // covered by both the block hooks and the periodic entity scan.
            if (!CaptureRecordingChunk(ChunkKey.FromBlock(key))) return;
        }
        if (baseline) return;
        CachedBlockState current = ReadCurrentBlockState(position);
        RecordBlockEvent(active, position, recordingElapsedSeconds, current);
    }

    internal void CaptureObservedBlockEntityPacket(BlockPos position)
    {
        if (Environment.CurrentManagedThreadId != mainThreadId)
        {
            BlockPos deferred = position.Copy();
            DeferOffMainThread(() => CaptureObservedBlockEntityPacket(deferred));
            return;
        }
        if (applyingReplayState)
        {
            return;
        }

        playback?.WorldPlayback?.ObserveLiveBlockEntityPacket(position);
    }

    private void QueueBlockNeighborhood(BlockPos position)
        => QueueBlockNeighborhood(position, pendingBlockChanges);

    private void QueueBlockNeighborhood(BlockPos position, HashSet<BlockKey> destination)
    {
        for (int dy = 0; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    QueueBlockPosition(
                        position.X + dx,
                        position.Y + dy,
                        position.Z + dz,
                        position.dimension,
                        destination);
                }
            }
        }

        QueueBlockPosition(position.X, position.Y - 1, position.Z, position.dimension, destination);
        QueueBlockPosition(position.X, position.Y + 2, position.Z, position.dimension, destination);
    }

    private void QueueBlockPosition(
        int x,
        int y,
        int z,
        int dimension,
        HashSet<BlockKey> destination)
    {
        if (y < 0 || y >= capi.World.MapSizeY)
        {
            return;
        }

        BlockPos position = new(x, y, z, dimension);
        if (recording is null || !WithinCapturedWorld(recording, position))
        {
            return;
        }

        destination.Add(BlockKey.From(position));
    }

    private void ProcessPausedBlockResync(int maximum)
    {
        DirectorReplayDocument? active = recording;
        if (active is null || maximum <= 0)
        {
            return;
        }

        int processed = 0;
        while (processed < maximum && pausedBlockResyncBatches.TryPeek(out PausedBlockResyncBatch? batch))
        {
            while (processed < maximum && batch.NextIndex < batch.Changes.Length)
            {
                CaptureBlockEvent(active, batch.Changes[batch.NextIndex++].ToBlockPos(), batch.TimeSeconds);
                processed++;
            }

            if (batch.NextIndex >= batch.Changes.Length)
            {
                pausedBlockResyncBatches.Dequeue();
            }
        }
    }

    private void FlushPendingBlockChanges(int maximum = int.MaxValue)
    {
        DirectorReplayDocument? active = recording;
        if (active is null || pendingBlockChanges.Count == 0 || maximum <= 0)
        {
            return;
        }

        BlockKey[] changes = maximum >= pendingBlockChanges.Count
            ? pendingBlockChanges.ToArray()
            : pendingBlockChanges.Take(maximum).ToArray();
        foreach (BlockKey key in changes)
        {
            pendingBlockChanges.Remove(key);
            CaptureBlockEvent(active, key.ToBlockPos(), recordingElapsedSeconds);
        }
    }

    private void CaptureBlockEntityChanges()
    {
        pendingBlockEntityCapture = null;
        QueueBlockEntityCapture();
        while (pendingBlockEntityCapture is not null)
        {
            ProcessBlockEntityCapture(int.MaxValue);
        }
    }

    private void QueueBlockEntityCapture()
    {
        DirectorReplayDocument? active = recording;
        if (pendingBlockEntityCapture is not null
            || active is null
            || !CaptureWorld
            || active.WorldSnapshot.Chunks.Count == 0)
        {
            return;
        }

        pendingBlockEntityCapture = new BlockEntityCaptureRound(
            active.WorldSnapshot.Chunks.ToArray(),
            recordingBlockEntities.Keys.ToLookup(ChunkKey.FromBlock));
    }

    private void ProcessBlockEntityCapture(int maximumChunks)
    {
        DirectorReplayDocument? active = recording;
        BlockEntityCaptureRound? capture = pendingBlockEntityCapture;
        if (active is null || capture is null || maximumChunks <= 0)
        {
            return;
        }

        int end = capture.NextChunkIndex + Math.Min(capture.Chunks.Length - capture.NextChunkIndex, maximumChunks);
        while (capture.NextChunkIndex < end)
        {
            DirectorReplayChunkSnapshot chunkSnapshot = capture.Chunks[capture.NextChunkIndex++];
            int internalChunkY = chunkSnapshot.ChunkY
                + chunkSnapshot.Dimension * GlobalConstants.DimensionSizeInChunks;
            IWorldChunk? chunk = game.WorldMap.GetChunk(
                chunkSnapshot.ChunkX,
                internalChunkY,
                chunkSnapshot.ChunkZ);
            if (chunk is null)
            {
                continue;
            }

            var chunkKey = new ChunkKey(
                chunkSnapshot.ChunkX,
                chunkSnapshot.ChunkY,
                chunkSnapshot.ChunkZ,
                chunkSnapshot.Dimension);

            foreach (BlockEntity blockEntity in DirectorGameCompatibility.BlockEntities(chunk))
            {
                BlockPos rawPosition = blockEntity.Pos;
                BlockPos position = new(rawPosition.X, rawPosition.Y, rawPosition.Z, chunkSnapshot.Dimension);
                BlockKey key = BlockKey.From(position);
                try
                {
                    string className = capi.ClassRegistry.GetBlockEntityClass(blockEntity.GetType()) ?? string.Empty;
                    byte[] data = DirectorReplaySerialization.SerializeBlockEntity(blockEntity);
                    if (!recordingBlockEntities.TryGetValue(key, out CachedBlockEntity cached)
                        || !string.Equals(cached.ClassName, className, StringComparison.Ordinal)
                        || !cached.Data.AsSpan().SequenceEqual(data))
                    {
                        CaptureBlockEvent(active, position, recordingElapsedSeconds);
                    }
                }
                catch (Exception exception)
                {
                    capi.Logger.Debug("VS Director: block entity update could not be captured: {0}", exception.Message);
                }
            }
            foreach (BlockKey key in capture.PreviousEntities[chunkKey])
            {
                BlockPos position = key.ToBlockPos();
                if (recordingBlockEntities.ContainsKey(key) && capi.World.BlockAccessor.GetBlockEntity(position) is null)
                    CaptureBlockEvent(active, position, recordingElapsedSeconds);
            }
        }

        if (capture.NextChunkIndex < capture.Chunks.Length)
        {
            return;
        }

        pendingBlockEntityCapture = null;
    }

    private void CaptureBlockEvent(DirectorReplayDocument active, BlockPos position, double timeSeconds)
    {
        RecordBlockEvent(active, position, timeSeconds, ReadCurrentBlockState(position));
    }

    private CachedBlockState ReadCurrentBlockState(BlockPos position)
    {
        Block solid = capi.World.BlockAccessor.GetBlock(position, BlockLayersAccess.Solid);
        Block fluid = capi.World.BlockAccessor.GetBlock(position, BlockLayersAccess.Fluid);
        BlockEntity? blockEntity = capi.World.BlockAccessor.GetBlockEntity(position);
        string blockEntityClass = string.Empty;
        byte[] blockEntityData = Array.Empty<byte>();
        if (blockEntity is not null)
        {
            try
            {
                blockEntityClass = capi.ClassRegistry.GetBlockEntityClass(blockEntity.GetType()) ?? string.Empty;
                blockEntityData = DirectorReplaySerialization.SerializeBlockEntity(blockEntity);
            }
            catch (Exception exception)
            {
                capi.Logger.Debug("VS Director: block entity event data could not be captured: {0}", exception.Message);
            }
        }

        return new CachedBlockState(
            solid.BlockId,
            fluid.BlockId,
            blockEntityClass,
            blockEntityData,
            HasBlockEntityState: true);
    }

    private void RecordBlockEvent(
        DirectorReplayDocument active,
        BlockPos position,
        double timeSeconds,
        CachedBlockState current)
    {
        BlockKey key = BlockKey.From(position);
        bool hasPrevious = recordingBlockStates.TryGetValue(key, out CachedBlockState previous)
            || TryGetSnapshotBlockState(key, out previous);
        if (hasPrevious && DirectorReplayBlockStateComparison.IsEquivalent(
            previous.SolidBlockId,
            previous.FluidBlockId,
            previous.HasBlockEntityState,
            previous.BlockEntityClass,
            previous.BlockEntityData,
            current.SolidBlockId,
            current.FluidBlockId,
            current.BlockEntityClass,
            current.BlockEntityData))
        {
            return;
        }

        recordingBlockStates[key] = new CachedBlockState(
            current.SolidBlockId,
            current.FluidBlockId,
            current.BlockEntityClass,
            CloneBytes(current.BlockEntityData),
            HasBlockEntityState: true);
        if (!CanCaptureEvent(active))
        {
            return;
        }

        DirectorReplayBlockEvent change = new()
        {
            TimeSeconds = timeSeconds,
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            Dimension = position.dimension,
            SolidBlockId = current.SolidBlockId,
            FluidBlockId = current.FluidBlockId,
            BlockEntityCaptured = true
        };
        if (string.IsNullOrWhiteSpace(current.BlockEntityClass))
        {
            recordingBlockEntities.Remove(key);
        }
        else
        {
            change.BlockEntityClass = current.BlockEntityClass;
            change.BlockEntityData = CloneBytes(current.BlockEntityData);
            recordingBlockEntities[key] = new CachedBlockEntity(
                change.BlockEntityClass,
                CloneBytes(change.BlockEntityData));
        }

        active.BlockEvents.Add(change);
    }

    private bool TryGetSnapshotBlockState(BlockKey key, out CachedBlockState state)
    {
        state = default;
        ChunkKey chunkKey = ChunkKey.FromBlock(key);
        if (!recordingSnapshotChunks.TryGetValue(chunkKey, out DirectorReplayChunkSnapshot? chunk))
        {
            return false;
        }

        if (decodedSnapshotChunkKey != chunkKey
            || decodedSnapshotSolid is null
            || decodedSnapshotFluid is null)
        {
            int blockCount = GlobalConstants.ChunkSize
                * GlobalConstants.ChunkSize
                * GlobalConstants.ChunkSize;
            decodedSnapshotSolid = DirectorReplayChunkCodec.Decode(chunk.SolidRuns, blockCount);
            decodedSnapshotFluid = DirectorReplayChunkCodec.Decode(chunk.FluidRuns, blockCount);
            decodedSnapshotChunkKey = chunkKey;
        }

        int localX = key.X - chunkKey.X * GlobalConstants.ChunkSize;
        int localY = key.Y - chunkKey.Y * GlobalConstants.ChunkSize;
        int localZ = key.Z - chunkKey.Z * GlobalConstants.ChunkSize;
        int index = localX
            + localZ * GlobalConstants.ChunkSize
            + localY * GlobalConstants.ChunkSize * GlobalConstants.ChunkSize;
        if ((uint)index >= (uint)decodedSnapshotSolid.Length
            || (uint)index >= (uint)decodedSnapshotFluid.Length)
        {
            return false;
        }

        CachedBlockEntity blockEntity = recordingBlockEntities.TryGetValue(key, out CachedBlockEntity cached)
            ? cached
            : new CachedBlockEntity(string.Empty, Array.Empty<byte>());
        state = new CachedBlockState(
            decodedSnapshotSolid[index],
            decodedSnapshotFluid[index],
            blockEntity.ClassName,
            CloneBytes(blockEntity.Data),
            HasBlockEntityState: true);
        return true;
    }

    private bool WithinCapturedWorld(DirectorReplayDocument document, BlockPos position)
    {
        DirectorReplayWorldSnapshot snapshot = document.WorldSnapshot;
        if (snapshot.Chunks.Count == 0)
        {
            return false;
        }

        return recordingSnapshotChunks.ContainsKey(ChunkKey.FromBlock(BlockKey.From(position)));
    }

    private bool WithinObservedCaptureWorld(DirectorReplayDocument document, BlockPos position)
    {
        if (WithinCapturedWorld(document, position))
        {
            return true;
        }

        int radius = CaptureRadiusChunks;
        if (capi.World.Player?.Entity is { } player
            && WithinChunkRadius(position, player.Pos.X, player.Pos.Z, player.Pos.Dimension, radius))
        {
            return true;
        }

        CameraPreset? camera = controller.CurrentPose;
        return camera is not null
            && WithinChunkRadius(position, camera.X, camera.Z, camera.Dimension, radius);
    }

    private static bool WithinChunkRadius(
        BlockPos position,
        double centerX,
        double centerZ,
        int centerDimension,
        int radius)
    {
        if (position.dimension != centerDimension
            || !double.IsFinite(centerX)
            || !double.IsFinite(centerZ))
        {
            return false;
        }

        int chunkX = (int)Math.Floor(position.X / (double)GlobalConstants.ChunkSize);
        int chunkZ = (int)Math.Floor(position.Z / (double)GlobalConstants.ChunkSize);
        int centerChunkX = (int)Math.Floor(centerX / GlobalConstants.ChunkSize);
        int centerChunkZ = (int)Math.Floor(centerZ / GlobalConstants.ChunkSize);
        return Math.Abs(chunkX - centerChunkX) <= radius
            && Math.Abs(chunkZ - centerChunkZ) <= radius;
    }

    private Entity? ResolveLiveActor(DirectorReplayActorTrack actor)
    {
        if (!string.IsNullOrWhiteSpace(actor.PlayerUid))
        {
            Entity? playerEntity = capi.World.PlayerByUid(actor.PlayerUid)?.Entity
                ?? capi.World.AllOnlinePlayers.FirstOrDefault(player => string.Equals(
                    player.PlayerUID,
                    actor.PlayerUid,
                    StringComparison.Ordinal))?.Entity;
            if (playerEntity is not null)
            {
                return playerEntity;
            }
        }

        Entity? entity = actor.EntityId > 0 && !actor.RecordedElsewhere
            ? capi.World.GetEntityById(actor.EntityId)
            : null;
        if (entity is null || string.IsNullOrWhiteSpace(actor.EntityCode))
        {
            return entity;
        }

        return string.Equals(entity.Code?.ToShortString(), actor.EntityCode, StringComparison.Ordinal)
            || string.Equals(entity.Code?.ToString(), actor.EntityCode, StringComparison.Ordinal)
                ? entity
                : null;
    }

    private Entity? TryCreateGhost(DirectorReplayActorTrack actor, Entity? liveEntity)
    {
        byte[] state = actor.InitialState.Length > 0
            ? actor.InitialState
            : actor.States.FirstOrDefault()?.Data ?? Array.Empty<byte>();
        if (state.Length == 0 && liveEntity is not null)
        {
            state = TrySerializeEntity(
                liveEntity,
                actor.ReplayEntityId,
                useThirdPersonPlayerAnimations: true);
        }

        if (state.Length == 0 || string.IsNullOrWhiteSpace(actor.EntityCode) || actor.ReplayEntityId >= 0)
        {
            return null;
        }

        Entity? ghost = null;
        long replayEntityId = actor.ReplayEntityId;
        try
        {
            SetApplyingReplayState(true);
            var properties = capi.World.GetEntityType(AssetLocation.Create(actor.EntityCode));
            if (properties?.Client is null || game.LoadedEntities.ContainsKey(replayEntityId))
                return null;
            replayGhostIds.Add(replayEntityId);
            // The packet factory registers the deserialized ID in a terrain
            // chunk. Preview snapshots can still contain the source actor's ID.
            var copy = capi.ClassRegistry.CreateEntity(properties);
            copy.Api = capi;
            copy.SimulationRange = actor.SimulationRange;
            DirectorGameCompatibility.EntityState(copy, state, true);
            copy.EntityId = replayEntityId;
            ghost = copy;
            ghost.Initialize(properties.Clone(), capi, game.WorldMap.ChunkIndex3D(ghost.Pos));
            ghost.AfterInitialized(onFirstSpawn: false);

            DetachReplayMount(ghost);
            ClearReplaySeatPassengers(ghost);
            game.LoadedEntities[ghost.EntityId] = ghost;
            replayThirdPersonIds.Add(ghost.EntityId);
            ghost.State = EnumEntityState.Inactive;
            ghost.IdleSoundChanceModifier = 0f;
            if (ghost is EntityPlayer ghostPlayer)
            {
                ConfigureReplayPlayer(ghostPlayer, markShapeModified: false);
            }
            CreateGhostRenderer(ghost);
            DetachReplayMount(ghost);
            ClearReplaySeatPassengers(ghost);
            if (ghost is EntityPlayer loadedGhostPlayer)
            {
                ConfigureReplayPlayer(loadedGhostPlayer, markShapeModified: true);
            }
            return ghost;
        }
        catch (Exception exception)
        {
            if (ghost is not null)
            {
                RemoveGhost(ghost);
            }
            replayGhostIds.Remove(replayEntityId);
            capi.Logger.Warning("VS Director: could not create replay ghost '{0}': {1}", actor.DisplayName, exception.Message);
            return null;
        }
        finally
        {
            SetApplyingReplayState(false);
        }
    }

    private void CreateGhostRenderer(Entity entity)
    {
        string? rendererName = entity.Properties?.Client?.RendererName;
        IDictionary? renderers = EntityRenderersField?.GetValue(game) as IDictionary;
        if (string.IsNullOrWhiteSpace(rendererName) || renderers?.Contains(entity.EntityId) == true)
        {
            entity.OnEntityLoaded();
            return;
        }

        if (!ClientMain.ClassRegistry.EntityRendererClassNameToTypeMapping.ContainsKey(rendererName))
        {
            throw new InvalidOperationException($"No renderer is registered for replay entity '{rendererName}'.");
        }

        if (entity.Properties?.Client is null || renderers is null)
        {
            throw new InvalidOperationException("The client entity renderer registry is unavailable.");
        }

        entity.Properties.Client.Renderer = ClientMain.ClassRegistry.CreateEntityRenderer(rendererName, entity, capi);
        renderers.Add(entity.EntityId, entity.Properties.Client.Renderer);
        entity.OnEntityLoaded();
    }

    private void RemoveGhost(Entity entity)
    {
        replayGhostIds.Remove(entity.EntityId);
        replayThirdPersonIds.Remove(entity.EntityId);
        try
        {
            DespawnReplayEntity(entity);
        }
        catch (Exception exception)
        {
            // The mod may keep updating this entity: at least its barrels must not spin on.
            ReplayModEntityState.StopSpinning(entity);
            capi.Logger.Warning("VS Director: replay copy of {0} could not be removed cleanly: {1}", entity.Code, exception.Message);
        }

        try
        {
            game.WorldMap.GetChunk(entity.InChunkIndex3d)?.RemoveEntity(entity.EntityId);
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: replay ghost chunk removal failed: {0}", exception.Message);
        }

        try
        {
            IDictionary? renderers = EntityRenderersField?.GetValue(game) as IDictionary;
            if (renderers?.Contains(entity.EntityId) == true)
            {
                game.RemoveEntityRenderer(entity);
            }
            else if (entity.Properties?.Client?.Renderer is { } detachedRenderer)
            {
                detachedRenderer.Dispose();
                entity.Properties.Client.Renderer = null;
            }
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: replay ghost renderer removal failed: {0}", exception.Message);
        }

        game.LoadedEntities.Remove(entity.EntityId);
    }

    private static void DespawnReplayEntity(Entity entity)
    {
        using IDisposable textureGuard = ReplayClothingTextureGuard.SuppressUnallocatedTextureRelease(
            entity.Properties?.Client?.Behaviors);
        entity.OnEntityDespawn(new EntityDespawnData { Reason = EnumDespawnReason.Removed });
    }

    /// <summary>
    /// A player's "die" animation can stay running after respawn (seen at weight ~0.5 next to
    /// walk/aim in live recordings): invisible in first person, but in replay it bends the body
    /// 45-90 degrees toward the ground. A real death plays "die" at full weight with no movement or
    /// weapon animation, so drop it only when it is mixed with those or not fully blended in.
    /// </summary>
    internal static void DropStuckDeathAnimation(DirectorReplayActorSample sample)
    {
        DirectorReplayAnimationSample? die = sample.AnimationStates.FirstOrDefault(state => IsDeathAnimationCode(state.Code));
        bool listed = sample.Animations.Any(IsDeathAnimationCode);
        if (die is null && !listed) return;
        bool alive = (die is not null && die.BlendedWeight < 0.95f)
            || sample.AnimationStates.Any(state => IsAliveAnimationCode(state.Code) && state.BlendedWeight > 0.05f)
            || sample.Animations.Any(IsAliveAnimationCode);
        if (!alive) return;
        sample.AnimationStates.RemoveAll(state => IsDeathAnimationCode(state.Code));
        sample.Animations.RemoveAll(IsDeathAnimationCode);
    }

    private static bool IsDeathAnimationCode(string? code)
        => string.Equals(code, "die", StringComparison.OrdinalIgnoreCase);

    private static bool IsAliveAnimationCode(string? code)
        => code is not null
            && (code.Equals("walk", StringComparison.OrdinalIgnoreCase)
                || code.Equals("sprint", StringComparison.OrdinalIgnoreCase)
                || code.StartsWith("sneak", StringComparison.OrdinalIgnoreCase)
                || code.StartsWith("swim", StringComparison.OrdinalIgnoreCase)
                || code.StartsWith("ricochet", StringComparison.OrdinalIgnoreCase)
                || code.StartsWith("helditem", StringComparison.OrdinalIgnoreCase));

    private DirectorReplayActorSample CaptureSample(Entity entity, double timeSeconds)
    {
        EntityPlayer? player = entity as EntityPlayer;
        List<DirectorReplayAnimationSample> animationStates = player is not null
            ? CaptureAnimationStatesFromManagers(
                player.AnimManager,
                player.TpAnimManager,
                normalizePlayerCodes: true)
            : CaptureAnimationStates(
                entity.AnimManager,
                normalizePlayerCodes: false);
        if (player is not null && player.Alive)
        {
            // Stuck "die" layer left over from a respawn (see DropStuckDeathAnimation).
            animationStates.RemoveAll(state => IsDeathAnimationCode(state.Code));
        }
        List<string> animations = animationStates.Select(state => state.Code).ToList();
        EntityAgent? agent = entity as EntityAgent;
        ReplayRenderedPose? renderedPose = renderedCapturePoses.TryGetValue(entity.EntityId, out ReplayRenderedPose? pose)
            ? pose
            : null;
        bool hasRecordedThirdPersonPose = player is not null
            && ShouldCaptureRecordedThirdPersonPose(player);
        float capturedHeadYaw = renderedPose?.HeadYaw ?? entity.Pos.HeadYaw;
        float capturedHeadPitch = renderedPose?.HeadPitch ?? entity.Pos.HeadPitch;
        float capturedBodyYaw = renderedPose?.BodyYaw ?? agent?.BodyYaw ?? entity.Pos.Yaw;
        DirectorReplayActorSample sample = new()
        {
            TimeSeconds = timeSeconds,
            X = renderedPose?.X ?? entity.Pos.X,
            Y = renderedPose?.Y ?? entity.Pos.Y,
            Z = renderedPose?.Z ?? entity.Pos.Z,
            Dimension = renderedPose?.Dimension ?? entity.Pos.Dimension,
            Yaw = renderedPose?.Yaw ?? entity.Pos.Yaw,
            Pitch = renderedPose?.Pitch ?? entity.Pos.Pitch,
            Roll = renderedPose?.Roll ?? entity.Pos.Roll,
            HeadYaw = capturedHeadYaw,
            HeadPitch = capturedHeadPitch,
            BodyYaw = capturedBodyYaw,
            HasThirdPersonPose = hasRecordedThirdPersonPose,
            ThirdPersonBodyYaw = hasRecordedThirdPersonPose ? capturedBodyYaw : 0f,
            ThirdPersonHeadYaw = hasRecordedThirdPersonPose ? capturedHeadYaw : 0f,
            ThirdPersonHeadPitch = hasRecordedThirdPersonPose ? capturedHeadPitch : 0f,
            HasMotion = true,
            MotionX = entity.Pos.Motion.X,
            MotionY = entity.Pos.Motion.Y,
            MotionZ = entity.Pos.Motion.Z,
            HasRenderState = true,
            HasRenderColor = true,
            RenderColor = entity.RenderColor,
            OnGround = entity.OnGround,
            FeetInLiquid = entity.FeetInLiquid,
            Swimming = entity.Swimming,
            ClimbingOnFace = entity.ClimbingOnFace?.Code ?? string.Empty,
            LocalEyePosX = entity.LocalEyePos.X,
            LocalEyePosY = entity.LocalEyePos.Y,
            LocalEyePosZ = entity.LocalEyePos.Z,
            SelectionBoxY2 = entity.SelectionBox.Y2,
            CollisionBoxY2 = entity.CollisionBox.Y2,
            HasAgentState = agent is not null,
            BodyYawServer = agent?.BodyYawServer ?? 0f,
            HasPlayerState = player is not null,
            HasPlayerPostureState = player is not null,
            CanStandUp = player?.PrevFrameCanStandUp ?? true,
            Controls = agent?.Controls.ToInt() ?? 0,
            ServerControls = agent?.ServerControls.ToInt() ?? 0,
            HandUse = (int)(player?.Controls.HandUse ?? EnumHandInteract.None),
            ServerHandUse = (int)(player?.ServerControls.HandUse ?? EnumHandInteract.None),
            WalkYaw = player?.WalkYaw ?? 0f,
            WalkPitch = player?.WalkPitch ?? 0f,
            GameMode = player?.Player?.WorldData is { } worldData ? (int)worldData.CurrentGameMode : -1,
            RightHandItem = SerializeItemStack(player?.RightHandItemSlot?.Itemstack),
            LeftHandItem = SerializeItemStack(player?.LeftHandItemSlot?.Itemstack),
            EquipmentItems = SerializeInventory(
                player?.Player?.InventoryManager.GetOwnInventory("character")),
            BackpackItems = SerializeInventory(
                player?.Player?.InventoryManager.GetOwnInventory("backpack")),
            Animations = animations,
            AnimationStates = animationStates
        };
        CaptureItemRenderState(entity, sample);
        return sample;
    }

    private bool ShouldCaptureRecordedThirdPersonPose(EntityPlayer player)
    {
        IClientPlayer? currentPlayer = capi.World.Player;
        EntityPlayer? localPlayer = currentPlayer?.Entity;
        bool isLocalPlayer = ReferenceEquals(player, localPlayer)
            || localPlayer?.EntityId == player.EntityId;
        return !isLocalPlayer
            || currentPlayer?.CameraMode != EnumCameraMode.FirstPerson
            || ReplayPlayerRenderMode.UseThirdPerson(player);
    }

    private static List<DirectorReplayAnimationSample> CaptureAnimationStatesFromManagers(
        IAnimationManager? primaryManager,
        IAnimationManager? thirdPersonManager,
        bool normalizePlayerCodes)
    {
        List<DirectorReplayAnimationSample> primaryStates = CaptureAnimationStates(
            primaryManager,
            normalizePlayerCodes);
        if (thirdPersonManager is null || ReferenceEquals(primaryManager, thirdPersonManager))
        {
            return primaryStates;
        }

        List<DirectorReplayAnimationSample> thirdPersonStates = CaptureAnimationStates(
            thirdPersonManager,
            normalizePlayerCodes);
        return MergeAnimationCaptureStates(primaryStates, thirdPersonStates);
    }

    private static List<DirectorReplayAnimationSample> MergeAnimationCaptureStates(
        List<DirectorReplayAnimationSample> primaryStates,
        List<DirectorReplayAnimationSample> thirdPersonStates)
    {
        if (primaryStates.Count == 0)
        {
            return thirdPersonStates;
        }
        if (thirdPersonStates.Count == 0)
        {
            // A local first-person manager can contain layers that have no
            // third-person counterpart at all. Importing those layers would
            // recreate the exact rigid FP pose this capture path is meant to
            // remove. The replay player can rebuild locomotion from controls;
            // an FP-only action is intentionally omitted from the observer
            // view instead of being applied to TpAnimManager.
            return new List<DirectorReplayAnimationSample>();
        }

        // The local player's active manager follows the live camera mode. In
        // first person it carries the advancing -fp/-ifp layers. The TP
        // manager is the authoritative source for replayable full-body layers
        // and render metadata. Preserve active-manager timing only for an
        // identity that the TP manager also owns; an FP-only layer must never
        // be remapped onto the third-person replay actor.
        Dictionary<string, DirectorReplayAnimationSample> primaryByIdentity = primaryStates
            .ToDictionary(
                AnimationCaptureIdentity,
                state => state,
                StringComparer.OrdinalIgnoreCase);
        foreach (DirectorReplayAnimationSample state in thirdPersonStates)
        {
            string identity = AnimationCaptureIdentity(state);
            if (primaryByIdentity.TryGetValue(identity, out DirectorReplayAnimationSample? primary))
            {
                state.Progress = primary.Progress;
                state.AnimationSpeed = primary.AnimationSpeed;
                state.EasingFactor = primary.EasingFactor;
                state.BlendedWeight = primary.BlendedWeight;
                state.Iterations = primary.Iterations;
                state.IsActive = primary.IsActive;
                state.IsRunning = primary.IsRunning;
                state.NowPlaying = primary.NowPlaying;
                state.ShouldRewind = primary.ShouldRewind;
                state.ShouldPlayTillEnd = primary.ShouldPlayTillEnd;
            }
        }
        return thirdPersonStates;
    }

    private static string AnimationCaptureIdentity(DirectorReplayAnimationSample state)
        => state.Code + "\n" + AnimationStateKey(state);

    private void CaptureItemRenderState(Entity entity, DirectorReplayActorSample sample)
    {
        if (entity is not EntityItem
            || !TryGetEntityRenderer(entity.EntityId, out object? renderer)
            || renderer is null)
        {
            return;
        }

        Type rendererType = renderer.GetType();
        if (!TryGetRendererField(rendererType, renderer, "touchGroundMS", out long touchGroundMs)
            || !TryGetRendererField(rendererType, renderer, "scaleRand", out float scaleRand)
            || !TryGetRendererField(rendererType, renderer, "yRotRand", out float yawRandom)
            || !TryGetRendererField(rendererType, renderer, "xangle", out float xAngle)
            || !TryGetRendererField(rendererType, renderer, "yangle", out float yAngle)
            || !TryGetRendererField(rendererType, renderer, "zangle", out float zAngle)
            || !TryGetRendererField(rendererType, renderer, "accum", out float accumulator))
        {
            return;
        }

        long elapsedMilliseconds = capi.World.ElapsedMilliseconds;
        sample.HasItemRenderState = true;
        sample.ItemRenderElapsedMilliseconds = Math.Max(0L, elapsedMilliseconds);
        sample.ItemTouchGroundAgeMilliseconds = Math.Clamp(
            elapsedMilliseconds - touchGroundMs,
            0L,
            86_400_000L);
        sample.ItemScaleRandom = scaleRand;
        sample.ItemYawRandom = yawRandom;
        sample.ItemRenderXAngle = xAngle;
        sample.ItemRenderYAngle = yAngle;
        sample.ItemRenderZAngle = zAngle;
        sample.ItemRenderAccumulator = accumulator;
    }

    private static byte[] SerializeItemStack(ItemStack? stack)
    {
        try
        {
            return stack?.ToBytes() ?? Array.Empty<byte>();
        }
        catch (Exception)
        {
            return Array.Empty<byte>();
        }
    }

    private static List<DirectorReplayAnimationSample> CaptureAnimationStates(
        IAnimationManager? manager,
        bool normalizePlayerCodes)
    {
        if (manager is null)
        {
            return new List<DirectorReplayAnimationSample>();
        }

        KeyValuePair<string, AnimationMetaData>[] activeAnimations;
        try
        {
            activeAnimations = manager.ActiveAnimationsByAnimCode?.ToArray()
                ?? Array.Empty<KeyValuePair<string, AnimationMetaData>>();
        }
        catch (Exception)
        {
            // The active dictionary can be replaced while an entity renderer
            // initializes. Keep the animator fallback below available so a
            // transient dictionary read cannot create an empty replay frame.
            activeAnimations = Array.Empty<KeyValuePair<string, AnimationMetaData>>();
        }

        int runningCapacity = manager.Animator?.Animations?.Length ?? 0;
        List<DirectorReplayAnimationSample> result = new(activeAnimations.Length + runningCapacity);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach ((string sourceCode, AnimationMetaData metadata) in activeAnimations
            .OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase))
        {
            RunningAnimation? running = TryGetRunningAnimation(manager, sourceCode);
            AddCapturedAnimationState(
                result,
                seen,
                sourceCode,
                metadata,
                running,
                normalizePlayerCodes);
        }

        if (manager.Animator?.Animations is { } runningAnimations)
        {
            foreach (RunningAnimation running in runningAnimations)
            {
                if (running.Animation is null
                    || (!running.Running && !running.Active))
                {
                    continue;
                }

                string stateCode = !string.IsNullOrWhiteSpace(running.meta?.Animation)
                    ? running.meta.Animation
                    : running.Animation.Code;
                AddCapturedAnimationState(
                    result,
                    seen,
                    stateCode,
                    running.meta,
                    running,
                    normalizePlayerCodes);
            }
        }
        return result;
    }

    private static void AddCapturedAnimationState(
        List<DirectorReplayAnimationSample> result,
        HashSet<string> seen,
        string sourceCode,
        AnimationMetaData? metadata,
        RunningAnimation? running,
        bool normalizePlayerCodes)
    {
        if (string.IsNullOrWhiteSpace(sourceCode))
        {
            return;
        }

        string code = string.IsNullOrWhiteSpace(metadata?.Code)
            ? sourceCode
            : metadata.Code;
        string stateCode = sourceCode;
        if (normalizePlayerCodes)
        {
            code = DirectorReplayMath.NormalizePlayerAnimationCode(code);
            stateCode = DirectorReplayMath.NormalizePlayerAnimationCode(stateCode);
        }
        string stateIdentity = code + "\n" + stateCode;
        if (code.Length == 0 || !seen.Add(stateIdentity))
        {
            return;
        }

        float progress = running?.AnimProgress ?? 0f;
        result.Add(new DirectorReplayAnimationSample
        {
            Code = code,
            StateCode = stateCode,
            Progress = float.IsFinite(progress) ? Math.Clamp(progress, 0f, 1f) : 0f,
            AnimationSpeed = metadata is not null && float.IsFinite(metadata.AnimationSpeed)
                ? metadata.AnimationSpeed
                : 1f,
            EasingFactor = running is not null && float.IsFinite(running.EasingFactor)
                ? Math.Clamp(running.EasingFactor, 0f, 1f)
                : 1f,
            BlendedWeight = running is not null && float.IsFinite(running.BlendedWeight)
                ? Math.Max(0f, running.BlendedWeight)
                : 1f,
            Iterations = Math.Clamp(running?.Iterations ?? 0, -1_000_000, 1_000_000),
            IsActive = running?.Active ?? true,
            IsRunning = running?.Running ?? true,
            NowPlaying = running?.NowPlaying ?? false,
            ShouldRewind = running?.ShouldRewind ?? false,
            ShouldPlayTillEnd = running?.ShouldPlayTillEnd ?? false,
            Weight = metadata is not null && float.IsFinite(metadata.Weight)
                ? Math.Max(0f, metadata.Weight)
                : 1f,
            EaseInSpeed = metadata is not null && float.IsFinite(metadata.EaseInSpeed)
                ? Math.Max(0f, metadata.EaseInSpeed)
                : 10f,
            EaseOutSpeed = metadata is not null && float.IsFinite(metadata.EaseOutSpeed)
                ? Math.Max(0f, metadata.EaseOutSpeed)
                : 10f,
            BlendMode = metadata is null ? 0 : (int)metadata.BlendMode,
            ElementWeights = metadata?.ElementWeight is null
                ? new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, float>(metadata.ElementWeight, StringComparer.OrdinalIgnoreCase),
            ElementBlendModes = metadata?.ElementBlendMode is null
                ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                : metadata.ElementBlendMode.ToDictionary(
                    item => item.Key,
                    item => (int)item.Value,
                    StringComparer.OrdinalIgnoreCase)
        });
    }

    private static RunningAnimation? TryGetRunningAnimation(IAnimationManager manager, string animationCode)
    {
        RunningAnimation? direct = null;
        try
        {
            direct = manager.Animator is null ? null : manager.GetAnimationState(animationCode);
        }
        catch (Exception)
        {
        }

        if (direct is not null
            && (direct.Running
                || direct.Active
                || direct.EasingFactor > 0.0001f
                || direct.BlendedWeight > 0.0001f))
        {
            return direct;
        }

        AnimationMetaData? activeMetadata = null;
        try
        {
            manager.ActiveAnimationsByAnimCode?.TryGetValue(animationCode, out activeMetadata);
        }
        catch (Exception)
        {
        }

        RunningAnimation? fallback = direct;
        if (manager.Animator?.Animations is not { } runningAnimations)
        {
            return fallback;
        }
        foreach (RunningAnimation running in runningAnimations)
        {
            if (running.Animation is null
                || (!AnimationIdentityMatches(running, animationCode)
                    && !AnimationIdentityMatches(running, activeMetadata?.Animation)
                    && !AnimationIdentityMatches(running, activeMetadata?.Code)))
            {
                continue;
            }

            fallback ??= running;
            if (running.Running
                || running.Active
                || running.EasingFactor > 0.0001f
                || running.BlendedWeight > 0.0001f)
            {
                return running;
            }
        }
        return fallback;
    }

    private static bool AnimationIdentityMatches(RunningAnimation running, string? identity)
        => !string.IsNullOrWhiteSpace(identity)
            && (string.Equals(running.Animation?.Code, identity, StringComparison.OrdinalIgnoreCase)
                || string.Equals(running.meta?.Animation, identity, StringComparison.OrdinalIgnoreCase)
                || string.Equals(running.meta?.Code, identity, StringComparison.OrdinalIgnoreCase));

    private void ApplyPlaybackFrame(Playback active)
    {
        // Also from every playback/export frame: game ticks do not run while
        // an export renders or the game is paused.
        UpdateGhostTerrain();
        UpdateTerrainHider();
        CurrentTerrainFocus = ReplayTerrainFocus(active.Document, active.TimeSeconds);
        if (active.WorldPlayback is { } focused)
            focused.Focus = CurrentTerrainFocus;
        if (active.WorldPlayback is { } world && PreloadsRemoteTerrain(active.Document))
        {
            var plan = BuildPlaybackPreloadWindow(active.Document, active.TimeSeconds, active.PreloadPlan);
            world.SetObservationColumns(plan.ObservationColumnSet);
            ApplyWorldScopeSettings(world);
        }
        else if (active.WorldPlayback is { } ghostWorld && UsesGhostTerrain(active.Document))
        {
            // Without VS Director on the server there is no preload plan. Only
            // chunks around the camera and the recorded player hold playback;
            // a chunk the server sends anywhere else is restored in the background.
            ghostWorld.SetObservationColumns(GhostObservationColumns(active));
            ghostWorld.SeekMode = IsExporting ? DirectorReplaySeekMode.Full : config.ReplaySeekMode;
        }
        long updateStarted = Stopwatch.GetTimestamp();
        double audioWorkMs = 0;
        double timelineTimeSeconds = active.TimeSeconds;
        DirectorReplayElementFreezeState freeze = DirectorReplayElementTimeline.SampleFreeze(
            active.Document.ViewportTimeline,
            timelineTimeSeconds);
        bool resumedFromFreeze = active.ElementFreezeActive && !freeze.Frozen;
        active.ElementFreezeActive = freeze.Frozen;
        active.ElementFullyFrozen = freeze.FullyFrozen;
        if (resumedFromFreeze)
        {
            // The replay content catches up to the logical timeline in one
            // step. Rebuild transient state instead of emitting every event
            // skipped while the content was frozen.
            active.TimedEventSeekPending = true;
        }
        active.TimeSeconds = freeze.ReplayTimeSeconds;
        active.PreparedTimeSeconds = active.TimeSeconds;
        active.PreparedCameraTimeSeconds = freeze.CameraTimeSeconds ?? active.TimeSeconds;
        active.PreparedRewindAmount = freeze.RewindAmount;
        replayAllowsOffscreenActorRendering = false;
        long animationFrame = ++replayAnimationFrame;
        double previousTime = active.AppliedTimeSeconds;
        bool backwards = active.TimeSeconds + TimeEpsilon < previousTime;
        bool resetTimedEvents = backwards || active.TimedEventSeekPending;
        float replayFrameDeltaSeconds = !resetTimedEvents
            && previousTime >= 0d
            && active.TimeSeconds > previousTime + TimeEpsilon
                ? (float)(active.TimeSeconds - previousTime)
                : 0f;
        if (resetTimedEvents)
        {
            ClearReplayParticles();
        }
        SetApplyingReplayState(true);
        try
        {
            if (active.WorldPlayback is not null)
            {
                active.WorldPlayback.ApplyAt(active.TimeSeconds, resetTimedEvents);
                if (active.WorldPlayback.IsBusy)
                {
                    if (active.WorldPlayback.IsSynchronizing)
                    {
                        HideReplayActors(active);
                    }
                    active.WorldPlayback.Advance(config.ReplayWorldOperationsPerFrame);
                    if (active.WorldPlayback.IsSynchronizing)
                    {
                        LogPlaybackStall(active, active.WorldPlayback.SyncReason);
                        return;
                    }
                }
            }
            EndPlaybackStall(active);
            if (resetTimedEvents || active.VisualClockDirty || LiveClockMoved || Math.Abs(active.TimeSeconds - previousTime) > TimeEpsilon
                || VSDirector.Runtime.DirectorCreationRuntime.Current?.ActiveVisuals is not null
                || active.Document.ViewportTimeline.Tracks.Any(t => t.TrackType == DirectorReplayElementTrackType.Weather))
            {
                ApplyClock(active, timelineTimeSeconds);
                active.VisualClockDirty = false;
            }
            visualEnvironment.Apply(VSDirector.Runtime.DirectorCreationRuntime.Current?.ActiveVisuals ?? DirectorReplayVisualElements.Evaluate(active.Document.ViewportTimeline, timelineTimeSeconds));
            DirectorReplayVisualRuntime.ReplaySpeed = PlaybackSpeed;
            ActionFrameDecorator?.Invoke(active.TimeSeconds);
            CameraPreset? camera = controller.IsActive ? controller.CurrentPose : null;
            double cameraX = camera?.X ?? game.MainCamera.CameraEyePos.X;
            double cameraZ = camera?.Z ?? game.MainCamera.CameraEyePos.Z;
            int cameraDimension = camera?.Dimension ?? game.EntityPlayer.Pos.Dimension;
            double maxDistanceSquared = ClientSettings.ViewDistance * ClientSettings.ViewDistance;
            bool actionDecoratorsActive = ActionDecoratorsActive?.Invoke()
                ?? (ActionSampleDecorator is not null || ActionEntityDecorator is not null);
            bool requiresFullActorSampling = RequiresFullActorSampling?.Invoke()
                ?? actionDecoratorsActive;
            replayAllowsOffscreenActorRendering = requiresFullActorSampling;
            int bindingCount = active.Bindings.Count;
            int animationStart = bindingCount == 0
                ? 0
                : active.AnimationUpdateCursor % bindingCount;
            bool dedicatedActorScheduling = dedicatedReplayRenderer.IsActive;
            if (dedicatedActorScheduling)
            {
                PrepareDedicatedAnimationSchedule(
                    active,
                    animationFrame,
                    animationStart,
                    resetTimedEvents,
                    requiresFullActorSampling,
                    cameraX,
                    cameraZ,
                    cameraDimension,
                    maxDistanceSquared);
            }
            else
            {
                scheduledReplayAnimationUpdates.Clear();
            }
            int animationUpdates = 0;
            long dedicatedAnimationWorkTicks = 0L;
            for (int bindingOffset = 0; bindingOffset < bindingCount; bindingOffset++)
            {
                int bindingIndex = (animationStart + bindingOffset) % bindingCount;
                ActorBinding binding = active.Bindings[bindingIndex];
                bool animatorReplaced = false;
                if (resetTimedEvents)
                {
                    binding.FullStateRestorePending = true;
                    binding.LastAppliedState = null;
                    if (dedicatedActorScheduling
                        && !ReferenceEquals(binding.Entity, game.EntityPlayer))
                    {
                        if (!binding.DedicatedAnimationWarmupFallbackActive
                            || binding.Entity.AnimManager?.Animator is not null)
                        {
                            binding.DedicatedAnimationWarmupFallbackActive = false;
                            binding.DedicatedAnimationPoseReady = false;
                            ResetDedicatedReplayAnimationWarmup(binding);
                        }
                    }
                }
                bool trackVisible = DirectorReplayMath.IsActorVisible(
                    binding.Track,
                    active.TimeSeconds);
                bool visualAllowed = trackVisible
                    && IsEntityAllowedByVisuals(binding.Track, binding.Entity)
                    && !IsReplacedByCorpse(active, binding);
                if (!trackVisible)
                {
                    if (binding.WasVisible
                        && binding.Entity.AnimManager is { } hiddenAnimationManager)
                    {
                        ResetReplayAnimations(binding, hiddenAnimationManager);
                    }
                    ParkReplayEntity(binding.Entity);
                    binding.WasVisible = false;
                    binding.WasInCurrentView = false;
                    binding.DedicatedAnimationPoseReady = true;
                    ResetDedicatedReplayAnimationWarmup(binding);
                    binding.LastAppliedState = null;
                    binding.FullStateRestorePending = true;
                    if (binding.LastAnimations.Count > 0)
                    {
                        binding.LastAnimations.Clear();
                    }
                    continue;
                }

                bool visible = visualAllowed;
                bool becameVisible = !binding.WasVisible;
                bool resetRendererState = becameVisible || resetTimedEvents;

                DirectorReplayActorPosition position = default;
                bool requiresActorPoseSampling = requiresFullActorSampling
                    || RequiresActorPoseSampling?.Invoke(
                        active.Document.ViewportTimeline,
                        binding.Track,
                        active.TimeSeconds) == true;
                bool hasSampledPosition = !requiresActorPoseSampling
                    && dedicatedActorScheduling
                    && binding.ScheduledPositionFrame == animationFrame
                    && binding.HasScheduledPosition;
                if (hasSampledPosition)
                {
                    position = binding.ScheduledPosition;
                }
                else if (!requiresActorPoseSampling)
                {
                    hasSampledPosition = DirectorReplayMath.TrySamplePosition(
                        binding.Track,
                        active.TimeSeconds,
                        interpolate: true,
                        out position);
                }

                if (hasSampledPosition)
                {
                    ApplyReplayPosition(binding.Entity, position);
                    if (!IsInCurrentReplayView(
                            binding.Entity,
                            cameraX,
                            cameraZ,
                            cameraDimension,
                            maxDistanceSquared))
                    {
                        SetReplayEntityVisibility(binding.Entity, false);
                        binding.WasInCurrentView = false;
                        binding.DedicatedAnimationMainViewVisible = false;
                        binding.DedicatedAnimationViewEligible = false;
                        binding.LastAppliedState = null;
                        binding.FullStateRestorePending = true;
                        if (becameVisible || backwards)
                        {
                            ResetItemPlaybackAnimation(binding.Entity);
                        }
                        binding.WasVisible = true;
                        continue;
                    }
                }

                DirectorReplayActorState? state = !binding.FullStateRestorePending ? binding.LastAppliedState : dedicatedActorScheduling
                    && binding.ScheduledStateFrame == animationFrame
                        ? binding.ScheduledState
                        : DirectorReplayMath.FindActorState(
                            binding.Track,
                            active.TimeSeconds);
                if (state is not null)
                {
                    // Full state packets also contain interpolation queues and
                    // animator state. Replaying them continuously makes remote
                    // actors snap back at the entity-state capture rate.
                    bool restoreFullState = binding.FullStateRestorePending
                        && !ReferenceEquals(state, binding.LastAppliedState)
                        && CanRestoreFullEntityState(binding);
                    if (restoreFullState)
                    {
                        IAnimationManager? animationManagerBeforeRestore = binding.Entity.AnimManager;
                        ApplyEntityState(binding.Entity, state.Data);
                        if (binding.Entity is EntityPlayer replayPlayer)
                        {
                            // Mod-owned watched attributes live in the full
                            // entity state. Equipment is restored from the
                            // sampled replay inventories below; both may affect
                            // the third-person mesh, so refresh it immediately.
                            ConfigureReplayPlayer(replayPlayer, markShapeModified: true);
                        }
                        // FromBytes can replace an entity's animation manager,
                        // but a normal visibility re-entry keeps the same
                        // manager. Do not stop every active layer on that
                        // re-entry; the sample reconciliation below restores
                        // the recorded state without a visible animation
                        // flash. A genuinely replaced manager still needs its
                        // replay bookkeeping reset before it is synchronized.
                        if (!ReferenceEquals(
                                animationManagerBeforeRestore,
                                binding.Entity.AnimManager))
                        {
                            ResetReplayAnimationTracking(binding);
                            animatorReplaced = true;
                        }
                    }
                    binding.LastAppliedState = state;
                    binding.FullStateRestorePending = false;
                }

                binding.ModState.Apply(binding.Entity, binding.Track, active.TimeSeconds, capi.Logger, binding.IsGhost, ReplayEntityIdOf);

                // Visual hiding must not stop sampling the actor. TrackEntity
                // evaluates this same instance after the replay frame, so a
                // hidden target still needs its current position, body yaw,
                // head yaw, and pitch before the camera is evaluated.
                if (!visualAllowed
                    && IsReplayEntityRenderable(binding.Entity)
                    && DirectorReplayMath.TrySample(
                        binding.Track,
                        active.TimeSeconds,
                        binding.InterpolatedSample,
                        interpolate: true))
                {
                    if (actionDecoratorsActive && ActionSampleDecorator is not null)
                    {
                        binding.InterpolatedSample = ActionSampleDecorator(
                            binding.Track,
                            active.TimeSeconds,
                            binding.InterpolatedSample);
                    }
                    ApplySample(
                        binding.Entity,
                        binding.InterpolatedSample,
                        binding,
                        forceAnimations: false,
                        updateAnimations: false);
                    binding.HasAppliedSample = true;
                }

                visible = IsReplayEntityRenderable(binding.Entity)
                    && visualAllowed;
                SetReplayEntityVisibility(binding.Entity, visible);
                if (!visible)
                {
                    binding.WasVisible = false;
                    binding.WasInCurrentView = false;
                    binding.DedicatedAnimationPoseReady = true;
                    ResetDedicatedReplayAnimationWarmup(binding);
                    binding.FullStateRestorePending = visualAllowed;
                    continue;
                }

                if (binding.IsGhost)
                {
                    binding.Entity.State = EnumEntityState.Inactive;
                    binding.Entity.IdleSoundChanceModifier = 0f;
                    if (becameVisible || animatorReplaced)
                    {
                        DetachReplayMount(binding.Entity);
                        ClearReplaySeatPassengers(binding.Entity);
                    }
                }

                if (DirectorReplayMath.TrySample(
                        binding.Track,
                        active.TimeSeconds,
                        binding.InterpolatedSample,
                        interpolate: true))
                {
                    if (actionDecoratorsActive && ActionSampleDecorator is not null)
                    {
                        binding.InterpolatedSample = ActionSampleDecorator(
                            binding.Track,
                            active.TimeSeconds,
                            binding.InterpolatedSample);
                    }
                    ApplyReplayPose(binding.Entity, binding.InterpolatedSample);
                    bool inCurrentView = IsInCurrentReplayView(
                        binding.Entity,
                        cameraX,
                        cameraZ,
                        cameraDimension,
                        maxDistanceSquared);
                    resetRendererState |= animatorReplaced
                        || (inCurrentView && !binding.WasInCurrentView);
                    if (dedicatedActorScheduling)
                    {
                        binding.DedicatedAnimationMainViewVisible = inCurrentView;
                        binding.DedicatedAnimationViewEligible = inCurrentView
                            || requiresFullActorSampling;
                    }
                    bool dedicatedPosePending = dedicatedActorScheduling
                        && !ReferenceEquals(binding.Entity, game.EntityPlayer)
                        && !binding.DedicatedAnimationPoseReady;
                    bool forceAnimations = DirectorReplayPlaybackPolicy.ShouldForceActorAnimations(
                        backwards,
                        becameVisible,
                        animatorReplaced,
                        inCurrentView,
                        binding.WasInCurrentView)
                        || resetTimedEvents
                        || dedicatedPosePending;
                    bool exactExport = exporter.IsExporting || obsExport?.StartGate.RecordingStarted == true;
                    bool wantsAnimationUpdate = forceAnimations || exactExport
                        || replayFrameDeltaSeconds > 0f && ShouldUpdateReplayAnimation(
                            binding,
                            animationFrame,
                            binding.Entity,
                            cameraX,
                            cameraZ);
                    bool updateAnimations = dedicatedActorScheduling
                        ? (inCurrentView || requiresFullActorSampling)
                            && wantsAnimationUpdate
                            && scheduledReplayAnimationUpdates.Contains(bindingIndex)
                        : (inCurrentView || requiresFullActorSampling)
                            && wantsAnimationUpdate
                            && (exactExport || animationUpdates < MaxReplayAnimationUpdatesPerFrame);
                    if (updateAnimations)
                    {
                        animationUpdates++;
                    }
                    else if (replayFrameDeltaSeconds > 0f)
                    {
                        binding.SkippedPoseSeconds = Math.Min(0.25f, binding.SkippedPoseSeconds + replayFrameDeltaSeconds);
                    }
                    long animationWorkStart = dedicatedActorScheduling && updateAnimations
                        ? Stopwatch.GetTimestamp()
                        : 0L;
                    ApplySample(
                        binding.Entity,
                        binding.InterpolatedSample,
                        binding,
                        forceAnimations: forceAnimations,
                        updateAnimations: updateAnimations,
                        poseAlreadyApplied: true);
                    if (animationWorkStart != 0L)
                    {
                        dedicatedAnimationWorkTicks += Stopwatch.GetTimestamp() - animationWorkStart;
                    }
                    if (actionDecoratorsActive)
                    {
                        ActionEntityDecorator?.Invoke(
                            binding.Track,
                            active.TimeSeconds,
                            binding.Entity,
                            binding.InterpolatedSample);
                    }
                    binding.HasAppliedSample = true;
                    bool hasRecordedAnimations = binding.InterpolatedSample.AnimationStates.Count > 0
                        || binding.InterpolatedSample.Animations.Count > 0;
                    if (dedicatedActorScheduling && updateAnimations)
                    {
                        binding.LastAnimationUpdateFrame = animationFrame;
                    }
                    if (dedicatedActorScheduling
                        && !ReferenceEquals(binding.Entity, game.EntityPlayer))
                    {
                        if (binding.DedicatedAnimationWarmupFallbackActive
                            && binding.Entity.AnimManager?.Animator is not null)
                        {
                            binding.DedicatedAnimationWarmupFallbackActive = false;
                            binding.DedicatedAnimationPoseReady = false;
                            ResetDedicatedReplayAnimationWarmup(binding);
                        }

                        if (!hasRecordedAnimations)
                        {
                            binding.DedicatedAnimationPoseReady = true;
                            ResetDedicatedReplayAnimationWarmup(binding);
                            binding.LastAnimationUpdateFrame = animationFrame;
                        }
                        else if (updateAnimations)
                        {
                            bool fallbackWithoutAnimator = binding.DedicatedAnimationWarmupFallbackActive
                                && binding.Entity.AnimManager?.Animator is null;
                            bool poseReady = !fallbackWithoutAnimator
                                && binding.Entity.AnimManager?.Animator is not null;
                            if (!fallbackWithoutAnimator && hasRecordedAnimations)
                            {
                                binding.AnimationPoseDirty = true;
                                // Detached actors are not guaranteed to pass
                                // through SystemRenderEntities' culling hook.
                                // Restore the animator pose before the dedicated
                                // render stages begin.
                                long poseWorkStart = Stopwatch.GetTimestamp();
                                poseReady = ApplyPendingReplayAnimationPose(
                                    active,
                                    binding,
                                    replayFrameDeltaSeconds);
                                dedicatedAnimationWorkTicks += Stopwatch.GetTimestamp() - poseWorkStart;
                            }
                            binding.DedicatedAnimationPoseReady = poseReady;
                            binding.DedicatedAnimationWarmupPending = !poseReady;
                            if (poseReady)
                            {
                                binding.DedicatedAnimationWarmupAttempts = 0;
                                binding.DedicatedAnimationWarmupNextFrame = -1L;
                                binding.DedicatedAnimationWarmupLastAttemptFrame = -1L;
                            }
                            else
                            {
                                if (!binding.DedicatedAnimationWarmupFallbackActive)
                                {
                                    binding.DedicatedAnimationWarmupNextFrame = animationFrame;
                                }
                            }
                        }
                        else if (forceAnimations)
                        {
                            // Do not draw a stale/T-pose actor. It will be
                            // selected again on the next frame unless a
                            // bounded renderer warm-up already owns it.
                            if (!binding.DedicatedAnimationWarmupFallbackActive)
                            {
                                binding.DedicatedAnimationPoseReady = false;
                            }
                        }
                    }
                    binding.WasInCurrentView = inCurrentView;
                    if (!dedicatedActorScheduling
                        && updateAnimations
                        && hasRecordedAnimations)
                    {
                        binding.LastAnimationUpdateFrame = animationFrame;
                        binding.AnimationPoseDirty = true;
                        ApplyPendingReplayAnimationPose(
                            active,
                            binding,
                            replayFrameDeltaSeconds);
                    }
                }

                SetReplayEntityVisibility(
                    binding.Entity,
                    binding.WasInCurrentView);

                if (resetRendererState
                    && !binding.InterpolatedSample.HasItemRenderState)
                {
                    ResetItemPlaybackAnimation(binding.Entity);
                }

                binding.WasVisible = true;
            }

            if (bindingCount > 0 && !dedicatedActorScheduling)
            {
                active.AnimationUpdateCursor =
                    (animationStart + Math.Max(1, MaxReplayAnimationUpdatesPerFrame)) % bindingCount;
            }
            else if (dedicatedActorScheduling && animationUpdates > 0)
            {
                double animationWorkMilliseconds =
                    dedicatedAnimationWorkTicks * 1000d / Stopwatch.Frequency;
                active.DedicatedAnimationBudget =
                    DirectorReplayActorSchedulingPolicy.AdaptAnimationBudget(
                        active.DedicatedAnimationBudget,
                        animationWorkMilliseconds,
                        animationUpdates);
            }

            long audioStarted = Stopwatch.GetTimestamp();
            ApplyTimedEvents(active, resetTimedEvents);
            audioWorkMs = Stopwatch.GetElapsedTime(audioStarted).TotalMilliseconds;
            active.TimedEventSeekPending = false;
            active.PendingParticleDeltaSeconds = UsesDeterministicParticleTimeline(active)
                ? DirectorReplayPlaybackPolicy.ResolvePendingParticleDelta(
                    replayFrameDeltaSeconds,
                    active.PendingParticleDeltaSeconds,
                    resetTimedEvents)
                : replayFrameDeltaSeconds;
            active.AppliedTimeSeconds = active.TimeSeconds;
        }
        finally
        {
            SetApplyingReplayState(false);
            active.TimeSeconds = timelineTimeSeconds;
            double workMs = Stopwatch.GetElapsedTime(updateStarted).TotalMilliseconds;
            active.ProfileFrames++;
            active.ProfileTotalMs += workMs;
            active.ProfilePeakMs = Math.Max(active.ProfilePeakMs, workMs);
            active.ProfileEventsMs += audioWorkMs;
            if (Stopwatch.GetElapsedTime(active.ProfileStarted).TotalSeconds >= 5)
            {
                long pages = active.Document.Pages?.PagesRead ?? 0;
                capi.Logger.Debug("VS Director replay update: avg {0:0.00}ms, peak {1:0.00}ms, events/audio {2:0.00}ms, actors {3}, sounds {4}, voice streams {5}, decoded pages {6}.",
                    active.ProfileTotalMs / active.ProfileFrames, active.ProfilePeakMs, active.ProfileEventsMs / active.ProfileFrames,
                    active.Bindings.Count, active.ReplaySounds.Count, active.VoiceStream?.ActiveSources ?? 0, pages - active.ProfilePages);
                active.ProfileStarted = Stopwatch.GetTimestamp(); active.ProfilePages = pages;
                active.ProfileFrames = 0; active.ProfileTotalMs = active.ProfilePeakMs = active.ProfileEventsMs = 0;
            }
        }
    }

    private void HideReplayActors(Playback active)
    {
        foreach (ActorBinding binding in active.Bindings)
        {
            ParkReplayEntity(binding.Entity);
            binding.WasVisible = false;
            binding.WasInCurrentView = false;
            bool keepWarmupBackoff = dedicatedReplayRenderer.IsActive
                && binding.DedicatedAnimationWarmupPending
                && !binding.DedicatedAnimationPoseReady;
            if (keepWarmupBackoff)
            {
                binding.DedicatedAnimationViewEligible = false;
                binding.DedicatedAnimationMainViewVisible = false;
                binding.DedicatedAnimationWarmupLastAttemptFrame = -1L;
            }
            else
            {
                binding.DedicatedAnimationPoseReady = true;
                ResetDedicatedReplayAnimationWarmup(binding);
            }
        }
    }

    private static void ResetDedicatedReplayAnimationWarmup(ActorBinding binding)
    {
        binding.DedicatedAnimationWarmupPending = false;
        binding.DedicatedAnimationWarmupAttempts = 0;
        binding.DedicatedAnimationWarmupNextFrame = -1L;
        binding.DedicatedAnimationWarmupLastAttemptFrame = -1L;
        binding.DedicatedAnimationWarmupFallbackActive = false;
        binding.DedicatedAnimationViewEligible = false;
        binding.DedicatedAnimationMainViewVisible = false;
    }

    private static bool IsReplayEntityRenderable(Entity entity)
        => entity is not EntityItem item || IsItemEntityAlive(item);

    private static bool CanRestoreFullEntityState(ActorBinding binding)
        => binding.Entity is not EntityPlayer
            && binding.Entity.GetBehavior("seatable") is null;

    private static bool IsItemEntityAlive(EntityItem item)
        => item.Itemstack is not null
            && item.WatchedAttributes.GetInt("entityDead") == 0;

    private bool ShouldRenderBinding(Playback active, ActorBinding binding)
        => ShouldPrepareBinding(active, binding)
            && VSDirector.Runtime.DirectorCreationRuntime.Current?.ReplacesReplayActor(active.Document.Id, binding.Track.ActorKey) != true;

    internal bool IsReplacedByCreation(long entityId) => playback is { } active
        && active.BindingsByEntityId.TryGetValue(entityId, out var binding)
        && VSDirector.Runtime.DirectorCreationRuntime.Current?.ReplacesReplayActor(active.Document.Id, binding.Track.ActorKey) == true;

    private bool ShouldPrepareBinding(Playback active, ActorBinding binding)
        => active.WorldPlayback?.IsSynchronizing != true
            && binding.WasVisible
            && (binding.WasInCurrentView
                || (replayAllowsOffscreenActorRendering
                    && DirectorOffscreenRenderRuntime.IsRendering))
            && IsReplayEntityRenderable(binding.Entity)
            && !IsFallingBlockAlreadyPlaced(binding.Entity);

    private void PrepareDedicatedAnimationSchedule(
        Playback active,
        long frame,
        int cursor,
        bool resetAnimations,
        bool requiresFullActorSampling,
        double cameraX,
        double cameraZ,
        int cameraDimension,
        double maxDistanceSquared)
    {
        replayActorSchedulingRequests.Clear();
        scheduledReplayAnimationUpdates.Clear();
        int currentViewAnimationCount = 0;

        for (int index = 0; index < active.Bindings.Count; index++)
        {
            ActorBinding binding = active.Bindings[index];
            Entity entity = binding.Entity;
            bool fallbackWithoutAnimator = binding.DedicatedAnimationWarmupFallbackActive
                && entity.AnimManager?.Animator is null;
            if (binding.DedicatedAnimationWarmupFallbackActive && !fallbackWithoutAnimator)
            {
                binding.DedicatedAnimationWarmupFallbackActive = false;
                binding.DedicatedAnimationPoseReady = false;
                ResetDedicatedReplayAnimationWarmup(binding);
            }
            bool trackVisible = DirectorReplayMath.IsActorVisible(binding.Track, active.TimeSeconds);
            bool inCurrentView = false;
            double distanceSquared = double.PositiveInfinity;
            if (trackVisible)
            {
                if (DirectorReplayMath.TrySamplePosition(
                        binding.Track,
                        active.TimeSeconds,
                        interpolate: true,
                        out DirectorReplayActorPosition position))
                {
                    binding.ScheduledPosition = position;
                    binding.HasScheduledPosition = true;
                    binding.ScheduledPositionFrame = frame;
                    double dx = position.X - cameraX;
                    double dz = position.Z - cameraZ;
                    distanceSquared = dx * dx + dz * dz;
                    inCurrentView = IsSampleInCurrentReplayView(
                        binding,
                        position,
                        cameraX,
                        cameraZ,
                        cameraDimension,
                        maxDistanceSquared);
                }
                else
                {
                    binding.HasScheduledPosition = false;
                    binding.ScheduledPositionFrame = frame;
                    double dx = entity.Pos.X - cameraX;
                    double dz = entity.Pos.Z - cameraZ;
                    distanceSquared = dx * dx + dz * dz;
                    inCurrentView = IsInCurrentReplayView(
                        entity,
                        cameraX,
                        cameraZ,
                        cameraDimension,
                        maxDistanceSquared);
                }
            }
            else
            {
                binding.HasScheduledPosition = false;
                binding.ScheduledPositionFrame = frame;
            }

            binding.DedicatedAnimationMainViewVisible = inCurrentView;
            binding.DedicatedAnimationViewEligible = trackVisible
                && (inCurrentView || requiresFullActorSampling);

            DirectorReplayActorState? scheduledState = !binding.FullStateRestorePending ? binding.LastAppliedState : trackVisible
                ? DirectorReplayMath.FindActorState(binding.Track, active.TimeSeconds)
                : null;
            binding.ScheduledState = scheduledState;
            binding.ScheduledStateFrame = frame;
            bool stateRestorePending = scheduledState is not null
                && binding.FullStateRestorePending
                && !ReferenceEquals(scheduledState, binding.LastAppliedState)
                && CanRestoreFullEntityState(binding);

            bool awaitingWarmup = binding.DedicatedAnimationWarmupPending
                && !binding.DedicatedAnimationPoseReady;
            bool eligible = trackVisible
                && (inCurrentView || requiresFullActorSampling)
                && !awaitingWarmup
                && !fallbackWithoutAnimator;
            if (eligible && inCurrentView)
            {
                currentViewAnimationCount++;
            }
            bool force = resetAnimations
                || !binding.WasVisible
                || stateRestorePending
                || (!binding.DedicatedAnimationPoseReady
                    && !awaitingWarmup
                    && !fallbackWithoutAnimator)
                || inCurrentView;
            replayActorSchedulingRequests.Add(
                new DirectorReplayActorSchedulingRequest(
                    eligible,
                    force,
                    binding.LastAnimationUpdateFrame,
                    distanceSquared));
        }

        DirectorReplayActorSchedulingResult result =
            DirectorReplayActorSchedulingPolicy.SelectAnimationUpdates(
                replayActorSchedulingRequests,
                frame,
                cursor,
                DirectorReplayActorSchedulingMode.Dedicated,
                budgetOverride: Math.Max(
                    active.DedicatedAnimationBudget,
                    currentViewAnimationCount));
        foreach (int index in result.SelectedIndices)
        {
            scheduledReplayAnimationUpdates.Add(index);
        }
        active.AnimationUpdateCursor = result.NextCursor;
    }

    private bool IsSampleInCurrentReplayView(
        ActorBinding binding,
        DirectorReplayActorPosition position,
        double cameraX,
        double cameraZ,
        int cameraDimension,
        double maxDistanceSquared)
    {
        Entity entity = binding.Entity;
        if (position.Dimension != cameraDimension)
        {
            return false;
        }

        double dx = position.X - cameraX;
        double dz = position.Z - cameraZ;
        if (!entity.AllowOutsideLoadedRange)
        {
            if (dx * dx + dz * dz > maxDistanceSquared)
            {
                return false;
            }

            EntityPos scheduledPosition = binding.ScheduledEntityPosition;
            scheduledPosition.SetPos(position.X, position.Y, position.Z);
            scheduledPosition.Dimension = position.Dimension;
            if (!game.WorldMap.IsChunkRendered(scheduledPosition))
            {
                return false;
            }
        }

        double internalY = position.Y + position.Dimension * 32768d;
        return capi.Render.DefaultFrustumCuller.SphereInFrustum(
            position.X,
            internalY,
            position.Z,
            entity.FrustumSphereRadius);
    }

    private static bool ShouldUpdateReplayAnimation(
        ActorBinding binding,
        long frame,
        Entity entity,
        double cameraX,
        double cameraZ)
    {
        if (binding.LastAnimationUpdateFrame < 0L)
        {
            return true;
        }

        double dx = entity.Pos.X - cameraX;
        double dz = entity.Pos.Z - cameraZ;
        double distanceSquared = dx * dx + dz * dz;
        int interval = distanceSquared <= 16d * 16d
            ? 1
            : distanceSquared <= 32d * 32d
                ? 2
                : 4;
        return frame - binding.LastAnimationUpdateFrame >= interval;
    }

    private void SetReplayEntityVisibility(Entity entity, bool visible)
    {
        entity.IsRendered = visible;
        entity.IsShadowRendered = visible;
        if (replayGhostIds.Contains(entity.EntityId) && IsFallingBlockEntity(entity))
        {
            SetFallingBlockField(entity, "DoRender", visible);
        }
    }

    /// <summary>The player's own body is hidden while the Dead mod's corpse lies there instead.</summary>
    private static bool IsReplacedByCorpse(Playback active, ActorBinding binding)
    {
        (bool hidden, bool keepGear) = binding.HiddenBody.Update(binding.Track, active.Document.Actors, active.TimeSeconds);
        binding.KeepGear = keepGear && binding.LastEquipmentItemData.Count > 0;
        // Without a corpse to show (mod missing) the body has to stay.
        return hidden && active.Bindings.Any(other => DirectorReplayHiddenBody.IsCorpse(other.Track)
                && DirectorReplayMath.IsActorVisible(other.Track, active.TimeSeconds));
    }

    private void ParkReplayEntity(Entity entity)
    {
        // Visibility is enforced by the replay renderer patches and by
        // IsRendered/IsShadowRendered. Moving a live or replay entity to a
        // synthetic dimension here corrupts camera tracking, chunk culling,
        // and texture lookup when a hidden TrackEntity target is reused.
        SetReplayEntityVisibility(entity, false);
    }

    private void SuppressLiveEntity(Entity entity)
    {
        if (!suppressedLiveEntities.ContainsKey(entity))
        {
            suppressedLiveEntities.Add(
                entity,
                new SavedEntityVisibility(entity.IsRendered, entity.IsShadowRendered));
        }

        entity.IsRendered = false;
        entity.IsShadowRendered = false;
    }

    private void SuppressLoadedRealityEntities(Playback active)
    {
        if (!ShouldSuppressLiveReality(active))
        {
            return;
        }
        foreach (Entity entity in game.LoadedEntities.Values.ToArray())
        {
            if (!IsReplayControlledEntity(active, entity))
            {
                SuppressLiveEntity(entity);
            }
        }
    }

    private bool IsReplayControlledEntity(Playback active, Entity entity)
        => replayGhostIds.Contains(entity.EntityId)
            || active.Bindings.Any(binding => ReferenceEquals(binding.Entity, entity));

    private void RestoreSuppressedLiveEntities()
    {
        foreach ((Entity entity, SavedEntityVisibility visibility) in suppressedLiveEntities)
        {
            try
            {
                if (!game.LoadedEntities.TryGetValue(entity.EntityId, out Entity? loaded)
                    || !ReferenceEquals(loaded, entity))
                {
                    continue;
                }
                entity.IsRendered = visibility.IsRendered;
                entity.IsShadowRendered = visibility.IsShadowRendered;
                if (entity is EntityPlayer)
                {
                    entity.MarkShapeModified();
                }
            }
            catch (Exception exception)
            {
                capi.Logger.Debug(
                    "VS Director: suppressed live entity visibility could not be restored: {0}",
                    exception.Message);
            }
        }

        suppressedLiveEntities.Clear();
    }

    private static bool IsFallingBlockEntity(Entity entity)
        => string.Equals(entity.GetType().FullName, FallingBlockEntityType, StringComparison.Ordinal);

    private static bool IsFallingBlockRenderActive(Entity entity)
        => entity.GetType().GetField("DoRender", BindingFlags.Instance | BindingFlags.Public)?.GetValue(entity)
            is not bool doRender
            || doRender;

    private bool IsFallingBlockAlreadyPlaced(Entity entity)
    {
        if (!IsFallingBlockEntity(entity))
        {
            return false;
        }

        try
        {
            if (entity.GetType().GetProperty("Block", BindingFlags.Instance | BindingFlags.Public)?.GetValue(entity)
                is not Block fallingBlock)
            {
                return false;
            }

            Block worldBlock = capi.World.BlockAccessor.GetBlock(entity.Pos.AsBlockPos, BlockLayersAccess.Solid);
            return worldBlock.BlockId == fallingBlock.BlockId;
        }
        catch
        {
            return false;
        }
    }

    private static void SetFallingBlockField(Entity entity, string name, bool value)
    {
        entity.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public)?.SetValue(entity, value);
    }

    internal bool TryGetDedicatedFallingBlockRenderState(Entity entity, out bool value)
    {
        value = false;
        if (!replayGhostIds.Contains(entity.EntityId) || !IsFallingBlockEntity(entity))
        {
            return false;
        }

        try
        {
            FieldInfo? field = entity.GetType().GetField(
                "DoRender",
                BindingFlags.Instance | BindingFlags.Public);
            if (field?.GetValue(entity) is not bool current)
            {
                return false;
            }

            value = current;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal void SetDedicatedFallingBlockRenderState(Entity entity, bool value)
    {
        if (!replayGhostIds.Contains(entity.EntityId) || !IsFallingBlockEntity(entity))
        {
            return;
        }

        try
        {
            SetFallingBlockField(entity, "DoRender", value);
        }
        catch
        {
        }
    }

    private void ResetItemPlaybackAnimation(Entity entity)
    {
        if (entity is not EntityItem item)
        {
            return;
        }

        // EntityItemRenderer seeds its falling rotation from the live world's
        // elapsed clock when the ghost is created. A replay actor can remain
        // hidden for minutes before its first lifetime begins, which otherwise
        // makes the item appear with an already advanced spin. Restart the
        // renderer on the exact visibility edge so hidden time is never
        // interpreted as replay animation time.
        item.itemSpawnedMilliseconds = capi.World.ElapsedMilliseconds;
        object? renderer = null;
        if (EntityRenderersField?.GetValue(game) is IDictionary renderers
            && renderers[entity.EntityId] is object registered)
        {
            renderer = registered;
        }
        else if (dedicatedReplayRenderer.TryGetRenderer(entity.EntityId, out EntityRenderer? dedicated))
        {
            renderer = dedicated;
        }

        if (renderer is null)
        {
            return;
        }

        Type type = renderer.GetType();
        SetRendererField(type, renderer, "touchGroundMS", capi.World.ElapsedMilliseconds);
        SetRendererField(type, renderer, "xangle", 0f);
        SetRendererField(type, renderer, "yangle", 0f);
        SetRendererField(type, renderer, "zangle", 0f);
        SetRendererField(type, renderer, "accum", 0f);
        SetRendererField(type, renderer, "lerpedPos", new Vec3d(entity.Pos.X, entity.Pos.Y, entity.Pos.Z));
    }

    private static List<byte[]> SerializeInventory(IInventory? inventory)
    {
        List<byte[]> result = new(inventory?.Count ?? 0);
        if (inventory is null)
        {
            return result;
        }
        for (int index = 0; index < inventory.Count; index++)
        {
            result.Add(SerializeItemStack(inventory[index]?.Itemstack));
        }
        return result;
    }

    private void ApplyReplayItemRenderState(Entity entity, DirectorReplayActorSample sample)
    {
        if (!sample.HasItemRenderState
            || entity is not EntityItem
            || !TryGetEntityRenderer(entity.EntityId, out object? renderer)
            || renderer is null)
        {
            return;
        }

        ApplyReplayItemRenderState(renderer, entity, sample);
    }

    private static void ApplyReplayItemRenderState(
        object renderer,
        Entity entity,
        DirectorReplayActorSample sample)
    {
        Type type = renderer.GetType();
        long elapsedMilliseconds = Math.Max(0L, sample.ItemRenderElapsedMilliseconds);
        SetRendererField(
            type,
            renderer,
            "touchGroundMS",
            elapsedMilliseconds - Math.Max(0L, sample.ItemTouchGroundAgeMilliseconds));
        SetRendererField(type, renderer, "scaleRand", sample.ItemScaleRandom);
        SetRendererField(type, renderer, "yRotRand", sample.ItemYawRandom);
        SetRendererField(type, renderer, "xangle", sample.ItemRenderXAngle);
        SetRendererField(type, renderer, "yangle", sample.ItemRenderYAngle);
        SetRendererField(type, renderer, "zangle", sample.ItemRenderZAngle);
        SetRendererField(type, renderer, "accum", sample.ItemRenderAccumulator);
        SetRendererField(type, renderer, "lerpedPos", new Vec3d(entity.Pos.X, entity.Pos.Y, entity.Pos.Z));
    }

    private bool TryGetEntityRenderer(long entityId, out object? renderer)
    {
        renderer = null;
        if (EntityRenderersField?.GetValue(game) is IDictionary renderers
            && renderers[entityId] is object registered)
        {
            renderer = registered;
            return true;
        }

        if (dedicatedReplayRenderer.TryGetRenderer(entityId, out EntityRenderer? dedicated)
            && dedicated is not null)
        {
            renderer = dedicated;
            return true;
        }

        return false;
    }

    private static bool TryGetRendererField<T>(
        Type rendererType,
        object renderer,
        string name,
        out T value)
    {
        if (FindRendererField(rendererType, name)?.GetValue(renderer)
            is T captured)
        {
            value = captured;
            return true;
        }

        value = default!;
        return false;
    }

    private static void SetRendererField(Type rendererType, object renderer, string name, object value)
    {
        FindRendererField(rendererType, name)?.SetValue(renderer, value);
    }

    private static FieldInfo? FindRendererField(Type rendererType, string name)
    {
        for (Type? type = rendererType; type is not null; type = type.BaseType)
        {
            FieldInfo? field = type.GetField(
                name,
                BindingFlags.Instance
                    | BindingFlags.Public
                    | BindingFlags.NonPublic
                    | BindingFlags.DeclaredOnly);
            if (field is not null)
            {
                return field;
            }
        }
        return null;
    }

    /// <summary>
    /// The replay time is an offset from the live clock, which keeps running while the replay is
    /// paused. True once it moved a game minute, so the sky stays where the replay stands.
    /// </summary>
    private bool LiveClockMoved => Math.Abs(capi.World.Calendar.TotalHours - appliedClockLiveHours) > 1d / 60d;

    private double appliedClockLiveHours;

    private void ApplyClock(Playback active, double timelineTimeSeconds)
    {
        DirectorReplayAmbientParticlePatch.LiveAmbientDuringPlayback = active.Document.AmbientCaptureVersion > 0;
        if (capi.World is ClientMain ambientGame)
        {
            DirectorReplayAmbientParticlePatch.FollowCamera(ambientGame, capi.World.ElapsedMilliseconds / 1000d);
        }
        if (!DirectorReplayMath.TrySampleClock(
            active.Document.ClockSamples,
            active.TimeSeconds,
            out DirectorReplayClockSample clock))
        {
            DirectorReplayWeatherVisualPatch.RecordedWeather = null;
            return;
        }
        DirectorReplayWeatherVisualPatch.RecordedWeather = active.Document.WeatherCaptureVersion > 0
            ? new DirectorReplayRecordedWeather(clock.PrecipitationType, clock.PrecipitationIntensity, clock.LightningRate)
            : null;

        double hoursPerDay = Math.Max(1d, capi.World.Calendar.HoursPerDay);
        // The world being watched in may have other day and month lengths: keep the recorded date and hour.
        clock.TotalHours = hoursPerDay * DirectorReplayCalendar.ViewerTotalDays(clock.TotalHours,
            clock.HoursPerDay, clock.DaysPerMonth, hoursPerDay, capi.World.Calendar.DaysPerMonth);
        bool sampledTime = DirectorReplayElementTimeline.TrySample(
                active.Document.ViewportTimeline,
                DirectorReplayElementTrackType.TimeOfDay,
                active.TimeSeconds,
                out DirectorReplayElementKeyframe timeOfDay);
        var creationVisuals = VSDirector.Runtime.DirectorCreationRuntime.Current?.ActiveVisuals;
        DirectorReplayEnvironmentVisuals environment = (creationVisuals ?? DirectorReplayVisualElements.Evaluate(active.Document.ViewportTimeline, timelineTimeSeconds)).Environment;
        if (creationVisuals is not null) sampledTime = false;
        if (sampledTime || environment.OverrideTime)
        {
            double dayStart = Math.Floor(clock.TotalHours / hoursPerDay) * hoursPerDay;
            int tick = sampledTime ? timeOfDay.TimeOfDayTick : environment.TimeOfDayTick;
            clock.TotalHours = dayStart + tick / 24000d * hoursPerDay;
        }
        float visualOffsetDays = (float)((clock.TotalHours - capi.World.Calendar.TotalHours) / hoursPerDay);
        game.timelapse = 0f;
        game.timelapsedCurrent = visualOffsetDays;
        game.timelapseEnd = float.MaxValue;
        capi.World.Calendar.Timelapse = visualOffsetDays;
        capi.World.Calendar.CalendarSpeedMul = Math.Clamp(clock.CalendarSpeedMul, 0f, 1000f);
        capi.World.Calendar.SeasonOverride = environment.OverrideSeason
            ? environment.Season
            : clock.SeasonOverride;
        if (!environment.OverrideSeason && clock.SeasonOverride is null && clock.SeasonRel is float recordedSeason
            && capi.World.Player?.Entity is { } viewer
            && DirectorReplayCalendar.SeasonDistance(capi.World.Calendar.GetSeasonRel(viewer.Pos.AsBlockPos), recordedSeason) > 0.2d)
        {
            // Watched in the other hemisphere: same month, opposite season. Show the recorded one.
            capi.World.Calendar.SeasonOverride = recordedSeason;
        }
        appliedClockLiveHours = capi.World.Calendar.TotalHours;
        RefreshVisualCalendar();
    }

    private void RefreshVisualCalendar()
    {
        // Sun/moon position, light strength, and shadow direction are cached
        // by ClientGameCalendar.Update(), unlike the night sky's TotalDays.
        object calendar = capi.World.Calendar;
        if (!ReferenceEquals(visualCalendar, calendar))
        {
            visualCalendar = calendar;
            visualCalendarUpdateMethod = calendar.GetType().GetMethod(
                "Update",
                BindingFlags.Instance | BindingFlags.Public,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            visualCalendarRefreshFailureLogged = false;
        }
        if (visualCalendarUpdateMethod is null)
        {
            if (!visualCalendarRefreshFailureLogged)
            {
                visualCalendarRefreshFailureLogged = true;
                capi.Logger.Warning("VS Director: client calendar does not expose Update(); replay daylight may be stale.");
            }
            return;
        }
        try
        {
            visualCalendarUpdateMethod.Invoke(calendar, null);
        }
        catch (Exception exception)
        {
            if (!visualCalendarRefreshFailureLogged)
            {
                visualCalendarRefreshFailureLogged = true;
                capi.Logger.Warning(
                    "VS Director: could not refresh replay daylight: {0}",
                    exception.Message);
            }
        }
    }

    private static IReadOnlyList<DirectorReplayElementKeyframe> EnabledElementKeyframes(
        DirectorReplayViewportTimeline timeline)
    {
        HashSet<Guid> enabledTrackIds = timeline.Tracks
            .Where(track => timeline.IsTrackEnabled(track))
            .Select(track => track.Id)
            .ToHashSet();
        return timeline.ElementKeyframes.Where(keyframe =>
            keyframe.TrackId == Guid.Empty
                ? !timeline.DisabledElementTracks.Contains(keyframe.TrackType)
                : enabledTrackIds.Contains(keyframe.TrackId)).ToArray();
    }

    private void ApplyTimedEvents(Playback active, bool resetCursors)
    {
        if (resetCursors)
        {
            active.NextParticleEvent = FirstEventAfter(active.Document.ParticleEvents, active.TimeSeconds);
            active.NextSoundEvent = FirstEventAfter(active.Document.SoundEvents, active.TimeSeconds);
            active.NextVoiceFrame = Math.Max(
                0,
                FirstVoiceFrameAfter(active.Document.VoiceFrames, active.TimeSeconds) - 1);
            RestoreReplayParticles(active);
            DirectorReplayAudioVisuals audio = active.Document.ViewportTimeline.Visuals.Audio;
            bool previewAudio = !active.Paused
                || exporter.IsExporting
                || obsExport?.IsActive == true;
            ResetReplaySounds(active, restoreAtCurrentTime: previewAudio);
            UpdateReplaySoundSpatialAnchors(active);
            ApplyReplayVoiceFrames(active);
            return;
        }

        bool dedicated = dedicatedReplayRenderer.IsActive;
        int maximumParticleEvents = dedicated
            ? DedicatedMaxParticleEventsPerPlaybackFrame
            : MaxParticleEventsPerPlaybackFrame;
        double maximumParticleAge = dedicated
            ? DedicatedMaxParticlePlaybackAgeSeconds
            : MaxParticlePlaybackAgeSeconds;
        double particleWorkBudget = dedicated
            ? DedicatedParticlePlaybackWorkBudgetMilliseconds
            : ParticlePlaybackWorkBudgetMilliseconds;
        DirectorReplayParticlePlaybackWindow particleWindow =
            DirectorReplayPlaybackPolicy.SelectParticleWindow(
                active.Document.ParticleEvents,
                active.NextParticleEvent,
                active.TimeSeconds,
                maximumParticleAge,
                maximumParticleEvents);
        active.NextParticleEvent = particleWindow.StartIndex;
        Stopwatch particleWork = Stopwatch.StartNew();
        int spawnedParticles = 0;
        while (active.NextParticleEvent < particleWindow.EndIndex
            && spawnedParticles < maximumParticleEvents
            && (spawnedParticles == 0
                || particleWork.Elapsed.TotalMilliseconds < particleWorkBudget))
        {
            DirectorReplayParticleEvent particle = active.Document.ParticleEvents[active.NextParticleEvent++];
            DirectorReplayParticleVisuals particleVisuals = active.Document.ViewportTimeline.Visuals.Particles;
            if (!ShouldRenderParticle(particle, particleVisuals))
            {
                continue;
            }
            SpawnParticle(particle, particleVisuals, (float)Math.Max(0d, active.TimeSeconds - particle.TimeSeconds));
            spawnedParticles++;
        }

        DirectorReplaySoundPlaybackWindow soundWindow = DirectorReplayPlaybackPolicy.SelectSoundWindow(
            active.Document.SoundEvents,
            active.NextSoundEvent,
            active.TimeSeconds);
        active.NextSoundEvent = soundWindow.StartIndex;
        while (active.NextSoundEvent < soundWindow.EndIndex)
        {
            DirectorReplaySoundEvent sound = active.Document.SoundEvents[active.NextSoundEvent++];
            if (DirectorReplayPlaybackPolicy.IsValidSoundPosition(sound.X, sound.Y, sound.Z))
            {
                ApplyReplaySoundEvent(active, sound);
            }
        }
        ApplyReplayVoiceFrames(active);
        UpdateReplaySoundSpatialAnchors(active);
        ApplyReplaySoundVisuals(active);
    }

    private static int FirstVoiceFrameAfter(IReadOnlyList<DirectorReplayVoiceFrame>? frames, double timeSeconds)
        => frames is null ? 0 : DirectorReplayTimeSearch.LowerBound(frames, timeSeconds - TimeEpsilon, static f => f.TimeSeconds);

    private void ApplyReplayVoiceFrames(Playback active)
    {
        IReadOnlyList<DirectorReplayVoiceFrame> frames = active.VoicePlaybackFrames
            ??= BuildVoicePlaybackFrames(active.Document);
        bool hasTimelineAudio = frames.Count > active.Document.VoiceFrames.Count;
        if ((!CaptureVoice && !hasTimelineAudio) || frames.Count == 0)
        {
            ResetReplayVoiceSounds(active);
            return;
        }
        try
        {
            active.VoiceAudio ??= new DirectorOpenAlNative();
            var al = active.VoiceAudio;
            active.VoiceStream ??= new DirectorReplayVoiceStream(frames, () => new DirectorReplayVoiceOutput(al));
            int dimension = controller.CurrentPose?.Dimension ?? game.EntityPlayer.Pos.Dimension;
            active.VoiceStream.Update(active.TimeSeconds, (float)DirectorReplayVisualRuntime.ReplaySpeed,
                ShouldPauseReplaySounds(active), frame =>
                {
                    if (frame.Spatialized && frame.Dimension != dimension) return 0;
                    var audio = active.Document.ViewportTimeline.Visuals.Audio;
                    if (!audio.Enabled || !DirectorReplayVoiceTrackPolicy.TryResolveGain(active.Document.ViewportTimeline, frame, active.TimeSeconds, out float gain)) return 0;
                    return frame.Volume * gain * audio.MasterVolume * Math.Clamp(ClientSettings.EntitySoundLevel / 100f, 0, 1);
                });
        }
        catch (Exception exception)
        {
            ResetReplayVoiceSounds(active);
            if (!active.VoiceFailureReported)
            {
                active.VoiceFailureReported = true;
                capi.Logger.Warning("VS Director: replay voice stream failed: {0}", exception.Message);
            }
        }
    }

    private void ResetReplayVoiceSounds(Playback active)
    {
        active.VoiceStream?.Dispose(); active.VoiceStream = null;
        active.VoiceAudio?.Dispose(); active.VoiceAudio = null;
        active.VoicePlaybackFrames = null;
    }

    private static IReadOnlyList<DirectorReplayVoiceFrame> BuildVoicePlaybackFrames(DirectorReplayDocument document)
    {
        IReadOnlyList<DirectorReplayVoiceFrame> fileFrames = DirectorReplayAudioFileFrames.Create(document.ViewportTimeline);
        if (fileFrames.Count == 0) return document.Pages?.OpenVoiceView() ?? document.VoiceFrames;
        IEnumerable<DirectorReplayVoiceFrame> recorded = document.Pages?.OpenVoiceView() ?? document.VoiceFrames;
        return recorded.Concat(fileFrames)
            .OrderBy(frame => frame.TimeSeconds)
            .ThenBy(frame => frame.SourceId, StringComparer.Ordinal)
            .ToArray();
    }

    private void ApplyReplaySoundEvent(Playback active, DirectorReplaySoundEvent sound)
    {
        if (sound.Action == DirectorReplaySoundAction.Play)
        {
            PlayReplaySound(active, sound, restoreTimeSeconds: null);
            return;
        }

        if (sound.InstanceId <= 0L
            || !active.ReplaySounds.TryGetValue(sound.InstanceId, out ILoadedSound? loadedSound))
        {
            return;
        }

        switch (sound.Action)
        {
            case DirectorReplaySoundAction.Pause:
                loadedSound.Pause();
                active.TimelinePausedReplaySounds.Add(sound.InstanceId);
                break;
            case DirectorReplaySoundAction.Stop:
                StopReplaySound(active, sound.InstanceId, loadedSound);
                break;
            case DirectorReplaySoundAction.Update:
                active.ReplaySoundStates[sound.InstanceId] = sound;
                ApplyReplaySoundParameters(
                    loadedSound,
                    sound,
                    updatePosition: !active.ActorAnchoredReplaySounds.Contains(sound.InstanceId));
                break;
        }
    }

    private void PlayReplaySound(
        Playback active,
        DirectorReplaySoundEvent sound,
        double? restoreTimeSeconds)
    {
        if (!ShouldPlaySound(sound))
        {
            return;
        }
        if (sound.InstanceId > 0L
            && active.ReplaySounds.Remove(sound.InstanceId, out ILoadedSound? previous))
        {
            active.ReplaySoundStates.Remove(sound.InstanceId);
            active.PlaybackOwnedSounds.Remove(previous);
            DisposeReplaySound(previous);
        }
        active.TimelinePausedReplaySounds.Remove(sound.InstanceId);
        active.ActorAnchoredReplaySounds.Remove(sound.InstanceId);

        SoundParams parameters = CreateSpatializedReplaySoundParams(
            active.Document,
            sound,
            capi.World.Player?.PlayerUID,
            out bool actorAnchored);
        ILoadedSound? loadedSound = capi.World.LoadSound(parameters);
        if (loadedSound is null)
        {
            return;
        }
        active.PlaybackOwnedSounds.Add(loadedSound);

        float playbackPosition = sound.PlaybackPosition;
        if (restoreTimeSeconds is double restoreTime && loadedSound.SoundLengthSeconds > 0f)
        {
            double elapsed = Math.Max(0d, restoreTime - sound.TimeSeconds);
            DirectorReplayAudioVisuals audio = DirectorReplayVisualRuntime.Current?.Audio
                ?? new DirectorReplayAudioVisuals();
            double effectivePitch = Math.Max(
                0.01d,
                sound.Pitch * EffectiveMasterPitch(audio) + sound.PitchOffset);
            double resolvedPosition = playbackPosition + elapsed * effectivePitch;
            if (!sound.ShouldLoop && resolvedPosition >= loadedSound.SoundLengthSeconds)
            {
                DisposeReplaySound(loadedSound);
                active.PlaybackOwnedSounds.Remove(loadedSound);
                return;
            }
            playbackPosition = sound.ShouldLoop
                ? (float)(resolvedPosition % loadedSound.SoundLengthSeconds)
                : (float)resolvedPosition;
        }
        loadedSound.PlaybackPosition = Math.Max(0f, playbackPosition);
        loadedSound.Start();
        if (sound.PitchOffset != 0f)
        {
            loadedSound.SetPitchOffset(sound.PitchOffset);
        }
        if (ShouldPauseReplaySounds(active))
        {
            loadedSound.Pause();
        }
        if (sound.InstanceId > 0L)
        {
            active.ReplaySounds[sound.InstanceId] = loadedSound;
            active.ReplaySoundStates[sound.InstanceId] = sound;
            if (actorAnchored)
            {
                active.ActorAnchoredReplaySounds.Add(sound.InstanceId);
            }
        }
    }

    private void ResetReplaySounds(Playback active, bool restoreAtCurrentTime)
    {
        ResetReplayVoiceSounds(active);
        foreach (ILoadedSound sound in active.PlaybackOwnedSounds)
        {
            DisposeReplaySound(sound);
        }
        active.PlaybackOwnedSounds.Clear();
        active.ReplaySounds.Clear();
        active.ReplaySoundStates.Clear();
        active.TimelinePausedReplaySounds.Clear();
        active.ActorAnchoredReplaySounds.Clear();
        if (!restoreAtCurrentTime)
        {
            return;
        }

        double prerollStart = Math.Max(
            0d,
            active.TimeSeconds
                - DefaultReplayPrerollSeconds);
        foreach (DirectorReplaySoundEvent sound in DirectorReplayPlaybackPolicy.SelectActiveSounds(
            active.Document.SoundEvents,
            active.TimeSeconds))
        {
            if (!sound.ShouldLoop && sound.TimeSeconds + TimeEpsilon < prerollStart)
            {
                continue;
            }
            PlayReplaySound(active, sound, active.TimeSeconds);
        }
    }

    private static void ApplyReplaySoundParameters(
        ILoadedSound loadedSound,
        DirectorReplaySoundEvent sound,
        bool updatePosition)
    {
        if (loadedSound.IsDisposed) return;
        DirectorReplayAudioVisuals audio = DirectorReplayVisualRuntime.Current?.Audio
            ?? new DirectorReplayAudioVisuals();
        SoundParams current = loadedSound.Params;
        if (current.ShouldLoop != sound.ShouldLoop) loadedSound.SetLooping(sound.ShouldLoop);
        if (updatePosition && !sound.RelativePosition && (current.Position is null
            || current.Position.X != (float)sound.X || current.Position.Y != (float)sound.Y || current.Position.Z != (float)sound.Z))
        {
            loadedSound.SetPosition((float)sound.X, (float)sound.Y, (float)sound.Z);
        }
        float pitch = Math.Clamp(sound.Pitch * EffectiveMasterPitch(audio), 0.1f, 4f);
        if (current.Pitch != pitch) loadedSound.SetPitch(pitch);
        loadedSound.SetPitchOffset(sound.PitchOffset);
        float volume = Math.Clamp(
            sound.Volume * SoundBusGain(sound, audio) * audio.MasterVolume,
            0f,
            4f);
        if (current.Volume != volume) loadedSound.SetVolume(volume);
        float lowPass = Math.Clamp(sound.LowPassFilter, 0f, 4f), reverb = Math.Clamp(sound.ReverbDecayTime, 0f, 120f);
        if (current.LowPassFilter != lowPass) loadedSound.SetLowPassfiltering(lowPass);
        if (current.ReverbDecayTime != reverb) loadedSound.SetReverb(reverb);
    }

    private static void StopReplaySound(
        Playback active,
        long instanceId,
        ILoadedSound loadedSound)
    {
        active.ReplaySounds.Remove(instanceId);
        active.ReplaySoundStates.Remove(instanceId);
        active.PlaybackOwnedSounds.Remove(loadedSound);
        active.TimelinePausedReplaySounds.Remove(instanceId);
        active.ActorAnchoredReplaySounds.Remove(instanceId);
        DisposeReplaySound(loadedSound);
    }

    private static void DisposeReplaySound(ILoadedSound sound)
    {
        try
        {
            sound.Stop();
            sound.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private void UpdateReplaySoundPauseState(Playback active)
    {
        bool shouldPause = ShouldPauseReplaySounds(active);
        foreach ((long instanceId, ILoadedSound sound) in active.ReplaySounds.ToArray())
        {
            if (sound.IsDisposed || !sound.Params.ShouldLoop && sound.HasStopped)
            {
                active.ReplaySounds.Remove(instanceId);
                active.ReplaySoundStates.Remove(instanceId);
                active.PlaybackOwnedSounds.Remove(sound);
                active.TimelinePausedReplaySounds.Remove(instanceId);
                active.ActorAnchoredReplaySounds.Remove(instanceId);
                continue;
            }
            if (shouldPause && sound.IsPlaying)
            {
                sound.Pause();
            }
            else if (!shouldPause
                && sound.IsPaused
                && !active.TimelinePausedReplaySounds.Contains(instanceId))
            {
                sound.Start();
            }
        }
        active.ActorLoops.RemoveWhere(static sound => sound.IsDisposed);
        foreach (ILoadedSound sound in active.ActorLoops)
        {
            if (shouldPause && sound.IsPlaying) sound.Pause();
            else if (!shouldPause && sound.IsPaused) sound.Start();
        }
        active.VoiceStream?.SetPaused(shouldPause);
    }

    /// <summary>
    /// Runs after the replay actors are gone: ends loops they left behind, and lets loops of live
    /// entities that started during the replay go on.
    /// </summary>
    private void EndActorLoops(Playback active)
    {
        foreach (ILoadedSound sound in active.ActorLoops)
        {
            if (sound.IsDisposed) continue;
            if (sound.Params.Position is { } position && game.LoadedEntities.Values.Any(entity =>
                    !replayGhostIds.Contains(entity.EntityId) && entity is not EntityPlayer
                    && Math.Abs(entity.Pos.X - position.X) <= 6d
                    && Math.Abs(entity.Pos.Y - position.Y) <= 6d
                    && Math.Abs(entity.Pos.Z - position.Z) <= 6d))
            {
                if (sound.IsPaused) sound.Start();
            }
            else DisposeReplaySound(sound);
        }
        active.ActorLoops.Clear();
    }

    private static bool ShouldSuppressLiveReality(Playback active)
    {
        _ = active;
        // Replay playback owns the visible scene. Live entities remain in
        // the client world for normal networking and are restored on stop,
        // but they must never leak into a replay frame.
        return true;
    }

    private bool IsEntityAllowedByVisuals(
        DirectorReplayActorTrack track,
        Entity entity)
    {
        DirectorReplayWorldVisuals? visuals = DirectorReplayVisualRuntime.Current?.World;
        if (visuals is null)
        {
            return true;
        }
        if (!visuals.ShowEntities)
        {
            return false;
        }
        if (visuals.HideTrackedEntity
            && hiddenTrackedReplayEntityId != 0L
            && entity.EntityId == hiddenTrackedReplayEntityId)
        {
            return false;
        }
        if (entity is EntityPlayer)
        {
            if (!visuals.ShowPlayers) return false;
            if (playback?.BindingsByEntityId.TryGetValue(entity.EntityId, out ActorBinding? binding) == true)
            {
                switch ((EnumGameMode)binding.InterpolatedSample.GameMode)
                {
                    case EnumGameMode.Survival or EnumGameMode.Guest when !visuals.ShowSurvivalPlayers: return false;
                    case EnumGameMode.Creative when !visuals.ShowCreativePlayers: return false;
                    case EnumGameMode.Spectator when !visuals.ShowSpectatorPlayers: return false;
                }
            }
            return true;
        }
        return true;
    }

    private bool ShouldPauseReplaySounds(Playback active)
        => active.ElementFullyFrozen || playbackChunkBuffering || active.WorldPlayback?.IsSynchronizing == true
            || DirectorReplayPlaybackPolicy.ShouldPauseReplaySounds(
                active.Paused && !(IsCreationSession && creationPlaybackAdvancing),
                game.IsPaused,
                obsExport is { IsActive: true, Client: not null }
                    && obsExport.StartGate.RecordingStarted);

    private void UpdateReplaySoundSpatialAnchors(Playback active)
    {
        if (active.ActorAnchoredReplaySounds.Count == 0
            || !TryGetReplaySoundAnchor(
                active.Document,
                active.TimeSeconds,
                capi.World.Player?.PlayerUID,
                out Vec3f position))
        {
            return;
        }

        foreach (long instanceId in active.ActorAnchoredReplaySounds.ToArray())
        {
            if (active.ReplaySounds.TryGetValue(instanceId, out ILoadedSound? sound)
                && !sound.IsDisposed)
            {
                sound.SetPosition(position);
            }
            else
            {
                active.ActorAnchoredReplaySounds.Remove(instanceId);
            }
        }
    }

    private static SoundParams CreateSpatializedReplaySoundParams(
        DirectorReplayDocument document,
        DirectorReplaySoundEvent sound,
        string? preferredPlayerUid,
        out bool actorAnchored)
    {
        SoundParams parameters = CreateReplaySoundParams(sound);
        bool shouldAnchor = DirectorSoundSpatialPolicy.AnchorRelativeSoundToWorld(
            sound.RelativePosition,
            parameters.SoundType);
        Vec3f position = new();
        actorAnchored = shouldAnchor && TryGetReplaySoundAnchor(
                document,
                sound.TimeSeconds,
                preferredPlayerUid,
                out position);
        if (actorAnchored)
        {
            parameters.RelativePosition = false;
            parameters.Position = position;
        }
        return parameters;
    }

    private static bool TryGetReplaySoundAnchor(
        DirectorReplayDocument document,
        double timeSeconds,
        string? preferredPlayerUid,
        out Vec3f position)
    {
        if (DirectorReplayAnchorSelector.TrySelect(
            document,
            timeSeconds,
            preferredPlayerUid,
            out DirectorReplayAnchorPose anchor))
        {
            position = new Vec3f(
                (float)anchor.X,
                (float)DirectorChunkWindow.ToAbsoluteY(anchor.Y, anchor.Dimension),
                (float)anchor.Z);
            return true;
        }

        position = new Vec3f();
        return false;
    }

    private static SoundParams CreateReplaySoundParams(DirectorReplaySoundEvent sound)
    {
        DirectorReplayAudioVisuals audio = DirectorReplayVisualRuntime.Current?.Audio
            ?? new DirectorReplayAudioVisuals();
        return new SoundParams
        {
            Location = new AssetLocation(sound.Location),
            Position = new Vec3f((float)sound.X, (float)sound.Y, (float)sound.Z),
            RelativePosition = audio.SpatialAudio ? sound.RelativePosition : true,
            ShouldLoop = sound.ShouldLoop,
            DisposeOnFinish = !sound.ShouldLoop,
            Pitch = Math.Clamp(sound.Pitch * EffectiveMasterPitch(audio), 0.1f, 4f),
            Range = Math.Max(0.1f, sound.Range),
            ReferenceDistance = Math.Max(0.1f, sound.ReferenceDistance),
            LowPassFilter = Math.Clamp(sound.LowPassFilter, 0f, 4f),
            ReverbDecayTime = Math.Clamp(sound.ReverbDecayTime, 0f, 120f),
            SoundType = (EnumSoundType)sound.SoundType,
            Volume = Math.Clamp(
                sound.Volume * SoundBusGain(sound, audio) * audio.MasterVolume,
                0f,
                4f)
        };
    }

    private static bool ShouldPlaySound(DirectorReplaySoundEvent sound)
    {
        DirectorReplayAudioVisuals? audio = DirectorReplayVisualRuntime.Current?.Audio;
        return !DirectorReplayWeatherVisualPatch.IsRecordedWeatherSound(sound)
            && (audio is null
                || audio.Enabled && audio.MasterVolume > 0f && SoundBusGain(sound, audio) > 0f);
    }

    private static float EffectiveMasterPitch(DirectorReplayAudioVisuals audio)
    {
        double replayRate = audio.PreservePitchWithReplaySpeed
            ? 1d
            : DirectorReplayVisualRuntime.ReplaySpeed;
        return (float)Math.Clamp(replayRate, 0.1d, 4d);
    }

    private static float SoundBusGain(
        DirectorReplaySoundEvent sound,
        DirectorReplayAudioVisuals audio)
    {
        return 1f;
    }

    private static void ApplyReplaySoundVisuals(Playback active)
    {
        if (active.ReplaySounds.Count == 0)
        {
            return;
        }
        foreach ((long instanceId, ILoadedSound loaded) in active.ReplaySounds)
        {
            if (loaded.IsDisposed || !active.ReplaySoundStates.TryGetValue(instanceId, out var state))
            {
                continue;
            }
            if (!ShouldPlaySound(state))
            {
                loaded.SetVolume(0f);
                continue;
            }
            ApplyReplaySoundParameters(
                loaded,
                state,
                updatePosition: !active.ActorAnchoredReplaySounds.Contains(instanceId));
        }
    }

    private static bool ShouldRenderParticle(
        DirectorReplayParticleEvent particle,
        DirectorReplayParticleVisuals visuals)
        => visuals.ShowParticles
            && !DirectorReplayModEffect.IsEffect(particle)
            && !DirectorReplayWeatherVisualPatch.IsRecordedWeatherParticle(particle);

    private void RestoreReplayParticles(Playback active)
    {
        DirectorReplayVisualSettings visuals = active.Document.ViewportTimeline.Visuals;
        double preroll = DefaultReplayPrerollSeconds;
        if (preroll <= TimeEpsilon || !visuals.Particles.ShowParticles)
        {
            return;
        }
        double start = Math.Max(0d, active.TimeSeconds - preroll);
        int first = DirectorReplayTimeSearch.LowerBound(active.Document.ParticleEvents, start - TimeEpsilon, static e => e.TimeSeconds);
        for (int index = first; index < active.Document.ParticleEvents.Count; index++)
        {
            var particle = active.Document.ParticleEvents[index];
            if (particle.TimeSeconds > active.TimeSeconds + TimeEpsilon)
            {
                break;
            }
            if (ShouldRenderParticle(particle, visuals.Particles))
            {
                SpawnParticle(
                    particle,
                    visuals.Particles,
                    (float)Math.Max(0d, active.TimeSeconds - particle.TimeSeconds));
            }
        }
    }

    private void SpawnParticle(
        DirectorReplayParticleEvent particle,
        DirectorReplayParticleVisuals visuals,
        float ageSeconds = 0f)
    {
        try
        {
            if (particle.Kind == DirectorReplayParticleKind.Simple)
            {
                SimpleParticleProperties properties = new(
                    particle.Quantity,
                    particle.Quantity,
                    particle.Color,
                    new Vec3d(particle.MinX, particle.MinY, particle.MinZ),
                    new Vec3d(particle.MaxX, particle.MaxY, particle.MaxZ),
                    new Vec3f(particle.MinVelocityX, particle.MinVelocityY, particle.MinVelocityZ),
                    new Vec3f(particle.MaxVelocityX, particle.MaxVelocityY, particle.MaxVelocityZ),
                    particle.LifeLength,
                    particle.GravityEffect)
                {
                    ParticleModel = (EnumParticleModel)particle.ParticleModel,
                    MinSize = particle.Scale,
                    MaxSize = particle.Scale
                };
                SpawnReplayParticles(properties, priority: false, ageSeconds);
                return;
            }

            IParticlePropertiesProvider? provider = CreateReplayParticleProvider(particle.ProviderType);
            if (provider is null)
            {
                return;
            }

            DirectorGameCompatibility.ParticleState(provider, particle.ProviderData, capi.World);
            SpawnReplayParticles(
                provider,
                provider is BlockBreakingParticleProps || provider.IgnoreUserConfig,
                ageSeconds);
        }
        catch (Exception exception)
        {
            LogReplayParticleFailureOnce(particle.ProviderType, exception);
        }
    }

    private IParticlePropertiesProvider? CreateReplayParticleProvider(string providerTypeName)
    {
        if (!replayParticleProviderFactories.TryGetValue(providerTypeName, out var factory))
        {
            factory = ResolveReplayParticleProviderFactory(providerTypeName);
            replayParticleProviderFactories[providerTypeName] = factory;
        }

        return factory();
    }

    private Func<IParticlePropertiesProvider?> ResolveReplayParticleProviderFactory(string providerTypeName)
    {
        Type? providerType = Type.GetType(providerTypeName, throwOnError: false);
        if (providerType is null || !typeof(IParticlePropertiesProvider).IsAssignableFrom(providerType))
        {
            LogReplayParticleFailureOnce(
                providerTypeName,
                new TypeLoadException("The recorded particle provider type is unavailable."));
            return static () => null;
        }

        try
        {
            _ = capi.ClassRegistry.CreateParticlePropertyProvider(providerType);
            return () => capi.ClassRegistry.CreateParticlePropertyProvider(providerType);
        }
        catch (Exception registryException)
        {
            // WeatherParticleProps inherits the complete serialized SimpleParticleProperties
            // payload but is not registered in the class registry. Replaying that payload as
            // the base provider preserves the recorded rain/snow volume without its transient
            // rain-height cache.
            if (typeof(SimpleParticleProperties).IsAssignableFrom(providerType))
            {
                return static () => new SimpleParticleProperties();
            }

            ConstructorInfo? constructor = providerType.GetConstructor(Type.EmptyTypes);
            if (constructor is not null)
            {
                return () => constructor.Invoke(null) as IParticlePropertiesProvider;
            }

            LogReplayParticleFailureOnce(providerTypeName, registryException);
            return static () => null;
        }
    }

    private void LogReplayParticleFailureOnce(string providerType, Exception exception)
    {
        string key = providerType + "|" + exception.GetType().FullName + "|" + exception.Message;
        if (!replayParticleFailureWarnings.Add(key))
        {
            return;
        }

        capi.Logger.Warning(
            "VS Director: replay particle provider '{0}' could not be restored; matching events will be skipped: {1}",
            string.IsNullOrWhiteSpace(providerType) ? "(simple)" : providerType,
            exception.Message);
    }

    private void SpawnReplayParticles(
        IParticlePropertiesProvider provider,
        bool priority,
        float ageSeconds = 0f)
    {
        bool dedicated = dedicatedReplayRenderer.IsActive;
        IParticlePool? pool = GetReplayParticlePool(provider.ParticleModel);
        FastParticlePool? particles = GetFastParticlePool(pool);
        if (pool is null || particles is null)
        {
            if (dedicated)
            {
                LogReplayParticleFailureOnce(
                    "dedicated-model:" + provider.ParticleModel,
                    new NotSupportedException(
                        "The dedicated replay particle pool does not support this model."));
                return;
            }

            capi.World.SpawnParticles(provider);
            return;
        }

        int availableSlots = DirectorReplayPlaybackPolicy.AvailableParticleSlots(
            ReplayParticleAliveCount(),
            dedicated ? DedicatedMaxReplayParticles : MaxReplayParticles,
            dedicated
                ? DedicatedReservedPriorityReplayParticles
                : ReservedPriorityReplayParticles,
            priority);
        if (availableSlots <= 0)
        {
            return;
        }

        ParticleBase? previousFirst = particles.FirstAlive;
        provider.Init(capi);
        pool.SpawnParticles(provider);
        int retained = 0;
        for (ParticleBase? current = particles.FirstAlive;
            current is not null && !ReferenceEquals(current, previousFirst);)
        {
            ParticleBase? next = current.Next;
            if (retained >= availableSlots)
            {
                particles.Kill(current);
                current = next;
                continue;
            }

            if (!float.IsFinite(current.LifeLength))
            {
                current.LifeLength = Math.Max(0.001f, provider.LifeLength * 5f);
            }
            float age = float.IsFinite(ageSeconds) ? Math.Max(0f, ageSeconds) : 0f;
            if (age >= current.LifeLength)
            {
                particles.Kill(current);
                current = next;
                continue;
            }
            if (age > 0f)
            {
                current.SecondsAlive = age;
                current.Position.Add(
                    current.Velocity.X * age,
                    current.Velocity.Y * age,
                    current.Velocity.Z * age);
            }
            retained++;
            current = next;
        }
    }

    private int ReplayParticleAliveCount()
    {
        int total = 0;
        foreach (IParticlePool pool in ReplayParticlePools())
        {
            FastParticlePool? particles = GetFastParticlePool(pool);
            if (particles is not null)
            {
                total = total > int.MaxValue - particles.AliveCount
                    ? int.MaxValue
                    : total + Math.Max(0, particles.AliveCount);
            }
        }
        return total;
    }

    private IParticlePool? GetReplayParticlePool(EnumParticleModel model)
    {
        if (dedicatedReplayRenderer.IsActive)
        {
            return dedicatedReplayRenderer.GetParticlePool(model);
        }

        object? manager = ParticleManagerField?.GetValue(game);
        object? system = manager is null ? null : ParticleSystemField?.GetValue(manager);
        IParticlePool[]? pools = system is null
            ? null
            : MainThreadParticlePoolsField?.GetValue(system) as IParticlePool[];
        int index = (int)model;
        return pools is not null && index >= 0 && index < pools.Length ? pools[index] : null;
    }

    private void ClearReplayParticles()
    {
        foreach (IParticlePool pool in ReplayParticlePools())
        {
            FastParticlePool? particles = GetFastParticlePool(pool);
            if (particles is null)
            {
                continue;
            }

            ParticleBase? current = particles.FirstAlive;
            while (current is not null)
            {
                ParticleBase? next = current.Next;
                particles.Kill(current);
                current = next;
            }
            SetParticlePoolAliveCount(pool, particles.AliveCount);
        }
    }

    private IParticlePool[] ReplayParticlePools()
    {
        if (dedicatedReplayRenderer.IsActive)
        {
            return dedicatedReplayRenderer.GetParticlePools();
        }

        object? manager = ParticleManagerField?.GetValue(game);
        object? system = manager is null ? null : ParticleSystemField?.GetValue(manager);
        return system is null
            ? Array.Empty<IParticlePool>()
            : MainThreadParticlePoolsField?.GetValue(system) as IParticlePool[]
                ?? Array.Empty<IParticlePool>();
    }

    private static FastParticlePool? GetFastParticlePool(IParticlePool? pool)
        => pool?.GetType().GetField(
            "ParticlesPool",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(pool)
            as FastParticlePool;

    private static void SetParticlePoolAliveCount(IParticlePool pool, int value)
    {
        pool.GetType().GetProperty(
            nameof(IParticlePool.QuantityAlive),
            BindingFlags.Instance | BindingFlags.Public)?.SetValue(pool, value);
    }

    private static int FirstEventAfter<T>(IReadOnlyList<T> events, double timeSeconds) where T : class
        => DirectorReplayTimeSearch.UpperBound(events, timeSeconds + TimeEpsilon, static e => e switch
        {
            DirectorReplayParticleEvent particle => particle.TimeSeconds,
            DirectorReplaySoundEvent sound => sound.TimeSeconds, _ => 0d
        });

    private static void ApplyEntityState(Entity entity, byte[] data)
    {
        if (data.Length == 0)
        {
            return;
        }

        long entityId = entity.EntityId;
        try { DirectorGameCompatibility.EntityState(entity, data, true); }
        finally { entity.EntityId = entityId; }
    }

    private static void ConfigureReplayPlayer(EntityPlayer player, bool markShapeModified)
    {
        player.TpAnimManager.UseFpAnmations = false;
        player.SelfFpAnimManager.UseFpAnmations = false;
        player.BodyYawLimits = null;
        player.HeadYawLimits = null;
        if (markShapeModified)
        {
            player.MarkShapeModified();
        }
    }

    private static void DetachReplayMount(Entity entity)
    {
        if (entity is not EntityAgent agent)
        {
            return;
        }

        IMountableSeat? seat = agent.MountedOn;
        try
        {
            MountedOnSetter?.Invoke(agent, new object?[] { null });
        }
        catch (Exception)
        {
        }

        if (seat is not null)
        {
            ClearSeatPassenger(seat, agent);
            seat.PassengerEntityIdForInit = 0L;
            seat.Controls?.StopAllMovement();
        }

        if (agent.WatchedAttributes.HasAttribute("mountedOn"))
        {
            agent.WatchedAttributes.RemoveAttribute("mountedOn");
        }
        if (agent is EntityPlayer player)
        {
            player.BodyYawLimits = null;
            player.HeadYawLimits = null;
        }
    }

    private static void ClearReplaySeatPassengers(Entity entity)
    {
        EntityBehavior? seatable = entity.GetBehavior("seatable");
        PropertyInfo? seatsProperty = seatable?.GetType().GetProperty(
            "Seats",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (seatsProperty?.GetValue(seatable) is not IEnumerable seats)
        {
            return;
        }

        foreach (object? value in seats)
        {
            if (value is not IMountableSeat seat)
            {
                continue;
            }

            Entity? passenger = seat.Passenger;
            if (passenger is EntityAgent agent && ReferenceEquals(agent.MountedOn, seat))
            {
                DetachReplayMount(agent);
            }
            else if (passenger is not null)
            {
                ClearSeatPassenger(seat, passenger);
            }
            seat.PassengerEntityIdForInit = 0L;
            seat.Controls?.StopAllMovement();
        }
    }

    private static void ClearSeatPassenger(IMountableSeat seat, Entity expectedPassenger)
    {
        if (!ReferenceEquals(seat.Passenger, expectedPassenger))
        {
            return;
        }

        try
        {
            seat.GetType().GetProperty(
                nameof(IMountableSeat.Passenger),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(seat, null);
        }
        catch (Exception)
        {
        }
    }

    private void ApplySample(
        Entity entity,
        DirectorReplayActorSample sample,
        ActorBinding binding,
        bool forceAnimations,
        bool updateAnimations = true,
        bool poseAlreadyApplied = false)
    {
        if (entity is EntityPlayer)
        {
            DropStuckDeathAnimation(sample);
            ClearDownedState(entity, sample);
        }
        if (!poseAlreadyApplied)
        {
            ApplyReplayPose(entity, sample);
        }
        ApplyReplayItemRenderState(entity, sample);
        if (entity is EntityAgent agent)
        {
            float replayBodyYaw = ReplayBodyYaw(entity, sample);
            agent.BodyYaw = replayBodyYaw;
            if (sample.HasAgentState)
            {
                agent.Controls.FromInt(sample.Controls);
                agent.ServerControls.FromInt(sample.ServerControls);
                agent.BodyYawServer = entity is EntityPlayer && sample.HasThirdPersonPose
                    ? NonZeroPlayerBodyYaw(replayBodyYaw)
                    : sample.BodyYawServer;
            }
        }

        if (entity is EntityPlayer player)
        {
            bool equipmentChanged = !binding.KeepGear && ApplyReplayEquipment(
                binding,
                sample,
                showEquipment: true);
            if (binding.IsGhost && !binding.PlayerSkinTexturePrepared)
            {
                // The clothing behavior reloads its overlays before its first
                // texture-source lookup, so allocate the skin region up front.
                binding.PlayerSkinTexturePrepared = TryPrepareReplayPlayerSkinTexture(player);
            }
            player.PrevFrameCanStandUp = sample.HasPlayerPostureState
                ? sample.CanStandUp
                : true;
            player.WalkYaw = sample.HasPlayerState ? sample.WalkYaw : sample.BodyYaw;
            player.WalkPitch = sample.HasPlayerState ? sample.WalkPitch : 0f;
            if (sample.HasPlayerState)
            {
                player.Controls.HandUse = NormalizeHandUse(sample.HandUse);
                player.ServerControls.HandUse = NormalizeHandUse(sample.ServerHandUse);
                if (!binding.KeepGear) ApplyReplayHandItems(binding, sample, showHeldItems: true);
            }
            else if (binding.IsGhost)
            {
                player.Controls.StopAllMovement();
                player.ServerControls.StopAllMovement();
                player.Controls.HandUse = EnumHandInteract.None;
                player.ServerControls.HandUse = EnumHandInteract.None;
            }
            ConfigureReplayPlayer(player, markShapeModified: equipmentChanged);
        }

        IReadOnlyList<string> animations = sample.Animations;
        IAnimationManager? animationManager = entity.AnimManager;
        if (animationManager is null || !updateAnimations)
        {
            return;
        }

        if (forceAnimations)
        {
            if (DirectorReplayPlaybackPolicy.ShouldResetActorAnimationManager(
                    forceAnimations,
                    sample.AnimationStates.Count > 0))
            {
                ResetReplayAnimations(binding, animationManager);
            }
            else
            {
                // Exact samples are reconciled state by state below. Clearing
                // the manager here used to destroy a valid pose whenever an
                // actor re-entered the frustum or the camera changed view.
                ResetReplayAnimationTracking(binding);
            }
        }

        if (entity is EntityPlayer replayPlayer)
        {
            // First-person capture cannot describe all full-body player
            // layers. Let the TP manager rebuild locomotion from the recorded
            // controls and pose instead of forcing its incomplete animation
            // set frame by frame. Explicit non-control actions are still
            // reconciled by SyncReplayPlayerAnimations.
            RunReplayPlayerAnimationTick(replayPlayer, sample);
            SyncReplayPlayerAnimations(binding, replayPlayer, animationManager, sample);
            // Server-recording slices give each action a replay-time frame; pin it so
            // slow motion, freezes and seeks show the same pose (death replay).
            List<DirectorReplayAnimationSample>? timed = null;
            foreach (DirectorReplayAnimationSample state in sample.AnimationStates)
            {
                if (state.RecordedFrame is not null && !IsControlDrivenAnimation(replayPlayer, state))
                {
                    (timed ??= new()).Add(state);
                }
            }
            if (timed is not null)
            {
                ApplyRecordedAnimationState(
                    animationManager,
                    timed,
                    recalculatePose: false,
                    onlyActive: true,
                    applyRecordedRenderMetadata: false);
            }
        }
        else
        {
            SyncExactReplayAnimations(binding, entity, animationManager, sample);
        }

        if (entity is not EntityPlayer)
        {
            ApplyRecordedAnimationState(
                animationManager,
                sample.AnimationStates,
                recalculatePose: false,
                onlyActive: true,
                applyRecordedRenderMetadata: true);
        }
    }

    private static void ApplyReplayPose(Entity entity, DirectorReplayActorSample sample)
    {
        ApplyReplayPosition(
            entity,
            new DirectorReplayActorPosition(sample.X, sample.Y, sample.Z, sample.Dimension));
        entity.Pos.Yaw = sample.Yaw;
        entity.Pos.Pitch = sample.Pitch;
        // Players never roll their body. A recorded roll comes from a seat (Ricochet push and
        // towed guns copy the gun's tilt into the pusher) and laid the replay player on the ground.
        entity.Pos.Roll = entity is EntityPlayer ? 0f : sample.Roll;
        entity.Pos.HeadYaw = ReplayHeadYaw(entity, sample);
        entity.Pos.HeadPitch = ReplayHeadPitch(entity, sample);
        entity.Pos.Motion.Set(sample.MotionX, sample.MotionY, sample.MotionZ);
        // The hurt flash is client-tick state that ghosts never recompute, so
        // drive the rendered tint from the recorded sample. White = no tint.
        entity.RenderColor = sample.HasRenderColor ? sample.RenderColor : unchecked((int)0xFFFFFFFF);
        if (!sample.HasRenderState)
        {
            return;
        }

        entity.OnGround = sample.OnGround;
        entity.FeetInLiquid = sample.FeetInLiquid;
        entity.Swimming = sample.Swimming;
        entity.ClimbingOnFace = string.IsNullOrWhiteSpace(sample.ClimbingOnFace)
            ? null
            : BlockFacing.FromCode(sample.ClimbingOnFace);
        entity.LocalEyePos.Set(sample.LocalEyePosX, sample.LocalEyePosY, sample.LocalEyePosZ);
        entity.SelectionBox.Y2 = sample.SelectionBoxY2;
        entity.OriginSelectionBox.Y2 = sample.SelectionBoxY2;
        entity.CollisionBox.Y2 = sample.CollisionBoxY2;
        entity.OriginCollisionBox.Y2 = sample.CollisionBoxY2;
    }

    private bool TryPrepareReplayPlayerSkinTexture(EntityPlayer player)
    {
        EntityPlayer? previous = ReplayPlayerInventoryContext.Current;
        ReplayPlayerInventoryContext.Current = player;
        try
        {
            _ = player.GetTextureSource();
            return ReplayClothingTextureGuard.AreTextureSpacesAllocated(
                player.Properties?.Client?.Behaviors);
        }
        catch (Exception exception)
        {
            capi.Logger.Debug(
                "VS Director: replay player skin texture could not be prepared: {0}",
                exception.GetBaseException().Message);
            return false;
        }
        finally
        {
            ReplayPlayerInventoryContext.Current = previous;
        }
    }

    private static void ApplyReplayPosition(
        Entity entity,
        DirectorReplayActorPosition position)
    {
        entity.Pos.SetPos(position.X, position.Y, position.Z);
        entity.Pos.Dimension = position.Dimension;
    }

    private static void ResetReplayAnimations(ActorBinding binding, IAnimationManager manager)
    {
        StopAllAnimationsImmediately(manager);

        ResetReplayAnimationTracking(binding);
    }

    private static void ResetReplayAnimationTracking(ActorBinding binding)
    {
        binding.ExplicitReplayAnimations.Clear();
        binding.LastAnimations.Clear();
    }

    private static void StopAllAnimationsImmediately(IAnimationManager? manager)
    {
        if (manager is null)
        {
            return;
        }
        manager.StopAllAnimations();
        manager.ActiveAnimationsByAnimCode.Clear();
        if (manager.Animator?.Animations is not { } runningAnimations)
        {
            return;
        }
        foreach (RunningAnimation running in runningAnimations)
        {
            if (running.Running || running.Active)
            {
                running.Stop();
            }
        }
    }

    private static void StopAnimationImmediately(IAnimationManager manager, string animationCode)
    {
        if (string.IsNullOrWhiteSpace(animationCode))
        {
            return;
        }
        manager.ActiveAnimationsByAnimCode.Remove(animationCode);
        if (manager.Animator?.Animations is not { } runningAnimations)
        {
            return;
        }
        foreach (RunningAnimation running in runningAnimations)
        {
            if (string.Equals(running.Animation?.Code, animationCode, StringComparison.OrdinalIgnoreCase)
                || string.Equals(running.meta?.Animation, animationCode, StringComparison.OrdinalIgnoreCase)
                || string.Equals(running.meta?.Code, animationCode, StringComparison.OrdinalIgnoreCase))
            {
                running.Stop();
            }
        }
    }

    private void RunReplayPlayerAnimationTick(EntityPlayer player, DirectorReplayActorSample sample)
    {
        bool savedShadowPass = player.selfNowShadowPass;
        try
        {
            // The local first-person player deliberately keeps idle active
            // alongside locomotion. A replay ghost must be evaluated with the
            // same observer semantics as a remote third-person player.
            player.selfNowShadowPass = true;
            player.OnGameTick(0f);
        }
        catch (Exception exception)
        {
            capi.Logger.Debug(
                "VS Director: replay player animation tick for entity {0} failed: {1}",
                player.EntityId,
                exception.Message);
        }
        finally
        {
            player.selfNowShadowPass = savedShadowPass;
            ApplyReplayPose(player, sample);
            player.BodyYaw = ReplayBodyYaw(player, sample);
            if (sample.HasAgentState)
            {
                player.BodyYawServer = sample.HasThirdPersonPose
                    ? NonZeroPlayerBodyYaw(player.BodyYaw)
                    : sample.BodyYawServer;
            }
            player.WalkYaw = sample.HasPlayerState ? sample.WalkYaw : sample.BodyYaw;
            player.WalkPitch = sample.HasPlayerState ? sample.WalkPitch : 0f;
        }
    }

    private static float ReplayBodyYaw(Entity entity, DirectorReplayActorSample sample)
        => entity is EntityPlayer && sample.HasThirdPersonPose
            ? sample.ThirdPersonBodyYaw
            : sample.BodyYaw;

    private static float ReplayHeadYaw(Entity entity, DirectorReplayActorSample sample)
        => entity is EntityPlayer && sample.HasThirdPersonPose
            ? sample.ThirdPersonHeadYaw
            : sample.HeadYaw;

    private static float ReplayHeadPitch(Entity entity, DirectorReplayActorSample sample)
        => entity is EntityPlayer && sample.HasThirdPersonPose
            ? sample.ThirdPersonHeadPitch
            : sample.HeadPitch;

    private static float NonZeroPlayerBodyYaw(float bodyYaw)
        => Math.Abs(bodyYaw) < 0.000001f ? 0.000001f : bodyYaw;

    private static void SyncReplayPlayerAnimations(
        ActorBinding binding,
        EntityPlayer player,
        IAnimationManager animationManager,
        DirectorReplayActorSample sample)
    {
        HashSet<string> desiredExplicitKeys = binding.DesiredExplicitAnimationKeys;
        desiredExplicitKeys.Clear();
        foreach (DirectorReplayAnimationSample state in sample.AnimationStates)
        {
            if (IsControlDrivenAnimation(player, state))
            {
                continue;
            }

            desiredExplicitKeys.Add(
                FindActiveAnimationKey(animationManager, state)
                ?? AnimationManagerKey(player, state));
        }

        List<string> keysToStop = binding.AnimationKeysToStop;
        keysToStop.Clear();
        // Full-state restore, seek and visibility changes can clear our tracking
        // set while leaving manager layers alive. Reconcile the actual manager,
        // including deserialized one-shot/aim layers, against this sample.
        foreach (string code in animationManager.ActiveAnimationsByAnimCode.Keys)
        {
            if (desiredExplicitKeys.Contains(code)
                || IsReplayTriggered(animationManager.ActiveAnimationsByAnimCode[code]))
            {
                continue;
            }

            keysToStop.Add(code);
        }
        foreach (string code in keysToStop)
        {
            StopAnimationImmediately(animationManager, code);
            binding.ExplicitReplayAnimations.Remove(code);
        }

        // Fading layers need not be in the active dictionary. Replay time may
        // be paused, so an absent explicit action must not wait for ease-out.
        if (animationManager.Animator?.Animations is { } runningAnimations)
            foreach (RunningAnimation running in runningAnimations)
            {
                if ((!running.Active && !running.Running) || IsReplayTriggered(running.meta)) continue;
                bool recorded = sample.AnimationStates.Any(state => !IsControlDrivenAnimation(player, state)
                    && (string.Equals(AnimationStateKey(state), running.Animation?.Code, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(AnimationStateKey(state), running.meta?.Animation, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(state.Code, running.meta?.Code, StringComparison.OrdinalIgnoreCase)));
                if (!recorded) running.Stop();
            }

        foreach (DirectorReplayAnimationSample state in sample.AnimationStates)
        {
            if (IsControlDrivenAnimation(player, state))
            {
                continue;
            }

            string? expectedKey = FindActiveAnimationKey(animationManager, state);
            if (expectedKey is not null)
            {
                binding.ExplicitReplayAnimations.Add(expectedKey);
                continue;
            }

            string? activeKey = StartReplayAnimation(player, animationManager, state);
            if (activeKey is not null)
            {
                binding.ExplicitReplayAnimations.Add(activeKey);
            }
        }

        binding.LastAnimations.Clear();
        binding.LastAnimations.AddRange(sample.Animations);
    }

    private static void SyncExactReplayAnimations(
        ActorBinding binding,
        Entity entity,
        IAnimationManager animationManager,
        DirectorReplayActorSample sample)
    {
        if (sample.AnimationStates.Count == 0)
        {
            SyncLegacyReplayAnimations(binding, animationManager, sample.Animations);
            return;
        }

        List<DirectorReplayAnimationSample> desiredStates = binding.DesiredAnimationStates;
        desiredStates.Clear();
        foreach (DirectorReplayAnimationSample state in sample.AnimationStates)
        {
            if (!ShouldStopSwimmingAnimation(entity, sample, state))
            {
                desiredStates.Add(state);
            }
        }

        List<string> keysToStop = binding.AnimationKeysToStop;
        keysToStop.Clear();
        foreach (string activeKey in animationManager.ActiveAnimationsByAnimCode.Keys)
        {
            bool matched = false;
            foreach (DirectorReplayAnimationSample state in desiredStates)
            {
                if (ActiveAnimationMatches(animationManager, activeKey, state))
                {
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                keysToStop.Add(activeKey);
            }
        }
        foreach (string activeKey in keysToStop)
        {
            StopAnimationImmediately(animationManager, activeKey);
        }

        StopExitedSwimmingAnimations(entity, animationManager, sample);
        binding.ExplicitReplayAnimations.Clear();
        foreach (DirectorReplayAnimationSample state in desiredStates)
        {
            string? expectedKey = FindActiveAnimationKey(animationManager, state);
            if (expectedKey is not null)
            {
                binding.ExplicitReplayAnimations.Add(expectedKey);
                continue;
            }

            string? activeKey = StartReplayAnimation(entity, animationManager, state);
            if (activeKey is not null)
            {
                binding.ExplicitReplayAnimations.Add(activeKey);
            }
        }

        binding.LastAnimations.Clear();
        foreach (DirectorReplayAnimationSample state in desiredStates)
        {
            binding.LastAnimations.Add(state.Code);
        }
    }

    private static bool ShouldStopSwimmingAnimation(
        Entity entity,
        DirectorReplayActorSample sample,
        DirectorReplayAnimationSample state)
        => sample.HasRenderState
            && !sample.Swimming
            && entity.Properties?.Habitat != EnumHabitat.Underwater
            && (IsSwimmingAnimationCode(state.Code) || IsSwimmingAnimationCode(state.StateCode));

    private static void StopExitedSwimmingAnimations(
        Entity entity,
        IAnimationManager animationManager,
        DirectorReplayActorSample sample)
    {
        if (!sample.HasRenderState
            || sample.Swimming
            || entity.Properties?.Habitat == EnumHabitat.Underwater
            || animationManager.Animator?.Animations is not { } runningAnimations)
        {
            return;
        }

        foreach (RunningAnimation running in runningAnimations)
        {
            if ((running.Running || running.Active)
                && (IsSwimmingAnimationCode(running.Animation?.Code)
                    || IsSwimmingAnimationCode(running.meta?.Code)
                    || IsSwimmingAnimationCode(running.meta?.Animation)))
            {
                running.Stop();
            }
        }
    }

    private static bool IsSwimmingAnimationCode(string? code)
        => !string.IsNullOrWhiteSpace(code)
            && code.Contains("swim", StringComparison.OrdinalIgnoreCase);

    private static void SyncLegacyReplayAnimations(
        ActorBinding binding,
        IAnimationManager animationManager,
        IReadOnlyList<string> animations)
    {
        bool changed = animations.Count != binding.LastAnimations.Count
            || !animations.SequenceEqual(binding.LastAnimations, StringComparer.OrdinalIgnoreCase);
        if (!changed)
        {
            return;
        }

        StopAllAnimationsImmediately(animationManager);
        binding.LastAnimations.Clear();
        binding.LastAnimations.AddRange(animations);
        foreach (string animation in animations)
        {
            DirectorReplayAnimationFilters.WithoutFilters(
                animationManager,
                () => animationManager.StartAnimation(animation));
        }
    }

    // Replay ghosts are always alive, so animations triggered by the Dead activity
    // (player "die") never fire on their own; replay them like any recorded action.
    private static bool IsControlDrivenAnimation(Entity entity, DirectorReplayAnimationSample state)
        => IsReplayTriggered(FindAnimationMetadata(entity, state));

    private static bool IsReplayTriggered(AnimationMetaData? metadata)
        => metadata?.TriggeredBy is { } trigger
            && !(trigger.OnControls?.Contains(EnumEntityActivity.Dead) ?? false)
            && !IsModPoseAnimation(metadata.Code);

    /// <summary>
    /// Downed mod poses are tied to Idle/Move controls but only allowed while the entity is
    /// downed. Left to the control system, a replay player keeps (or never gets) them depending on
    /// stale watched attributes, so replay starts and stops them exactly as recorded.
    /// </summary>
    private static bool IsModPoseAnimation(string? code)
        => code is not null && (code.Equals("downedprone", StringComparison.OrdinalIgnoreCase)
            || code.Equals("pronecrawl", StringComparison.OrdinalIgnoreCase)
            || code.Equals("deathprone", StringComparison.OrdinalIgnoreCase)
            || code.Equals("dragged", StringComparison.OrdinalIgnoreCase)
            || code.Equals("dragging", StringComparison.OrdinalIgnoreCase)
            || code.Equals("draggingidle", StringComparison.OrdinalIgnoreCase)
            || code.Equals("execute", StringComparison.OrdinalIgnoreCase));

    private static readonly string[] DownedStateAttributes =
        { "downed", "downeddied", "executing", "beingexecuted", "dragged", "dragging", "carried", "carrying", "stowed",
          // Dead mod: deadBodyHidden hides the whole player body while the corpse stands in for it.
          "deadBodyHidden", "deadPending", "deadstowed", "deadhanging", "deaddragging", "deaddying" };

    /// <summary>
    /// The Downed mod vetoes walk/idle while these watched attributes say "downed". A replay
    /// player copies them from the first recorded state, so one downed at the start stayed prone
    /// for the whole replay. Replay animations come from the recording, so clear them.
    /// </summary>
    private static void ClearDownedState(Entity entity, DirectorReplayActorSample? sample = null)
    {
        if (entity.EntityId >= 0) return; // replay copies only, never a live entity
        // A player recorded dead keeps Alive=false from its initial state; renderers and mods skip
        // dead players. Follow the recorded pose instead.
        bool recordedDead = sample?.Animations?.Any(code => code is "die" or "deathprone") == true;
        if (entity.Alive == recordedDead) entity.Alive = !recordedDead;
        foreach (string key in DownedStateAttributes)
        {
            if (entity.WatchedAttributes.GetBool(key)) entity.WatchedAttributes.SetBool(key, false);
        }
    }

    private static bool ShouldApplyRecordedAnimationRenderMetadata(Entity entity)
        => entity is not EntityPlayer;

    private static string? StartReplayAnimation(
        Entity entity,
        IAnimationManager animationManager,
        DirectorReplayAnimationSample state)
    {
        bool applyRecordedRenderMetadata = ShouldApplyRecordedAnimationRenderMetadata(entity);
        AnimationMetaData? metadata = FindAnimationMetadata(entity, state);
        if (metadata is not null)
        {
            AnimationMetaData replayMetadata = metadata.Clone();
            replayMetadata.AnimationSpeed = float.IsFinite(state.AnimationSpeed)
                ? state.AnimationSpeed
                : replayMetadata.AnimationSpeed;
            if (applyRecordedRenderMetadata)
            {
                ApplyRecordedAnimationMetadata(replayMetadata, state);
            }
            try
            {
                DirectorReplayAnimationFilters.WithoutFilters(
                    animationManager,
                    () => animationManager.StartAnimation(replayMetadata));
                return replayMetadata.Animation;
            }
            catch (Exception)
            {
                return null;
            }
        }

        string stateKey = AnimationStateKey(state);
        if (stateKey.Length == 0 || animationManager.Animator is null)
        {
            return null;
        }

        AnimationMetaData fallback = new()
        {
            Code = string.IsNullOrWhiteSpace(state.Code) ? stateKey : state.Code,
            Animation = stateKey,
            AnimationSpeed = float.IsFinite(state.AnimationSpeed) ? state.AnimationSpeed : 1f
        };
        if (applyRecordedRenderMetadata)
        {
            ApplyRecordedAnimationMetadata(fallback, state);
        }
        try
        {
            return DirectorReplayAnimationFilters.WithoutFilters(
                animationManager,
                () => animationManager.TryStartAnimation(fallback)) ? stateKey : null;
        }
        catch (Exception)
        {
            // Some entity renderers create their animator one frame after the
            // replay ghost. The next playback frame will retry once it exists.
            return null;
        }
    }

    private static void ApplyRecordedAnimationMetadata(
        AnimationMetaData metadata,
        DirectorReplayAnimationSample state)
    {
        metadata.Weight = float.IsFinite(state.Weight) ? Math.Max(0f, state.Weight) : metadata.Weight;
        metadata.EaseInSpeed = float.IsFinite(state.EaseInSpeed)
            ? Math.Max(0f, state.EaseInSpeed)
            : metadata.EaseInSpeed;
        metadata.EaseOutSpeed = float.IsFinite(state.EaseOutSpeed)
            ? Math.Max(0f, state.EaseOutSpeed)
            : metadata.EaseOutSpeed;
        if (Enum.IsDefined(typeof(EnumAnimationBlendMode), state.BlendMode))
        {
            metadata.BlendMode = (EnumAnimationBlendMode)state.BlendMode;
        }
        metadata.ElementWeight = state.ElementWeights is null
            ? new Dictionary<string, float>()
            : new Dictionary<string, float>(state.ElementWeights, StringComparer.OrdinalIgnoreCase);
        metadata.ElementBlendMode = state.ElementBlendModes is null
            ? new Dictionary<string, EnumAnimationBlendMode>(StringComparer.OrdinalIgnoreCase)
            : state.ElementBlendModes
                .Where(item => Enum.IsDefined(typeof(EnumAnimationBlendMode), item.Value))
                .ToDictionary(
                    item => item.Key,
                    item => (EnumAnimationBlendMode)item.Value,
                    StringComparer.OrdinalIgnoreCase);
    }

    private static void ApplyRecordedAnimationMetadataInPlace(
        AnimationMetaData metadata,
        DirectorReplayAnimationSample state)
    {
        metadata.Weight = float.IsFinite(state.Weight) ? Math.Max(0f, state.Weight) : metadata.Weight;
        metadata.EaseInSpeed = float.IsFinite(state.EaseInSpeed)
            ? Math.Max(0f, state.EaseInSpeed)
            : metadata.EaseInSpeed;
        metadata.EaseOutSpeed = float.IsFinite(state.EaseOutSpeed)
            ? Math.Max(0f, state.EaseOutSpeed)
            : metadata.EaseOutSpeed;
        if (Enum.IsDefined(typeof(EnumAnimationBlendMode), state.BlendMode))
        {
            metadata.BlendMode = (EnumAnimationBlendMode)state.BlendMode;
        }

        metadata.ElementWeight ??= new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        metadata.ElementWeight.Clear();
        if (state.ElementWeights is not null)
        {
            foreach ((string key, float value) in state.ElementWeights)
            {
                metadata.ElementWeight[key] = value;
            }
        }

        metadata.ElementBlendMode ??=
            new Dictionary<string, EnumAnimationBlendMode>(StringComparer.OrdinalIgnoreCase);
        metadata.ElementBlendMode.Clear();
        if (state.ElementBlendModes is null)
        {
            return;
        }
        foreach ((string key, int value) in state.ElementBlendModes)
        {
            if (Enum.IsDefined(typeof(EnumAnimationBlendMode), value))
            {
                metadata.ElementBlendMode[key] = (EnumAnimationBlendMode)value;
            }
        }
    }

    private static AnimationMetaData? FindAnimationMetadata(
        Entity entity,
        DirectorReplayAnimationSample state)
    {
        string code = state.Code?.Trim() ?? string.Empty;
        string stateKey = AnimationStateKey(state);
        AnimationMetaData[]? animations = entity.Properties?.Client?.Animations;
        AnimationMetaData? exact = animations?.FirstOrDefault(metadata =>
            metadata is not null
            && string.Equals(metadata.Animation, stateKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(metadata.Code, code, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        if (code.Length > 0
            && entity.Properties?.Client?.AnimationsByMetaCode?.TryGetValue(code, out AnimationMetaData? byCode) == true
            && (stateKey.Length == 0
                || string.Equals(byCode.Animation, stateKey, StringComparison.OrdinalIgnoreCase)))
        {
            return byCode;
        }

        AnimationMetaData? byAnimation = animations?.FirstOrDefault(metadata =>
            metadata is not null
            && string.Equals(metadata.Animation, stateKey, StringComparison.OrdinalIgnoreCase));
        if (byAnimation is not null)
        {
            return byAnimation;
        }

        return code.Length > 0
            && entity.Properties?.Client?.AnimationsByMetaCode?.TryGetValue(code, out byCode) == true
                ? byCode
                : animations?.FirstOrDefault(metadata => metadata is not null
                    && string.Equals(metadata.Code, code, StringComparison.OrdinalIgnoreCase));
    }

    private static string AnimationStateKey(DirectorReplayAnimationSample state)
        => string.IsNullOrWhiteSpace(state.StateCode)
            ? state.Code?.Trim() ?? string.Empty
            : state.StateCode.Trim();

    private static string AnimationManagerKey(Entity entity, DirectorReplayAnimationSample state)
    {
        AnimationMetaData? metadata = FindAnimationMetadata(entity, state);
        return string.IsNullOrWhiteSpace(metadata?.Animation)
            ? AnimationStateKey(state)
            : metadata.Animation.Trim();
    }

    private static string? FindActiveAnimationKey(
        IAnimationManager manager,
        DirectorReplayAnimationSample state)
    {
        foreach (string activeKey in manager.ActiveAnimationsByAnimCode.Keys)
        {
            if (ActiveAnimationMatches(manager, activeKey, state))
            {
                return activeKey;
            }
        }
        return null;
    }

    private static bool ActiveAnimationMatches(
        IAnimationManager manager,
        string activeKey,
        DirectorReplayAnimationSample state)
    {
        string code = state.Code?.Trim() ?? string.Empty;
        string stateKey = AnimationStateKey(state);
        if (!manager.ActiveAnimationsByAnimCode.TryGetValue(activeKey, out AnimationMetaData? metadata)
            || metadata is null)
        {
            return string.Equals(activeKey, stateKey, StringComparison.OrdinalIgnoreCase)
                || (code.Length > 0 && string.Equals(activeKey, code, StringComparison.OrdinalIgnoreCase));
        }

        bool animationMatches = stateKey.Length == 0
            || string.Equals(activeKey, stateKey, StringComparison.OrdinalIgnoreCase)
            || string.Equals(metadata.Animation, stateKey, StringComparison.OrdinalIgnoreCase)
            || (code.Length > 0
                && string.Equals(stateKey, code, StringComparison.OrdinalIgnoreCase)
                && string.Equals(metadata.Code, code, StringComparison.OrdinalIgnoreCase));
        bool metadataMatches = code.Length == 0
            || string.IsNullOrWhiteSpace(metadata.Code)
            || string.Equals(metadata.Code, code, StringComparison.OrdinalIgnoreCase);
        return animationMatches && metadataMatches;
    }

    private void ApplyReplayHandItems(
        ActorBinding binding,
        DirectorReplayActorSample sample,
        bool showHeldItems)
    {
        byte[] rightHandItem = showHeldItems ? sample.RightHandItem : Array.Empty<byte>();
        byte[] leftHandItem = showHeldItems ? sample.LeftHandItem : Array.Empty<byte>();
        if (!ItemDataEquals(binding.LastRightHandItemData, rightHandItem))
        {
            binding.RightHandSlot.Set(ResolveReplayHandItem(binding, rightHandItem));
            binding.LastRightHandItemData = rightHandItem;
        }
        if (!ItemDataEquals(binding.LastLeftHandItemData, leftHandItem))
        {
            binding.LeftHandSlot.Set(ResolveReplayHandItem(binding, leftHandItem));
            binding.LastLeftHandItemData = leftHandItem;
        }
    }

    private void PrepareReplayHandItems(ActorBinding binding)
    {
        int equipmentSlots = binding.Track.EquipmentSlotCapacity;
        int backpackSlots = binding.Track.BackpackSlotCapacity;
        foreach (DirectorReplayActorSample sample in binding.Track.Samples.IsPaged
            ? binding.Track.Samples.Take(1) : binding.Track.Samples)
        {
            if (!sample.HasPlayerState)
            {
                continue;
            }

            sample.RightHandItem = CacheReplayHandItem(binding, sample.RightHandItem);
            sample.LeftHandItem = CacheReplayHandItem(binding, sample.LeftHandItem);
            equipmentSlots = Math.Max(equipmentSlots, sample.EquipmentItems.Count);
            backpackSlots = Math.Max(backpackSlots, sample.BackpackItems.Count);
            CacheReplayInventory(binding, sample.EquipmentItems);
            CacheReplayInventory(binding, sample.BackpackItems);
        }

        if (binding.Entity is not EntityPlayer)
        {
            return;
        }

        // Older recordings can have no serialized equipment lists at all.
        // The player renderer treats a missing character inventory as a signal
        // to skip its entire clothing tessellation path, so replay players
        // must always expose the vanilla inventory shape even when every slot
        // is empty. Preserve larger modded inventories recorded by newer files.
        equipmentSlots = Math.Max(DefaultReplayEquipmentSlots, equipmentSlots);
        backpackSlots = Math.Max(DefaultReplayBackpackSlots, backpackSlots);
        binding.ReplayEquipmentInventory = new InventoryGeneric(
            equipmentSlots,
            "character",
            "vsdirector-replay-" + binding.Entity.EntityId,
            capi);
        binding.ReplayBackpackInventory = new InventoryGeneric(
            backpackSlots,
            "backpack",
            "vsdirector-replay-" + binding.Entity.EntityId,
            capi);
    }

    private bool ApplyReplayEquipment(
        ActorBinding binding,
        DirectorReplayActorSample sample,
        bool showEquipment)
    {
        IReadOnlyList<byte[]> equipment = showEquipment
            ? sample.EquipmentItems
            : Array.Empty<byte[]>();
        IReadOnlyList<byte[]> backpack = showEquipment
            ? sample.BackpackItems
            : Array.Empty<byte[]>();
        bool changed = ApplyReplayInventory(
            binding,
            binding.ReplayEquipmentInventory,
            equipment,
            binding.LastEquipmentItemData);
        return ApplyReplayInventory(
                binding,
                binding.ReplayBackpackInventory,
                backpack,
                binding.LastBackpackItemData)
            || changed;
    }

    private bool ApplyReplayInventory(
        ActorBinding binding,
        InventoryGeneric? inventory,
        IReadOnlyList<byte[]> items,
        List<byte[]?> lastItems)
    {
        if (inventory is null)
        {
            return false;
        }

        while (lastItems.Count < inventory.Count)
        {
            lastItems.Add(null);
        }

        bool changed = false;
        for (int index = 0; index < inventory.Count; index++)
        {
            byte[] data = index < items.Count ? items[index] : Array.Empty<byte>();
            if (ItemDataEquals(lastItems[index], data))
            {
                continue;
            }

            inventory[index].Itemstack = ResolveReplayHandItem(binding, data)?.Clone();
            lastItems[index] = data;
            changed = true;
        }
        return changed;
    }

    private void CacheReplayInventory(ActorBinding binding, List<byte[]> items)
    {
        for (int index = 0; index < items.Count; index++)
        {
            items[index] = CacheReplayHandItem(binding, items[index]);
        }
    }

    private byte[] CacheReplayHandItem(ActorBinding binding, byte[]? data)
    {
        if (data is not { Length: > 0 })
        {
            return Array.Empty<byte>();
        }

        if (binding.HandItemSnapshots.TryGetValue(data, out ReplayHandItemSnapshot? existing))
        {
            return existing.Data;
        }

        ReplayHandItemSnapshot snapshot = new(data, DeserializeItemStack(data));
        binding.HandItemSnapshots.Add(data, snapshot);
        return snapshot.Data;
    }

    private ItemStack? ResolveReplayHandItem(ActorBinding binding, byte[]? data)
    {
        if (data is not { Length: > 0 })
        {
            return null;
        }

        return binding.HandItemSnapshots.TryGetValue(data, out ReplayHandItemSnapshot? snapshot)
            ? snapshot.Stack
            : DeserializeItemStack(data);
    }

    private static bool ItemDataEquals(byte[]? left, byte[]? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        ReadOnlySpan<byte> leftData = left ?? Array.Empty<byte>();
        ReadOnlySpan<byte> rightData = right ?? Array.Empty<byte>();
        return leftData.SequenceEqual(rightData);
    }

    private ItemStack? DeserializeItemStack(byte[]? data)
    {
        if (data is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            return DirectorGameCompatibility.Item(data, capi.World);
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: replay hand item could not be restored: {0}", exception.Message);
            return null;
        }
    }

    private static EnumHandInteract NormalizeHandUse(int value)
        => Enum.IsDefined(typeof(EnumHandInteract), value)
            ? (EnumHandInteract)value
            : EnumHandInteract.None;

    private static void ApplyRecordedAnimationState(
        IAnimationManager? manager,
        IReadOnlyList<DirectorReplayAnimationSample> states,
        bool recalculatePose,
        bool onlyActive = false,
        float advanceSeconds = 0f,
        bool applyRecordedRenderMetadata = true)
    {
        if (manager?.Animator is null)
        {
            return;
        }

        float poseDeltaSeconds = 0f;
        if (recalculatePose)
        {
            float dt = float.IsFinite(advanceSeconds)
                ? Math.Max(0f, advanceSeconds)
                : 0f;
            poseDeltaSeconds = DirectorReplayPlaybackPolicy.ResolveAnimatorPoseDelta(
                states.Count > 0,
                dt);
            manager.HeadController?.OnFrame(dt);
            bool needsRegistration = false;
            foreach (DirectorReplayAnimationSample state in states)
            {
                string? stateCode = FindActiveAnimationKey(manager, state);
                RunningAnimation? running = stateCode is null
                    ? null
                    : TryGetRunningAnimation(manager, stateCode);
                if (stateCode is not null
                    && (running is null || (!running.Active && !running.Running)))
                {
                    needsRegistration = true;
                    break;
                }
            }
            if (needsRegistration)
            {
                // StartAnimation updates the manager dictionary first. Register
                // a newly active RunningAnimation before restoring its frame.
                manager.Animator.OnFrame(manager.ActiveAnimationsByAnimCode, 0f);
            }
        }

        foreach (DirectorReplayAnimationSample state in states)
        {
            string? stateCode = FindActiveAnimationKey(manager, state);
            if (stateCode is null)
            {
                if (onlyActive)
                {
                    continue;
                }
                stateCode = AnimationStateKey(state);
            }
            RunningAnimation? running = TryGetRunningAnimation(manager, stateCode);
            if (running?.Animation is null)
            {
                continue;
            }

            int frameCount = Math.Max(1, running.Animation.QuantityFrames - 1);
            // Server-recording slices carry time-based frames that run past the end of
            // looping animations; wrap those instead of freezing on the last frame.
            running.CurrentFrame = state.RecordedFrame is float recordedFrame
                ? (recordedFrame > frameCount && running.Animation.OnAnimationEnd == EnumEntityAnimationEndHandling.Repeat
                    ? recordedFrame % frameCount
                    : Math.Clamp(recordedFrame, 0f, frameCount))
                : Math.Clamp(state.Progress, 0f, 1f) * frameCount;
            running.EasingFactor = Math.Clamp(state.EasingFactor, 0f, 1f);
            running.BlendedWeight = Math.Max(0f, state.BlendedWeight);
            // Keep the layer evaluable until matrices are calculated below.
            // Do not mark a newly started layer active during the state-only
            // pass: AnimatorBase uses the false-to-true transition to add it
            // to its private active-or-running list. Skipping that transition
            // leaves ActiveAnimationsByAnimCode populated but produces the
            // default pose for every animation.
            running.Iterations = 0;
            if (recalculatePose)
            {
                running.Active = true;
                running.Running = true;
            }
            if (running.meta is not null)
            {
                AnimationMetaData replayMetadata = onlyActive
                    ? running.meta
                    : running.meta.Clone();
                if (float.IsFinite(state.AnimationSpeed))
                {
                    replayMetadata.AnimationSpeed = state.AnimationSpeed;
                }
                // Player replay always renders through TpAnimManager. Its
                // local metadata owns the full-body bone masks and blend
                // modes; recorded first-person variants may only restore
                // frame timing, never replace that render configuration.
                if (applyRecordedRenderMetadata && onlyActive)
                {
                    ApplyRecordedAnimationMetadataInPlace(replayMetadata, state);
                }
                else if (applyRecordedRenderMetadata)
                {
                    ApplyRecordedAnimationMetadata(replayMetadata, state);
                }
                running.meta = replayMetadata;
                if (manager.ActiveAnimationsByAnimCode.ContainsKey(stateCode))
                {
                    manager.ActiveAnimationsByAnimCode[stateCode] = replayMetadata;
                }
            }
        }

        if (recalculatePose)
        {
            manager.Animator.OnFrame(
                manager.ActiveAnimationsByAnimCode,
                poseDeltaSeconds);

            foreach (DirectorReplayAnimationSample state in states)
            {
                string? stateCode = FindActiveAnimationKey(manager, state);
                if (stateCode is null)
                {
                    continue;
                }
                RunningAnimation? running = TryGetRunningAnimation(manager, stateCode);
                if (running is null)
                {
                    continue;
                }

                running.Iterations = state.Iterations;
                running.Active = state.IsActive;
                running.Running = state.IsRunning;
                running.NowPlaying = state.NowPlaying;
                running.ShouldRewind = state.ShouldRewind;
                running.ShouldPlayTillEnd = state.ShouldPlayTillEnd;
                running.EasingFactor = Math.Clamp(state.EasingFactor, 0f, 1f);
                running.BlendedWeight = Math.Max(0f, state.BlendedWeight);
            }
        }
    }

    private byte[] TrySerializeEntity(
        Entity entity,
        long entityId,
        bool useThirdPersonPlayerAnimations = false)
    {
        try
        {
            return DirectorReplaySerialization.SerializeEntity(
                entity,
                entityId,
                useThirdPersonPlayerAnimations);
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: entity {0} state could not be serialized: {1}", entity.EntityId, exception.Message);
            return Array.Empty<byte>();
        }
    }

    private bool CanCaptureEvent(DirectorReplayDocument document)
        => !recordingPaused
            && ReferenceEquals(recording, document)
            && document.BlockEvents.Count + document.ParticleEvents.Count + document.SoundEvents.Count
            < config.ReplayMaxWorldEvents;

    private static bool UsesDeterministicParticleTimeline(Playback active)
        => active.Document.ParticleCaptureVersion >= DirectorReplayDocument.CurrentParticleCaptureVersion;

    private const double CreatureSampleSpacing = 0.1d;

    private static bool ThinCreatureSample(DirectorReplayActorTrack track, DirectorReplayActorSample sample)
    {
        if (track.PlayerUid.Length > 0 || sample.HasPlayerState || track.Samples.Count < 2)
        {
            return false;
        }
        DirectorReplayActorSample last = track.Samples[^1], before = track.Samples[^2];
        if (last.TimeSeconds - before.TimeSeconds >= CreatureSampleSpacing - TimeEpsilon
            || sample.TimeSeconds - last.TimeSeconds > CreatureSampleSpacing)
        {
            return false;
        }
        // Keep the moment an animation starts or stops, and any visible state change.
        return SameAnimationSet(last, sample) && SameAnimationSet(before, last)
            && last.OnGround == sample.OnGround
            && ItemDataEquals(last.RightHandItem, sample.RightHandItem)
            && ItemDataEquals(last.LeftHandItem, sample.LeftHandItem);
    }

    private static bool SameAnimationSet(DirectorReplayActorSample a, DirectorReplayActorSample b)
    {
        if (a.AnimationStates.Count != b.AnimationStates.Count || a.Animations.Count != b.Animations.Count)
        {
            return false;
        }
        for (int i = 0; i < a.AnimationStates.Count; i++)
        {
            if (!string.Equals(a.AnimationStates[i]?.Code, b.AnimationStates[i]?.Code, StringComparison.Ordinal)
                || a.AnimationStates[i]?.Iterations != b.AnimationStates[i]?.Iterations)
            {
                return false;
            }
        }
        return a.Animations.SequenceEqual(b.Animations, StringComparer.Ordinal);
    }

    private static void AddOrReplaceSample(
        DirectorReplayActorTrack track,
        DirectorReplayActorSample sample)
    {
        if (track.Samples.Count > 0 && sample.HasPlayerState)
        {
            DirectorReplayActorSample previous = track.Samples[^1];
            if (ItemDataEquals(previous.RightHandItem, sample.RightHandItem))
            {
                sample.RightHandItem = previous.RightHandItem;
            }
            if (ItemDataEquals(previous.LeftHandItem, sample.LeftHandItem))
            {
                sample.LeftHandItem = previous.LeftHandItem;
            }
        }

        if (track.Samples.Count > 0
            && Math.Abs(track.Samples[^1].TimeSeconds - sample.TimeSeconds) <= TimeEpsilon)
        {
            track.Samples[^1] = sample;
        }
        else if (ThinCreatureSample(track, sample))
        {
            // Mobs and items keep about ten samples a second: the newest sample slides
            // forward until it is a tenth of a second past the one before. Playback blends
            // positions and animation frames between samples, so this does not show.
            track.Samples[^1] = sample;
        }
        else
        {
            track.Samples.Add(sample);
        }
    }

    private void SetApplyingReplayState(bool applying)
    {
        applyingReplayState = applying;
    }

    internal void MaintainSingleplayerWorldSuspension()
    {
        if (singleplayerWorldSuspension.Maintain())
        {
            return;
        }

        capi.Logger.Warning(
            "VS Director: replay playback stopped because the world was opened to multiplayer.");
        StopPlayback();
    }

    // The integrated server also suspends its network and chunk threads. Open
    // the server only while the client is missing data for the current selection.
    internal bool CanStreamReplayTerrain(DirectorReplayPreloadPlan? plan, bool remoteWarmup)
    {
        if (!singleplayerWorldSuspension.IsActive)
        {
            nextTerrainCheckMs = 0;
            lastMissingTerrainColumns = -1;
            terrainTimedOut = waitingForTerrain = false;
            return true;
        }

        long now = Environment.TickCount64;
        if (now >= nextTerrainCheckMs || plan is null)
        {
            nextTerrainCheckMs = now + 250;
            int missing = plan?.ExpandedColumns.Count(c => !IsTerrainColumnReceived(game.WorldMap, c)) ?? 0;
            if (remoteWarmup) missing++;
            if (plan is not null && playback is { } active && !IsPlaybackObservationAreaReady(active.Document, active.TimeSeconds))
                missing++;
            if (missing != lastMissingTerrainColumns || game.IsPaused)
            {
                lastTerrainProgressMs = now;
                lastMissingTerrainColumns = missing;
                terrainTimedOut = false;
            }
            if (missing > 0 && !terrainTimedOut && now - lastTerrainProgressMs >= 60000)
            {
                terrainTimedOut = true;
                capi.ShowChatMessage(Lang.Get("vsdirector:replay-preload-stalled"));
            }
            waitingForTerrain = missing > 0 && !terrainTimedOut;
            singleplayerWorldSuspension.SetTerrainLoading(waitingForTerrain);
        }
        return waitingForTerrain && !game.IsPaused;
    }

    internal static bool IsTerrainColumnReceived(ClientWorldMap map, DirectorReplayPreloadColumn column)
    {
        int size = map.ClientChunkSize;
        int offset = column.Dimension * DirectorChunkWindow.DimensionHeight / size;
        for (int y = 0; y < (map.MapSizeY + size - 1) / size; y++)
        {
            if (map.GetChunk(column.X, offset + y, column.Z) is not ClientChunk
                { LoadedFromServer: true, MapChunk: not null }) return false;
        }
        return true;
    }

    private bool SeekForExport(double timeSeconds)
    {
        Playback? active = playback;
        if (active is null)
        {
            return false;
        }

        active.Paused = true;
        double target = Math.Clamp(timeSeconds, 0d, active.Document.DurationSeconds);
        double delta = target - active.TimeSeconds;
        if (delta < -TimeEpsilon || delta > 1d)
        {
            active.TimedEventSeekPending = true;
        }
        active.TimeSeconds = target;
        ApplyPlaybackFrame(active);
        return true;
    }

    private void PollPendingSave()
    {
        PendingReplaySave? active = pendingSave;
        if (active is null
            || !active.Operation.TryTakeCompletion(out string? path, out Exception? exception))
        {
            return;
        }

        if (exception is not null || string.IsNullOrWhiteSpace(path))
        {
            string error = exception?.Message ?? "Replay save returned no output path.";
            capi.Logger.Error("VS Director: asynchronous replay save failed: {0}", exception ?? new IOException(error));
            FailPendingSave(active, error);
            return;
        }

        CompletePendingSave(active, path);
    }

    private DirectorReplayInfo CompletePendingSave(PendingReplaySave active, string path)
    {
        DirectorReplayInfo info = new(
            path,
            active.Document.Id,
            active.Document.Name,
            active.Document.CreatedUtc,
            active.Document.DurationSeconds,
            active.Document.Actors.Count);
        if (ReferenceEquals(pendingSave, active))
        {
            pendingSave = null;
        }
        if (active.DisposeStoreWhenSaved)
        {
            active.Store.Dispose();
        }

        RecordingSaveCompleted?.Invoke(info, string.Empty);
        PlaybackStateChanged?.Invoke();
        return info;
    }

    private void FailPendingSave(PendingReplaySave active, string error)
    {
        active.Error = string.IsNullOrWhiteSpace(error) ? "replay-save-failed" : error;
        RecordingSaveCompleted?.Invoke(null, active.Error);
        PlaybackStateChanged?.Invoke();
    }

    private void RetireStore(DirectorReplayStore? retiring)
    {
        if (retiring is null)
        {
            return;
        }

        if (pendingSave is { } active && ReferenceEquals(active.Store, retiring))
        {
            active.DisposeStoreWhenSaved = true;
            return;
        }

        retiring.Dispose();
    }

    private static async Task<DirectorReplayDocument> LoadReplayWithServerCompanionAsync(
        string path,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        return await DirectorReplayIO.LoadPagedAsync(path, progress, cancellationToken).ConfigureAwait(false);
    }

    private void BeginPlaybackLoad(PendingReplayLoad loading)
    {
        var activeStore = store;
        string? playerUid = capi.World.Player?.PlayerUID;
        bool snapshot = config.ReplayApplyWorldSnapshot;
        var token = loading.Cancellation.Token;
        loading.Task = Task.Run(async () =>
        {
            DirectorReplayDocument document;
            if (loading.Info.PartPaths is { Count: > 1 } partPaths)
            {
                // A split recording: every part file stays separate on disk and is read lazily;
                // they play as one replay, the borders show as "Part N" markers.
                var parts = new List<DirectorReplayDocument>(partPaths.Count);
                foreach (string partPath in partPaths)
                {
                    var part = await LoadReplayWithServerCompanionAsync(partPath, null, token).ConfigureAwait(false);
                    DirectorReplayActorContinuity.Apply(part);
                    parts.Add(part);
                    token.ThrowIfCancellationRequested();
                }
                document = DirectorReplayGroupMerge.Merge(parts);
                capi.Logger.Notification("VS Director: playing {0} replay parts as one ({1:0.#} s).", parts.Count, document.DurationSeconds);
            }
            else
            {
                document = await LoadReplayWithServerCompanionAsync(loading.Info.Path,
                    new ReplayLoadProgress(loading), token).ConfigureAwait(false);
                DirectorReplayActorContinuity.Apply(document);
            }
            int earlyChunks = DirectorReplayEarlyTerrain.Apply(document);
            capi.Logger.Debug("VS Director: {0} of {1} recorded chunks were saved after the start and are shown from the start; {2} stay later.",
                earlyChunks, document.WorldSnapshot.Chunks.Count, document.WorldSnapshot.Chunks.Count(c => c.CapturedAtSeconds > 0));
            token.ThrowIfCancellationRequested();
            if (!loading.ProjectOwned) activeStore?.ApplyTimelineEdits(loading.Info.Path, document);
            // Put back damage and death sounds the recording client never heard.
            int combatSounds = DirectorReplayCombatSounds.Apply(document, ResolveReplayCombatSounds, token);
            if (combatSounds > 0)
                capi.Logger.Debug("VS Director: restored {0} damage/death sounds from recorded hurt and death animations.", combatSounds);
            var route = DirectorReplayPreloadPlanner.Build(document, playerUid,
                DirectorReplayPlaybackPolicy.ShouldRebuildWorld(document, loading.QuickMode, snapshot),
                cancellationToken: token);
            return (document, route);
        }, token);
    }

    private void PollPendingLoad()
    {
        PendingReplayLoad? loading = pendingLoad;
        if (loading is null || loading.Task is not { IsCompleted: true } task)
        {
            return;
        }

        pendingLoad = null;
        try
        {
            var (document, preloadPlan) = task.GetAwaiter().GetResult();
            TrimWorldSnapshotToRange(document);
            // The route plan is built before a modded-dimension replay is flattened for
            // this world; move its columns too, or startup waits for chunks in a dimension
            // this world never sends.
            if (document.WorldId != capi.World.SavegameIdentifier
                && PrepareOtherWorldReplay(document, loading.Info.Path))
                preloadPlan = preloadPlan.WithDimension(0);
            else if (document.WorldId == capi.World.SavegameIdentifier && config.ReplayFoldDimensions
                && FoldOtherDimensions(document) is int folded)
                preloadPlan = preloadPlan.WithDimension(folded);
            if (document.ServerReplay is { RequiredForCompletePlayback: true, Available: false })
                throw new InvalidDataException("This coordinated replay requires its server companion data. Copy the matching server replay directory beside the client volume and try again.");
            document.Name = loading.Info.Name;
            PendingPlaybackStart starting = new PendingPlaybackStart(
                document,
                loading.Info.Path,
                loading.QuickMode,
                preloadPlan,
                loading.PauseAfterLoad,
                preferLiveActors: !config.ReplayUseDedicatedRenderer
                    && document.Actors.Count > IndependentActorLimitForDenseReplay)
            {
                StartupPlan = BuildPlaybackPreloadWindow(document, 0d, preloadPlan, startup: true)
            };
            pendingPlaybackStart = starting;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            playbackLoadError = exception.Message;
            replayLoadOverlayVisible = false;
            capi.Logger.Error("VS Director: replay document could not be loaded: {0}", exception);
            CleanupFailedPlaybackStart();
        }
        finally
        {
            loading.Cancellation.Dispose();
            PlaybackStateChanged?.Invoke();
        }
    }

    private void PollPendingPreloadEditorLoad()
    {
        PendingPreloadEditorLoad? loading = pendingPreloadEditorLoad;
        if (loading?.Task is not { IsCompleted: true } task)
        {
            return;
        }

        pendingPreloadEditorLoad = null;
        try
        {
            DirectorReplayDocument document = task.GetAwaiter().GetResult();
            if (document.ServerReplay is { RequiredForCompletePlayback: true, Available: false })
                throw new InvalidDataException("This coordinated replay requires its server companion data. Copy the matching server replay directory beside the client volume and try again.");
            document.Name = loading.Info.Name;
            store?.ApplyTimelineEdits(loading.Info.Path, document);
            loadedPreloadEditor = new LoadedPreloadEditor(
                document,
                loading.Info.Path,
                DirectorReplayPreloadPlanner.Build(
                    document,
                    capi.World.Player?.PlayerUID,
                    DirectorReplayPlaybackPolicy.ShouldRebuildWorld(
                        document,
                        quickMode: false,
                        config.ReplayApplyWorldSnapshot)));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            capi.Logger.Warning(
                "VS Director: replay preload preview could not be loaded: {0}",
                exception.Message);
        }
        finally
        {
            loading.Cancellation.Dispose();
            PlaybackStateChanged?.Invoke();
        }
    }

    private void CancelPreloadEditorLoad()
    {
        PendingPreloadEditorLoad? loading = pendingPreloadEditorLoad;
        pendingPreloadEditorLoad = null;
        if (loading is null)
        {
            return;
        }

        loading.Cancellation.Cancel();
        loading.Cancellation.Dispose();
    }

    private void ClearPreloadEditor()
    {
        CancelPreloadEditorLoad();
        loadedPreloadEditor = null;
    }

    private void ProcessPendingPlaybackStart()
    {
        PendingPlaybackStart? starting = pendingPlaybackStart;
        if (starting is null)
        {
            return;
        }

        try
        {
            if (!starting.ChunksReady)
            {
                if (!UsesGhostTerrain(starting.Document)
                    && ((PreloadsRemoteTerrain(starting.Document) && !UpdatePreloadReadiness(starting))
                    || !IsPlaybackObservationAreaReady(starting.Document, 0d)))
                {
                    // Poses in a dimension the observer cannot load ask for chunks at
                    // Y+16384 forever. Start anyway after a grace period instead of
                    // leaving the loading panel stuck with a dead Play button.
                    if (Environment.TickCount64 - starting.ChunkWaitStartedMs < PlaybackChunkWaitTimeoutMs)
                    {
                        return;
                    }
                    capi.Logger.Warning(
                        "VS Director: replay observation chunks are still not ready after {0} s; starting playback anyway.",
                        PlaybackChunkWaitTimeoutMs / 1000L);
                    capi.ShowChatMessage(Lang.Get("vsdirector:replay-chunk-wait-timeout"));
                }

                starting.ChunksReady = true;
                capi.Logger.Debug(
                    "VS Director: replay observation chunks are ready; initializing {0} actors.",
                    starting.Document.Actors.Count);
            }

            Stopwatch actorWork = Stopwatch.StartNew();
            int createdThisFrame = 0;
            while (createdThisFrame < PlaybackActorsPerFrame
                && starting.NextActorIndex < starting.Document.Actors.Count
                && (createdThisFrame == 0
                    || actorWork.Elapsed.TotalMilliseconds < PlaybackActorWorkBudgetMilliseconds))
            {
                DirectorReplayActorTrack actor = starting.Document.Actors[starting.NextActorIndex++];
                // The creation renderer supplies the selected performer and
                // equipment. Keep its recorded track for world preload/audio
                // anchors, but do not create a second visible actor.
                if (IsCreationSession && creationExcludedActorKey.Length > 0
                    && actor.ActorKey == creationExcludedActorKey) continue;
                ActorBinding? binding = CreatePlaybackBinding(
                    actor,
                    starting.PreferLiveActors,
                    starting.ClaimedEntityIds,
                    out bool missing);
                createdThisFrame++;
                if (binding is not null)
                {
                    starting.Bindings.Add(binding);
                    InitializePlaybackBinding(binding);
                }
                else if (missing)
                {
                    starting.MissingActors++;
                }
            }

            if (starting.NextActorIndex < starting.Document.Actors.Count)
            {
                return;
            }

            if (starting.PreferLiveActors)
            {
                int reused = starting.Bindings.Count(binding => !binding.IsGhost);
                capi.Logger.Debug(
                    "VS Director: dense replay reused {0} live actors and created {1} independent actors.",
                    reused,
                    starting.Bindings.Count - reused);
            }

            bool startedPlayback = FinishLoadedPlayback(
                starting.Document,
                starting.SourcePath,
                starting.QuickMode,
                starting.PreloadPlan,
                starting.Bindings,
                starting.PauseAfterLoad,
                out _,
                out string error);
            pendingPlaybackStart = null;
            if (!startedPlayback)
            {
                playbackLoadError = error;
                replayLoadOverlayVisible = false;
                inputLockHandler(false);
                CleanupFailedPlaybackStart();
            }
            PlaybackStateChanged?.Invoke();
        }
        catch (Exception exception)
        {
            pendingPlaybackStart = null;
            playbackLoadError = exception.Message;
            replayLoadOverlayVisible = false;
            capi.Logger.Error("VS Director: replay actors could not be initialized: {0}", exception);
            RestorePendingBindings(starting.Bindings);
            CleanupFailedPlaybackStart();
            PlaybackStateChanged?.Invoke();
        }
    }

    private long playbackStallStartedMs = -1;
    private string playbackStallReason = string.Empty;

    private void LogPlaybackStall(Playback active, string reason)
    {
        if (playbackStallStartedMs >= 0) return;
        playbackStallStartedMs = Environment.TickCount64;
        playbackStallReason = string.IsNullOrEmpty(reason) ? "unknown" : reason;
        capi.Logger.Notification("VS Director: replay paused to catch up the world at {0:0.###}s: {1}.",
            active.TimeSeconds, playbackStallReason);
    }

    private void EndPlaybackStall(Playback active)
    {
        if (playbackStallStartedMs < 0) return;
        capi.Logger.Notification("VS Director: replay resumed at {0:0.###}s after {1} ms ({2}).",
            active.TimeSeconds, Environment.TickCount64 - playbackStallStartedMs, playbackStallReason);
        playbackStallStartedMs = -1;
    }

    private bool IsPlaybackObservationAreaReady(DirectorReplayDocument document, double timeSeconds)
    {
        if (pendingCameraColumn is { } target && (!IsTerrainColumnReceived(game.WorldMap, target)
            || playback?.WorldPlayback?.HasPendingColumn(target) == true)) return false;
        if (!IsActiveCameraAreaReady())
        {
            return false;
        }

        string preferredPlayerUid = capi.World.Player?.PlayerUID ?? string.Empty;
        return !DirectorReplayAnchorSelector.TrySelect(
                document,
                timeSeconds,
                preferredPlayerUid,
                out DirectorReplayAnchorPose replayPose)
            || IsPoseChunkWindowReady(replayPose.X, replayPose.Z, replayPose.Dimension);
    }

    private bool IsActiveCameraAreaReady()
        => !controller.IsActive
            || controller.CurrentPose is not { } cameraPose
            || IsPoseChunkWindowReady(cameraPose.X, cameraPose.Z, cameraPose.Dimension);

    /// <summary>Mid-playback terrain wait: chunks around the camera, seconds waited, seconds until it plays on without them.</summary>
    internal (int Ready, int Total, double WaitedSeconds, double GiveUpSeconds)? BufferingTerrainProgress
        => playbackChunkBuffering
            ? (bufferingChunkCounts.Ready, bufferingChunkCounts.Total,
                Math.Max(0, Environment.TickCount64 - playbackChunkBufferingStartedMs) / 1000d,
                PlaybackChunkWindowGiveUpMs / 1000d)
            : null;

    internal (int Ready, int Total)? StartupTerrainProgress => pendingPlaybackStart is { ChunksReady: false } start
        ? (start.PreloadReadyColumns, start.StartupPlan.ObservationColumns.Count) : null;

    private bool UpdatePreloadReadiness(PendingPlaybackStart starting)
    {
        long now = capi.ElapsedMilliseconds;
        var columns = starting.StartupPlan.ObservationColumns;
        if (starting.LastPreloadCheckMs > 0 && now - starting.LastPreloadCheckMs < 500)
            return starting.PreloadReadyColumns == columns.Count;

        starting.LastPreloadCheckMs = now;
        int ready = 0;
        DirectorReplayPreloadColumn missing = default;
        foreach (DirectorReplayPreloadColumn column in columns)
        {
            if (IsTerrainColumnReceived(game.WorldMap, column)) ready++;
            else missing = column;
        }
        if (starting.LastTerrainProgressMs == 0 || game.IsPaused || ready != starting.PreloadReadyColumns)
            starting.LastTerrainProgressMs = now;
        if (ready != starting.PreloadReadyColumns)
        {
            starting.PreloadReadyColumns = ready;
            capi.Logger.Debug(
                "VS Director: replay startup terrain received: {0}/{1} columns.",
                ready,
                columns.Count);
        }
        if (ready < columns.Count && now - starting.LastTerrainProgressMs >= 120000)
            throw new TimeoutException(Lang.Get("vsdirector:replay-preload-incomplete", ready, columns.Count,
                missing.X, missing.Z, missing.Dimension));
        return ready == columns.Count;
    }

    private bool IsPoseChunkWindowReady(double x, double z, int dimension)
    {
        if (!double.IsFinite(x) || !double.IsFinite(z))
        {
            return false;
        }

        // Recorded terrain is built on the client; the server sends nothing to wait for.
        if (playback is { } ghostPlayback && UsesGhostTerrain(ghostPlayback.Document))
        {
            return true;
        }

        int chunkSize = game.WorldMap.ClientChunkSize;
        int centerChunkX = (int)Math.Floor(x / chunkSize);
        int centerChunkZ = (int)Math.Floor(z / chunkSize);
        var window = (dimension, centerChunkX, centerChunkZ);
        if (unreachableChunkWindows.Contains(window))
        {
            return true;
        }
        bool ready = DirectorChunkWindow.IsReady(
            centerChunkX,
            centerChunkZ,
            dimension,
            PlaybackReadyRadiusChunks,
            game.WorldMap.MapSizeY,
            chunkSize,
            (chunkX, chunkY, chunkZ) => game.WorldMap.GetChunk(chunkX, chunkY, chunkZ) is not null);
        if (ready || playback is null)
        {
            chunkWindowWaitStartedMs.Remove(window);
            return ready;
        }
        bufferingChunkCounts = DirectorChunkWindow.Count(
            centerChunkX,
            centerChunkZ,
            dimension,
            PlaybackReadyRadiusChunks,
            game.WorldMap.MapSizeY,
            chunkSize,
            (chunkX, chunkY, chunkZ) => game.WorldMap.GetChunk(chunkX, chunkY, chunkZ) is not null);

        // Terrain the take did not record and the server will not send (an arena
        // dimension the observer is not in, or land far outside view distance on a
        // server without VS Director) never arrives. Play on without it instead of
        // buffering forever.
        int liveDimension = capi.World.Player?.Entity?.Pos.Dimension ?? 0;
        bool otherDimension = dimension != liveDimension && !PreloadsRemoteTerrain(playback?.Document);
        long now = Environment.TickCount64;
        if (!chunkWindowWaitStartedMs.TryGetValue(window, out long started))
        {
            chunkWindowWaitStartedMs[window] = started = now;
        }
        if (!otherDimension && (game.IsPaused || now - started < PlaybackChunkWindowGiveUpMs))
        {
            return false;
        }

        unreachableChunkWindows.Add(window);
        chunkWindowWaitStartedMs.Remove(window);
        capi.Logger.Notification(
            "VS Director: replay terrain at chunk {0},{1} (dimension {2}) did not load; playing without it.",
            centerChunkX,
            centerChunkZ,
            dimension);
        if (!unreachableTerrainNoticeShown)
        {
            unreachableTerrainNoticeShown = true;
            capi.ShowChatMessage(Lang.Get("vsdirector:replay-terrain-unavailable"));
        }
        return true;
    }

    private void ResetUnreachableChunkWindows()
    {
        unreachableChunkWindows.Clear();
        chunkWindowWaitStartedMs.Clear();
        unreachableTerrainNoticeShown = false;
    }

    private void SetPlaybackChunkBuffering(bool buffering)
    {
        if (playbackChunkBuffering == buffering)
        {
            return;
        }

        playbackChunkBuffering = buffering;
        bufferingChunkCounts = default;
        playbackChunkBufferingStartedMs = buffering ? Environment.TickCount64 : 0;
        capi.Logger.Debug(
            "VS Director: replay remote chunk buffering {0} at {1:0.###}s.",
            buffering ? "started" : "finished",
            playback?.TimeSeconds ?? 0d);
        PlaybackStateChanged?.Invoke();
    }

    private void CleanupFailedPlaybackStart()
    {
        if (playback is not null)
        {
            StopPlayback();
            return;
        }

        foreach (long entityId in replayGhostIds.ToArray())
        {
            Entity? ghost = game.LoadedEntities.TryGetValue(entityId, out Entity? loaded)
                ? loaded
                : null;
            if (ghost is null)
            {
                continue;
            }

            try
            {
                RemoveGhost(ghost);
            }
            catch (Exception exception)
            {
                capi.Logger.Debug(
                    "VS Director: partially created replay ghost could not be removed: {0}",
                    exception.Message);
            }
        }

        replayGhostIds.Clear();
        replayThirdPersonIds.Clear();
        RestoreSuppressedLiveEntities();
        SetApplyingReplayState(false);
        singleplayerWorldSuspension.Release();
        inputLockHandler(false);
    }

    private void ClearRecordingState()
    {
        recording = null;
        recordingActors = null;
        recordingEntityActors.Clear();
        recordingReusableActorTypes.Clear();
        recordingVisibleActors.Clear();
        recordingBlockEntities.Clear();
        recordingBlockStates.Clear();
        pendingBlockChanges.Clear();
        pausedBlockChanges.Clear();
        pausedBlockResyncBatches.Clear();
        recordingSnapshotChunks.Clear();
        pendingWorldCapture.Clear();
        nextWorldCaptureScan = 0;
        renderedCapturePoses.Clear();
        decodedSnapshotChunkKey = null;
        decodedSnapshotSolid = null;
        decodedSnapshotFluid = null;
        pendingEntityStateCaptures.Clear();
        pendingBlockEntityCapture = null;
        recordingElapsedSeconds = 0d;
        recordingAccumulator = 0d;
        entityStateAccumulator = 0d;
        recordingPaused = false;
        capturedParticles.Clear();
        voiceCaptureTimeline.Reset();
    }

    private static byte[] CloneBytes(byte[]? data)
        => data is null || data.Length == 0 ? Array.Empty<byte>() : (byte[])data.Clone();

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        capi.Event.BlockChanged -= OnBlockChanged;
        capi.Event.OnEntitySpawn -= OnEntitySpawn;
        capi.Event.OnEntityLoaded -= OnEntityLoaded;
        capi.Event.OnEntityDespawn -= OnEntityDespawn;
        LeaveWorld();
        DirectorReplayRuntime.ReleaseCreationSession(this);
        PendingReplaySave? abandonedSave = pendingSave;
        pendingSave = null;
        if (abandonedSave is not null)
        {
            Task? completion = abandonedSave.Operation.Completion;
            if (completion is null || completion.IsCompleted)
            {
                abandonedSave.Store.Dispose();
            }
            else
            {
                _ = completion.ContinueWith(
                    _ => abandonedSave.Store.Dispose(),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
        dedicatedReplayRenderer.Dispose();
        singleplayerWorldSuspension.Dispose();
        exporter.Dispose();
    }

    private sealed class PendingReplaySave
    {
        public PendingReplaySave(
            DirectorReplayDocument document,
            DirectorReplayStore store,
            DirectorReplayCompressionProfile compression,
            bool wasPaused,
            bool[]? trimOpaque = null,
            bool[]? surfaceOnlyOpaque = null)
        {
            Document = document;
            this.surfaceOnlyOpaque = surfaceOnlyOpaque;
            Store = store;
            Compression = compression;
            WasPaused = wasPaused;
            this.trimOpaque = trimOpaque;
            Operation = new DirectorRetryableAsyncSave<string>(
                async () =>
                {
                    await Task.Run(TrimTerrain).ConfigureAwait(false);
                    return await Store.SaveAsync(Document, Compression).ConfigureAwait(false);
                });
        }

        private bool[]? trimOpaque;
        private bool[]? surfaceOnlyOpaque;

        /// <summary>Player who recorded; their own positions and samples are never hidden.</summary>
        public string? RecorderUid { get; init; }

        /// <summary>Runs the optional hidden-terrain trim once, before the first save attempt.</summary>
        public void TrimTerrain()
        {
            // Anti-peeking first: players without "see underground" on a server
            // running VS Director keep only what the sky or a player could see.
            bool[]? surface = Interlocked.Exchange(ref surfaceOnlyOpaque, null);
            if (surface is not null)
            {
                // Only the recording player opens up where they stood: other players'
                // positions must not reveal their caves (old behaviour when unknown).
                var standing = Document.Actors
                    .Where(actor => actor is not null && !string.IsNullOrEmpty(actor.PlayerUid) && actor.Samples is not null
                        && (string.IsNullOrEmpty(RecorderUid) || actor.PlayerUid == RecorderUid))
                    .SelectMany(actor => actor.Samples)
                    .Where(sample => sample is not null && double.IsFinite(sample.X) && double.IsFinite(sample.Y) && double.IsFinite(sample.Z))
                    .Select(sample => ((int)Math.Floor(sample.X), (int)Math.Floor(sample.Y + 0.1), (int)Math.Floor(sample.Z), sample.Dimension))
                    .Distinct()
                    .ToList();
                var result = DirectorReplaySurfaceTerrain.Apply(Document.WorldSnapshot, standing, surface, Document.BlockEvents);
                if (result.IsHidden is { } isHidden)
                    DirectorReplaySurfaceTerrain.StripHiddenEvents(Document, isHidden, RecorderUid);
            }

            bool[]? opaque = Interlocked.Exchange(ref trimOpaque, null);
            if (opaque is not null)
            {
                DirectorReplayTerrainTrim.Trim(Document.WorldSnapshot, Document.BlockEvents, opaque);
            }
        }

        public DirectorReplayDocument Document { get; }

        public DirectorReplayStore Store { get; }

        public DirectorReplayCompressionProfile Compression { get; }

        public bool WasPaused { get; }

        public DirectorRetryableAsyncSave<string> Operation { get; }

        public string Error { get; set; } = string.Empty;

        public bool DisposeStoreWhenSaved { get; set; }
    }

    private sealed class Playback
    {
        public long ProfileStarted = Stopwatch.GetTimestamp(), ProfilePages;
        public int ProfileFrames;
        public double ProfileTotalMs, ProfilePeakMs, ProfileEventsMs;
        public Playback(
            DirectorReplayDocument document,
            string sourcePath,
            bool quickMode,
            DirectorReplayPreloadPlan preloadPlan,
            List<ActorBinding> bindings,
            DirectorReplayWorldPlayback? worldPlayback,
            float savedTimelapseStep,
            float savedTimelapseCurrent,
            float savedTimelapseEnd,
            float savedCalendarTimelapse,
            float savedCalendarSpeedMultiplier,
            float? savedSeasonOverride)
        {
            Document = document;
            SourcePath = sourcePath;
            QuickMode = quickMode;
            PreloadPlan = preloadPlan;
            Bindings = bindings;
            BindingsByEntityId = bindings.ToDictionary(binding => binding.Entity.EntityId);
            WorldPlayback = worldPlayback;
            SavedTimelapseStep = savedTimelapseStep;
            SavedTimelapseCurrent = savedTimelapseCurrent;
            SavedTimelapseEnd = savedTimelapseEnd;
            SavedCalendarTimelapse = savedCalendarTimelapse;
            SavedCalendarSpeedMultiplier = savedCalendarSpeedMultiplier;
            SavedSeasonOverride = savedSeasonOverride;
        }

        public DirectorReplayDocument Document { get; }

        public string SourcePath { get; }

        public bool QuickMode { get; }

        public DirectorReplayPreloadPlan PreloadPlan { get; set; }

        public List<ActorBinding> Bindings { get; }

        public Dictionary<long, ActorBinding> BindingsByEntityId { get; }

        public DirectorReplayWorldPlayback? WorldPlayback { get; set; }

        public float SavedTimelapseStep { get; }

        public float SavedTimelapseCurrent { get; }

        public float SavedTimelapseEnd { get; }

        public float SavedCalendarTimelapse { get; }

        public float SavedCalendarSpeedMultiplier { get; }

        public float? SavedSeasonOverride { get; }

        public double TimeSeconds { get; set; }

        public double AppliedTimeSeconds { get; set; } = -1d;

        public bool VisualClockDirty { get; set; }
        public double PreparedTimeSeconds { get; set; } = -1d;

        public double PreparedCameraTimeSeconds { get; set; } = -1d;

        public double PreparedRewindAmount { get; set; }

        public double Speed { get; set; } = 1d;

        public bool Paused { get; set; }

        public bool ElementFreezeActive { get; set; }

        public bool ElementFullyFrozen { get; set; }

        public int NextParticleEvent { get; set; }

        public int NextSoundEvent { get; set; }

        public int NextVoiceFrame { get; set; }

        public Dictionary<long, ILoadedSound> ReplaySounds { get; } = new();
        public Dictionary<long, DirectorReplaySoundEvent> ReplaySoundStates { get; } = new();

        public HashSet<ILoadedSound> PlaybackOwnedSounds { get; } =
            new(ReferenceEqualityComparer.Instance);

        public DirectorOpenAlNative? VoiceAudio { get; set; }
        public DirectorReplayVoiceStream? VoiceStream { get; set; }
        public IReadOnlyList<DirectorReplayVoiceFrame>? VoicePlaybackFrames { get; set; }
        public bool VoiceFailureReported { get; set; }

        public HashSet<ILoadedSound> ReplayWorldOwnedSounds { get; } =
            new(ReferenceEqualityComparer.Instance);

        public Dictionary<ILoadedSound, float> SuppressedLiveSoundVolumes { get; } =
            new(ReferenceEqualityComparer.Instance);

        public HashSet<ILoadedSound> SuppressedLiveSoundStarts { get; } =
            new(ReferenceEqualityComparer.Instance);

        /// <summary>Loops that replay actors' own mod code plays; not part of the recording.</summary>
        public HashSet<ILoadedSound> ActorLoops { get; } =
            new(ReferenceEqualityComparer.Instance);

        public HashSet<long> TimelinePausedReplaySounds { get; } = new();

        public HashSet<long> ActorAnchoredReplaySounds { get; } = new();

        public bool TimedEventSeekPending { get; set; }

        public float PendingParticleDeltaSeconds { get; set; }

        public int AnimationUpdateCursor { get; set; }

        public int DedicatedAnimationBudget { get; set; }
            = DirectorReplayActorSchedulingPolicy.DedicatedAnimationBudget;
    }

    private sealed class PendingReplayLoad
    {
        public PendingReplayLoad(DirectorReplayInfo info, bool quickMode, bool pauseAfterLoad)
        {
            Info = info;
            QuickMode = quickMode;
            PauseAfterLoad = pauseAfterLoad;
        }

        public DirectorReplayInfo Info { get; set; }

        public bool QuickMode { get; }

        public bool PauseAfterLoad { get; }

        public bool ProjectOwned { get; init; }

        public CancellationTokenSource Cancellation { get; } = new();

        public Task<(DirectorReplayDocument, DirectorReplayPreloadPlan)>? Task { get; set; }

        public double Progress;
    }

    private sealed class PendingPreloadEditorLoad
    {
        public PendingPreloadEditorLoad(DirectorReplayInfo info)
        {
            Info = info;
        }

        public DirectorReplayInfo Info { get; set; }

        public CancellationTokenSource Cancellation { get; } = new();

        public Task<DirectorReplayDocument>? Task { get; set; }
    }

    private sealed class LoadedPreloadEditor
    {
        public LoadedPreloadEditor(
            DirectorReplayDocument document,
            string sourcePath,
            DirectorReplayPreloadPlan preloadPlan)
        {
            Document = document;
            SourcePath = sourcePath;
            PreloadPlan = preloadPlan;
        }

        public DirectorReplayDocument Document { get; }

        public string SourcePath { get; }

        public DirectorReplayPreloadPlan PreloadPlan { get; set; }
    }

    private sealed class PendingPlaybackStart
    {
        public PendingPlaybackStart(
            DirectorReplayDocument document,
            string sourcePath,
            bool quickMode,
            DirectorReplayPreloadPlan preloadPlan,
            bool pauseAfterLoad,
            bool preferLiveActors)
        {
            Document = document;
            SourcePath = sourcePath;
            QuickMode = quickMode;
            PreloadPlan = preloadPlan;
            PauseAfterLoad = pauseAfterLoad;
            PreferLiveActors = preferLiveActors;
        }

        public DirectorReplayDocument Document { get; }

        public string SourcePath { get; }

        public bool QuickMode { get; }

        public bool PauseAfterLoad { get; }

        public DirectorReplayPreloadPlan PreloadPlan { get; set; }

        public required DirectorReplayPreloadPlan StartupPlan { get; set; }
        public long LastTerrainProgressMs { get; set; }

        public bool PreferLiveActors { get; }

        public List<ActorBinding> Bindings { get; } = new();

        public HashSet<long> ClaimedEntityIds { get; } = new();

        public int NextActorIndex { get; set; }

        public int MissingActors { get; set; }

        public bool ChunksReady { get; set; }

        public int PreloadReadyColumns { get; set; }

        public long LastPreloadCheckMs { get; set; }

        public long ChunkWaitStartedMs { get; } = Environment.TickCount64;
    }

    private sealed class ReplayLoadProgress : IProgress<double>
    {
        private readonly PendingReplayLoad owner;

        public ReplayLoadProgress(PendingReplayLoad owner)
        {
            this.owner = owner;
        }

        public void Report(double value)
        {
            owner.Progress = Math.Clamp(value, 0d, 1d);
        }
    }

    private sealed class ActorBinding
    {
        public ActorBinding(
            DirectorReplayActorTrack track,
            Entity entity,
            DirectorReplayActorSample savedState,
            byte[] savedFullState,
            bool savedRendered,
            bool savedShadowRendered,
            long? savedItemSpawnedMilliseconds,
            bool isGhost,
            Entity? hiddenLiveEntity,
            bool hiddenLiveRendered,
            bool? savedTpUseFpAnimations,
            bool? savedSelfUseFpAnimations)
        {
            Track = track;
            Entity = entity;
            SavedState = savedState;
            SavedFullState = savedFullState;
            SavedRendered = savedRendered;
            SavedShadowRendered = savedShadowRendered;
            SavedItemSpawnedMilliseconds = savedItemSpawnedMilliseconds;
            IsGhost = isGhost;
            HiddenLiveEntity = hiddenLiveEntity;
            HiddenLiveRendered = hiddenLiveRendered;
            SavedTpUseFpAnimations = savedTpUseFpAnimations;
            SavedSelfUseFpAnimations = savedSelfUseFpAnimations;
            ScheduledEntityPosition = entity.Pos.Copy();
        }

        public DirectorReplayActorTrack Track { get; }

        public Entity Entity { get; }

        public DirectorReplayActorSample SavedState { get; }

        public byte[] SavedFullState { get; }

        public bool SavedRendered { get; }

        public bool SavedShadowRendered { get; }

        public long? SavedItemSpawnedMilliseconds { get; }

        public bool IsGhost { get; }

        public Entity? HiddenLiveEntity { get; }

        public bool HiddenLiveRendered { get; }

        public bool? SavedTpUseFpAnimations { get; }

        public bool? SavedSelfUseFpAnimations { get; }

        public DirectorReplayActorState? LastAppliedState { get; set; }

        public bool FullStateRestorePending { get; set; } = true;

        public List<string> LastAnimations { get; } = new();

        public HashSet<string> ExplicitReplayAnimations { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> DesiredExplicitAnimationKeys { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<string> AnimationKeysToStop { get; } = new();

        public List<DirectorReplayAnimationSample> DesiredAnimationStates { get; } = new();

        public DummySlot RightHandSlot { get; } = new();

        public DummySlot LeftHandSlot { get; } = new();

        public InventoryGeneric? ReplayEquipmentInventory { get; set; }

        public InventoryGeneric? ReplayBackpackInventory { get; set; }

        public List<byte[]?> LastEquipmentItemData { get; } = new();

        public List<byte[]?> LastBackpackItemData { get; } = new();

        public Dictionary<byte[], ReplayHandItemSnapshot> HandItemSnapshots { get; }
            = new(ByteArrayValueComparer.Instance);

        public byte[]? LastRightHandItemData { get; set; }

        public byte[]? LastLeftHandItemData { get; set; }

        public DirectorReplayActorSample InterpolatedSample { get; set; } = new();

        public bool HasAppliedSample { get; set; }

        public bool PlayerSkinTexturePrepared { get; set; }

        public bool WasVisible { get; set; }


        public bool WasInCurrentView { get; set; }

        public long LastAnimationUpdateFrame { get; set; } = -1L;

        public bool AnimationPoseDirty { get; set; }

        public object? LastAnimator { get; set; }

        // Dedicated playback keeps an actor hidden while a forced first-view
        // animation update is waiting for its bounded frame budget. Preview
        // playback never consults this latch.
        public bool DedicatedAnimationPoseReady { get; set; } = true;

        public float SkippedPoseSeconds { get; set; }

        public ReplayModPose ModPose { get; } = new();

        public ReplayModEntityState ModState { get; } = new();

        public DirectorReplayHiddenBody HiddenBody { get; } = new();

        public bool KeepGear { get; set; }

        public bool DedicatedAnimationWarmupPending { get; set; }

        public int DedicatedAnimationWarmupAttempts { get; set; }

        public long DedicatedAnimationWarmupNextFrame { get; set; } = -1L;

        public long DedicatedAnimationWarmupLastAttemptFrame { get; set; } = -1L;

        public bool DedicatedAnimationWarmupFallbackLogged { get; set; }

        public bool DedicatedAnimationWarmupFallbackActive { get; set; }

        // Captured during ApplyPlaybackFrame using the primary camera. It is
        // intentionally independent from pose readiness and from any later
        // offscreen or shadow frustum.
        public bool DedicatedAnimationMainViewVisible { get; set; }

        public bool DedicatedAnimationViewEligible { get; set; }

        public DirectorReplayActorPosition ScheduledPosition { get; set; }

        public long ScheduledPositionFrame { get; set; } = -1L;

        public bool HasScheduledPosition { get; set; }

        public EntityPos ScheduledEntityPosition { get; }

        public DirectorReplayActorState? ScheduledState { get; set; }

        public long ScheduledStateFrame { get; set; } = -1L;
    }

    private sealed class BlockEntityCaptureRound
    {
        public BlockEntityCaptureRound(DirectorReplayChunkSnapshot[] chunks, ILookup<ChunkKey, BlockKey> previousEntities)
        {
            Chunks = chunks;
            PreviousEntities = previousEntities;
        }

        public DirectorReplayChunkSnapshot[] Chunks { get; }

        public ILookup<ChunkKey, BlockKey> PreviousEntities { get; }

        public int NextChunkIndex { get; set; }
    }

    private sealed record ReplayRenderedPose(
        double X,
        double Y,
        double Z,
        int Dimension,
        float Yaw,
        float Pitch,
        float Roll,
        float HeadYaw,
        float HeadPitch,
        float BodyYaw);

    private sealed class PausedBlockResyncBatch
    {
        public PausedBlockResyncBatch(BlockKey[] changes, double timeSeconds)
        {
            Changes = changes;
            TimeSeconds = timeSeconds;
        }

        public BlockKey[] Changes { get; }

        public double TimeSeconds { get; }

        public int NextIndex { get; set; }
    }

    private readonly record struct CachedBlockEntity(string ClassName, byte[] Data);

    private readonly record struct SavedEntityVisibility(bool IsRendered, bool IsShadowRendered);

    private readonly record struct RecordingActorBinding(string ActorKey, Entity Entity);

    private sealed class LiveActionCapture
    {
        public LiveActionCapture(
            string name,
            DirectorReplayActorPathSource source,
            Entity entity,
            DirectorReplayActorTrack track)
        {
            Name = name;
            Source = source;
            Entity = entity;
            Track = track;
        }

        public string Name { get; }

        public DirectorReplayActorPathSource Source { get; }

        public Entity Entity { get; }

        public DirectorReplayActorTrack Track { get; }

        public double ElapsedSeconds { get; set; }

        public double Accumulator { get; set; }
    }

    private sealed record ReplayHandItemSnapshot(byte[] Data, ItemStack? Stack);

    private sealed class ReplayLoadedSoundMarker
    {
        public ReplayLoadedSoundMarker(long instanceId)
        {
            InstanceId = instanceId;
        }

        public long InstanceId { get; }

        public DirectorReplayDocument? CaptureDocument { get; set; }

        public bool CapturedActive { get; set; }

        /// <summary>A loop of a vehicle: its owner moves and tunes it on every frame.</summary>
        public bool ActorLoop { get; set; }

        public bool AwaitsPosition { get; set; }

        public float PitchOffset { get; set; }
    }

    private sealed class ByteArrayValueComparer : IEqualityComparer<byte[]>
    {
        public static ByteArrayValueComparer Instance { get; } = new();

        public bool Equals(byte[]? left, byte[]? right)
            => ReferenceEquals(left, right)
                || (left is not null && right is not null && left.AsSpan().SequenceEqual(right));

        public int GetHashCode(byte[] value)
        {
            unchecked
            {
                int hash = 17;
                foreach (byte item in value)
                {
                    hash = hash * 31 + item;
                }
                return hash;
            }
        }
    }

    private readonly record struct CachedBlockState(
        int SolidBlockId,
        int FluidBlockId,
        string BlockEntityClass,
        byte[] BlockEntityData,
        bool HasBlockEntityState);

    private readonly record struct BlockKey(int X, int Y, int Z, int Dimension)
    {
        public static BlockKey From(BlockPos position)
            => new(position.X, position.Y, position.Z, position.dimension);

        public static BlockKey From(DirectorReplayBlockEntitySnapshot snapshot)
            => new(snapshot.X, snapshot.Y, snapshot.Z, snapshot.Dimension);

        public BlockPos ToBlockPos() => new(X, Y, Z, Dimension);
    }

    private readonly record struct ChunkKey(int X, int Y, int Z, int Dimension)
    {
        public static ChunkKey FromBlock(BlockKey block)
            => new(
                (int)Math.Floor(block.X / (double)GlobalConstants.ChunkSize),
                (int)Math.Floor(block.Y / (double)GlobalConstants.ChunkSize),
                (int)Math.Floor(block.Z / (double)GlobalConstants.ChunkSize),
                block.Dimension);
    }

    private sealed class ObsReplayExportSession
    {
        public ObsReplayExportSession(
            string sceneName,
            double startSeconds,
            double endSeconds,
            double restoreTimeSeconds,
            double restoreSpeed,
            bool restorePaused,
            double timeScale,
            int framesPerSecond,
            int settleFrames,
            DirectorReplayViewportTimeline timeline)
        {
            SceneName = sceneName;
            StartSeconds = startSeconds;
            EndSeconds = endSeconds;
            RestoreTimeSeconds = restoreTimeSeconds;
            RestoreSpeed = restoreSpeed;
            RestorePaused = restorePaused;
            StartGate = new DirectorReplayObsExportStartGate(settleFrames);
            Clock = new DirectorReplayElementExportClock(
                timeline,
                startSeconds,
                endSeconds,
                timeScale,
                framesPerSecond);
        }

        public string SceneName { get; }

        public double StartSeconds { get; }

        public double EndSeconds { get; }

        public double RestoreTimeSeconds { get; }

        public double RestoreSpeed { get; }

        public bool RestorePaused { get; }

        public DirectorReplayObsExportStartGate StartGate { get; }

        public DirectorReplayElementExportClock Clock { get; }

        public CancellationTokenSource Cancellation { get; } = new();

        public DirectorObsWebSocketClient? Client { get; set; }

        public string Status { get; set; } = "preparing";

        public string Error { get; set; } = string.Empty;

        public string OutputPath { get; set; } = string.Empty;

        public string OutputDirectory { get; set; } = string.Empty;

        public bool Restored { get; set; }

        public bool IsActive => Status is "preparing" or "rendering" or "stopping";
    }
}
