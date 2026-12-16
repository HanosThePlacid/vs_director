using System.Collections;

namespace VSDirector.Data;

/// <summary>
/// Finds the recorded chunks (32x32x32 boxes) that hold air connected to the sky: the
/// surface, and caves or ravines open to it. Air is flooded from the top face of the
/// highest recorded box in each column, across box borders. Boxes the flood never
/// reaches are buried rock (or closed caves) that a camera above ground cannot see.
/// </summary>
public static class DirectorReplaySkyOpenBoxes
{
    private const int Size = 32;
    private const int Volume = Size * Size * Size;

    public static HashSet<(int X, int Y, int Z, int Dimension)> Compute(
        IReadOnlyList<DirectorReplayChunkSnapshot> chunks, CancellationToken cancel = default)
    {
        var open = new HashSet<(int, int, int, int)>();
        var boxes = new Dictionary<(int X, int Y, int Z, int D), BitArray>();
        var top = new Dictionary<(int X, int Z, int D), int>();
        int[] ids = new int[Volume];
        foreach (DirectorReplayChunkSnapshot chunk in chunks)
        {
            cancel.ThrowIfCancellationRequested();
            if (chunk is null) continue;
            var key = (chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension);
            if (chunk.SolidRuns is null || chunk.SolidRuns.Count == 0)
            {
                open.Add(key); // nothing to judge: keep it
                continue;
            }
            DirectorReplayChunkCodec.DecodeInto(chunk.SolidRuns, ids);
            var passable = new BitArray(Volume);
            for (int i = 0; i < Volume; i++) passable[i] = ids[i] == 0;
            boxes[key] = passable;
            var column = (chunk.ChunkX, chunk.ChunkZ, chunk.Dimension);
            if (!top.TryGetValue(column, out int y) || chunk.ChunkY > y) top[column] = chunk.ChunkY;
        }

        var reached = new Dictionary<(int, int, int, int), BitArray>();
        var queue = new Queue<((int X, int Y, int Z, int D) Box, int Index)>();
        void Visit((int X, int Y, int Z, int D) box, int index)
        {
            if (!boxes.TryGetValue(box, out BitArray? passable) || !passable[index]) return;
            if (!reached.TryGetValue(box, out BitArray? seen)) reached[box] = seen = new BitArray(Volume);
            if (seen[index]) return;
            seen[index] = true;
            open.Add(box);
            queue.Enqueue((box, index));
        }

        // Sky: the top face of the highest recorded box in every column.
        foreach (((int x, int z, int d), int y) in top)
            for (int lz = 0; lz < Size; lz++)
                for (int lx = 0; lx < Size; lx++)
                    Visit((x, y, z, d), (31 * Size + lz) * Size + lx);

        int steps = 0;
        while (queue.Count > 0)
        {
            if ((++steps & 0xFFFF) == 0) cancel.ThrowIfCancellationRequested();
            ((int X, int Y, int Z, int D) box, int index) = queue.Dequeue();
            int lx = index % Size, lz = index / Size % Size, ly = index / (Size * Size);
            Step(box, lx - 1, ly, lz); Step(box, lx + 1, ly, lz);
            Step(box, lx, ly - 1, lz); Step(box, lx, ly + 1, lz);
            Step(box, lx, ly, lz - 1); Step(box, lx, ly, lz + 1);
        }
        return open;

        void Step((int X, int Y, int Z, int D) box, int lx, int ly, int lz)
        {
            int bx = box.X, by = box.Y, bz = box.Z;
            if (lx < 0) { lx += Size; bx--; } else if (lx >= Size) { lx -= Size; bx++; }
            if (ly < 0) { ly += Size; by--; } else if (ly >= Size) { ly -= Size; by++; }
            if (lz < 0) { lz += Size; bz--; } else if (lz >= Size) { lz -= Size; bz++; }
            Visit((bx, by, bz, box.D), (ly * Size + lz) * Size + lx);
        }
    }
}
