using System.Collections;

namespace VSDirector.Data;

/// <summary>
/// Finds the recorded chunks (32x32x32 boxes) that hold the ground surface: exactly one box per
/// 32x32 map square, the one holding the most topmost solid blocks of its block columns,
/// plus the box directly above it (tree tops).
/// Everything else (cliff sides, caves, rock under the surface, slopes crossing into the next
/// box) counts as buried and is skipped while the camera stays above ground.
/// </summary>
public static class DirectorReplaySkyOpenBoxes
{
    private const int Size = 32;
    private const int Volume = Size * Size * Size;

    /// <summary>Blocks below the topmost solid block still counted as surface (ground under trees).</summary>
    public const int GroundDepth = 12;

    public static HashSet<(int X, int Y, int Z, int Dimension)> Compute(
        IReadOnlyList<DirectorReplayChunkSnapshot> chunks, CancellationToken cancel = default)
    {
        var open = new HashSet<(int, int, int, int)>();
        var columns = new Dictionary<(int X, int Z, int D), List<DirectorReplayChunkSnapshot>>();
        foreach (DirectorReplayChunkSnapshot chunk in chunks)
        {
            if (chunk is null) continue;
            if (chunk.SolidRuns is null || chunk.SolidRuns.Count == 0)
            {
                open.Add((chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension)); // nothing to judge: keep it
                continue;
            }
            var column = (chunk.ChunkX, chunk.ChunkZ, chunk.Dimension);
            if (!columns.TryGetValue(column, out var list)) columns[column] = list = new();
            list.Add(chunk);
        }

        int[] ids = new int[Volume];
        var topY = new int[Size * Size];
        foreach (((int cx, int cz, int d), List<DirectorReplayChunkSnapshot> boxes) in columns)
        {
            cancel.ThrowIfCancellationRequested();
            boxes.Sort((a, b) => b.ChunkY.CompareTo(a.ChunkY));
            Array.Fill(topY, int.MinValue);
            int found = 0;
            // Top down: the first solid block of each (x, z) is its surface.
            foreach (DirectorReplayChunkSnapshot box in boxes)
            {
                if (found == Size * Size) break;
                DirectorReplayChunkCodec.DecodeInto(box.SolidRuns, ids);
                for (int lz = 0; lz < Size; lz++)
                    for (int lx = 0; lx < Size; lx++)
                    {
                        int column = lz * Size + lx;
                        if (topY[column] != int.MinValue) continue;
                        for (int ly = Size - 1; ly >= 0; ly--)
                            if (ids[(ly * Size + lz) * Size + lx] != 0)
                            {
                                topY[column] = box.ChunkY * Size + ly;
                                found++;
                                break;
                            }
                    }
            }
            // One box per 32x32 map square: the one holding the most top-surface blocks.
            var votes = new Dictionary<int, int>();
            foreach (int y in topY)
                if (y != int.MinValue) votes[y >> 5] = votes.GetValueOrDefault(y >> 5) + 1;
            if (votes.Count > 0)
            {
                int surfaceY = votes.MaxBy(v => v.Value).Key;
                open.Add((cx, surfaceY, cz, d));
                // Plus the box above, so tree tops reaching past the surface box are not cut off.
                open.Add((cx, surfaceY + 1, cz, d));
            }
        }
        return open;
    }
}
