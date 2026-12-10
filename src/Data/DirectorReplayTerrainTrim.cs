namespace VSDirector.Data;

/// <summary>
/// Optional size saver: blocks that cannot be seen (every neighbour is an opaque full block
/// without fluid) are replaced with the chunk's most common hidden block, usually its rock,
/// so long same-block runs compress to almost nothing. Blocks near anything changed during
/// the recording, blocks with block entities and chunk border layers are kept exactly.
/// Limits: a free camera inside solid ground sees plain rock, and ore that only becomes
/// visible by mining more than two blocks from a recorded change shows as rock.
/// </summary>
public static class DirectorReplayTerrainTrim
{
    private const int Size = 32;
    private const int Count = Size * Size * Size;
    private const int KeepRadius = 2;

    /// <returns>Number of blocks replaced.</returns>
    public static long Trim(DirectorReplayWorldSnapshot snapshot, IReadOnlyList<DirectorReplayBlockEvent> blockEvents, bool[] opaque)
    {
        var keep = new HashSet<(int, int, int, int)>();
        foreach (var change in blockEvents)
        {
            if (change is null) continue;
            for (int dx = -KeepRadius; dx <= KeepRadius; dx++)
                for (int dy = -KeepRadius; dy <= KeepRadius; dy++)
                    for (int dz = -KeepRadius; dz <= KeepRadius; dz++)
                        keep.Add((change.X + dx, change.Y + dy, change.Z + dz, change.Dimension));
        }
        foreach (var entity in snapshot.BlockEntities)
            if (entity is not null) keep.Add((entity.X, entity.Y, entity.Z, entity.Dimension));

        long replaced = 0;
        int[] solid = new int[Count], fluid = new int[Count];
        var hidden = new bool[Count];
        var tally = new Dictionary<int, int>();
        foreach (var chunk in snapshot.Chunks)
        {
            if (chunk?.SolidRuns is null) continue;
            DirectorReplayChunkCodec.DecodeInto(chunk.SolidRuns, solid);
            DirectorReplayChunkCodec.DecodeInto(chunk.FluidRuns, fluid);
            bool Opaque(int index) => fluid[index] == 0 && (uint)solid[index] < (uint)opaque.Length && opaque[solid[index]];
            Array.Clear(hidden);
            tally.Clear();
            int found = 0;
            int baseX = chunk.ChunkX * Size, baseY = chunk.ChunkY * Size, baseZ = chunk.ChunkZ * Size;
            for (int y = 1; y < Size - 1; y++)
                for (int z = 1; z < Size - 1; z++)
                    for (int x = 1; x < Size - 1; x++)
                    {
                        int i = (y * Size + z) * Size + x;
                        if (!Opaque(i) || !Opaque(i - 1) || !Opaque(i + 1) || !Opaque(i - Size) || !Opaque(i + Size)
                            || !Opaque(i - Size * Size) || !Opaque(i + Size * Size)) continue;
                        if (keep.Count > 0 && keep.Contains((baseX + x, baseY + y, baseZ + z, chunk.Dimension))) continue;
                        hidden[i] = true;
                        found++;
                        tally[solid[i]] = tally.GetValueOrDefault(solid[i]) + 1;
                    }
            if (found == 0) continue;
            int filler = tally.MaxBy(pair => pair.Value).Key;
            int changed = 0;
            for (int i = 0; i < Count; i++)
                if (hidden[i] && solid[i] != filler) { solid[i] = filler; changed++; }
            if (changed == 0) continue;
            replaced += changed;
            chunk.SolidRuns = new DirectorReplayList<DirectorReplayBlockRun>(DirectorReplayChunkCodec.Encode(solid));
        }
        return replaced;
    }
}
