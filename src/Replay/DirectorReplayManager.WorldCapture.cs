using System.Collections.Concurrent;
using System.Diagnostics;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using VSDirector.Data;

namespace VSDirector.Replay;

internal sealed partial class DirectorReplayManager
{
    private readonly Queue<ChunkKey> pendingWorldCapture = new();

    // Block hooks (BlockAccessor SetBlock / bulk commit patches and the
    // BlockChanged event) can fire on game or mod worker threads, for example
    // while chunks of a newly entered dimension arrive. Every recording
    // collection is main-thread only, so such calls are queued and replayed on
    // the game tick. A plain HashSet written from a worker while the tick
    // copied it crashed with "Collection was modified" (pre.27, 2026-11-26).
    private readonly int mainThreadId = Environment.CurrentManagedThreadId;
    private readonly ConcurrentQueue<Action> offThreadBlockWork = new();
    private const int OffThreadBlockWorkPerTick = 20000;

    /// <summary>True (and the work queued for the game tick) when called off the main thread.</summary>
    private bool DeferOffMainThread(Action work)
    {
        if (Environment.CurrentManagedThreadId == mainThreadId) return false;
        offThreadBlockWork.Enqueue(work);
        return true;
    }

    private void DrainOffThreadBlockWork()
    {
        for (int index = 0; index < OffThreadBlockWorkPerTick && offThreadBlockWork.TryDequeue(out Action? work); index++)
        {
            try
            {
                work();
            }
            catch (Exception exception)
            {
                capi.Logger.Warning("VS Director: deferred block change failed: {0}", exception.Message);
            }
        }
    }
    private double nextWorldCaptureScan;

    private void CaptureAdditionalWorldChunks()
    {
        if (recording is not { } active || recordingPaused || !CaptureWorld || applyingReplayState) return;
        if (recordingElapsedSeconds >= nextWorldCaptureScan)
        {
            nextWorldCaptureScan = recordingElapsedSeconds + .5;
            pendingWorldCapture.Clear();
            var centers = new List<(double X, double Y, double Z, int Dimension)>();
            if (capi.World.Player?.Entity is { } player)
                centers.Add((player.Pos.X, player.Pos.Y, player.Pos.Z, player.Pos.Dimension));
            if (controller.CurrentPose is { } camera)
                centers.Add((camera.X, camera.Y, camera.Z, camera.Dimension));
            foreach (var chunk in DirectorReplayCaptureArea.MissingChunks(active.WorldSnapshot, centers,
                CaptureRadiusChunks, config.ReplayRangeBelowBlocks, config.ReplayRangeAboveBlocks))
                pendingWorldCapture.Enqueue(new(chunk.X, chunk.Y, chunk.Z, active.WorldSnapshot.Dimension));
        }
        var timer = Stopwatch.StartNew();
        int attempts = 0;
        // View-distance capture has far more chunks to collect; the 4 ms budget
        // still bounds the frame cost.
        int maxAttempts = config.ReplayTerrainCapture == DirectorReplayTerrainCapture.ViewDistance ? 24 : 4;
        while (attempts++ < maxAttempts && timer.Elapsed.TotalMilliseconds < 4 && pendingWorldCapture.TryDequeue(out var key))
            CaptureRecordingChunk(key);
    }

    /// <summary>Horizontal capture radius in chunks for the current setting.</summary>
    internal int CaptureRadiusChunks => config.ReplayTerrainCapture == DirectorReplayTerrainCapture.ViewDistance
        ? ViewDistanceChunks()
        : Math.Clamp(config.ReplaySnapshotRadiusChunks, 0, 16);

    /// <summary>
    /// The server-approved view distance in chunks; the client never holds
    /// terrain beyond it, so recording further would only find unloaded chunks.
    /// </summary>
    private int ViewDistanceChunks()
    {
        int blocks = capi.World.Player?.WorldData?.LastApprovedViewDistance ?? 0;
        if (blocks <= 0)
        {
            blocks = capi.Settings.Int["viewDistance"];
        }

        if (blocks <= 0)
        {
            return Math.Clamp(config.ReplaySnapshotRadiusChunks, 0, 16);
        }

        return Math.Clamp((blocks + 31) / 32, 1, DirectorReplayCaptureArea.MaxRadiusChunks);
    }

    // Capture before the first write, including all blocks in a tree's chunk.
    // Tick capture alone can lose a fast block change immediately after moving.
    internal void CaptureBlockBeforeChange(BlockPos position)
    {
        if (Environment.CurrentManagedThreadId != mainThreadId)
        {
            if (!ShouldTrackDirectBlockChanges) return;
            BlockPos deferred = position.Copy();
            DeferOffMainThread(() => CaptureBlockBeforeChange(deferred));
            return;
        }
        if (recording is not { } active || recordingPaused || !CaptureWorld || !ShouldTrackDirectBlockChanges
            || !WithinObservedCaptureWorld(active, position)) return;
        CaptureRecordingChunk(ChunkKey.FromBlock(BlockKey.From(position)));
    }

    private bool CaptureRecordingChunk(ChunkKey key)
    {
        if (recording is not { } active || recordingPaused || !CaptureWorld || applyingReplayState
            || key.Dimension != active.WorldSnapshot.Dimension || key.Y < 0
            || key.Y * 32 >= active.WorldSnapshot.MapSizeY) return false;
        if (recordingSnapshotChunks.ContainsKey(key)) return true;
        var addition = new DirectorReplayWorldSnapshot { Dimension = key.Dimension };
        if (!DirectorReplayWorldCapture.CaptureChunk(capi, game, addition, key.X, key.Y, key.Z, recordingElapsedSeconds))
            return false;
        var captured = addition.Chunks.Single();
        active.WorldSnapshot.FollowCaptureArea = true;
        active.WorldSnapshot.Chunks.Add(captured);
        active.WorldSnapshot.BlockEntities.AddRange(addition.BlockEntities);
        recordingSnapshotChunks.Add(key, captured);
        foreach (var entity in addition.BlockEntities)
            recordingBlockEntities[BlockKey.From(entity)] = new CachedBlockEntity(entity.ClassName, CloneBytes(entity.Data));
        active.IncludesWorldSnapshot = true;
        active.CaptureScope = DirectorReplayDocument.ClientWorldCaptureScope;
        return true;
    }
}
