using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;

namespace VSDirector.Replay;

/// <summary>
/// Strict surface test: chunks outside the replay's surface boxes are never tessellated, so
/// no mesh is built or uploaded for them (hiding a chunk only skips drawing a mesh already built).
/// Runs on the tessellation thread; the allow list is replaced, never changed in place.
/// </summary>
internal static class ReplayStrictSurfaceTessellationPatch
{
    // Internal chunk coordinates (Y includes the dimension offset). Null = filter off.
    private static volatile HashSet<(int X, int Y, int Z)>? allowed;
    // Chunks skipped while the filter was on, to tessellate when it is turned off.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int X, int Y, int Z), byte> skipped = new();

    internal static bool Active => allowed is not null;
    internal static int SkippedCount => skipped.Count;

    internal static void SetAllowed(HashSet<(int X, int Y, int Z)>? chunks, ClientMain? game)
    {
        allowed = chunks;
        if (chunks is not null || game is null) return;
        // Turned off: build the meshes that were skipped.
        foreach (var chunk in skipped.Keys)
            game.WorldMap.MarkChunkDirty(chunk.X, chunk.Y, chunk.Z, false, false, null, false);
        skipped.Clear();
    }

    internal static void TryPatch(Harmony harmony, ILogger logger)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(typeof(ChunkTesselatorManager), "TesselateChunk",
                new[] { typeof(int), typeof(int), typeof(int), typeof(bool), typeof(bool), typeof(bool).MakeByRefType() });
            if (target is null)
            {
                logger.Debug("VS Director: strict surface tessellation hook not found.");
                return;
            }
            harmony.Patch(target, prefix: new HarmonyMethod(AccessTools.Method(typeof(ReplayStrictSurfaceTessellationPatch), nameof(Prefix)))
                { priority = Priority.VeryHigh });
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: strict surface tessellation patch failed: {0}", exception.Message);
        }
    }

    private static bool Prefix(int chunkX, int chunkY, int chunkZ, ref int __result, ref bool requeue)
    {
        var filter = allowed;
        if (filter is null || filter.Contains((chunkX, chunkY, chunkZ))) return true;
        skipped.TryAdd((chunkX, chunkY, chunkZ), 0);
        __result = 0;
        requeue = false;
        return false;
    }
}
