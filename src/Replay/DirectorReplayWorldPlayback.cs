using VSDirector.Compatibility;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VSDirector.Data;

namespace VSDirector.Replay;

internal sealed class DirectorReplayWorldPlayback : IDisposable
{
    private readonly Queue<ReplayChunkKey> historyRefreshQueue = new();
    private readonly HashSet<ReplayChunkKey> historyRefreshSet = [];
    private ReplayChunkKey? historyRefreshChunk;
    private int historyRefreshIndex;
    private int[]? historySolid, historyFluid;
    private IReadOnlySet<DirectorReplayPreloadColumn>? observation;
    private readonly HashSet<ReplayChunkKey> deferredBaseline = new();
    private ReplayChunkKey? backgroundRefresh;
    private bool firstBaseline;
    private readonly List<int> backgroundIndices = new();
    private int backgroundComparison;
    private bool backgroundCompared;
    private readonly Dictionary<ReplayChunkKey, BlockKey[]> recordedChangesByChunk;
    // Every position with recorded changes, per chunk, all dimensions (read by worker threads).
    private readonly Dictionary<ReplayChunkKey, BlockKey[]> eventKeysByChunk;

    internal void SetObservationColumns(IReadOnlySet<DirectorReplayPreloadColumn>? columns)
    {
        if (ReferenceEquals(columns, observation)) return;
        observation = columns;
        if (columns is { Count: > 0 })
        {
            double x = 0, z = 0;
            foreach (var c in columns) { x += c.X; z += c.Z; }
            observationCenter = (x / columns.Count, z / columns.Count);
        }
    }

    // Middle of the observed columns (camera / followed player); far chunks are
    // restored nearest to it first.
    private (double X, double Z)? observationCenter;

    /// <summary>Chunk height layers that count as near the camera (underground scope); null = all layers.</summary>
    private (int Min, int Max)? observationChunkY;
    internal void SetObservationChunkY((int Min, int Max)? range)
    {
        observationChunkY = range;
        // Underground: buried boxes the camera is now near are restored after all.
        if (range is null || skippedBuried.Count == 0) return;
        foreach (var key in skippedBuried.Where(InObservation).ToList())
        {
            skippedBuried.Remove(key);
            deferredBaseline.Add(key);
        }
    }

    // Boxes with air open to the sky (computed once in the background). Until it is ready
    // nothing counts as buried, so restores behave as before.
    private volatile HashSet<(int X, int Y, int Z, int Dimension)>? skyOpenBoxes;
    private readonly CancellationTokenSource skyOpenCancel = new();
    // Buried boxes not restored: only rebuilt when the camera goes underground near them.
    private readonly HashSet<ReplayChunkKey> skippedBuried = new();

    /// <summary>Restore only boxes open to the sky (plus any with recorded changes); buried rock waits for an underground camera.</summary>
    internal bool SkipBuriedBoxes { get; set; } = true;

    /// <summary>Strict surface test: only surface boxes are restored, no exceptions (changes, block entities, underground camera).</summary>
    internal bool StrictSurfaceOnly { get; set; }

    /// <summary>Surface boxes once computed (background), else null.</summary>
    internal IReadOnlyCollection<(int X, int Y, int Z, int Dimension)>? SurfaceBoxes => skyOpenBoxes;

    private bool IsBuried(ReplayChunkKey key)
        => StrictSurfaceOnly ? skyOpenBoxes is { } strictOpen && !strictOpen.Contains((key.X, key.Y, key.Z, key.Dimension))
        : SkipBuriedBoxes && observationChunkY is null && skyOpenBoxes is { } open
            && !open.Contains((key.X, key.Y, key.Z, key.Dimension))
            && !recordedChangesByChunk.ContainsKey(key) && !entitiesByChunk.ContainsKey(key);

    /// <summary>
    /// Playback only (never exports): seeks avoid full rebuilds. Chunks first recorded inside the
    /// jump are restored near the camera first and the rest in the background, and more of each
    /// frame goes to catching up.
    /// </summary>
    internal bool FastSeek { get; set; } = true;

    /// <summary>Playback only: skip farmland block entity data (moisture, nutrients); the blocks are still restored.</summary>
    internal bool SkipFarmlandData { get; set; }

    private static bool IsFarmland(string className) => className.Contains("Farmland", StringComparison.OrdinalIgnoreCase);

    /// <summary>How jumps on the timeline are caught up (set from the config by the manager).</summary>
    internal DirectorReplaySeekMode SeekMode { get; set; } = DirectorReplaySeekMode.Fast;

    /// <summary>More changed positions than this between two times fall back to a full rebuild.</summary>
    private const int IncrementalSeekMaxPositions = 400_000;
    private bool incrementalActive;
    private double incrementalLow, incrementalHigh;

    /// <summary>Why the world last started catching up; logged by the manager when playback stalls.</summary>
    internal string SyncReason { get; private set; } = string.Empty;

    private bool InObservation(ReplayChunkKey key) => observation is null
        || (observation.Contains(new(key.X, key.Z, document.WorldSnapshot.Dimension))
            && (observationChunkY is not (int minY, int maxY) || (key.Y >= minY && key.Y <= maxY)));

    internal bool HasPendingColumn(DirectorReplayPreloadColumn column)
        => column.Dimension == document.WorldSnapshot.Dimension
            && (deferredBaseline.Any(c => c.X == column.X && c.Z == column.Z)
                || historyRefreshSet.Any(c => c.X == column.X && c.Z == column.Z)
                || pendingChunkRedrawSet.Any(c => c.ChunkX == column.X && c.ChunkZ == column.Z));

    private bool Loaded(ReplayChunkKey key) => game.WorldMap.GetChunk(key.X,
        key.Y + document.WorldSnapshot.Dimension * GlobalConstants.DimensionSizeInChunks, key.Z) is ClientChunk
        { LoadedFromServer: true, MapChunk: not null };

    // ---- Parallel chunk restore (fast seek / playback) ----
    // Main thread copies a chunk's live block ids; a worker decodes the recording, overlays the
    // recorded changes at the current time and compares; the main thread writes only the blocks
    // that differ, all chunks of one column in a single commit (one relight and redraw).
    private const int MaxRestoreJobs = 8;
    private readonly Dictionary<ReplayChunkKey, RestoreJob> restoreJobs = new();
    private readonly HashSet<ReplayChunkKey> parallelBackground = new();

    private sealed class RestoreJob(ReplayChunkKey key, double time, int[] liveSolid, int[] liveFluid)
    {
        public ReplayChunkKey Key { get; } = key;
        public double Time { get; } = time;
        public int[] LiveSolid { get; } = liveSolid;
        public int[] LiveFluid { get; } = liveFluid;
        public Task<RestoreResult>? Work { get; set; }
    }

    private sealed record RestoreResult(int[] Diffs, int[] Solid, int[] Fluid);

    private ReplayChunkKey? PickDeferred()
    {
        ReplayChunkKey? next = null;
        double best = double.MaxValue;
        foreach (var c in deferredBaseline)
        {
            if (InObservation(c)) return c;
            if (SeekMode == DirectorReplaySeekMode.NearOnly) continue;
            double d = Focus is { } focus
                ? Math.Floor(focus.RingDistance(c.X + 0.5d, c.Z + 0.5d))
                : observationCenter is (double ox, double oz)
                    ? Math.Sqrt((c.X - ox) * (c.X - ox) + (c.Z - oz) * (c.Z - oz))
                    : 0;
            d = d * 4096 - c.Y;
            if (d < best) { best = d; next = c; }
        }
        return next;
    }

    private double RefreshOrder(ReplayChunkKey c, int i)
        => InObservation(c) ? -1e18 + i
            : Focus is { } focus ? Math.Floor(focus.RingDistance(c.X + 0.5d, c.Z + 0.5d)) * 4096 - c.Y
            : i;

    private void AdvanceParallelRefresh(Stopwatch timer)
    {
        // Start jobs: nearest first, and the rest of that chunk's column with it.
        while (restoreJobs.Count < MaxRestoreJobs && historyRefreshQueue.Count > 0)
        {
            var queued = historyRefreshQueue.ToArray();
            int bestIndex = 0;
            double bestKey = double.MaxValue;
            for (int i = 0; i < queued.Length; i++)
            {
                double order = RefreshOrder(queued[i], i);
                if (order < bestKey) { bestKey = order; bestIndex = i; }
            }
            var pick = queued[bestIndex];
            var batch = queued.Where(c => c.X == pick.X && c.Z == pick.Z && c.Dimension == pick.Dimension)
                .Take(Math.Max(1, MaxRestoreJobs - restoreJobs.Count)).ToHashSet();
            historyRefreshQueue.Clear();
            foreach (var c in queued) if (!batch.Contains(c)) historyRefreshQueue.Enqueue(c);
            foreach (var c in batch) StartRestoreJob(c);
        }

        // Apply finished jobs, one column per commit.
        var ready = restoreJobs.Values.Where(j => j.Work is { IsCompleted: true }).ToList();
        foreach (var column in ready.GroupBy(j => (j.Key.X, j.Key.Z, j.Key.Dimension)))
        {
            ApplyRestoreColumn(column.ToList());
            if (!HasBaselineTime(timer)) break;
        }
    }

    private void StartRestoreJob(ReplayChunkKey key)
    {
        var chunk = game.WorldMap.GetChunk(key.X, key.Y + key.Dimension * GlobalConstants.DimensionSizeInChunks, key.Z);
        if (!Loaded(key) || chunk is null || chunk.Disposed || (!chunk.Unpack_ReadOnly() && chunk.Data is null) || chunk.Data is not { } data)
        {
            // Unloaded: the chunk arrival hook queues it again on delivery.
            historyRefreshSet.Remove(key); parallelBackground.Remove(key);
            return;
        }
        var liveSolid = new int[ChunkBlockCount];
        var liveFluid = new int[ChunkBlockCount];
        data.TakeBulkReadLock();
        try
        {
            for (int i = 0; i < ChunkBlockCount; i++) { liveSolid[i] = data.GetBlockIdUnsafe(i); liveFluid[i] = data.GetFluid(i); }
        }
        finally { data.ReleaseBulkReadLock(); }
        var job = new RestoreJob(key, requestedTime, liveSolid, liveFluid);
        baselineChunks.TryGetValue(key, out var baseline);
        BlockKey[] eventKeys = eventKeysByChunk.GetValueOrDefault(key) ?? [];
        job.Work = Task.Run(() => ComputeRestore(job, baseline, eventKeys));
        restoreJobs[key] = job;
    }

    // Worker thread: reads only data that is fixed after start (baselines, recorded changes).
    private RestoreResult ComputeRestore(RestoreJob job, DirectorReplayChunkSnapshot? baseline, BlockKey[] eventKeys)
    {
        int[] solid, fluid;
        if (baseline is not null)
        {
            bool captured = baseline.CapturedAtSeconds <= job.Time;
            solid = DirectorReplayChunkCodec.Decode(captured ? baseline.SolidRuns : null, ChunkBlockCount);
            fluid = DirectorReplayChunkCodec.Decode(captured ? baseline.FluidRuns : null, ChunkBlockCount);
        }
        else
        {
            // No recorded baseline: keep live blocks, set only positions with recorded changes.
            solid = (int[])job.LiveSolid.Clone();
            fluid = (int[])job.LiveFluid.Clone();
        }
        foreach (var key in eventKeys)
        {
            if (!blockEventsByPosition.TryGetValue(key, out var changes)) continue;
            int at = LastPositionEvent(changes, job.Time);
            if (at < 0) continue;
            var change = changes[at];
            int local = (key.Y & 31) * 1024 + (key.Z & 31) * 32 + (key.X & 31);
            solid[local] = change.SolidBlockId; fluid[local] = change.FluidBlockId;
        }
        var diffs = new List<int>();
        for (int i = 0; i < ChunkBlockCount; i++)
            if (solid[i] != job.LiveSolid[i] || fluid[i] != job.LiveFluid[i]) diffs.Add(i);
        return new RestoreResult(diffs.ToArray(), solid, fluid);
    }

    private void ApplyRestoreColumn(List<RestoreJob> jobs)
    {
        bool wasApplying = BeginApplyingState();
        try
        {
            var bulk = capi.World.GetBlockAccessorBulkUpdate(synchronize: false, relight: true);
            bulk.ReadFromStagedByDefault = true;
            var applied = new List<RestoreJob>();
            foreach (var job in jobs)
            {
                var key = job.Key;
                restoreJobs.Remove(key);
                parallelBackground.Remove(key);
                if (job.Work!.IsFaulted || !Loaded(key))
                {
                    if (job.Work.IsFaulted) capi.Logger.Warning("VS Director: chunk restore failed at {0}: {1}", key, job.Work.Exception?.GetBaseException().Message);
                    historyRefreshSet.Remove(key);
                    continue;
                }
                var result = job.Work.Result;
                BlockKey At(int index) => new(key.X * 32 + index % 32, key.Y * 32 + index / 1024, key.Z * 32 + index / 32 % 32, key.Dimension);
                foreach (int index in result.Diffs)
                    StageBlockPair(bulk, At(index).ToBlockPos(), result.Solid[index], result.Fluid[index]);
                // Playback moved on while the worker ran: recorded positions follow the current time.
                if (Math.Abs(job.Time - requestedTime) > 0.000001d && eventKeysByChunk.TryGetValue(key, out var eventKeys))
                    foreach (var blockKey in eventKeys)
                    {
                        if (!blockEventsByPosition.TryGetValue(blockKey, out var changes)) continue;
                        int at = LastPositionEvent(changes, requestedTime);
                        if (at < 0) continue;
                        StageBlockPair(bulk, blockKey.ToBlockPos(), changes[at].SolidBlockId, changes[at].FluidBlockId);
                    }
                applied.Add(job);
            }
            bulk.Commit();
            foreach (var job in applied)
            {
                var key = job.Key;
                RestoreChunkBlockEntities(key);
                historyRefreshSet.Remove(key);
            }
        }
        finally { applyingState(wasApplying); }
    }

    // Block entities only where one is recorded or live, instead of checking all 32768 positions.
    private void RestoreChunkBlockEntities(ReplayChunkKey key)
    {
        var positions = new HashSet<BlockKey>();
        if (entitiesByChunk.TryGetValue(key, out var recorded))
            foreach (var e in recorded) positions.Add(new(e.X, e.Y, e.Z, e.Dimension));
        if (eventKeysByChunk.TryGetValue(key, out var eventKeys))
            foreach (var k in eventKeys) positions.Add(k);
        var live = game.WorldMap.GetChunk(key.X, key.Y + key.Dimension * GlobalConstants.DimensionSizeInChunks, key.Z);
        foreach (var e in DirectorGameCompatibility.BlockEntities(live))
            positions.Add(new(e.Pos.X, e.Pos.Y, e.Pos.Z, key.Dimension));
        foreach (var blockKey in positions)
        {
            var position = blockKey.ToBlockPos();
            TryGetReplayBlockEntity(position, requestedTime, out var entity);
            bool restore = entity is not null || capi.World.BlockAccessor.GetBlockEntity(position) is not null;
            if (!restore) continue;
            if (entity is not null) RecreateBlockEntity(entity); else RemoveBlockEntity(position);
        }
    }

    private void ScheduleDeferredBaseline()
    {
        // Fast seek also restores during ordinary event playback; otherwise a lagging event phase
        // starved the chunks next to the player.
        bool phaseAllows = phase == ApplyPhase.None || FastSeek && phase == ApplyPhase.Events;
        if (FastSeek)
        {
            // Several background chunks at once: they are compared on worker threads.
            while (deferredBaseline.Count > 0 && phaseAllows && parallelBackground.Count < MaxRestoreJobs)
            {
                if (PickDeferred() is not { } pick) break;
                deferredBaseline.Remove(pick);
                if (!Loaded(pick)) continue; // The normal chunk arrival hook restores it on delivery.
                parallelBackground.Add(pick);
                if (historyRefreshSet.Add(pick)) historyRefreshQueue.Enqueue(pick);
            }
            return;
        }
        if (deferredBaseline.Count == 0 || !phaseAllows || backgroundRefresh.HasValue) return;
        ReplayChunkKey? next = null;
        double best = double.MaxValue;
        foreach (var c in deferredBaseline)
        {
            if (InObservation(c)) { next = c; break; }
            // Near only: far chunks wait until the camera comes close.
            if (SeekMode == DirectorReplaySeekMode.NearOnly) continue;
            // Same order as the first rebuild: whole rings out from the recording player
            // (the way ahead counts as nearer), then top down so surfaces show early.
            double d = Focus is { } focus
                ? Math.Floor(focus.RingDistance(c.X + 0.5d, c.Z + 0.5d))
                : observationCenter is (double ox, double oz)
                    ? Math.Sqrt((c.X - ox) * (c.X - ox) + (c.Z - oz) * (c.Z - oz))
                    : 0;
            d = d * 4096 - c.Y;
            if (d < best) { best = d; next = c; }
        }
        if (next is not { } key || (HasPendingChunkRefresh && !InObservation(key))) return;
        deferredBaseline.Remove(key);
        if (!Loaded(key)) return; // The normal chunk arrival hook restores it on delivery.
        backgroundRefresh = key;
        backgroundCompared = false;
        backgroundComparison = 0;
        backgroundIndices.Clear();
        if (historyRefreshSet.Add(key)) historyRefreshQueue.Enqueue(key);
    }
    public void ObserveServerRecordingChunkLoad(int x, int internalY, int z)
    {
        if (!started) return;
        // Chunks from a dimension visited later in the take are stored beside
        // the start snapshot, so the internal Y names the dimension.
        int dimension = Math.DivRem(internalY, GlobalConstants.DimensionSizeInChunks, out int y);
        var key = new ReplayChunkKey(x, y, z, dimension);
        if (baselineChunks.TryGetValue(key, out var chunk)
            ? !document.HasHistoricalBaselines || chunk.CapturedAtSeconds <= requestedTime
            : sparsePositions.ContainsKey(key))
        {
            deferredBaseline.Remove(key);
            if (backgroundRefresh == key) backgroundRefresh = null;
            parallelBackground.Remove(key);
            // Buried below the recorded surface: the camera above ground cannot see it.
            if (phase != ApplyPhase.Baseline && IsBuried(key))
            {
                skippedBuried.Add(key);
                return;
            }
            if (restoreJobs.Remove(key)) historyRefreshSet.Remove(key);
            // The rebuild has not reached this chunk yet and will write it from the
            // live blocks the server just sent; restoring it now only repeats that
            // work and stalls the rebuild while the server streams chunks in.
            if (phase == ApplyPhase.Baseline && historyRefreshChunk != key
                && baselineChunkOrder.TryGetValue(key, out int order) && order > baselineChunkIndex)
            {
                rebuildStats.SkippedRefreshes++;
                return;
            }
            if (historyRefreshChunk == key) historyRefreshIndex = 0;
            else if (historyRefreshSet.Add(key)) historyRefreshQueue.Enqueue(key);
            if (phase != ApplyPhase.Baseline)
                SyncReason = $"server sent chunk {x},{y},{z} (dimension {dimension}){(InObservation(key) ? string.Empty : " outside camera area, background")}";
        }
    }
    private const int ChunkSize = GlobalConstants.ChunkSize;
    private const int ChunkBlockCount = ChunkSize * ChunkSize * ChunkSize;
    private const int CommitBatchSize = 4096;
    private const int MinimumOperationBudget = 4096;
    private const int BlockEntityOperationCost = 512;
    private const int BlockEntityScanCost = 8;
    // Marking a chunk dirty is cheap; the tessellator thread does the work.
    // Two per frame (the old limit) left a 4000-chunk view-distance replay at
    // "rebuilding chunks 95.5%" for thousands of frames after every seek.
    private const int MaxChunkRedrawsPerAdvance = 96;
    private const double ChunkRedrawBudgetMilliseconds = 2d;
    private const double BaselineWorkBudgetMilliseconds = 4d;
    private const string LiveRealityObservationTaskCode =
        "vsdirector-replay-live-reality-observations";

    private readonly ICoreClientAPI capi;
    private readonly ClientMain game;
    private readonly DirectorReplayDocument document;
    private readonly Action<bool> applyingState;
    private readonly Func<bool> isApplyingState;
    private readonly int mainThreadId;

    private readonly Dictionary<BlockKey, BlockPair> originalBlocks = new();
    private readonly Dictionary<BlockKey, DirectorReplayBlockEntitySnapshot> originalBlockEntities = new();
    private readonly HashSet<BlockKey> touchedBlockEntities = new();
    // Animation callbacks from these entities describe replay state, not a
    // live server transition. The marker lets capture hooks distinguish that
    // case even when a replay reuses the world's existing entity instance.
    private readonly ConditionalWeakTable<BlockEntity, ReplayBlockEntityMarker>
        replayBlockEntities = new();
    private readonly Dictionary<ReplayChunkKey, DirectorReplayChunkSnapshot> baselineChunks;
    /// <summary>Position in WorldSnapshot.Chunks of the snapshot baselineChunks keeps for each key.</summary>
    private readonly Dictionary<ReplayChunkKey, int> baselineChunkOrder = new();
    private readonly Dictionary<BlockKey, DirectorReplayBlockEntitySnapshot> baselineBlockEntitySnapshots;
    private readonly Dictionary<BlockKey, IReadOnlyList<DirectorReplayBlockEvent>> blockEventsByPosition;
    private readonly HashSet<BlockKey> legacyEmptyStarts = new();
    private readonly List<DirectorReplayBlockEvent> legacyCompletions = new();
    private readonly Dictionary<ReplayChunkKey, BlockKey[]> sparsePositions;
    private readonly Dictionary<ReplayChunkKey, DirectorReplayBlockEntitySnapshot[]> entitiesByChunk;
    private int historicalSnapshotIndex;
    private readonly Queue<BlockKey> restoreUnobservedEntities = new();
    private int unobservedPeak = 1;
    private readonly HashSet<BlockKey> baselineBlockEntities;
    private readonly HashSet<string> unavailableBlockEntityClasses = new(StringComparer.Ordinal);
    private readonly Dictionary<BlockKey, DirectorReplayBlockEvent> pendingEventBlockEntities = new();
    private readonly Queue<BlockKey> pendingEventBlockEntityKeys = new();
    private readonly Queue<ChunkRedraw> pendingChunkRedraws = new();
    private readonly HashSet<ChunkRedraw> pendingChunkRedrawSet = new();
    // Network callbacks may arrive off-thread. Keep immutable coordinates and
    // merge them until the client thread can snapshot the live world safely.
    private readonly object liveRealityObservationSync = new();
    private readonly Dictionary<BlockKey, LiveRealityObservationKind>
        pendingLiveRealityObservations = new();
    private bool liveRealityObservationTaskQueued;
    private int nextBlockEvent;
    private IEnumerator<DirectorReplayBlockEvent>? indexedSeek;
    private DirectorReplayBlockEvent? nextIndexedChange;
    // Joined recording parts have no pages of their own, but their changes are ordered and indexed by position too.
    private bool UseIndexedSeek => document.HasHistoricalBaselines
        || (document.Pages is not null && document.WorldSnapshot.Chunks.All(c => c.CapturedAtSeconds == 0));
    private IEnumerator<DirectorReplayBlockEvent>? deferredChunks;
    private DirectorReplayBlockEvent? nextDeferredBlock;
    private DirectorReplayChunkSnapshot[] historicalChunks = [];
    private int historicalChunkIndex, historicalComparisonIndex, historicalChangeIndex;
    private int[]? historicalSolid, historicalFluid;
    private bool historicalCompared;
    private BlockPos[]? historicalBlockEntities;
    private int historicalBlockEntityIndex;
    private readonly List<int> historicalChanges = new();
    private Dictionary<ReplayChunkKey, BlockKey[]> baselineOriginalKeys = new();
    private double appliedTime;
    private double requestedTime;
    private double baselineTime;
    private ApplyPhase phase;
    private int baselineChunkIndex;
    // Rebuild order: position i of the rebuild writes Chunks[baselinePermutation[i]].
    // Nearest the camera / followed player first, top down, so terrain appears from
    // the viewer outward instead of in the order the recording captured it.
    private int[] baselinePermutation = Array.Empty<int>();

    /// <summary>Recording player and where they are heading, in chunks; set by the manager.</summary>
    internal DirectorReplayTerrainFocus? Focus { get; set; }

    private void BuildBaselinePermutation()
    {
        var chunks = document.WorldSnapshot.Chunks;
        var order = new int[chunks.Count];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        DirectorReplayTerrainFocus focus = Focus
            ?? (observationCenter is (double ox, double oz) ? new DirectorReplayTerrainFocus(ox, oz, ox, oz)
            : new DirectorReplayTerrainFocus(document.WorldSnapshot.CenterChunkX, document.WorldSnapshot.CenterChunkZ,
                document.WorldSnapshot.CenterChunkX, document.WorldSnapshot.CenterChunkZ));
        var keys = new double[order.Length];
        for (int i = 0; i < order.Length; i++)
        {
            var c = chunks[i];
            // Whole chunk-distance rings from the player first (the way ahead counts as nearer);
            // within a ring, higher chunks first so the surface shows early.
            keys[i] = Math.Floor(focus.RingDistance(c.ChunkX + 0.5d, c.ChunkZ + 0.5d)) * 4096 - c.ChunkY;
        }
        Array.Sort(keys, order);
        baselinePermutation = order;
        baselineChunkOrder.Clear();
        for (int i = 0; i < order.Length; i++)
        {
            var c = chunks[order[i]];
            baselineChunkOrder[new ReplayChunkKey(c.ChunkX, c.ChunkY, c.ChunkZ, c.Dimension)] = i;
        }
    }

    private DirectorReplayChunkSnapshot BaselineChunkAt(int position)
        => document.WorldSnapshot.Chunks[position < baselinePermutation.Length ? baselinePermutation[position] : position];
    private int baselineBlockIndex;
    private int[]? baselineSolid;
    private int[]? baselineFluid;
    private bool baselineChunkPrepared;
    private int baselineComparisonIndex;
    private bool baselineComparisonComplete;
    private bool baselineUsesChangedIndices;
    private readonly List<int> baselineChangedIndices = new();
    private int baselineChangedIndex;
    private List<BlockPos>? baselineExtraBlockEntities;
    private int baselineExtraChunkIndex;
    private BlockPos[]? baselineExtraChunkPositions;
    private int baselineExtraChunkPositionIndex;
    private bool baselineExtraScanComplete;
    private int baselineExtraBlockEntityIndex;
    private int baselineBlockEntityIndex;
    private long baselineProcessedBlocks;
    private int baselineRedrawPeak;
    private readonly Stopwatch baselineClock = new();
    private readonly RebuildDiagnostics rebuildStats = new();

    /// <summary>
    /// Where a rebuild spends its time, for the 5 s heartbeat and the final
    /// "replay world rebuilt" debug line. Times are main-thread work only;
    /// the rest of the wall-clock time is frames the rebuild did not run in.
    /// </summary>
    private sealed class RebuildDiagnostics
    {
        public long Frames, RefreshFrames, ChunkTicks, RefreshTicks, UnobservedTicks, ExtraScanTicks,
            ExtraRemoveTicks, RecreateTicks, RedrawTicks, SlowestRecreateTicks;
        public int Recreated, Unobserved, ExtraRemoved, Redraws, SkippedRefreshes;
        public string SlowestRecreate = "";
        public double NextHeartbeat;

        public void Reset()
        {
            Frames = RefreshFrames = ChunkTicks = RefreshTicks = UnobservedTicks = ExtraScanTicks = 0;
            ExtraRemoveTicks = RecreateTicks = RedrawTicks = SlowestRecreateTicks = 0;
            Recreated = Unobserved = ExtraRemoved = Redraws = SkippedRefreshes = 0;
            SlowestRecreate = "";
            NextHeartbeat = 5d;
        }

        public static double Ms(long ticks) => ticks * 1000d / Stopwatch.Frequency;

        public string Breakdown()
            => string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "{0} frames ({1} spent restoring live chunks, {2:0} ms, {15} arrivals left to the rebuild); work ms: chunks {3:0}, unobserved BEs {4:0} ({5}), "
                + "extra BE scan {6:0}, extra BE removal {7:0} ({8}), BE recreate {9:0} ({10}, slowest {11:0.0} ms {12}), redraws {13:0} ({14})",
                Frames, RefreshFrames, Ms(RefreshTicks), Ms(ChunkTicks), Ms(UnobservedTicks), Unobserved,
                Ms(ExtraScanTicks), Ms(ExtraRemoveTicks), ExtraRemoved, Ms(RecreateTicks), Recreated,
                Ms(SlowestRecreateTicks), SlowestRecreate, Ms(RedrawTicks), Redraws, SkippedRefreshes);
    }

    private string RebuildStep()
    {
        if (HasPendingChunkRefresh) return "restoring live chunks";
        if (baselineChunkIndex < document.WorldSnapshot.Chunks.Count) return "chunk blocks";
        if (restoreUnobservedEntities.Count > 0) return "unobserved block entities";
        if (!baselineExtraScanComplete) return "extra block entity scan";
        if (baselineExtraBlockEntities is { } extra && baselineExtraBlockEntityIndex < extra.Count) return "extra block entity removal";
        if (baselineBlockEntityIndex < document.WorldSnapshot.BlockEntities.Count) return "block entity recreate";
        return pendingChunkRedraws.Count > 0 ? "chunk redraws" : "finishing";
    }

    private void RebuildHeartbeat()
    {
        if (phase != ApplyPhase.Baseline || baselineClock.Elapsed.TotalSeconds < rebuildStats.NextHeartbeat)
        {
            return;
        }

        rebuildStats.NextHeartbeat = baselineClock.Elapsed.TotalSeconds + 5d;
        capi.Logger.Debug(
            "VS Director: replay rebuild for {0:0.##} s still running after {1:0.0} s, step '{2}': chunks {3}/{4}, "
            + "unobserved BEs left {5}, extra scan {6}/{4}, extra BEs {7}/{8}, BEs {9}/{10}, redraws queued {11}, live chunk refresh queued {12}; {13}",
            baselineTime, baselineClock.Elapsed.TotalSeconds, RebuildStep(),
            baselineChunkIndex, document.WorldSnapshot.Chunks.Count,
            restoreUnobservedEntities.Count, baselineExtraChunkIndex,
            baselineExtraBlockEntityIndex, baselineExtraBlockEntities?.Count ?? 0,
            baselineBlockEntityIndex, document.WorldSnapshot.BlockEntities.Count,
            pendingChunkRedraws.Count, historyRefreshQueue.Count + (historyRefreshChunk.HasValue ? 1 : 0),
            rebuildStats.Breakdown());
    }
    private volatile bool started;
    private bool synchronizing;
    private volatile bool disposed;

    public DirectorReplayWorldPlayback(
        ICoreClientAPI capi,
        ClientMain game,
        DirectorReplayDocument document,
        Action<bool> applyingState,
        Func<bool> isApplyingState)
    {
        this.capi = capi;
        this.game = game;
        this.document = document;
        this.applyingState = applyingState;
        this.isApplyingState = isApplyingState;
        mainThreadId = Environment.CurrentManagedThreadId;
        baselineChunks = document.WorldSnapshot.Chunks
            .GroupBy(chunk => new ReplayChunkKey(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension))
            .ToDictionary(group => group.Key, group => group.Last());
        for (int i = 0; i < document.WorldSnapshot.Chunks.Count; i++)
        {
            var c = document.WorldSnapshot.Chunks[i];
            baselineChunkOrder[new ReplayChunkKey(c.ChunkX, c.ChunkY, c.ChunkZ, c.Dimension)] = i;
        }
        baselineBlockEntitySnapshots = document.WorldSnapshot.BlockEntities
            .GroupBy(snapshot => new BlockKey(snapshot.X, snapshot.Y, snapshot.Z, snapshot.Dimension))
            .ToDictionary(group => group.Key, group => group.Last());
        blockEventsByPosition = document.Pages is { } pages
            ? pages.BlockPositions.ToDictionary(
                item => new BlockKey(item.X, item.Y, item.Z, item.Dimension),
                item => (IReadOnlyList<DirectorReplayBlockEvent>)new DirectorReplayList<DirectorReplayBlockEvent>(item.Indices.Length, index => document.BlockEvents[item.Indices[index]]))
            : document.BlockEvents
            .GroupBy(change => new BlockKey(change.X, change.Y, change.Z, change.Dimension))
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<DirectorReplayBlockEvent>)group.OrderBy(change => change.TimeSeconds).ToArray());
        baselineBlockEntities = document.WorldSnapshot.BlockEntities
            .Select(snapshot => new BlockKey(snapshot.X, snapshot.Y, snapshot.Z, snapshot.Dimension))
            .ToHashSet();
        entitiesByChunk = baselineBlockEntitySnapshots.Values
            .GroupBy(s => new ReplayChunkKey(s.X >> 5, s.Y >> 5, s.Z >> 5, s.Dimension))
            .ToDictionary(g => g.Key, g => g.ToArray());
        sparsePositions = blockEventsByPosition.Keys
            .Where(k => !baselineChunks.ContainsKey(new(k.X >> 5, k.Y >> 5, k.Z >> 5, k.Dimension)))
            .GroupBy(k => new ReplayChunkKey(k.X >> 5, k.Y >> 5, k.Z >> 5, k.Dimension))
            .ToDictionary(g => g.Key, g => g.ToArray());
        if (!document.HasHistoricalBaselines) RepairLegacyPlacements();
        eventKeysByChunk = blockEventsByPosition.Keys
            .GroupBy(k => new ReplayChunkKey(k.X >> 5, k.Y >> 5, k.Z >> 5, k.Dimension)).ToDictionary(g => g.Key, g => g.ToArray());
        recordedChangesByChunk = blockEventsByPosition.Keys.Where(k => k.Dimension == document.WorldSnapshot.Dimension)
            .GroupBy(k => new ReplayChunkKey(k.X >> 5, k.Y >> 5, k.Z >> 5, k.Dimension)).ToDictionary(g => g.Key, g => g.ToArray());
        var skyChunks = document.WorldSnapshot.Chunks.ToArray();
        var skyCancel = skyOpenCancel.Token;
        _ = Task.Run(() =>
        {
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var report = new System.Text.StringBuilder();
                var open = DirectorReplaySkyOpenBoxes.Compute(skyChunks, report, skyCancel);
                skyOpenBoxes = open;
                capi.Logger.Notification("VS Director: strict surface keeps {0} of {1} recorded chunks ({2} ms).", open.Count, skyChunks.Length, watch.ElapsedMilliseconds);
                try
                {
                    string path = System.IO.Path.Combine(GamePaths.Logs, "vsdirector-surface-chunks.txt");
                    System.IO.File.WriteAllText(path,
                        $"Strict surface chunk report {DateTime.Now:yyyy-MM-dd HH:mm:ss}: kept {open.Count} of {skyChunks.Length} recorded chunks.\n"
                        + "Per map column (chunk X,Z): surface block heights, box range kept, recorded/kept/skipped box Y (box = 32 blocks, y = box*32).\n"
                        + report);
                    capi.Logger.Notification("VS Director: strict surface chunk report written to {0}", path);
                }
                catch (Exception exception) { capi.Logger.Debug("VS Director: surface chunk report not written: {0}", exception.Message); }
            }
            catch (OperationCanceledException) { }
            catch (Exception exception) { capi.Logger.Warning("VS Director: sky-open box scan failed: {0}", exception.Message); }
        }, skyCancel);
    }

    private void RepairLegacyPlacements()
    {
        // Older clients seeded newly initialized entities outside the snapshot
        // with their *placed* block ID at time zero, before a BE existed.
        foreach (var group in sparsePositions.Values)
        foreach (var key in group)
        {
            var history = blockEventsByPosition[key];
            if (history.Count < 2) continue;
            var first = history[0];
            var placed = history[1];
            if (first.TimeSeconds != 0 || !first.BlockEntityCaptured || !string.IsNullOrEmpty(first.BlockEntityClass)
                || first.SolidBlockId == 0 || placed.TimeSeconds <= 0 || placed.SolidBlockId != first.SolidBlockId
                || !placed.BlockEntityCaptured || placed.BlockEntityClass is not ("Sapling" or "KnappingSurface")) continue;
            var empty = first.DeepClone();
            empty.SolidBlockId = 0;
            legacyEmptyStarts.Add(key);
            var last = history[^1];
            DirectorReplayBlockEvent? removed = null;
            if (last.BlockEntityClass == "KnappingSurface" && KnappingCompletion(last) is double end)
            {
                removed = new DirectorReplayBlockEvent { TimeSeconds = end, X = key.X, Y = key.Y, Z = key.Z,
                    Dimension = key.Dimension, FluidBlockId = last.FluidBlockId, BlockEntityCaptured = true };
                legacyCompletions.Add(removed);
            }
            // Leave all intermediate voxel states backed by the original replay pages.
            blockEventsByPosition[key] = new DirectorReplayList<DirectorReplayBlockEvent>(
                history.Count + (removed is null ? 0 : 1),
                i => i == 0 ? empty : i == history.Count ? removed! : history[i]);
        }
        legacyCompletions.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));
    }

    private double? KnappingCompletion(DirectorReplayBlockEvent last)
    {
        var sounds = document.SoundEvents;
        int start = DirectorReplayTimeSearch.LowerBound(sounds, last.TimeSeconds, s => s.TimeSeconds);
        double hit = double.NegativeInfinity;
        for (int i = start; i < sounds.Count; i++)
        {
            var s = sounds[i];
            if (s.TimeSeconds > last.TimeSeconds + 1) break;
            if (s.RelativePosition || s.Action != DirectorReplaySoundAction.Play
                || Math.Floor(s.X) != last.X || Math.Floor(s.Y) != last.Y || Math.Floor(s.Z) != last.Z) continue;
            if (s.Location is "game:sounds/player/knap1.ogg" or "game:sounds/player/knap2.ogg") hit = s.TimeSeconds;
            if (s.TimeSeconds - hit <= .15 && s.Location is ("game:sounds/player/collect1.ogg"
                or "game:sounds/player/collect2.ogg" or "game:sounds/player/collect3.ogg"))
                return s.TimeSeconds;
        }
        return null;
    }

    public int ModifiedBlockCount => originalBlocks.Count;

    private bool HasPendingChunkRefresh => historyRefreshChunk.HasValue || historyRefreshQueue.Count > 0 || restoreJobs.Count > 0;

    // Incoming live chunks replace replay terrain even while paused. Their
    // restoration must keep the manager advancing until the queue is drained.
    public bool IsBusy
        => phase != ApplyPhase.None || HasPendingChunkRefresh || deferredBaseline.Count > 0 || pendingChunkRedraws.Count > 0;

    public bool IsSynchronizing => synchronizing
        || (HasPendingChunkRefresh && (observation is null
            || historyRefreshSet.Any(k => InObservation(k) && (HoldNearChunks || (k != backgroundRefresh && !parallelBackground.Contains(k))))))
        || (HoldNearChunks && observation is not null && deferredBaseline.Any(InObservation));

    /// <summary>
    /// Playback waits for chunks left for later (deferred) only right after loading or a
    /// jump. When the camera merely moves (a cut to another place), those chunks are
    /// restored first but playback keeps running; Full mode always waits.
    /// </summary>
    private bool holdNearChunks = true;
    private bool HoldNearChunks => holdNearChunks || SeekMode == DirectorReplaySeekMode.Full;

    private int ObservedDeferredCount()
        => deferredBaseline.Count(InObservation) + (backgroundRefresh is { } b && InObservation(b) ? 1 : 0)
            + parallelBackground.Count(InObservation);

    internal bool IsReplayBlockEntity(BlockEntity blockEntity)
        => started
            && !disposed
            && replayBlockEntities.TryGetValue(blockEntity, out _);

    public bool IsReady
        => started && !IsBusy;

    // Work a seek waits for, so the loading bar reports what is really left.
    private int syncNearPeak, syncBlocksTotal, syncBlocksDone;

    /// <summary>Chunks near the camera/player still to restore before playback resumes.</summary>
    internal int NearChunksLeft => observation is null ? 0
        : deferredBaseline.Count(InObservation) + historyRefreshSet.Count(InObservation);

    /// <summary>Seek catch-up: near chunks done/total and changed blocks set/total.</summary>
    internal (int ChunksDone, int ChunksTotal, int BlocksDone, int BlocksTotal) SyncWork()
    {
        int left = NearChunksLeft;
        syncNearPeak = Math.Max(syncNearPeak, left);
        int blocksDone = nextIndexedChange is null ? syncBlocksTotal : Math.Min(syncBlocksDone, syncBlocksTotal);
        return (syncNearPeak - left, syncNearPeak, blocksDone, syncBlocksTotal);
    }

    public string Phase => IsSynchronizing && phase != ApplyPhase.Baseline && SyncWork() is var work
            && (work.BlocksDone < work.BlocksTotal || work.ChunksDone < work.ChunksTotal)
        ? work.ChunksDone < work.ChunksTotal ? "near-chunks" : "seek-blocks"
        : HasPendingChunkRefresh ? "refresh" : phase switch
    {
        ApplyPhase.Baseline => "baseline",
        ApplyPhase.Events => "events",
        _ => "ready"
    };

    public double Progress
    {
        get
        {
            long totalBlocks = (long)document.WorldSnapshot.Chunks.Count * ChunkBlockCount;
            if (phase == ApplyPhase.Baseline)
            {
                if (baselineChunkIndex >= document.WorldSnapshot.Chunks.Count)
                {
                    // Block entities and chunk redraws after the last chunk.
                    if (restoreUnobservedEntities.Count > 0)
                    {
                        unobservedPeak = Math.Max(unobservedPeak, restoreUnobservedEntities.Count);
                        return 0.9d + (1d - restoreUnobservedEntities.Count / (double)unobservedPeak) * 0.05d;
                    }
                    baselineRedrawPeak = Math.Max(baselineRedrawPeak, pendingChunkRedraws.Count);
                    double tail = baselineRedrawPeak == 0
                        ? 0d
                        : 1d - pendingChunkRedraws.Count / (double)baselineRedrawPeak;
                    return 0.9d + Math.Clamp(tail, 0d, 1d) * 0.09d;
                }

                return totalBlocks <= 0L
                    ? 0.9d
                    : Math.Clamp(baselineProcessedBlocks / (double)totalBlocks * 0.9d, 0d, 0.9d);
            }

            if (IsSynchronizing)
            {
                // A seek: near chunks (each about as costly as 200 block changes) and changed blocks.
                var work = SyncWork();
                double total = work.ChunksTotal * 200d + work.BlocksTotal;
                if (total > 0)
                    return Math.Clamp((work.ChunksDone * 200d + work.BlocksDone) / total, 0d, 0.999d);
            }

            if (phase == ApplyPhase.Events)
            {
                int target = LastEventAtOrBefore(requestedTime);
                return target <= 0
                    ? 1d
                    : 0.9d + Math.Clamp(nextBlockEvent / (double)target, 0d, 1d) * 0.1d;
            }

            return started ? 1d : 0d;
        }
    }

    public void Start()
    {
        if (started || document.WorldSnapshot.Chunks.Count == 0)
        {
            return;
        }

        started = true;
        bool wasApplyingState = BeginApplyingState();
        try
        {
            BeginBaseline(0d);
            firstBaseline = true;
        }
        finally
        {
            applyingState(wasApplyingState);
        }
    }

    public void ApplyAt(double timeSeconds, bool synchronize = false)
    {
        if (!started)
        {
            return;
        }

        double time = double.IsFinite(timeSeconds)
            ? Math.Clamp(timeSeconds, 0d, document.DurationSeconds)
            : 0d;
        requestedTime = time;
        if (synchronize)
        {
            if (!synchronizing) { syncNearPeak = 0; syncBlocksTotal = 0; syncBlocksDone = 0; }
            synchronizing = true;
            SyncReason = $"seek to {time:0.###}s (applied {appliedTime:0.###}s)";
        }
        if (phase == ApplyPhase.Baseline)
        {
            if (time + 0.000001d < baselineTime)
            {
                SyncReason = $"full rebuild: time {time:0.###}s before running rebuild {baselineTime:0.###}s";
                BeginBaseline(time);
            }
            return;
        }

        if ((UseIndexedSeek && synchronize && time - appliedTime > 5d && phase == ApplyPhase.None)
            || (nextIndexedChange is not null && time + 0.000001d < baselineTime)
            || time + 0.000001d < appliedTime
            || (historicalSolid is not null && historicalChunkIndex < historicalChunks.Length
                && time + 0.000001d < historicalChunks[historicalChunkIndex].CapturedAtSeconds))
        {
            if (TryBeginIncrementalSeek(time))
            {
                return;
            }
            SyncReason = time + 0.000001d < appliedTime
                ? $"full rebuild: time went back {appliedTime - time:0.####}s ({appliedTime:0.###}s to {time:0.###}s)"
                : $"full rebuild: indexed seek {appliedTime:0.###}s to {time:0.###}s";
            BeginBaseline(time);
            return;
        }

        if (HasPendingEvent(time))
        {
            phase = ApplyPhase.Events;
            return;
        }

        appliedTime = time;
        if (phase == ApplyPhase.None)
        {
            synchronizing = false;
        }
    }

    public void Advance(int operationBudget)
    {
        if (!started || !IsBusy)
        {
            return;
        }

        int remaining = Math.Clamp(operationBudget, MinimumOperationBudget, 1000000);
        Stopwatch stopwatch = Stopwatch.StartNew();
        bool wasApplyingState = BeginApplyingState();
        try
        {
            // Read incoming live blocks before baseline/event work can overwrite
            // them; those values must survive in originalBlocks for replay exit.
            if (phase == ApplyPhase.Baseline)
            {
                rebuildStats.Frames++;
                RebuildHeartbeat();
            }

            ScheduleDeferredBaseline();
            if (holdNearChunks && observation is not null)
            {
                int waiting = ObservedDeferredCount();
                if (waiting > 0) SyncReason = $"restoring {waiting} chunks near the camera left for later after the jump";
                else if (!synchronizing && phase == ApplyPhase.None) holdNearChunks = false;
            }
            // During a seek too, once the near chunks are done: far background restores must not
            // block the event phase, or the catch-up never ends.
            if (FastSeek && phase == ApplyPhase.Events && HasPendingChunkRefresh
                && (!IsSynchronizing || !historyRefreshSet.Any(InObservation)))
            {
                // Share the frame: chunk restores get their own slice, then events get theirs.
                AdvanceHistoryRefresh(remaining, Stopwatch.StartNew());
                stopwatch.Restart();
            }
            else if (HasPendingChunkRefresh && (IsSynchronizing || phase == ApplyPhase.None))
            {
                long refreshStart = Stopwatch.GetTimestamp();
                AdvanceHistoryRefresh(remaining, stopwatch);
                if (phase == ApplyPhase.Baseline)
                {
                    rebuildStats.RefreshFrames++;
                    rebuildStats.RefreshTicks += Stopwatch.GetTimestamp() - refreshStart;
                }
                return;
            }

            if (phase == ApplyPhase.Baseline)
            {
                remaining = AdvanceBaseline(remaining, stopwatch);
                if (phase == ApplyPhase.Baseline)
                {
                    return;
                }
            }

            if (phase == ApplyPhase.Events && remaining > 0)
            {
                AdvanceEvents(remaining, stopwatch);
            }
        }
        finally
        {
            // Own time budget: baseline work may have used up the frame's, and
            // redraws starved behind it never let the baseline finish.
            bool rebuilding = phase == ApplyPhase.Baseline;
            long redrawStart = Stopwatch.GetTimestamp();
            int redrawsBefore = pendingChunkRedraws.Count;
            AdvancePendingChunkRedraws(
                MaxChunkRedrawsPerAdvance,
                Stopwatch.StartNew());
            if (rebuilding)
            {
                rebuildStats.RedrawTicks += Stopwatch.GetTimestamp() - redrawStart;
                rebuildStats.Redraws += Math.Max(0, redrawsBefore - pendingChunkRedraws.Count);
            }
            applyingState(wasApplyingState);
        }
    }

    private void BeginBaseline(double targetTime)
    {
        indexedSeek?.Dispose(); indexedSeek = null; nextIndexedChange = null;
        incrementalActive = false;
        holdNearChunks = true;
        deferredBaseline.Clear();
        skippedBuried.Clear();
        firstBaseline = false;
        backgroundRefresh = null;
        restoreJobs.Clear(); parallelBackground.Clear();
        historyRefreshQueue.Clear(); historyRefreshSet.Clear(); historyRefreshChunk = null; historySolid = historyFluid = null;
        requestedTime = Math.Clamp(targetTime, 0d, document.DurationSeconds);
        baselineTime = requestedTime;
        phase = ApplyPhase.Baseline;
        synchronizing = true;
        baselineChunkIndex = 0;
        BuildBaselinePermutation();
        baselineBlockIndex = 0;
        ReleaseBaselineArrays();
        baselineChunkPrepared = false;
        baselineComparisonIndex = 0;
        baselineComparisonComplete = false;
        baselineUsesChangedIndices = false;
        baselineChangedIndices.Clear();
        baselineChangedIndex = 0;
        baselineExtraBlockEntities = null;
        baselineExtraChunkIndex = 0;
        baselineExtraChunkPositions = null;
        baselineExtraChunkPositionIndex = 0;
        baselineExtraScanComplete = false;
        baselineExtraBlockEntityIndex = 0;
        baselineBlockEntityIndex = 0;
        baselineProcessedBlocks = 0L;
        baselineRedrawPeak = 0;
        baselineClock.Restart();
        rebuildStats.Reset();
        capi.Logger.Debug(
            "VS Director: replay rebuild started for {0:0.##} s ({1} chunks, {2} block entities, {3} original blocks kept, {4} touched block entities).",
            requestedTime, document.WorldSnapshot.Chunks.Count, document.WorldSnapshot.BlockEntities.Count,
            originalBlocks.Count, touchedBlockEntities.Count);
        pendingEventBlockEntities.Clear();
        pendingEventBlockEntityKeys.Clear();
        baselineOriginalKeys = originalBlocks.Keys.GroupBy(k => new ReplayChunkKey(k.X >> 5, k.Y >> 5, k.Z >> 5, k.Dimension))
            .ToDictionary(g => g.Key, g => g.ToArray());
        historicalChunks = !document.HasHistoricalBaselines ? [] : document.WorldSnapshot.Chunks
            .Where(c => c.CapturedAtSeconds > targetTime).OrderBy(c => c.CapturedAtSeconds).ToArray();
        historicalChunkIndex = 0;
        restoreUnobservedEntities.Clear();
        unobservedPeak = 1;
        foreach (var key in touchedBlockEntities)
        {
            if (IsFutureChunk(key, targetTime)) restoreUnobservedEntities.Enqueue(key);
        }
        ResetHistoricalChunk();
        deferredChunks?.Dispose();
        deferredChunks = DeferredEvents(targetTime).GetEnumerator();
        nextDeferredBlock = deferredChunks.MoveNext() ? deferredChunks.Current : null;
    }

    /// <summary>
    /// Seek by redoing only the blocks that changed between the applied time and
    /// <paramref name="time"/>: each gets its last recorded state at the target (or its
    /// baseline / original block when it had none yet). Cost follows the number of edits,
    /// not the size of the recorded world. Falls back (false) to a full rebuild when a
    /// later-captured chunk or an inferred legacy completion lies between the two times.
    /// </summary>
    private bool TryBeginIncrementalSeek(double time)
    {
        // Scrubbing: a new jump while the last incremental seek is still applying widens its
        // range; every position changed anywhere in it is set to the new target, so blocks the
        // last seek already touched are redone and the world ends up consistent.
        bool restarting = incrementalActive && phase == ApplyPhase.Events;
        // Chunks still being restored in the background (or after a server packet) read the
        // seek time block by block, so a seek may start while they run.
        if (SeekMode == DirectorReplaySeekMode.Full || !UseIndexedSeek) return false;
        // Fast seek: ordinary event playback still applying is no reason to rebuild everything;
        // every position changed between the two times is set to its target state below.
        bool eventsOnly = FastSeek && phase == ApplyPhase.Events && nextIndexedChange is null;
        if (!restarting && !eventsOnly && (phase != ApplyPhase.None || nextIndexedChange is not null || pendingEventBlockEntities.Count > 0))
        {
            capi.Logger.Debug("VS Director: full rebuild instead of incremental seek to {0:0.###} s: busy ({1}, pending block entities {2}).",
                time, phase, pendingEventBlockEntities.Count);
            return false;
        }
        double low = Math.Min(time, appliedTime), high = Math.Max(time, appliedTime);
        if (restarting)
        {
            low = Math.Min(low, incrementalLow);
            high = Math.Max(high, incrementalHigh);
        }
        // Server recordings capture chunks all through the take. A chunk captured inside the
        // jumped range is handled on its own: going forward it is restored whole from its
        // recorded baseline; going back its blocks return to the live terrain they replaced.
        var crossed = document.WorldSnapshot.Chunks
            .Where(c => c.CapturedAtSeconds > low + 0.000001d && c.CapturedAtSeconds <= high + 0.000001d).ToList();
        string? refuse = crossed.Count > 0 && !document.HasHistoricalBaselines ? "a chunk was first recorded inside the jumped range"
            : crossed.Count > 96 && !FastSeek ? $"{crossed.Count} chunks were first recorded inside the jumped range"
            : legacyCompletions.Any(c => c.TimeSeconds > low + 0.000001d && c.TimeSeconds <= high + 0.000001d) ? "legacy completions in range"
            : nextDeferredBlock is not null && nextDeferredBlock.TimeSeconds <= high + 0.000001d ? "deferred blocks pending"
            : null;
        if (refuse is not null)
        {
            capi.Logger.Debug("VS Director: full rebuild instead of incremental seek to {0:0.###} s: {1}.", time, refuse);
            return false;
        }
        var keys = new HashSet<BlockKey>();
        var restoreWhole = new List<ReplayChunkKey>();
        foreach (DirectorReplayChunkSnapshot c in crossed)
        {
            var chunkKey = new ReplayChunkKey(c.ChunkX, c.ChunkY, c.ChunkZ, c.Dimension);
            if (c.CapturedAtSeconds <= time + 0.000001d) restoreWhole.Add(chunkKey);
            else foreach (BlockKey original in baselineOriginalKeys.GetValueOrDefault(chunkKey) ?? []) keys.Add(original);
        }
        int end = LastEventAtOrBefore(high);
        for (int i = LastEventAtOrBefore(low); i < end; i++)
        {
            DirectorReplayBlockEvent change = document.BlockEvents[i];
            var key = new BlockKey(change.X, change.Y, change.Z, change.Dimension);
            if (legacyEmptyStarts.Contains(key))
            {
                capi.Logger.Debug("VS Director: full rebuild instead of incremental seek to {0:0.###} s: legacy empty start.", time);
                return false;
            }
            keys.Add(key);
            if (keys.Count > IncrementalSeekMaxPositions)
            {
                capi.Logger.Debug("VS Director: full rebuild instead of incremental seek to {0:0.###} s: over {1} changed blocks.", time, IncrementalSeekMaxPositions);
                return false;
            }
        }
        // Fast seek: only positions near the camera/player are set before playback resumes. The
        // chunks of every other changed position go to the background queue (nearest rings first),
        // whose restore puts each block in its state at the seek time. Applying all of them first
        // (126k blocks with their block entities) held playback for minutes.
        int farChunks = 0;
        if (FastSeek && observation is not null && keys.Count > 0)
        {
            var near = new HashSet<BlockKey>();
            foreach (BlockKey key in keys)
            {
                var chunkKey = new ReplayChunkKey(key.X >> 5, key.Y >> 5, key.Z >> 5, key.Dimension);
                if (InObservation(chunkKey)) near.Add(key);
                else if (deferredBaseline.Add(chunkKey)) farChunks++;
            }
            keys = near;
        }
        Stopwatch timer = Stopwatch.StartNew();
        indexedSeek?.Dispose(); indexedSeek = null; nextIndexedChange = null;
        pendingEventBlockEntities.Clear();
        pendingEventBlockEntityKeys.Clear();
        incrementalActive = true;
        holdNearChunks = true;
        incrementalLow = low;
        incrementalHigh = high;
        requestedTime = time;
        baselineTime = time;
        appliedTime = Math.Min(appliedTime, time);
        nextBlockEvent = LastEventAtOrBefore(time);
        synchronizing = true;
        SyncReason = $"incremental seek to {time:0.###}s ({keys.Count} changed blocks)";
        foreach (ReplayChunkKey whole in restoreWhole)
        {
            // Fast seek: chunks away from the camera and player wait in the background queue
            // (nearest rings first) instead of holding up the seek.
            if (FastSeek && observation is not null && !InObservation(whole)) { deferredBaseline.Add(whole); continue; }
            if (historyRefreshSet.Add(whole)) historyRefreshQueue.Enqueue(whole);
        }
        if (keys.Count == 0)
        {
            appliedTime = time;
            phase = HasPendingEvent(time) ? ApplyPhase.Events : ApplyPhase.None;
            synchronizing = phase != ApplyPhase.None;
            incrementalActive = false;
            return true;
        }
        syncBlocksTotal = keys.Count; syncBlocksDone = 0;
        indexedSeek = IncrementalStates(keys.OrderBy(k => (k.Dimension, k.Y >> 5, k.X >> 5, k.Z >> 5)).ToList(), time).GetEnumerator();
        nextIndexedChange = indexedSeek.MoveNext() ? indexedSeek.Current : null;
        phase = ApplyPhase.Events;
        capi.Logger.Debug("VS Director: incremental seek to {0:0.###} s, {1} changed blocks found in {2:0.0} ms ({3} chunks restored whole, {4} far chunks left to the background).",
            time, keys.Count, timer.Elapsed.TotalMilliseconds, restoreWhole.Count, farChunks);
        return true;
    }

    /// <summary>State of each position at <paramref name="time"/>, as block events the event phase applies.</summary>
    private IEnumerable<DirectorReplayBlockEvent> IncrementalStates(List<BlockKey> keys, double time)
    {
        ReplayChunkKey? decoded = null;
        int[]? solid = null, fluid = null;
        foreach (BlockKey key in keys)
        {
            if (!blockEventsByPosition.TryGetValue(key, out var changes)) continue;
            int index = LastPositionEvent(changes, time);
            if (index >= 0)
            {
                var change = changes[index].DeepClone();
                if (!change.BlockEntityCaptured)
                {
                    for (int i = index - 1; i >= 0; i--)
                    {
                        var previous = changes[i];
                        if (!previous.BlockEntityCaptured) continue;
                        change.BlockEntityCaptured = true; change.BlockEntityClass = previous.BlockEntityClass;
                        change.BlockEntityData = previous.BlockEntityData; break;
                    }
                }
                change.TimeSeconds = Math.Min(change.TimeSeconds, time);
                yield return change;
                continue;
            }
            // Before its first recorded change: the recorded baseline, or the live block it replaced.
            var chunkKey = new ReplayChunkKey(key.X >> 5, key.Y >> 5, key.Z >> 5, key.Dimension);
            if (baselineChunks.TryGetValue(chunkKey, out var chunk)
                && !(document.HasHistoricalBaselines && chunk.CapturedAtSeconds > time + 0.000001d))
            {
                if (decoded != chunkKey)
                {
                    bool empty = !document.HasHistoricalBaselines && chunk.CapturedAtSeconds > 0;
                    solid = DirectorReplayChunkCodec.Decode(empty ? null : chunk.SolidRuns, ChunkBlockCount);
                    fluid = DirectorReplayChunkCodec.Decode(empty ? null : chunk.FluidRuns, ChunkBlockCount);
                    decoded = chunkKey;
                }
                int local = (key.Y & 31) * 1024 + (key.Z & 31) * 32 + (key.X & 31);
                DirectorReplayBlockEntitySnapshot? entity = baselineBlockEntitySnapshots.GetValueOrDefault(key);
                yield return new DirectorReplayBlockEvent
                {
                    TimeSeconds = time, X = key.X, Y = key.Y, Z = key.Z, Dimension = key.Dimension,
                    SolidBlockId = solid![local], FluidBlockId = fluid![local],
                    BlockEntityCaptured = true,
                    BlockEntityClass = entity?.ClassName ?? string.Empty,
                    BlockEntityData = entity?.Data ?? Array.Empty<byte>()
                };
            }
            else if (originalBlocks.TryGetValue(key, out var original))
            {
                yield return new DirectorReplayBlockEvent
                {
                    TimeSeconds = time, X = key.X, Y = key.Y, Z = key.Z, Dimension = key.Dimension,
                    SolidBlockId = original.SolidBlockId, FluidBlockId = original.FluidBlockId
                };
            }
        }
    }

    private IEnumerable<DirectorReplayBlockEvent> DeferredEvents(double targetTime)
    {
        int i = 0;
        // Indexed reconstruction already includes inferred completions at or before the seek.
        if (UseIndexedSeek)
            while (i < legacyCompletions.Count && legacyCompletions[i].TimeSeconds <= targetTime + .000001) i++;
        if (!document.HasHistoricalBaselines)
            foreach (var change in DirectorReplayDeferredChunks.Events(document.WorldSnapshot))
            {
                while (i < legacyCompletions.Count && legacyCompletions[i].TimeSeconds < change.TimeSeconds)
                    yield return legacyCompletions[i++];
                yield return change;
            }
        while (i < legacyCompletions.Count) yield return legacyCompletions[i++];
    }

    private int AdvanceBaseline(int budget, Stopwatch stopwatch)
    {
        long chunkStart = Stopwatch.GetTimestamp();
        IBulkBlockAccessor bulk = capi.World.GetBlockAccessorBulkUpdate(
            synchronize: false,
            relight: true);
        bulk.ReadFromStagedByDefault = true;
        int staged = 0;
        while (budget > 0
            && HasBaselineTime(stopwatch)
            && baselineChunkIndex < document.WorldSnapshot.Chunks.Count)
        {
            DirectorReplayChunkSnapshot chunk = BaselineChunkAt(baselineChunkIndex);
            var chunkKey = new ReplayChunkKey(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension);
            // Before the first frame these columns still contain live terrain. Restore them
            // from the recorded baseline and position history as the camera approaches.
            // Every rebuild (not only the first) restores far chunks in the background
            // after playback resumes, unless the user asked for full rebuilds.
            if (!baselineChunkPrepared && IsBuried(chunkKey)
                && (chunk.CapturedAtSeconds == 0 || (document.HasHistoricalBaselines && chunk.CapturedAtSeconds <= baselineTime)))
            {
                skippedBuried.Add(chunkKey);
                baselineProcessedBlocks += ChunkBlockCount;
                CompleteBaselineChunk();
                continue;
            }
            if ((firstBaseline || SeekMode != DirectorReplaySeekMode.Full) && observation is not null && !InObservation(chunkKey)
                && !baselineChunkPrepared
                && (chunk.CapturedAtSeconds == 0 || (document.HasHistoricalBaselines && chunk.CapturedAtSeconds <= baselineTime)))
            {
                deferredBaseline.Add(chunkKey);
                baselineProcessedBlocks += ChunkBlockCount;
                CompleteBaselineChunk();
                continue;
            }
            if (document.HasHistoricalBaselines && chunk.CapturedAtSeconds > baselineTime)
            {
                // Preserve the live background where this clip has no historical baseline yet.
                var originals = baselineOriginalKeys.GetValueOrDefault(new(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension)) ?? [];
                while (budget > 0 && HasBaselineTime(stopwatch) && baselineBlockIndex < originals.Length)
                {
                    var key = originals[baselineBlockIndex++];
                    if (originalBlocks.TryGetValue(key, out var original) && OriginalsAreCurrent(key))
                    {
                        bulk.SetBlock(original.SolidBlockId, key.ToBlockPos(), BlockLayersAccess.Solid);
                        bulk.SetBlock(original.FluidBlockId, key.ToBlockPos(), BlockLayersAccess.Fluid);
                        staged++;
                        if (staged >= CommitBatchSize) { bulk.Commit(); bulk.ReadFromStagedByDefault = true; staged = 0; }
                    }
                    budget--;
                }
                if (baselineBlockIndex >= originals.Length) { baselineProcessedBlocks += ChunkBlockCount; CompleteBaselineChunk(); }
                continue;
            }
            if (!baselineChunkPrepared)
            {
                baselineSolid = ArrayPool<int>.Shared.Rent(ChunkBlockCount);
                baselineFluid = ArrayPool<int>.Shared.Rent(ChunkBlockCount);
                DirectorReplayChunkCodec.DecodeInto(
                    !document.HasHistoricalBaselines && chunk.CapturedAtSeconds > 0 ? null : chunk.SolidRuns,
                    baselineSolid.AsSpan(0, ChunkBlockCount));
                DirectorReplayChunkCodec.DecodeInto(
                    !document.HasHistoricalBaselines && chunk.CapturedAtSeconds > 0 ? null : chunk.FluidRuns,
                    baselineFluid.AsSpan(0, ChunkBlockCount));
                baselineChangedIndices.Clear();
                baselineChangedIndex = 0;
                baselineBlockIndex = 0;
                baselineComparisonIndex = 0;
                baselineComparisonComplete = false;
                baselineUsesChangedIndices = false;
                baselineChunkPrepared = true;
            }

            if (!baselineComparisonComplete)
            {
                ChunkComparisonResult result = AdvanceChangedBlockComparison(
                    chunk,
                    baselineSolid!,
                    baselineFluid!,
                    baselineChangedIndices,
                    ref baselineComparisonIndex,
                    ref budget,
                    stopwatch);
                if (result == ChunkComparisonResult.Pending)
                {
                    break;
                }

                baselineComparisonComplete = true;
                baselineUsesChangedIndices = result == ChunkComparisonResult.Complete;
                if (!baselineUsesChangedIndices)
                {
                    baselineChangedIndices.Clear();
                }
            }

            if (baselineUsesChangedIndices)
            {
                while (budget > 0
                    && HasBaselineTime(stopwatch)
                    && baselineChangedIndex < baselineChangedIndices.Count)
                {
                    int index = baselineChangedIndices[baselineChangedIndex++];
                    staged += StageBaselineBlock(bulk, chunk, index, baselineSolid!, baselineFluid!);
                    budget--;
                    if (staged >= CommitBatchSize)
                    {
                        bulk.Commit();
                        bulk.ReadFromStagedByDefault = true;
                        staged = 0;
                    }
                }

                if (baselineChangedIndex < baselineChangedIndices.Count)
                {
                    break;
                }

                baselineProcessedBlocks += ChunkBlockCount;
                CompleteBaselineChunk();
                continue;
            }

            while (budget > 0
                && HasBaselineTime(stopwatch)
                && baselineBlockIndex < ChunkBlockCount)
            {
                int index = baselineBlockIndex++;
                staged += StageBaselineBlock(bulk, chunk, index, baselineSolid!, baselineFluid!);
                baselineProcessedBlocks++;
                budget--;
                if (staged >= CommitBatchSize)
                {
                    bulk.Commit();
                    bulk.ReadFromStagedByDefault = true;
                    staged = 0;
                }
            }

            if (baselineBlockIndex >= ChunkBlockCount)
            {
                CompleteBaselineChunk();
            }
        }

        if (staged > 0)
        {
            bulk.Commit();
        }
        rebuildStats.ChunkTicks += Stopwatch.GetTimestamp() - chunkStart;

        if (baselineChunkIndex >= document.WorldSnapshot.Chunks.Count
            && AdvanceBaselineBlockEntities(ref budget, stopwatch)
            && pendingChunkRedraws.Count == 0)
        {
            nextBlockEvent = UseIndexedSeek ? LastEventAtOrBefore(baselineTime) : 0;
            if (UseIndexedSeek)
            {
                indexedSeek = IndexedStateAt(baselineTime).GetEnumerator();
                nextIndexedChange = indexedSeek.MoveNext() ? indexedSeek.Current : null;
            }
            appliedTime = 0d;
            capi.Logger.Debug(
                "VS Director: replay world rebuilt for {0:0.##} s in {1:0.0} s ({2} chunks, {3} block entities, {4} chunk redraws peak); {5}",
                baselineTime,
                baselineClock.Elapsed.TotalSeconds,
                document.WorldSnapshot.Chunks.Count,
                document.WorldSnapshot.BlockEntities.Count,
                baselineRedrawPeak,
                rebuildStats.Breakdown());
            phase = HasPendingEvent(requestedTime) ? ApplyPhase.Events : ApplyPhase.None;
            if (phase == ApplyPhase.None)
            {
                appliedTime = requestedTime;
                synchronizing = false;
            }
        }

        return budget;
    }

    private int StageBaselineBlock(
        IBulkBlockAccessor bulk,
        DirectorReplayChunkSnapshot chunk,
        int index,
        int[] solid,
        int[] fluid)
    {
        int localX = index % ChunkSize;
        int localZ = index / ChunkSize % ChunkSize;
        int localY = index / (ChunkSize * ChunkSize);
        BlockPos position = new(
            chunk.ChunkX * ChunkSize + localX,
            chunk.ChunkY * ChunkSize + localY,
            chunk.ChunkZ * ChunkSize + localZ,
            chunk.Dimension);
        return StageBlockPair(bulk, position, solid[index], fluid[index]);
    }

    private bool AdvanceBaselineBlockEntities(ref int budget, Stopwatch stopwatch)
    {
        long sectionStart = Stopwatch.GetTimestamp();
        int unobservedBefore = restoreUnobservedEntities.Count;
        try
        {
            return AdvanceBaselineBlockEntitySteps(ref budget, stopwatch, ref sectionStart);
        }
        finally
        {
            rebuildStats.Unobserved += Math.Max(0, unobservedBefore - restoreUnobservedEntities.Count);
        }
    }

    private bool AdvanceBaselineBlockEntitySteps(ref int budget, Stopwatch stopwatch, ref long sectionStart)
    {
        void Lap(ref long field, ref long start)
        {
            long now = Stopwatch.GetTimestamp();
            field += now - start;
            start = now;
        }

        while (budget >= BlockEntityOperationCost && HasBaselineTime(stopwatch)
            && restoreUnobservedEntities.TryDequeue(out var key))
        {
            var position = key.ToBlockPos();
            int cost = BlockEntityOperationCost;
            if (originalBlockEntities.Remove(key, out var original))
            {
                RecreateBlockEntity(original);
                if (capi.World.BlockAccessor.GetBlockEntity(position) is { } restored)
                    UnmarkReplayBlockEntity(restored);
            }
            else if (capi.World.BlockAccessor.GetBlockEntity(position) is null)
            {
                // Nothing to restore and nothing to remove: most touched positions
                // after a long playback are plain blocks. Charging them a full block
                // entity operation made this step take ~50 s on a 1.3M-position seek.
                cost = 1;
            }
            else RemoveBlockEntity(position);
            touchedBlockEntities.Remove(key);
            originalBlocks.Remove(key);
            budget -= cost;
        }
        Lap(ref rebuildStats.UnobservedTicks, ref sectionStart);
        if (restoreUnobservedEntities.Count > 0) return false;
        baselineExtraBlockEntities ??= new List<BlockPos>();
        if (!baselineExtraScanComplete)
        {
            baselineExtraScanComplete = AdvanceExtraBlockEntityScan(ref budget, stopwatch);
            Lap(ref rebuildStats.ExtraScanTicks, ref sectionStart);
            if (!baselineExtraScanComplete)
            {
                return false;
            }
        }

        while (budget >= BlockEntityOperationCost
            && HasBaselineTime(stopwatch)
            && baselineExtraBlockEntityIndex < baselineExtraBlockEntities.Count)
        {
            BlockPos position = baselineExtraBlockEntities[baselineExtraBlockEntityIndex++];
            PreserveOriginalBlockEntity(position);
            RemoveBlockEntity(position);
            rebuildStats.ExtraRemoved++;
            budget -= BlockEntityOperationCost;
        }

        Lap(ref rebuildStats.ExtraRemoveTicks, ref sectionStart);
        if (baselineExtraBlockEntityIndex < baselineExtraBlockEntities.Count)
        {
            return false;
        }

        while (budget >= BlockEntityScanCost
            && HasBaselineTime(stopwatch)
            && baselineBlockEntityIndex < document.WorldSnapshot.BlockEntities.Count)
        {
            DirectorReplayBlockEntitySnapshot snapshot =
                document.WorldSnapshot.BlockEntities[baselineBlockEntityIndex++];
            if (deferredBaseline.Contains(new(snapshot.X >> 5, snapshot.Y >> 5, snapshot.Z >> 5, snapshot.Dimension))) continue;
            if (IsFutureChunk(new(snapshot.X, snapshot.Y, snapshot.Z, snapshot.Dimension), baselineTime))
            {
                budget -= BlockEntityScanCost;
                continue;
            }
            if (budget < BlockEntityOperationCost)
            {
                baselineBlockEntityIndex--;
                break;
            }
            long recreateStart = Stopwatch.GetTimestamp();
            RecreateBlockEntity(snapshot);
            long took = Stopwatch.GetTimestamp() - recreateStart;
            rebuildStats.Recreated++;
            if (took > rebuildStats.SlowestRecreateTicks)
            {
                rebuildStats.SlowestRecreateTicks = took;
                rebuildStats.SlowestRecreate = $"{snapshot.ClassName} at {snapshot.X},{snapshot.Y},{snapshot.Z}";
            }
            budget -= BlockEntityOperationCost;
        }

        Lap(ref rebuildStats.RecreateTicks, ref sectionStart);
        return baselineBlockEntityIndex >= document.WorldSnapshot.BlockEntities.Count;
    }

    private bool AdvanceExtraBlockEntityScan(ref int budget, Stopwatch stopwatch)
    {
        while (budget >= BlockEntityScanCost
            && HasBaselineTime(stopwatch)
            && baselineExtraChunkIndex < document.WorldSnapshot.Chunks.Count)
        {
            DirectorReplayChunkSnapshot chunkSnapshot =
                document.WorldSnapshot.Chunks[baselineExtraChunkIndex];
            if (deferredBaseline.Contains(new(chunkSnapshot.ChunkX, chunkSnapshot.ChunkY, chunkSnapshot.ChunkZ, chunkSnapshot.Dimension)))
            { baselineExtraChunkIndex++; continue; }
            if (document.HasHistoricalBaselines && chunkSnapshot.CapturedAtSeconds > baselineTime)
            { baselineExtraChunkIndex++; continue; }
            int internalChunkY = chunkSnapshot.ChunkY
                + chunkSnapshot.Dimension * GlobalConstants.DimensionSizeInChunks;
            IWorldChunk? chunk = game.WorldMap.GetChunk(
                chunkSnapshot.ChunkX,
                internalChunkY,
                chunkSnapshot.ChunkZ);
            if (baselineExtraChunkPositions is null)
            {
                baselineExtraChunkPositions = DirectorGameCompatibility.BlockEntities(chunk)
                    .Select(entity => new BlockPos(
                        entity.Pos.X,
                        entity.Pos.Y,
                        entity.Pos.Z,
                        chunkSnapshot.Dimension))
                    .ToArray();
                baselineExtraChunkPositionIndex = 0;
            }

            while (budget >= BlockEntityScanCost
                && HasBaselineTime(stopwatch)
                && baselineExtraChunkPositionIndex < baselineExtraChunkPositions.Length)
            {
                BlockPos position = baselineExtraChunkPositions[baselineExtraChunkPositionIndex++];
                if (!baselineBlockEntities.Contains(BlockKey.From(position)))
                {
                    baselineExtraBlockEntities!.Add(position);
                }
                budget -= BlockEntityScanCost;
            }

            if (baselineExtraChunkPositionIndex < baselineExtraChunkPositions.Length)
            {
                return false;
            }

            baselineExtraChunkPositions = null;
            baselineExtraChunkPositionIndex = 0;
            baselineExtraChunkIndex++;
        }

        return baselineExtraChunkIndex >= document.WorldSnapshot.Chunks.Count;
    }

    private void CompleteBaselineChunk()
    {
        baselineChunkIndex++;
        baselineBlockIndex = 0;
        ReleaseBaselineArrays();
        baselineChunkPrepared = false;
        baselineComparisonIndex = 0;
        baselineComparisonComplete = false;
        baselineUsesChangedIndices = false;
        baselineChangedIndices.Clear();
        baselineChangedIndex = 0;
    }

    private void ReleaseBaselineArrays()
    {
        if (baselineSolid is not null)
        {
            ArrayPool<int>.Shared.Return(baselineSolid);
            baselineSolid = null;
        }
        if (baselineFluid is not null)
        {
            ArrayPool<int>.Shared.Return(baselineFluid);
            baselineFluid = null;
        }
    }

    // Playback is paused while catching up after a seek, so fast seek spends more of each frame on it.
    private const double FastSeekWorkBudgetMilliseconds = 33d;
    private bool HasBaselineTime(Stopwatch stopwatch)
        => stopwatch.Elapsed.TotalMilliseconds < (FastSeek && synchronizing ? FastSeekWorkBudgetMilliseconds : BaselineWorkBudgetMilliseconds);

    private ChunkComparisonResult AdvanceChangedBlockComparison(
        DirectorReplayChunkSnapshot snapshot,
        int[] solid,
        int[] fluid,
        List<int> changed,
        ref int comparisonIndex,
        ref int budget,
        Stopwatch stopwatch)
    {
        if (comparisonIndex >= ChunkBlockCount)
        {
            return ChunkComparisonResult.Complete;
        }
        if (budget <= 0 || !HasBaselineTime(stopwatch))
        {
            return ChunkComparisonResult.Pending;
        }

        int internalChunkY = snapshot.ChunkY
            + snapshot.Dimension * GlobalConstants.DimensionSizeInChunks;
        IWorldChunk? chunk = game.WorldMap.GetChunk(snapshot.ChunkX, internalChunkY, snapshot.ChunkZ);
        if (chunk is null || chunk.Disposed || (!chunk.Unpack_ReadOnly() && chunk.Data is null))
        {
            return ChunkComparisonResult.Unavailable;
        }

        IChunkBlocks? data = chunk.Data;
        if (data is null)
        {
            return ChunkComparisonResult.Unavailable;
        }

        data.TakeBulkReadLock();
        try
        {
            while (budget > 0
                && HasBaselineTime(stopwatch)
                && comparisonIndex < ChunkBlockCount)
            {
                int index = comparisonIndex++;
                if (data.GetBlockIdUnsafe(index) != solid[index]
                    || data.GetFluid(index) != fluid[index])
                {
                    changed.Add(index);
                }
            }
        }
        finally
        {
            data.ReleaseBulkReadLock();
        }

        return comparisonIndex >= ChunkBlockCount
            ? ChunkComparisonResult.Complete
            : ChunkComparisonResult.Pending;
    }

    private void AdvanceEvents(int budget, Stopwatch stopwatch)
    {
        IBulkBlockAccessor? bulk = null;
        int staged = 0;
        while (HasPendingEvent(requestedTime)
            && HasBaselineTime(stopwatch)
            && budget > 0)
        {
            if (nextIndexedChange is null && historicalChunkIndex < historicalChunks.Length
                && historicalChunks[historicalChunkIndex].CapturedAtSeconds <= requestedTime + 0.000001d
                && (nextBlockEvent >= document.BlockEvents.Count
                    || historicalChunks[historicalChunkIndex].CapturedAtSeconds <= document.BlockEvents[nextBlockEvent].TimeSeconds))
            {
                if (staged > 0) { bulk!.Commit(); staged = 0; }
                AdvancePendingEventBlockEntities(ref budget, stopwatch);
                if (pendingEventBlockEntities.Count > 0) break;
                if (!AdvanceHistoricalChunk(ref budget, stopwatch)) break;
                continue;
            }
            bool indexed = nextIndexedChange is not null;
            bool deferred = !indexed && nextDeferredBlock is not null && (nextBlockEvent >= document.BlockEvents.Count
                || nextDeferredBlock.TimeSeconds <= document.BlockEvents[nextBlockEvent].TimeSeconds);
            DirectorReplayBlockEvent change = indexed ? nextIndexedChange! : deferred ? nextDeferredBlock! : document.BlockEvents[nextBlockEvent];
            BlockPos position = new(change.X, change.Y, change.Z, change.Dimension);
            BlockKey key = BlockKey.From(position);
            if (change.TimeSeconds == 0 && legacyEmptyStarts.Contains(key)) change = blockEventsByPosition[key][0];
            // An event without captured BE state is an opaque transition. Apply
            // the previous authoritative BE state before changing its block.
            if (!change.BlockEntityCaptured && pendingEventBlockEntities.ContainsKey(key))
            {
                break;
            }

            if (indexed) { nextIndexedChange = indexedSeek!.MoveNext() ? indexedSeek.Current : null; syncBlocksDone++; }
            else if (deferred) nextDeferredBlock = deferredChunks!.MoveNext() ? deferredChunks.Current : null;
            else nextBlockEvent++;
            budget--;
            appliedTime = Math.Max(appliedTime, change.TimeSeconds);
            if (change.Dimension == document.WorldSnapshot.Dimension &&
                deferredBaseline.Contains(new(change.X >> 5, change.Y >> 5, change.Z >> 5, change.Dimension))) continue;
            if (bulk is null)
            {
                bulk = capi.World.GetBlockAccessorBulkUpdate(synchronize: false, relight: true);
                bulk.ReadFromStagedByDefault = true;
            }
            staged += StageBlockPair(bulk, position, change.SolidBlockId, change.FluidBlockId);
            if (staged >= CommitBatchSize)
            {
                bulk.Commit();
                bulk.ReadFromStagedByDefault = true;
                staged = 0;
            }

            if (change.BlockEntityCaptured)
            {
                if (!pendingEventBlockEntities.ContainsKey(key))
                {
                    pendingEventBlockEntityKeys.Enqueue(key);
                }
                pendingEventBlockEntities[key] = change;
            }
        }

        if (staged > 0)
        {
            bulk!.Commit();
        }
        AdvancePendingEventBlockEntities(ref budget, stopwatch);

        if (!HasPendingEvent(requestedTime)
            && pendingEventBlockEntities.Count == 0
            && pendingEventBlockEntityKeys.Count == 0)
        {
            appliedTime = requestedTime;
            phase = ApplyPhase.None;
            synchronizing = false;
            incrementalActive = false;
        }
    }

    private void AdvancePendingEventBlockEntities(ref int budget, Stopwatch stopwatch)
    {
        DiscardStalePendingEventBlockEntityKeys();
        while (budget >= BlockEntityOperationCost
            && HasBaselineTime(stopwatch)
            && pendingEventBlockEntityKeys.Count > 0)
        {
            BlockKey key = pendingEventBlockEntityKeys.Peek();
            DirectorReplayBlockEvent change = pendingEventBlockEntities[key];

            BlockPos position = new(change.X, change.Y, change.Z, change.Dimension);
            if (string.IsNullOrWhiteSpace(change.BlockEntityClass))
            {
                RemoveBlockEntity(position);
            }
            else
            {
                ApplyBlockEntity(
                    new DirectorReplayBlockEntitySnapshot
                    {
                        X = change.X,
                        Y = change.Y,
                        Z = change.Z,
                        Dimension = change.Dimension,
                        ClassName = change.BlockEntityClass,
                        Data = change.BlockEntityData
                    },
                    // A state transition can finish an animation between
                    // the entity update and the next render frame. Always
                    // rebuild this event's chunk so the static mesh receives
                    // the closed/open door state deterministically.
                    forceRedraw: true);
            }

            pendingEventBlockEntityKeys.Dequeue();
            pendingEventBlockEntities.Remove(key);
            budget -= BlockEntityOperationCost;
            DiscardStalePendingEventBlockEntityKeys();
        }

    }

    private void DiscardStalePendingEventBlockEntityKeys()
    {
        while (pendingEventBlockEntityKeys.Count > 0
            && !pendingEventBlockEntities.ContainsKey(pendingEventBlockEntityKeys.Peek()))
        {
            pendingEventBlockEntityKeys.Dequeue();
        }
    }

    private bool HasPendingEvent(double timeSeconds)
        => nextIndexedChange is not null || (nextBlockEvent < document.BlockEvents.Count
            && document.BlockEvents[nextBlockEvent].TimeSeconds <= timeSeconds + 0.000001d)
            || (nextDeferredBlock is not null && nextDeferredBlock.TimeSeconds <= timeSeconds + 0.000001d)
            || (historicalChunkIndex < historicalChunks.Length && historicalChunks[historicalChunkIndex].CapturedAtSeconds <= timeSeconds + 0.000001d);

    private void ResetHistoricalChunk()
    {
        historicalSolid = historicalFluid = null;
        historicalComparisonIndex = historicalChangeIndex = 0;
        historicalCompared = false;
        historicalBlockEntities = null;
        historicalBlockEntityIndex = 0;
        historicalSnapshotIndex = 0;
        historicalChanges.Clear();
    }

    private bool AdvanceHistoricalChunk(ref int budget, Stopwatch stopwatch)
    {
        var chunk = historicalChunks[historicalChunkIndex];
        // Fast seek: a chunk first recorded later in the take, away from the camera/player, is not
        // written inline (about 35 ms each at 4 ms a frame left the world minutes behind playback).
        // The background queue restores it nearest ring first, at the current time.
        if (FastSeek && observation is not null && historicalSolid is null && !historicalCompared && historicalChangeIndex == 0)
        {
            var key = new ReplayChunkKey(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension);
            // Already queued for a whole restore (seek): that restore reads the current time.
            bool queued = historyRefreshSet.Contains(key) || deferredBaseline.Contains(key);
            if (queued || !InObservation(key))
            {
                if (queued) { }
                else if (!IsBuried(key)) deferredBaseline.Add(key);
                else skippedBuried.Add(key);
                appliedTime = Math.Max(appliedTime, chunk.CapturedAtSeconds);
                historicalChunkIndex++;
                ResetHistoricalChunk();
                return true;
            }
        }
        historicalSolid ??= DirectorReplayChunkCodec.Decode(chunk.SolidRuns, ChunkBlockCount);
        historicalFluid ??= DirectorReplayChunkCodec.Decode(chunk.FluidRuns, ChunkBlockCount);
        if (!historicalCompared)
        {
            var result = AdvanceChangedBlockComparison(chunk, historicalSolid, historicalFluid, historicalChanges,
                ref historicalComparisonIndex, ref budget, stopwatch);
            if (result == ChunkComparisonResult.Pending) return false;
            if (result == ChunkComparisonResult.Unavailable)
            {
                historicalChanges.Clear();
                for (int i = 0; i < ChunkBlockCount; i++) historicalChanges.Add(i);
            }
            historicalCompared = true;
        }
        var bulk = capi.World.GetBlockAccessorBulkUpdate(synchronize: false, relight: true);
        bulk.ReadFromStagedByDefault = true;
        int staged = 0;
        while (budget > 0 && HasBaselineTime(stopwatch) && historicalChangeIndex < historicalChanges.Count)
        {
            staged += StageBaselineBlock(bulk, chunk, historicalChanges[historicalChangeIndex++], historicalSolid, historicalFluid);
            budget--;
            if (staged >= CommitBatchSize) { bulk.Commit(); bulk.ReadFromStagedByDefault = true; staged = 0; }
        }
        if (staged > 0) bulk.Commit();
        if (historicalChangeIndex < historicalChanges.Count) return false;
        // The baseline is authoritative even where the block IDs did not change.
        // Captured block-entity events at this timestamp are applied after the chunk.
        historicalBlockEntities ??= DirectorGameCompatibility.BlockEntities(game.WorldMap.GetChunk(chunk.ChunkX,
            chunk.ChunkY + chunk.Dimension * GlobalConstants.DimensionSizeInChunks,
            chunk.ChunkZ)).Select(entity => new BlockPos(entity.Pos.X, entity.Pos.Y, entity.Pos.Z,
                chunk.Dimension)).ToArray();
        while (historicalBlockEntityIndex < historicalBlockEntities.Length
            && budget >= BlockEntityOperationCost && HasBaselineTime(stopwatch))
        {
            BlockPos position = historicalBlockEntities[historicalBlockEntityIndex++];
            if (!baselineBlockEntities.Contains(BlockKey.From(position))) RemoveBlockEntity(position);
            budget -= BlockEntityOperationCost;
        }
        if (historicalBlockEntityIndex < historicalBlockEntities.Length) return false;
        if (entitiesByChunk.TryGetValue(new(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension), out var snapshots))
        {
            while (historicalSnapshotIndex < snapshots.Length && budget >= BlockEntityOperationCost && HasBaselineTime(stopwatch))
            {
                RecreateBlockEntity(snapshots[historicalSnapshotIndex++]);
                budget -= BlockEntityOperationCost;
            }
            if (historicalSnapshotIndex < snapshots.Length) return false;
        }
        appliedTime = Math.Max(appliedTime, chunk.CapturedAtSeconds);
        historicalChunkIndex++;
        ResetHistoricalChunk();
        return true;
    }

    /// <summary>Numbers for the replay debug overlay (main thread; walks every recorded chunk, so call a few times a second).</summary>
    internal WorldDebugStats DebugStats()
    {
        var chunks = document.WorldSnapshot.Chunks;
        var pending = new HashSet<ReplayChunkKey>(deferredBaseline);
        foreach (var key in historyRefreshQueue) pending.Add(key);
        if (historyRefreshChunk is { } current) pending.Add(current);
        if (phase == ApplyPhase.Baseline)
            for (int i = baselineChunkIndex; i < chunks.Count; i++)
            {
                var c = BaselineChunkAt(i);
                pending.Add(new(c.ChunkX, c.ChunkY, c.ChunkZ, c.Dimension));
            }
        var open = skyOpenBoxes;
        int surface = 0, surfacePending = 0, pendingNear = 0, loaded = 0, recorded = 0;
        var columnsAll = new HashSet<(int, int, int)>();
        var columnsPending = new HashSet<(int, int, int)>();
        foreach (var c in chunks)
        {
            if (c is null) continue;
            recorded++;
            var key = new ReplayChunkKey(c.ChunkX, c.ChunkY, c.ChunkZ, c.Dimension);
            bool isPending = pending.Contains(key);
            columnsAll.Add((key.X, key.Z, key.Dimension));
            if (isPending) columnsPending.Add((key.X, key.Z, key.Dimension));
            if (open is not null && open.Contains((key.X, key.Y, key.Z, key.Dimension)))
            {
                surface++;
                if (isPending) surfacePending++;
            }
            if (isPending && InObservation(key)) pendingNear++;
            if (Loaded(key)) loaded++;
        }
        int now = LastEventAtOrBefore(requestedTime);
        int Since(double seconds) => now - LastEventAtOrBefore(requestedTime - seconds);
        return new WorldDebugStats(recorded, open is null ? -1 : surface, skippedBuried.Count, pending.Count, surfacePending,
            pendingNear, loaded, observation?.Count ?? 0, phase.ToString(), appliedTime, requestedTime,
            pendingChunkRedraws.Count, Since(60), Since(300), Since(600), document.BlockEvents.Count, SyncReason, observationChunkY,
            columnsAll.Count - columnsPending.Count, columnsAll.Count);
    }

    internal readonly record struct WorldDebugStats(int Recorded, int Surface, int Buried, int Pending, int SurfacePending,
        int PendingNear, int LoadedOnClient, int ObservationColumns, string Phase, double Applied, double Requested,
        int Redraws, int Changes1Min, int Changes5Min, int Changes10Min, int ChangesTotal, string SyncReason, (int Min, int Max)? UndergroundY,
        int ColumnsDone, int ColumnsTotal);

    private int LastEventAtOrBefore(double timeSeconds)
    {
        int low = 0;
        int high = document.BlockEvents.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (document.BlockEvents[middle].TimeSeconds <= timeSeconds + 0.000001d)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    private static int LastPositionEvent(IReadOnlyList<DirectorReplayBlockEvent> changes, double time)
    {
        int lo = 0, hi = changes.Count;
        while (lo < hi) { int mid = lo + (hi - lo) / 2; if (changes[mid].TimeSeconds <= time + 0.000001d) lo = mid + 1; else hi = mid; }
        return lo - 1;
    }

    private IEnumerable<DirectorReplayBlockEvent> IndexedStateAt(double time)
    {
        foreach (var changes in blockEventsByPosition.Values)
        {
            int index = LastPositionEvent(changes, time);
            if (index < 0) continue;
            var change = changes[index].DeepClone();
            if (!change.BlockEntityCaptured)
            {
                for (int i = index - 1; i >= 0; i--)
                {
                    var previous = changes[i];
                    if (!previous.BlockEntityCaptured) continue;
                    change.BlockEntityCaptured = true; change.BlockEntityClass = previous.BlockEntityClass;
                    change.BlockEntityData = previous.BlockEntityData; break;
                }
            }
            yield return change;
        }
    }

    // The chunk object the saved originals of each chunk position were read from. The client
    // swaps in a new object whenever the server sends a chunk, so the same object means the
    // replay may already have written to it and its blocks are not the live world's any more.
    private readonly Dictionary<ReplayChunkKey, IWorldChunk?> originalsChunk = new();

    private static ReplayChunkKey ChunkOf(BlockKey key) => new(key.X >> 5, key.Y >> 5, key.Z >> 5, key.Dimension);

    private IWorldChunk? LiveChunk(ReplayChunkKey key)
        => game.WorldMap.GetChunk(key.X, key.Y + key.Dimension * GlobalConstants.DimensionSizeInChunks, key.Z);

    /// <summary>Call before saving an original: forgets those read from a chunk the server has since replaced.</summary>
    private void TrackOriginals(BlockKey key)
    {
        ReplayChunkKey chunkKey = ChunkOf(key);
        IWorldChunk? live = LiveChunk(chunkKey);
        if (originalsChunk.TryGetValue(chunkKey, out IWorldChunk? known))
        {
            if (ReferenceEquals(known, live)) return;
            for (int index = 0; index < ChunkBlockCount; index++)
            {
                BlockKey stale = new(chunkKey.X * 32 + index % 32, chunkKey.Y * 32 + index / 1024,
                    chunkKey.Z * 32 + index / 32 % 32, chunkKey.Dimension);
                originalBlocks.Remove(stale);
                originalBlockEntities.Remove(stale);
                touchedBlockEntities.Remove(stale);
            }
        }
        originalsChunk[chunkKey] = live;
    }

    private bool OriginalsAreCurrent(BlockKey key)
        => LiveChunk(ChunkOf(key)) is { } live
            && originalsChunk.TryGetValue(ChunkOf(key), out IWorldChunk? known)
            && ReferenceEquals(known, live);

    private int StageBlockPair(
        IBulkBlockAccessor bulk,
        BlockPos position,
        int requestedSolid,
        int requestedFluid)
    {
        int currentSolid = bulk.GetBlock(position, BlockLayersAccess.Solid).BlockId;
        int currentFluid = bulk.GetBlock(position, BlockLayersAccess.Fluid).BlockId;
        int solid = FilterSolidBlock(requestedSolid, position);
        int fluid = FilterFluidBlock(requestedFluid);
        if (currentSolid == solid && currentFluid == fluid)
        {
            return 0;
        }

        BlockKey key = BlockKey.From(position);
        TrackOriginals(key);
        originalBlocks.TryAdd(key, new BlockPair(currentSolid, currentFluid));
        PreserveOriginalBlockEntity(position);
        int count = 0;
        if (currentSolid != solid)
        {
            bulk.SetBlock(solid, position, BlockLayersAccess.Solid);
            count++;
        }

        if (currentFluid != fluid)
        {
            bulk.SetBlock(fluid, position, BlockLayersAccess.Fluid);
            count++;
        }

        QueueChunkRedraw(position);

        return count;
    }

    private void AdvanceHistoryRefresh(int budget, Stopwatch timer)
    {
        if (FastSeek) { AdvanceParallelRefresh(timer); return; }
        bool wasApplying = BeginApplyingState();
        var bulk = capi.World.GetBlockAccessorBulkUpdate(synchronize: false, relight: true);
        bulk.ReadFromStagedByDefault = true; int staged = 0;
        try
        {
            while (budget > 0 && HasBaselineTime(timer))
            {
                if (historyRefreshChunk is null)
                {
                    // Camera/player area first, then the nearest ring to the recording player
                    // (not server arrival order, which put far chunks first).
                    if (historyRefreshQueue.Count == 0) break;
                    int queued = historyRefreshQueue.Count, bestIndex = 0;
                    double bestKey = double.MaxValue;
                    for (int i = 0; i < queued; i++)
                    {
                        var c = historyRefreshQueue.Dequeue();
                        double order = InObservation(c) ? double.MinValue + i
                            : Focus is { } focus ? Math.Floor(focus.RingDistance(c.X + 0.5d, c.Z + 0.5d)) * 4096 - c.Y
                            : i;
                        if (order < bestKey) { bestKey = order; bestIndex = i; }
                        historyRefreshQueue.Enqueue(c);
                    }
                    for (int i = 0; i < bestIndex; i++) historyRefreshQueue.Enqueue(historyRefreshQueue.Dequeue());
                    var next = historyRefreshQueue.Dequeue();
                    historyRefreshChunk = next; historyRefreshIndex = 0;
                    if (baselineChunks.TryGetValue(next, out var baseline))
                    {
                        bool captured = baseline.CapturedAtSeconds <= requestedTime;
                        historySolid = DirectorReplayChunkCodec.Decode(captured ? baseline.SolidRuns : null, ChunkBlockCount);
                        historyFluid = DirectorReplayChunkCodec.Decode(captured ? baseline.FluidRuns : null, ChunkBlockCount);
                    }
                }
                var chunk = historyRefreshChunk.Value;
                bool synthetic = backgroundRefresh == chunk;
                if (synthetic && !backgroundCompared)
                {
                    var result = AdvanceChangedBlockComparison(baselineChunks[chunk], historySolid!, historyFluid!,
                        backgroundIndices, ref backgroundComparison, ref budget, timer);
                    if (result == ChunkComparisonResult.Pending) break;
                    if (result == ChunkComparisonResult.Unavailable)
                    {
                        // A later packet enqueues a fresh restoration if this column was unloaded.
                        if (Loaded(chunk)) backgroundIndices.AddRange(Enumerable.Range(0, ChunkBlockCount));
                    }
                    if (Loaded(chunk))
                    {
                        static int Local(int x, int y, int z) => (y & 31) * 1024 + (z & 31) * 32 + (x & 31);
                        if (recordedChangesByChunk.TryGetValue(chunk, out var changedPositions))
                            backgroundIndices.AddRange(changedPositions.Select(k => Local(k.X, k.Y, k.Z)));
                        if (entitiesByChunk.TryGetValue(chunk, out var entities))
                            backgroundIndices.AddRange(entities.Select(e => Local(e.X, e.Y, e.Z)));
                        var live = game.WorldMap.GetChunk(chunk.X, chunk.Y + document.WorldSnapshot.Dimension * GlobalConstants.DimensionSizeInChunks, chunk.Z);
                        backgroundIndices.AddRange(DirectorGameCompatibility.BlockEntities(live).Select(e => Local(e.Pos.X, e.Pos.Y, e.Pos.Z)));
                    }
                    backgroundCompared = true;
                    if (backgroundIndices.Count == 0 || !Loaded(chunk))
                    {
                        historyRefreshSet.Remove(chunk);
                        historyRefreshChunk = backgroundRefresh = null;
                        historySolid = historyFluid = null;
                        continue;
                    }
                }
                int index = synthetic ? backgroundIndices[historyRefreshIndex++] : historyRefreshIndex++;
                var sparse = historySolid is null ? sparsePositions[chunk] : null;
                var key = sparse is null
                    ? new BlockKey(chunk.X * 32 + index % 32, chunk.Y * 32 + index / 1024, chunk.Z * 32 + index / 32 % 32, chunk.Dimension)
                    : sparse[index];
                var position = key.ToBlockPos();
                int solid = historySolid?[index] ?? 0, fluid = historyFluid?[index] ?? 0;
                bool known = sparse is null;
                if (historyRefreshIndex >= (synthetic ? backgroundIndices.Count : sparse?.Length ?? ChunkBlockCount))
                {
                    historyRefreshSet.Remove(chunk); historyRefreshChunk = null; historySolid = historyFluid = null;
                    if (synthetic) backgroundRefresh = null;
                }
                budget--;
                if (blockEventsByPosition.TryGetValue(key, out var changes))
                {
                    int at = LastPositionEvent(changes, requestedTime);
                    if (at >= 0)
                    {
                        var change = changes[at];
                        solid = change.SolidBlockId; fluid = change.FluidBlockId;
                        known = true;
                    }
                }
                if (!known) continue;
                TryGetReplayBlockEntity(position, requestedTime, out var entity);
                bool restoreEntity = entity is not null || capi.World.BlockAccessor.GetBlockEntity(position) is not null;
                staged += StageBlockPair(bulk, position, solid, fluid);
                if (restoreEntity)
                {
                    if (staged > 0) { bulk.Commit(); bulk.ReadFromStagedByDefault = true; staged = 0; }
                    if (entity is not null) RecreateBlockEntity(entity); else RemoveBlockEntity(position);
                    budget -= BlockEntityOperationCost;
                }
                if (staged >= CommitBatchSize) { bulk.Commit(); bulk.ReadFromStagedByDefault = true; staged = 0; }
            }
            if (staged > 0) bulk.Commit();
        }
        finally { applyingState(wasApplying); }
    }

    private int FilterSolidBlock(int requestedBlockId, BlockPos position)
    {
        if (!ValidBlockId(requestedBlockId))
        {
            return 0;
        }
        DirectorReplayWorldVisuals world = document.ViewportTimeline.Visuals.World;
        if (!world.ShowTerrain || requestedBlockId == 0)
        {
            return 0;
        }
        return requestedBlockId;
    }

    private int FilterFluidBlock(int requestedBlockId)
    {
        if (!ValidBlockId(requestedBlockId))
        {
            return 0;
        }
        DirectorReplayVisualSettings visuals = document.ViewportTimeline.Visuals;
        if (!visuals.World.ShowTerrain || requestedBlockId == 0)
        {
            return 0;
        }
        return requestedBlockId;
    }

    private void PreserveOriginalBlockEntity(BlockPos position)
    {
        BlockKey key = BlockKey.From(position);
        TrackOriginals(key);
        if (!touchedBlockEntities.Add(key))
        {
            return;
        }

        BlockEntity? blockEntity = capi.World.BlockAccessor.GetBlockEntity(position);
        if (blockEntity is null)
        {
            return;
        }

        try
        {
            originalBlockEntities[key] =
                DirectorReplaySerialization.CaptureBlockEntity(capi, position, blockEntity);
        }
        catch (Exception exception)
        {
            capi.Logger.Warning(
                "VS Director: could not preserve block entity at {0}: {1}",
                position,
                exception.Message);
        }
    }

    private void ApplyBlockEntity(
        DirectorReplayBlockEntitySnapshot snapshot,
        bool forceRedraw = false,
        bool forceRecreate = false)
    {
        if (string.IsNullOrWhiteSpace(snapshot.ClassName))
        {
            return;
        }
        // Playback: farmland keeps the block (look) but not its moisture/nutrient data, which is
        // 95% of all recorded block entities. Exports restore it fully.
        if (SkipFarmlandData && IsFarmland(snapshot.ClassName))
        {
            return;
        }

        // A replay can outlive a mod that registered one of its block entity
        // classes. Never pass an unknown class name into the game registry:
        // Vintage Story throws from SpawnBlockEntity on the render thread.
        Type? registeredClass;
        try { registeredClass = capi.ClassRegistry.GetBlockEntity(snapshot.ClassName); }
        catch (Exception exception)
        {
            registeredClass = null;
            LogUnavailableBlockEntity(snapshot.ClassName, exception.Message);
        }
        if (registeredClass is null)
        {
            LogUnavailableBlockEntity(snapshot.ClassName, "class is not registered by the current mod set");
            return;
        }

        BlockPos position = new(snapshot.X, snapshot.Y, snapshot.Z, snapshot.Dimension);
        PreserveOriginalBlockEntity(position);
        BlockKey key = BlockKey.From(position);
        touchedBlockEntities.Add(key);
        BlockEntity? current = capi.World.BlockAccessor.GetBlockEntity(position);
        string? currentClass = current is null
            ? null
            : capi.ClassRegistry.GetBlockEntityClass(current.GetType());
        bool replaced = forceRecreate
            || current is null
            || !string.Equals(currentClass, snapshot.ClassName, StringComparison.Ordinal);
        if (replaced)
        {
            if (current is not null)
            {
                UnmarkReplayBlockEntity(current);
                capi.World.BlockAccessor.RemoveBlockEntity(position);
            }

            try
            {
                capi.World.BlockAccessor.SpawnBlockEntity(snapshot.ClassName, position);
            }
            catch (Exception exception)
            {
                LogUnavailableBlockEntity(snapshot.ClassName, exception.Message);
                return;
            }
            current = capi.World.BlockAccessor.GetBlockEntity(position);
        }

        if (current is not null)
        {
            MarkReplayBlockEntity(current);
            DirectorReplaySerialization.ApplyBlockEntityData(
                current,
                snapshot.Data,
                capi.World,
                redrawOnClient: false);
            Action? animationRetessellated =
                DirectorReplaySerialization.CreateActiveAnimationRetessellationCallback(current);
            if (animationRetessellated is not null)
            {
                int internalChunkY = (position.Y >> 5)
                    + position.dimension * GlobalConstants.DimensionSizeInChunks;
                ReplayRemoteChunkPriorityPatch.RetessellateExistingChunkInOrder(
                    game.WorldMap,
                    position.X >> 5,
                    internalChunkY,
                    position.Z >> 5,
                    animationRetessellated);
            }
            // Existing block entities are responsible for requesting a redraw
            // when their visual state changes (for example, a beehive only
            // changes its mesh when Harvestable flips). Rebuilding the whole
            // chunk for every serialized timer/counter update is prohibitively
            // expensive during a replay event burst. New/replaced entities do
            // need one explicit mesh invalidation. Active animations are
            // promoted separately so detached-camera transitions do not wait
            // behind terrain near the real player.
            if (replaced || forceRedraw)
            {
                QueueChunkRedraw(position);
            }
        }
    }

    private void LogUnavailableBlockEntity(string className, string reason)
    {
        if (!unavailableBlockEntityClasses.Add(className)) return;
        capi.Logger.Warning(
            "VS Director: replay skipped unavailable block entity '{0}': {1}",
            className,
            reason);
    }

    private void RemoveBlockEntity(BlockPos position)
    {
        if (SkipFarmlandData && capi.World.BlockAccessor.GetBlockEntity(position) is { } farmland
            && IsFarmland(farmland.GetType().Name))
        {
            return;
        }
        PreserveOriginalBlockEntity(position);
        touchedBlockEntities.Add(BlockKey.From(position));
        BlockEntity? current = capi.World.BlockAccessor.GetBlockEntity(position);
        if (current is not null)
        {
            UnmarkReplayBlockEntity(current);
            capi.World.BlockAccessor.RemoveBlockEntity(position);
            QueueChunkRedraw(position);
        }
    }

    private void MarkReplayBlockEntity(BlockEntity blockEntity)
        => replayBlockEntities.GetValue(
            blockEntity,
            static _ => new ReplayBlockEntityMarker());

    private void UnmarkReplayBlockEntity(BlockEntity blockEntity)
    {
        DirectorReplaySerialization.InvalidateAnimationOwners(blockEntity);
        replayBlockEntities.Remove(blockEntity);
    }

    private void QueueChunkRedraw(BlockPos position)
    {
        int internalChunkY = (position.Y >> 5)
            + position.dimension * GlobalConstants.DimensionSizeInChunks;
        ChunkRedraw redraw = new(
            position.X >> 5,
            internalChunkY,
            position.Z >> 5);
        if (pendingChunkRedrawSet.Add(redraw))
        {
            pendingChunkRedraws.Enqueue(redraw);
        }
    }

    private void RecreateBlockEntity(DirectorReplayBlockEntitySnapshot snapshot)
        => ApplyBlockEntity(snapshot, forceRedraw: true, forceRecreate: true);

    public void ObserveLiveBlockChange(BlockPos position)
        => QueueLiveRealityObservation(position, LiveRealityObservationKind.Block);

    public void ObserveLiveBlockEntityState(BlockPos position)
        => QueueLiveRealityObservation(position, LiveRealityObservationKind.BlockEntityState);

    public void ObserveLiveBlockEntityPacket(BlockPos position)
        => QueueLiveRealityObservation(position, LiveRealityObservationKind.BlockEntityPacket);

    private void QueueLiveRealityObservation(
        BlockPos position,
        LiveRealityObservationKind kind)
    {
        if (position is null)
        {
            return;
        }

        BlockKey key = BlockKey.From(position);
        bool onMainThread = Environment.CurrentManagedThreadId == mainThreadId;
        if (onMainThread && isApplyingState())
        {
            return;
        }

        bool processImmediately = onMainThread && !ReplayChunkEntityInitializationPatch.IsInitializing;
        bool enqueueMainThreadTask = false;
        lock (liveRealityObservationSync)
        {
            if (disposed)
            {
                return;
            }

            pendingLiveRealityObservations.TryGetValue(
                key,
                out LiveRealityObservationKind pending);
            pendingLiveRealityObservations[key] = pending | kind;
            if (!processImmediately && !liveRealityObservationTaskQueued)
            {
                liveRealityObservationTaskQueued = true;
                enqueueMainThreadTask = true;
            }
        }

        if (processImmediately)
        {
            ProcessPendingLiveRealityObservations();
            return;
        }

        if (!enqueueMainThreadTask)
        {
            return;
        }

        try
        {
            capi.Event.EnqueueMainThreadTask(
                ProcessPendingLiveRealityObservations,
                LiveRealityObservationTaskCode);
        }
        catch (Exception exception)
        {
            lock (liveRealityObservationSync)
            {
                liveRealityObservationTaskQueued = false;
                pendingLiveRealityObservations.Clear();
            }
            capi.Logger.Warning(
                "VS Director: live replay-world isolation could not be queued from thread {0}: {1}",
                Environment.CurrentManagedThreadId,
                exception.GetBaseException().Message);
        }
    }

    private void ProcessPendingLiveRealityObservations()
    {
        KeyValuePair<BlockKey, LiveRealityObservationKind>[] observations;
        lock (liveRealityObservationSync)
        {
            liveRealityObservationTaskQueued = false;
            if (disposed || pendingLiveRealityObservations.Count == 0)
            {
                pendingLiveRealityObservations.Clear();
                return;
            }

            observations = pendingLiveRealityObservations.ToArray();
            pendingLiveRealityObservations.Clear();
        }

        if (!started || disposed)
        {
            return;
        }

        // Playback applies a replay snapshot under the same boundary used by
        // this queue. A network notification can therefore land between the
        // dequeue and the end of that boundary. Keep it queued until the
        // replay write is complete; dropping it leaves the live-world backup
        // stale and lets a later callback overwrite the replay state.
        if (isApplyingState())
        {
            RequeueLiveRealityObservations(observations);
            return;
        }

        foreach ((BlockKey key, LiveRealityObservationKind kind) in observations)
        {
            ProcessLiveRealityObservation(key, kind);
        }
    }

    private void RequeueLiveRealityObservations(
        IReadOnlyList<KeyValuePair<BlockKey, LiveRealityObservationKind>> observations)
    {
        bool enqueueMainThreadTask = false;
        lock (liveRealityObservationSync)
        {
            if (disposed)
            {
                return;
            }

            foreach ((BlockKey key, LiveRealityObservationKind kind) in observations)
            {
                pendingLiveRealityObservations.TryGetValue(
                    key,
                    out LiveRealityObservationKind pending);
                pendingLiveRealityObservations[key] = pending | kind;
            }

            if (pendingLiveRealityObservations.Count > 0
                && !liveRealityObservationTaskQueued)
            {
                liveRealityObservationTaskQueued = true;
                enqueueMainThreadTask = true;
            }
        }

        if (!enqueueMainThreadTask)
        {
            return;
        }

        try
        {
            capi.Event.EnqueueMainThreadTask(
                ProcessPendingLiveRealityObservations,
                LiveRealityObservationTaskCode);
        }
        catch (Exception exception)
        {
            lock (liveRealityObservationSync)
            {
                liveRealityObservationTaskQueued = false;
            }
            capi.Logger.Warning(
                "VS Director: deferred live replay-world isolation could not be rescheduled: {0}",
                exception.GetBaseException().Message);
        }
    }

    private void ProcessLiveRealityObservation(
        BlockKey key,
        LiveRealityObservationKind kind)
    {
        BlockPos position = key.ToBlockPos();
        if (!CanObserveReality(position, out BlockPair replayBlocks))
        {
            return;
        }

        bool wasApplyingState = BeginApplyingState();
        try
        {
            TrackOriginals(key);
            if ((kind & LiveRealityObservationKind.Block) != 0)
            {
                originalBlocks[key] = new BlockPair(
                    capi.World.BlockAccessor.GetBlock(
                        position,
                        BlockLayersAccess.Solid).BlockId,
                    capi.World.BlockAccessor.GetBlock(
                        position,
                        BlockLayersAccess.Fluid).BlockId);
            }

            if ((kind & (LiveRealityObservationKind.BlockEntityState
                | LiveRealityObservationKind.BlockEntityPacket)) != 0)
            {
                PreserveLatestRealityBlockEntity(position, key);
            }

            ReapplyReplayPosition(position, replayBlocks);
        }
        catch (Exception exception)
        {
            capi.Logger.Warning(
                "VS Director: queued live replay-world isolation failed at {0}, {1}, {2} " +
                "(dimension {3}, observation {4}, expected main thread {5}, current thread {6}): {7}",
                key.X,
                key.Y,
                key.Z,
                key.Dimension,
                kind,
                mainThreadId,
                Environment.CurrentManagedThreadId,
                exception.GetBaseException().Message);
        }
        finally
        {
            applyingState(wasApplyingState);
        }
    }

    public bool OwnsReplayBlockEntitySound(Vec3f position)
    {
        BlockPos blockPosition = new(
            (int)Math.Floor(position.X),
            (int)Math.Floor(position.Y),
            (int)Math.Floor(position.Z),
            document.WorldSnapshot.Dimension);
        return TryGetReplayBlockEntity(
                blockPosition,
                requestedTime,
                out DirectorReplayBlockEntitySnapshot? snapshot)
            && snapshot is not null;
    }

    private bool CanObserveReality(BlockPos position, out BlockPair replayBlocks)
    {
        replayBlocks = default;
        return started
            && !disposed
            && TryGetReplayBlockPair(position, requestedTime, out replayBlocks);
    }

    private void PreserveLatestRealityBlockEntity(BlockPos position, BlockKey key)
    {
        touchedBlockEntities.Add(key);
        BlockEntity? blockEntity = capi.World.BlockAccessor.GetBlockEntity(position);
        if (blockEntity is null)
        {
            originalBlockEntities.Remove(key);
            return;
        }

        originalBlockEntities[key] = CreateBlockEntitySnapshot(blockEntity, position);
    }

    private DirectorReplayBlockEntitySnapshot CreateBlockEntitySnapshot(
        BlockEntity blockEntity,
        BlockPos position)
        => new()
        {
            X = position.X,
            Y = position.Y,
            Z = position.Z,
            Dimension = position.dimension,
            ClassName = capi.ClassRegistry.GetBlockEntityClass(blockEntity.GetType()) ?? string.Empty,
            Data = DirectorReplaySerialization.SerializeBlockEntity(blockEntity)
        };

    private void ReapplyReplayPosition(BlockPos position, BlockPair replayBlocks)
    {
        bool wasApplyingState = BeginApplyingState();
        try
        {
            IBulkBlockAccessor bulk = capi.World.GetBlockAccessorBulkUpdate(
                synchronize: false,
                relight: true);
            bulk.ReadFromStagedByDefault = true;
            if (StageBlockPair(
                    bulk,
                    position,
                    replayBlocks.SolidBlockId,
                    replayBlocks.FluidBlockId) > 0)
            {
                bulk.Commit();
            }

            if (TryGetReplayBlockEntity(position, requestedTime, out DirectorReplayBlockEntitySnapshot? snapshot)
                && snapshot is not null)
            {
                RecreateBlockEntity(snapshot);
            }
            else
            {
                RemoveBlockEntity(position);
            }
        }
        finally
        {
            applyingState(wasApplyingState);
        }
    }

    private bool TryGetReplayBlockPair(
        BlockPos position,
        double timeSeconds,
        out BlockPair blocks)
    {
        BlockKey key = BlockKey.From(position);
        bool found = false;
        blocks = default;
        if (baselineChunks.TryGetValue(
                new ReplayChunkKey(position.X >> 5, position.Y >> 5, position.Z >> 5, position.dimension),
                out DirectorReplayChunkSnapshot? chunk))
        {
            if (document.HasHistoricalBaselines && chunk.CapturedAtSeconds > timeSeconds) return false;
            int index = (position.Y & (ChunkSize - 1)) * ChunkSize * ChunkSize
                + (position.Z & (ChunkSize - 1)) * ChunkSize
                + (position.X & (ChunkSize - 1));
            blocks = new BlockPair(
                chunk.CapturedAtSeconds <= timeSeconds ? ReadBlockRun(chunk.SolidRuns, index) : 0,
                chunk.CapturedAtSeconds <= timeSeconds ? ReadBlockRun(chunk.FluidRuns, index) : 0);
            found = true;
        }

        if (blockEventsByPosition.TryGetValue(key, out IReadOnlyList<DirectorReplayBlockEvent>? changes))
        {
            int index = LastPositionEvent(changes, timeSeconds);
            if (index >= 0)
            {
                var change = changes[index];
                blocks = new BlockPair(change.SolidBlockId, change.FluidBlockId);
                found = true;
            }
        }

        return found;
    }

    private bool TryGetReplayBlockEntity(
        BlockPos position,
        double timeSeconds,
        out DirectorReplayBlockEntitySnapshot? snapshot)
    {
        BlockKey key = BlockKey.From(position);
        snapshot = null;
        if (IsFutureChunk(key, timeSeconds)) return false;
        bool found = baselineChunks.ContainsKey(
                new ReplayChunkKey(position.X >> 5, position.Y >> 5, position.Z >> 5, position.dimension));
        baselineBlockEntitySnapshots.TryGetValue(key, out snapshot);

        if (blockEventsByPosition.TryGetValue(key, out IReadOnlyList<DirectorReplayBlockEvent>? changes))
        {
            for (int index = LastPositionEvent(changes, timeSeconds); index >= 0; index--)
            {
                var change = changes[index];
                found = true;
                if (!change.BlockEntityCaptured)
                {
                    continue;
                }

                snapshot = string.IsNullOrWhiteSpace(change.BlockEntityClass)
                    ? null
                    : new DirectorReplayBlockEntitySnapshot
                    {
                        X = change.X,
                        Y = change.Y,
                        Z = change.Z,
                        Dimension = change.Dimension,
                        ClassName = change.BlockEntityClass,
                        Data = change.BlockEntityData
                    };
                break;
            }
        }

        return found;
    }

    private bool IsFutureChunk(BlockKey key, double time)
        => document.HasHistoricalBaselines
            && baselineChunks.TryGetValue(new(key.X >> 5, key.Y >> 5, key.Z >> 5, key.Dimension), out var chunk)
            && chunk.CapturedAtSeconds > time;

    private static int ReadBlockRun(IReadOnlyList<DirectorReplayBlockRun> runs, int index)
    {
        int offset = 0;
        foreach (DirectorReplayBlockRun run in runs)
        {
            int end = offset + Math.Max(0, run.Length);
            if (index < end)
            {
                return run.BlockId;
            }
            offset = end;
        }

        return 0;
    }

    private void AdvancePendingChunkRedraws(int maximum, Stopwatch stopwatch)
    {
        baselineRedrawPeak = Math.Max(baselineRedrawPeak, pendingChunkRedraws.Count);
        int remaining = Math.Max(0, maximum);
        while (remaining-- > 0
            && pendingChunkRedraws.Count > 0
            && stopwatch.Elapsed.TotalMilliseconds < ChunkRedrawBudgetMilliseconds)
        {
            ChunkRedraw redraw = pendingChunkRedraws.Dequeue();
            pendingChunkRedrawSet.Remove(redraw);
            try
            {
                ReplayRemoteChunkPriorityPatch.RetessellateExistingChunkInOrder(
                    game.WorldMap,
                    redraw.ChunkX,
                    redraw.ChunkY,
                    redraw.ChunkZ,
                    onRetessellated: null);
            }
            catch
            {
                // A deferred update can race a chunk unload. The preload path
                // will rebuild that chunk if it becomes visible again.
            }
        }
    }

    private void FlushPendingChunkRedraws()
    {
        while (pendingChunkRedraws.Count > 0)
        {
            ChunkRedraw redraw = pendingChunkRedraws.Dequeue();
            pendingChunkRedrawSet.Remove(redraw);
            try
            {
                ReplayRemoteChunkPriorityPatch.RetessellateExistingChunkInOrder(
                    game.WorldMap,
                    redraw.ChunkX,
                    redraw.ChunkY,
                    redraw.ChunkZ,
                    onRetessellated: null);
            }
            catch
            {
                // A deferred update can race a chunk unload. The preload path
                // will rebuild that chunk if it becomes visible again.
            }
        }
        pendingChunkRedrawSet.Clear();
    }

    private bool ValidBlockId(int blockId)
        => blockId >= 0 && blockId < game.Blocks.Count;

    public void Dispose()
    {
        skyOpenCancel.Cancel();
        indexedSeek?.Dispose(); indexedSeek = null; nextIndexedChange = null;
        ResetHistoricalChunk();
        historicalChunks = [];
        baselineOriginalKeys.Clear();
        deferredChunks?.Dispose();
        deferredChunks = null;
        nextDeferredBlock = null;
        lock (liveRealityObservationSync)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            liveRealityObservationTaskQueued = false;
            pendingLiveRealityObservations.Clear();
        }

        ReleaseBaselineArrays();
        if (!started)
        {
            return;
        }

        bool wasApplyingState = BeginApplyingState();
        try
        {
            IBulkBlockAccessor bulk = capi.World.GetBlockAccessorBulkUpdate(
                synchronize: false,
                relight: true);
            bulk.ReadFromStagedByDefault = true;
            int staged = 0;
            foreach ((BlockKey key, BlockPair original) in originalBlocks)
            {
                // A chunk the server replaced since holds its real blocks already.
                if (!OriginalsAreCurrent(key)) continue;
                BlockPos position = key.ToBlockPos();
                bulk.SetBlock(original.SolidBlockId, position, BlockLayersAccess.Solid);
                bulk.SetBlock(original.FluidBlockId, position, BlockLayersAccess.Fluid);
                QueueChunkRedraw(position);
                staged += 2;
                if (staged >= CommitBatchSize)
                {
                    bulk.Commit();
                    bulk.ReadFromStagedByDefault = true;
                    staged = 0;
                }
            }

            if (staged > 0)
            {
                bulk.Commit();
            }

            foreach (BlockKey key in touchedBlockEntities)
            {
                if (!OriginalsAreCurrent(key)) continue;
                BlockPos position = key.ToBlockPos();
                try
                {
                    if (originalBlockEntities.TryGetValue(key, out DirectorReplayBlockEntitySnapshot? original))
                    {
                        RecreateBlockEntity(original);
                    }
                    else if (capi.World.BlockAccessor.GetBlockEntity(position) is not null)
                    {
                        capi.World.BlockAccessor.RemoveBlockEntity(position);
                        QueueChunkRedraw(position);
                    }
                }
                catch (Exception exception)
                {
                    // One failing block entity must not leave the rest of the replay behind.
                    capi.Logger.Warning("VS Director: could not restore block entity at {0}: {1}", position, exception.Message);
                }
            }
            FlushPendingChunkRedraws();
        }
        catch (Exception exception)
        {
            capi.Logger.Error("VS Director: failed to restore replay world state: {0}", exception);
        }
        finally
        {
            applyingState(wasApplyingState);
        }
    }

    private bool BeginApplyingState()
    {
        bool wasApplying = isApplyingState();
        applyingState(true);
        return wasApplying;
    }

    private readonly record struct BlockPair(int SolidBlockId, int FluidBlockId);

    private sealed class ReplayBlockEntityMarker
    {
    }

    [Flags]
    private enum LiveRealityObservationKind
    {
        None = 0,
        Block = 1,
        BlockEntityState = 2,
        BlockEntityPacket = 4
    }

    private enum ApplyPhase
    {
        None,
        Baseline,
        Events
    }

    private enum ChunkComparisonResult
    {
        Pending,
        Complete,
        Unavailable
    }

    private readonly record struct ChunkRedraw(int ChunkX, int ChunkY, int ChunkZ);

    // Dimension is part of the key: a take that teleports into a modded arena keeps
    // that terrain beside the start snapshot, at the same dimension-local chunk Y.
    private readonly record struct ReplayChunkKey(int X, int Y, int Z, int Dimension);

    private readonly record struct BlockKey(int X, int Y, int Z, int Dimension)
    {
        public static BlockKey From(BlockPos position)
            => new(position.X, position.Y, position.Z, position.dimension);

        public BlockPos ToBlockPos() => new(X, Y, Z, Dimension);
    }
}
