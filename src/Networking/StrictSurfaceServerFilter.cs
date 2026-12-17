using System.Collections.Concurrent;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.Server;

namespace VSDirector.Networking;

/// <summary>
/// Server side of the strict surface replay test. Vanilla chunk streaming (and the replay chunk
/// sender) skip chunks the client is said to have; for a player in strict surface playback every
/// chunk outside their surface list answers "already sent", so it is never packed or sent.
/// </summary>
internal static class StrictSurfaceServerFilter
{
    private static readonly ConcurrentDictionary<int, HashSet<long>> filters = new();
    private static bool patched;

    internal static void TryPatch(ILogger logger)
    {
        if (patched) return; // singleplayer: client and server share the process
        patched = true;
        try
        {
            var target = AccessTools.Method(typeof(ConnectedClient), nameof(ConnectedClient.DidSendChunk), new[] { typeof(long) });
            if (target is null) { logger.Debug("VS Director: strict surface send hook not found."); return; }
            new Harmony("vsdirector.strictsurface.server").Patch(target,
                postfix: new HarmonyMethod(AccessTools.Method(typeof(StrictSurfaceServerFilter), nameof(Postfix))));
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: strict surface send patch failed: {0}", exception.Message);
        }
    }

    internal static void Set(ServerMain server, ConnectedClient client, DirectorStrictSurfaceRequest request)
    {
        if (request.Active && request.Xs.Length == request.Ys.Length && request.Ys.Length == request.Zs.Length)
        {
            var set = new HashSet<long>(request.Xs.Length);
            for (int i = 0; i < request.Xs.Length; i++)
                set.Add(server.WorldMap.ChunkIndex3D(request.Xs[i], request.Ys[i], request.Zs[i]));
            filters[client.Id] = set;
            return;
        }
        if (filters.TryRemove(client.Id, out _))
            client.CurrentChunkSentRadius = 0; // rescan: send what was skipped
    }

    internal static void Remove(int clientId) => filters.TryRemove(clientId, out _);

    private static void Postfix(ConnectedClient __instance, long index3d, ref bool __result)
    {
        if (!__result && filters.TryGetValue(__instance.Id, out var allowed) && !allowed.Contains(index3d))
            __result = true;
    }
}
