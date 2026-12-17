using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using VSDirector.Data;
using VSDirector.Runtime;

namespace VSDirector.Replay;

/// <summary>
/// On a server that does not run VS Director, the client only holds chunks near the
/// real player, so a replay watched far from where it was recorded has nowhere to
/// write its recorded terrain. This creates empty, client-only chunks for every
/// recorded chunk the client lacks, lit by full sunlight, and reports each one as a
/// newly arrived chunk; world playback then fills it with the snapshot's blocks the
/// same way it fills chunks the server sends. Nothing is sent to the server. A real
/// chunk sent by the server replaces a ghost the normal way. On stop every ghost
/// still in place is unloaded again.
/// </summary>
internal sealed class DirectorReplayGhostTerrain
{
    private const int MaxCreatesPerUpdate = 64;
    private const double UpdateIntervalSeconds = .1;

    private static readonly FieldInfo? ChunksField = AccessTools.Field(typeof(ClientWorldMap), "chunks");
    private static readonly FieldInfo? ChunksLockField = AccessTools.Field(typeof(ClientWorldMap), "chunksLock");
    private static readonly FieldInfo? PoolField = AccessTools.Field(typeof(ClientWorldMap), "chunkDataPool");
    private static readonly FieldInfo? MapChunkField = AccessTools.Field(typeof(ClientChunk), "clientmapchunk");
    private static readonly FieldInfo? LoadedFromServerField = AccessTools.Field(typeof(ClientChunk), "loadedFromServer");
    private static readonly FieldInfo? MapChunksField = AccessTools.Field(typeof(ClientWorldMap), "MapChunks");
    private static readonly FieldInfo? RainHeightMapField = AccessTools.Field(typeof(ClientMapChunk), "rainheightmap");
    private static readonly FieldInfo? TerrainHeightMapField = AccessTools.Field(typeof(ClientMapChunk), "terrainheightmap");
    private static readonly FieldInfo? ChunkRendererField = AccessTools.Field(typeof(ClientMain), "chunkRenderer");
    private static readonly MethodInfo? RemovePoolLocationsMethod =
        AccessTools.Method(typeof(ClientChunk), "RemoveDataPoolLocations");
    private static readonly PropertyInfo? SunBrightnessProperty =
        AccessTools.Property(typeof(ClientWorldMap), "SunBrightness");

    private readonly ICoreClientAPI capi;
    private readonly ClientMain game;
    private readonly Action<int, int, int> chunkArrived;
    private readonly List<(int X, int Y, int Z)> pending;
    private readonly Dictionary<long, (ClientChunk Chunk, int X, int Z)> ghosts = new();
    private readonly HashSet<long> createdMapChunks = new();
    // Recorded chunk Ys per column, for refilling around the camera after the first pass.
    private readonly Dictionary<(int X, int Z), List<int>> columnYs = new();
    private readonly Func<IReadOnlyList<(double X, double Z)>>? focus;
    private const int RefillRadiusChunks = 10;
    private const double RefillIntervalSeconds = .5;
    private int refilled;
    private int nextPending;
    private double nextUpdate;
    private bool failed;

    public DirectorReplayGhostTerrain(
        ICoreClientAPI capi,
        ClientMain game,
        DirectorReplayDocument document,
        Action<int, int, int> chunkArrived,
        Func<IReadOnlyList<(double X, double Z)>>? focus = null)
    {
        this.focus = focus;
        this.capi = capi;
        this.game = game;
        this.chunkArrived = chunkArrived;
        Document = document;

        // Only terrain in the dimension the viewer is in can be drawn; the
        // client has no world for any other dimension on a server.
        int liveDimension = capi.World.Player?.Entity?.Pos.Dimension ?? 0;
        var seen = new HashSet<(int, int, int)>();
        pending = new();
        foreach (DirectorReplayChunkSnapshot chunk in document.WorldSnapshot.Chunks)
        {
            if (chunk is null || chunk.Dimension != liveDimension) continue;
            int internalY = chunk.ChunkY + chunk.Dimension * GlobalConstants.DimensionSizeInChunks;
            if (seen.Add((chunk.ChunkX, internalY, chunk.ChunkZ)))
            {
                pending.Add((chunk.ChunkX, internalY, chunk.ChunkZ));
                if (!columnYs.TryGetValue((chunk.ChunkX, chunk.ChunkZ), out var ys)) columnYs[(chunk.ChunkX, chunk.ChunkZ)] = ys = new();
                ys.Add(internalY);
            }
        }

        // Nearest the recording center first, top down so surfaces show early.
        double cx = document.WorldSnapshot.CenterChunkX;
        double cz = document.WorldSnapshot.CenterChunkZ;
        pending.Sort((a, b) =>
        {
            double da = (a.X - cx) * (a.X - cx) + (a.Z - cz) * (a.Z - cz);
            double db = (b.X - cx) * (b.X - cx) + (b.Z - cz) * (b.Z - cz);
            int c = da.CompareTo(db);
            return c != 0 ? c : b.Y.CompareTo(a.Y);
        });
    }

    public DirectorReplayDocument Document { get; }

    public int GhostCount => ghosts.Count;

    /// <summary>True when every recorded chunk now has a chunk on the client.</summary>
    public bool Complete => failed || nextPending >= pending.Count;

    /// <summary>True for recorded chunks this class will create; callers waiting on terrain can treat them as coming.</summary>
    public bool Covers(int chunkX, int internalChunkY, int chunkZ)
        => !failed && pending.Contains((chunkX, internalChunkY, chunkZ));

    public void Update(double nowSeconds)
    {
        if (failed || nowSeconds < nextUpdate) return;
        bool firstPass = nextPending < pending.Count;
        // After the first pass, keep refilling recorded chunks near the camera and the
        // recorded players: in singleplayer the local server loads and unloads its own
        // chunks while the replay plays, which would otherwise leave holes for good.
        if (!firstPass && focus is null) return;
        nextUpdate = nowSeconds + (firstPass ? UpdateIntervalSeconds : RefillIntervalSeconds);

        ClientWorldMap map = game.WorldMap;
        if (ChunksField?.GetValue(map) is not Dictionary<long, ClientChunk> chunks
            || ChunksLockField?.GetValue(map) is not { } gate
            || PoolField?.GetValue(map) is not ClientChunkDataPool pool
            || MapChunkField is null
            || LoadedFromServerField is null)
        {
            Fail("game internals not found");
            return;
        }

        ushort sun = (ushort)(SunBrightnessProperty?.GetValue(map) is int brightness ? brightness : 24);
        int created = 0;
        try
        {
            IEnumerable<(int X, int Y, int Z)> work = firstPass ? FirstPass() : Refill();
            foreach ((int x, int y, int z) in work)
            {
                if (created >= MaxCreatesPerUpdate) break;
                if (!map.IsValidChunkPos(x, y, z)) continue;
                long index = map.ChunkIndex3D(x, y, z);
                bool present;
                using (DirectorGameLock.Enter(gate)) present = chunks.ContainsKey(index);
                if (present) continue;

                ClientChunk chunk = ClientChunk.CreateNew(pool);
                chunk.Lighting.FloodWithSunlight(sun);
                chunk.Empty = false;
                chunk.LightPositions = new HashSet<int>();
                // Ghost chunks never get the server's mod data: vanilla GetModdata (block
                // reinforcement in the block info HUD) dereferences it and crashed the game.
                chunk.ModData ??= new Dictionary<string, byte[]>();
                MapChunkField.SetValue(chunk, MapChunkFor(map, x, z));
                LoadedFromServerField.SetValue(chunk, true);
                using (DirectorGameLock.Enter(gate)) chunks[index] = chunk;
                ghosts[index] = (chunk, x, z);
                created++;
                if (!firstPass) refilled++;

                map.MarkChunkDirty(x, y, z, false, false, null, false);
                map.SetChunksAroundDirty(x, y, z);
                chunkArrived(x, y, z);
            }
        }
        catch (Exception exception)
        {
            Fail(exception.Message);
        }

        if (firstPass && nextPending >= pending.Count && ghosts.Count > 0)
        {
            capi.Logger.Notification(
                "VS Director: created {0} client-only replay chunks for terrain the server did not send.",
                ghosts.Count);
        }
    }

    private IEnumerable<(int X, int Y, int Z)> FirstPass()
    {
        ResortFromFocus();
        while (nextPending < pending.Count) yield return pending[nextPending++];
    }

    private (int X, int Z)? sortedFocus;
    private double nextResort;

    /// <summary>
    /// Order what is left of the first pass by distance to the camera / followed player
    /// (top down per column). The constructor only knows the recording's center, which
    /// on a long take can be far from where the camera starts.
    /// </summary>
    private void ResortFromFocus()
    {
        if (focus?.Invoke() is not { Count: > 0 } points) return;
        (double px, double pz) = points[0];
        (double ax, double az) = points.Count > 1 ? points[1] : points[0];
        if (!double.IsFinite(px) || !double.IsFinite(pz)) return;
        if (!double.IsFinite(ax) || !double.IsFinite(az)) (ax, az) = (px, pz);
        int cx = (int)Math.Floor(px / GlobalConstants.ChunkSize), cz = (int)Math.Floor(pz / GlobalConstants.ChunkSize);
        double now = Environment.TickCount64 / 1000d;
        if (sortedFocus == (cx, cz) && now < nextResort) return;
        sortedFocus = (cx, cz);
        nextResort = now + 2;
        int remaining = pending.Count - nextPending;
        if (remaining <= 1) return;
        var ring = new DirectorReplayTerrainFocus(px / GlobalConstants.ChunkSize, pz / GlobalConstants.ChunkSize,
            ax / GlobalConstants.ChunkSize, az / GlobalConstants.ChunkSize);
        pending.Sort(nextPending, remaining, Comparer<(int X, int Y, int Z)>.Create((a, b) =>
        {
            // Ring by ring from the recording player (way ahead counts nearer), top down within a ring.
            int c = Math.Floor(ring.RingDistance(a.X + 0.5d, a.Z + 0.5d)).CompareTo(Math.Floor(ring.RingDistance(b.X + 0.5d, b.Z + 0.5d)));
            return c != 0 ? c : b.Y.CompareTo(a.Y);
        }));
    }

    private IEnumerable<(int X, int Y, int Z)> Refill()
    {
        IReadOnlyList<(double X, double Z)> points = focus?.Invoke() ?? Array.Empty<(double, double)>();
        var visited = new HashSet<(int, int)>();
        foreach ((double px, double pz) in points)
        {
            if (!double.IsFinite(px) || !double.IsFinite(pz)) continue;
            int cx = (int)Math.Floor(px / GlobalConstants.ChunkSize), cz = (int)Math.Floor(pz / GlobalConstants.ChunkSize);
            // Rings outward, so the nearest holes fill first.
            for (int ring = 0; ring <= RefillRadiusChunks; ring++)
            for (int dx = -ring; dx <= ring; dx++)
            for (int dz = -ring; dz <= ring; dz++)
            {
                if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != ring || !visited.Add((cx + dx, cz + dz))) continue;
                if (!columnYs.TryGetValue((cx + dx, cz + dz), out var ys)) continue;
                for (int i = ys.Count - 1; i >= 0; i--) yield return (cx + dx, ys[i], cz + dz);
            }
        }
    }

    /// <summary>Chunks created after the first pass, where the client had dropped the slot.</summary>
    public int RefilledCount => refilled;

    /// <summary>Unloads every ghost chunk that is still in place.</summary>
    public void Remove()
    {
        if (ghosts.Count == 0) return;
        ClientWorldMap map = game.WorldMap;
        if (map is null
            || ChunksField?.GetValue(map) is not Dictionary<long, ClientChunk> chunks
            || ChunksLockField?.GetValue(map) is not { } gate)
        {
            ghosts.Clear();
            return;
        }

        object? renderer = ChunkRendererField?.GetValue(game);
        var columns = new HashSet<(int, int)>();
        int removed = 0;
        foreach ((long index, (ClientChunk ghost, int x, int z)) in ghosts)
        {
            ClientChunk? current;
            using (DirectorGameLock.Enter(gate)) chunks.TryGetValue(index, out current);
            // The server sent the real chunk meanwhile: it owns the slot now.
            if (!ReferenceEquals(current, ghost)) continue;
            try
            {
                if (renderer is not null) RemovePoolLocationsMethod?.Invoke(ghost, new[] { renderer });
                foreach (BlockEntity? blockEntity in ghost.BlockEntities.Values.ToArray())
                    blockEntity?.OnBlockUnloaded();
            }
            catch (Exception exception)
            {
                capi.Logger.Warning("VS Director: could not unload a replay chunk cleanly: {0}", exception.Message);
            }

            using (DirectorGameLock.Enter(gate))
            {
                ghost.Dispose();
                chunks.Remove(index);
            }

            columns.Add((x, z));
            removed++;
        }

        var mapChunks = MapChunksField?.GetValue(map) as Dictionary<long, ClientMapChunk>;
        foreach ((int x, int z) in columns)
        {
            if (mapChunks is null) break;
            long key = map.MapChunkIndex2D(x, z);
            if (!createdMapChunks.Contains(key)) continue;
            bool any = false;
            for (int y = 0; y < map.ChunkMapSizeY && !any; y++) any = map.GetChunk(x, y, z) is not null;
            if (!any) mapChunks.Remove(key);
        }

        ghosts.Clear();
        createdMapChunks.Clear();
        capi.Logger.Notification("VS Director: removed {0} client-only replay chunks.", removed);
    }

    private ClientMapChunk MapChunkFor(ClientWorldMap map, int x, int z)
    {
        long key = map.MapChunkIndex2D(x, z);
        if (map.GetMapChunk(x, z) is ClientMapChunk existing) return existing;
        var created = new ClientMapChunk();
        // A map chunk from the server carries height maps; weather and the block
        // accessor read them, so a ghost column gets empty ones instead of null.
        int area = GlobalConstants.ChunkSize * GlobalConstants.ChunkSize;
        RainHeightMapField?.SetValue(created, new ushort[area]);
        TerrainHeightMapField?.SetValue(created, new ushort[area]);
        if (MapChunksField?.GetValue(map) is Dictionary<long, ClientMapChunk> mapChunks) mapChunks[key] = created;
        createdMapChunks.Add(key);
        return created;
    }

    private void Fail(string reason)
    {
        failed = true;
        capi.Logger.Warning("VS Director: replay terrain far from the player cannot be shown: {0}", reason);
    }
}
