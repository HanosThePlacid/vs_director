using System.Reflection;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.Client.NoObf;
using VSDirector.Data;
using VSDirector.Runtime;

namespace VSDirector.Replay;

/// <summary>
/// While a replay plays, hides every loaded chunk the replay did not record,
/// so the theater world's own terrain (or live server terrain) does not show
/// around the recorded area. Uses <see cref="ClientChunk.SetVisibility"/>,
/// which only flags the chunk's terrain meshes as hidden: no blocks change,
/// the flag survives re-tessellation, and showing the chunk again is instant.
/// Chunks that load or finish meshing later are caught by the periodic scan.
/// Block entities with their own renderers and entities are not affected.
/// </summary>
internal sealed class DirectorReplayTerrainHider
{
    private const double ScanIntervalSeconds = .1;

    private static readonly FieldInfo? ChunksField =
        typeof(ClientWorldMap).GetField("chunks", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly FieldInfo? ChunksLockField =
        typeof(ClientWorldMap).GetField("chunksLock", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

    private readonly ClientMain game;
    private readonly HashSet<long> recorded = new();
    private readonly HashSet<long> hidden = new();
    private readonly List<KeyValuePair<long, ClientChunk>> scratch = new();
    private double nextScan;
    private bool failed;

    public DirectorReplayTerrainHider(ClientMain game, DirectorReplayDocument document)
    {
        this.game = game;
        Document = document;
        foreach (DirectorReplayChunkSnapshot chunk in document.WorldSnapshot.Chunks)
        {
            if (chunk is not null)
            {
                recorded.Add(Index(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension));
            }
        }

        // Blocks the replay changes outside its snapshot still belong to it.
        if (document.Pages is { } pages)
        {
            foreach (var position in pages.BlockPositions)
            {
                recorded.Add(Index(position.X >> 5, position.Y >> 5, position.Z >> 5, position.Dimension));
            }
        }
        else
        {
            foreach (DirectorReplayBlockEvent change in document.BlockEvents)
            {
                recorded.Add(Index(change.X >> 5, change.Y >> 5, change.Z >> 5, change.Dimension));
            }
        }
    }

    public DirectorReplayDocument Document { get; }

    /// <summary>False when the replay holds no terrain: hiding would blank the whole world.</summary>
    public bool HasRecordedTerrain => Document.WorldSnapshot.Chunks.Count > 0;

    public int HiddenCount => hidden.Count;

    // Strict surface test: when set, only these chunks stay visible (recorded or not).
    private HashSet<long>? allowed;

    /// <summary>Show only these recorded boxes (chunk coordinates); null shows every recorded chunk again.</summary>
    public void SetAllowed(IEnumerable<(int X, int Y, int Z, int Dimension)>? boxes)
    {
        allowed = boxes is null ? null : boxes.Select(b => Index(b.X, b.Y, b.Z, b.Dimension)).ToHashSet();
        nextScan = 0;
    }

    public bool HasAllowList => allowed is not null;

    public void Update(double nowSeconds)
    {
        if (failed || !HasRecordedTerrain || nowSeconds < nextScan)
        {
            return;
        }

        nextScan = nowSeconds + ScanIntervalSeconds;
        if (!Snapshot())
        {
            return;
        }

        foreach ((long index, ClientChunk chunk) in scratch)
        {
            if (allowed?.Contains(index) ?? recorded.Contains(index))
            {
                if (hidden.Remove(index))
                {
                    chunk.SetVisibility(true);
                }

                continue;
            }

            // Repeated every scan: a chunk that had no meshes yet ignores the
            // call, and a chunk reloaded from the server is a new object.
            chunk.SetVisibility(false);
            hidden.Add(index);
        }

        scratch.Clear();
    }

    /// <summary>Shows every chunk this hider hid.</summary>
    public void Restore()
    {
        if (hidden.Count == 0)
        {
            return;
        }

        if (Snapshot())
        {
            foreach ((long index, ClientChunk chunk) in scratch)
            {
                if (hidden.Contains(index))
                {
                    chunk.SetVisibility(true);
                }
            }
        }

        scratch.Clear();
        hidden.Clear();
    }

    private bool Snapshot()
    {
        scratch.Clear();
        ClientWorldMap? map = game.WorldMap;
        if (map is null
            || ChunksField?.GetValue(map) is not Dictionary<long, ClientChunk> chunks
            || ChunksLockField?.GetValue(map) is not { } gate)
        {
            failed = true;
            return false;
        }

        using (DirectorGameLock.Enter(gate))
        {
            foreach (KeyValuePair<long, ClientChunk> pair in chunks)
            {
                if (pair.Value is not null)
                {
                    scratch.Add(pair);
                }
            }
        }

        return true;
    }

    private long Index(int chunkX, int chunkY, int chunkZ, int dimension)
        => game.WorldMap.ChunkIndex3D(chunkX, chunkY + dimension * GlobalConstants.DimensionSizeInChunks, chunkZ);
}
