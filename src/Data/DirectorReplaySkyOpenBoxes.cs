using System.Collections;

namespace VSDirector.Data;

/// <summary>
/// Finds the recorded chunks (32x32x32 boxes) that hold the ground surface. Per 32x32 map square:
/// every box from its lowest surface block (or a lower neighbour's, up to 2 boxes down, so canyon
/// and cliff walls stay solid) minus the ground layer, up to its highest surface block plus one box
/// (tree tops), plus every higher box up to build height that holds any block (towers).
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
        => Compute(chunks, null, cancel);

    /// <param name="report">When given, gets one line per map column: recorded box heights,
    /// surface range, kept and skipped boxes (for tuning strict surface).</param>
    public static HashSet<(int X, int Y, int Z, int Dimension)> Compute(
        IReadOnlyList<DirectorReplayChunkSnapshot> chunks, System.Text.StringBuilder? report,
        CancellationToken cancel = default)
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
        // Per map column: lowest and highest surface block (world Y), and the box ranges they need.
        var surface = new Dictionary<(int X, int Z, int D), (int MinTop, int MaxTop)>();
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
            int minTop = int.MaxValue, maxTop = int.MinValue;
            foreach (int y in topY)
            {
                if (y == int.MinValue) continue;
                minTop = Math.Min(minTop, y);
                maxTop = Math.Max(maxTop, y);
            }
            if (minTop != int.MaxValue) surface[(cx, cz, d)] = (minTop, maxTop);
        }

        foreach (((int cx, int cz, int d), List<DirectorReplayChunkSnapshot> boxes) in columns)
        {
            cancel.ThrowIfCancellationRequested();
            if (!surface.TryGetValue((cx, cz, d), out var own))
            {
                report?.AppendLine($"{cx},{cz} d{d}: no solid surface; recorded [{string.Join(",", boxes.Select(b => b.ChunkY).OrderBy(y => y))}] kept none");
                continue;
            }
            // Down to the lowest surface of this column or a lower neighbour (canyon / cliff walls
            // are seen from there), minus the ground layer; up to this column's highest surface.
            int low = own.MinTop;
            foreach ((int nx, int nz) in new[] { (cx + 1, cz), (cx - 1, cz), (cx, cz + 1), (cx, cz - 1) })
                if (surface.TryGetValue((nx, nz, d), out var n)) low = Math.Min(low, Math.Max(n.MinTop, own.MinTop - 2 * Size));
            int lowBox = (low - GroundDepth) >> 5;
            int highBox = (own.MaxTop >> 5) + 1; // plus the box above: tree tops
            var kept = new List<int>();
            foreach (DirectorReplayChunkSnapshot box in boxes)
            {
                bool keep = box.ChunkY >= lowBox && box.ChunkY <= highBox;
                // Tall builds (towers, spires): every higher box that holds any block.
                if (!keep && box.ChunkY > highBox && HasAnyBlock(box, ids)) keep = true;
                if (keep)
                {
                    open.Add((cx, box.ChunkY, cz, d));
                    kept.Add(box.ChunkY);
                }
            }
            if (report is not null)
            {
                var recorded = boxes.Select(b => b.ChunkY).OrderBy(y => y).ToList();
                kept.Sort();
                report.AppendLine($"{cx},{cz} d{d}: surface y {own.MinTop}..{own.MaxTop} (box {own.MinTop >> 5}..{own.MaxTop >> 5}), "
                    + $"keep box {lowBox}..{highBox}; recorded [{string.Join(",", recorded)}] kept [{string.Join(",", kept)}] "
                    + $"skipped [{string.Join(",", recorded.Except(kept))}]");
            }
        }
        return open;
    }

    private static bool HasAnyBlock(DirectorReplayChunkSnapshot box, int[] ids)
    {
        DirectorReplayChunkCodec.DecodeInto(box.SolidRuns, ids);
        foreach (int id in ids)
            if (id != 0) return true;
        return false;
    }
}
