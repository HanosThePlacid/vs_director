using System.Collections;

namespace VSDirector.Data;

/// <summary>
/// Anti-peeking pass for replays saved by players who may not see underground
/// (servers running VS Director, players without vsdirector.see-underground).
/// Starting from the sky and from every place a recorded player stood, it floods
/// through every block that is not an opaque full block. Blocks touching that
/// reachable space are what someone could really have seen and are kept exactly.
/// Everything else becomes the chunk's common hidden block (usually its rock):
/// closed caves are filled, hidden ores and buried chests disappear, and their
/// block entities are dropped. Caves open to the surface stay visible.
/// </summary>
public static class DirectorReplaySurfaceTerrain
{
    private const int Size = 32;
    private const int Count = Size * Size * Size;

    public readonly record struct Result(long Replaced, int BlockEntitiesRemoved, int ChunksChanged, int BlockEventsRemoved)
    {
        /// <summary>True for a block cell that was hidden from the sky and the recording player (null when nothing was recorded).</summary>
        public Func<int, int, int, int, bool>? IsHidden { get; init; }
    }

    public static Result Apply(
        DirectorReplayWorldSnapshot snapshot,
        IEnumerable<(int X, int Y, int Z, int Dimension)> standingPositions,
        bool[] opaque,
        DirectorReplayList<DirectorReplayBlockEvent>? blockEvents = null)
    {
        // 1. Which cells can light and eyes pass through, per chunk.
        var chunks = new Dictionary<(int, int, int, int), int>();
        var list = new List<DirectorReplayChunkSnapshot>();
        var passable = new List<BitArray>();
        int[] solid = new int[Count], fluid = new int[Count];
        foreach (var chunk in snapshot.Chunks)
        {
            if (chunk?.SolidRuns is null) continue;
            var key = (chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension);
            if (chunks.ContainsKey(key)) continue;
            DirectorReplayChunkCodec.DecodeInto(chunk.SolidRuns, solid);
            DirectorReplayChunkCodec.DecodeInto(chunk.FluidRuns, fluid);
            var bits = new BitArray(Count);
            for (int i = 0; i < Count; i++)
                bits[i] = !IsOpaque(solid[i], fluid[i], opaque);
            chunks[key] = list.Count;
            list.Add(chunk);
            passable.Add(bits);
        }
        if (list.Count == 0) return default;

        // Neighbouring chunk of every chunk in the six directions (-1 = not recorded).
        var neighbours = new int[list.Count, 6];
        for (int c = 0; c < list.Count; c++)
        {
            var k = list[c];
            neighbours[c, 0] = chunks.GetValueOrDefault((k.ChunkX + 1, k.ChunkY, k.ChunkZ, k.Dimension), -1);
            neighbours[c, 1] = chunks.GetValueOrDefault((k.ChunkX - 1, k.ChunkY, k.ChunkZ, k.Dimension), -1);
            neighbours[c, 2] = chunks.GetValueOrDefault((k.ChunkX, k.ChunkY + 1, k.ChunkZ, k.Dimension), -1);
            neighbours[c, 3] = chunks.GetValueOrDefault((k.ChunkX, k.ChunkY - 1, k.ChunkZ, k.Dimension), -1);
            neighbours[c, 4] = chunks.GetValueOrDefault((k.ChunkX, k.ChunkY, k.ChunkZ + 1, k.Dimension), -1);
            neighbours[c, 5] = chunks.GetValueOrDefault((k.ChunkX, k.ChunkY, k.ChunkZ - 1, k.Dimension), -1);
        }

        // Cell next to (c, i) in direction d; false when that chunk was not recorded.
        bool Step(int c, int i, int d, out int nc, out int ni)
        {
            int x = i & 31, z = (i >> 5) & 31, y = i >> 10;
            nc = c;
            switch (d)
            {
                case 0: if (x == 31) { nc = neighbours[c, 0]; x = 0; } else x++; break;
                case 1: if (x == 0) { nc = neighbours[c, 1]; x = 31; } else x--; break;
                case 2: if (y == 31) { nc = neighbours[c, 2]; y = 0; } else y++; break;
                case 3: if (y == 0) { nc = neighbours[c, 3]; y = 31; } else y--; break;
                case 4: if (z == 31) { nc = neighbours[c, 4]; z = 0; } else z++; break;
                default: if (z == 0) { nc = neighbours[c, 5]; z = 31; } else z--; break;
            }
            ni = (y << 10) | (z << 5) | x;
            return nc >= 0;
        }

        var reached = new BitArray[list.Count];
        for (int i = 0; i < reached.Length; i++) reached[i] = new BitArray(Count);
        var queue = new Queue<(int Chunk, int Index)>();

        void Seed(int chunk, int index, bool force = false)
        {
            if (!force && !passable[chunk][index] || reached[chunk][index]) return;
            reached[chunk][index] = true;
            queue.Enqueue((chunk, index));
        }

        // 2a. Sky: the top layer of the highest recorded chunk of every column.
        var top = new Dictionary<(int, int, int), int>();
        for (int c = 0; c < list.Count; c++)
        {
            var chunk = list[c];
            var column = (chunk.ChunkX, chunk.ChunkZ, chunk.Dimension);
            if (!top.TryGetValue(column, out int best) || list[best].ChunkY < chunk.ChunkY) top[column] = c;
        }
        foreach (int c in top.Values)
            for (int z = 0; z < Size; z++)
                for (int x = 0; x < Size; x++)
                    Seed(c, ((Size - 1) * Size + z) * Size + x);

        // 2b. Where recorded players stood (feet and eyes): a player in a closed
        // mine saw that mine.
        foreach (var (x, y, z, dimension) in standingPositions)
            for (int dy = 0; dy <= 1; dy++)
                if (TryLocate(chunks, x, y + dy, z, dimension, out int c, out int i)) Seed(c, i, force: true);

        // 3. Flood through passable cells, across chunk borders.
        while (queue.Count > 0)
        {
            var (c, i) = queue.Dequeue();
            for (int d = 0; d < 6; d++)
                if (Step(c, i, d, out int nc, out int ni)) Seed(nc, ni);
        }

        // 4. Keep only what touches reachable space.
        bool HiddenCell(int c, int i)
        {
            if (reached[c][i]) return false;
            for (int d = 0; d < 6; d++)
                if (Step(c, i, d, out int nc, out int ni) && reached[nc][ni]) return false;
            return true;
        }

        bool Hidden(int x, int y, int z, int dimension)
            => TryLocate(chunks, x, y, z, dimension, out int c, out int i) && HiddenCell(c, i);

        long replaced = 0;
        int changedChunks = 0;
        var tally = new Dictionary<int, int>();
        var hidden = new BitArray(Count);
        // Every stored baseline of a chunk (historical baselines repeat keys).
        foreach (var chunk in snapshot.Chunks)
        {
            if (chunk?.SolidRuns is null) continue;
            DirectorReplayChunkCodec.DecodeInto(chunk.SolidRuns, solid);
            DirectorReplayChunkCodec.DecodeInto(chunk.FluidRuns, fluid);
            hidden.SetAll(false);
            tally.Clear();
            int found = 0;
            int c = chunks[(chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension)];
            for (int i = 0; i < Count; i++)
            {
                if (!HiddenCell(c, i)) continue;
                hidden[i] = true;
                found++;
                if (IsOpaque(solid[i], fluid[i], opaque)) tally[solid[i]] = tally.GetValueOrDefault(solid[i]) + 1;
            }
            if (found == 0) continue;

            // A chunk with no hidden rock of its own (all hidden cells were cave
            // air) keeps air rather than inventing a block.
            int filler = tally.Count > 0 ? tally.MaxBy(pair => pair.Value).Key : 0;
            int changed = 0;
            bool fluidChanged = false;
            for (int i = 0; i < Count; i++)
            {
                if (!hidden[i]) continue;
                if (solid[i] != filler) { solid[i] = filler; changed++; }
                if (fluid[i] != 0) { fluid[i] = 0; fluidChanged = true; changed++; }
            }
            if (changed == 0) continue;
            replaced += changed;
            changedChunks++;
            chunk.SolidRuns = new DirectorReplayList<DirectorReplayBlockRun>(DirectorReplayChunkCodec.Encode(solid));
            if (fluidChanged)
                chunk.FluidRuns = new DirectorReplayList<DirectorReplayBlockRun>(DirectorReplayChunkCodec.Encode(fluid));
        }

        int before = snapshot.BlockEntities.Count;
        snapshot.BlockEntities.RemoveAll(entity => entity is not null
            && Hidden(entity.X, entity.Y, entity.Z, entity.Dimension));
        int removedEvents = blockEvents?.RemoveAll(change => change is not null
            && Hidden(change.X, change.Y, change.Z, change.Dimension)) ?? 0;
        return new Result(replaced, before - snapshot.BlockEntities.Count, changedChunks, removedEvents) { IsHidden = Hidden };
    }

    /// <summary>
    /// Drops what happened inside hidden space: samples of other creatures and
    /// players (a player mining in a closed cave or sitting in a hidden base),
    /// and sounds and particles from there. The recording player is kept.
    /// </summary>
    public static (int Samples, int Actors, int Sounds, int Particles) StripHiddenEvents(
        DirectorReplayDocument document, Func<int, int, int, int, bool> hidden, string? recorderUid)
    {
        static (int Y, int Dimension) Split(double absoluteY)
        {
            int y = (int)Math.Floor(absoluteY);
            int dimension = y >= 32768 ? y / 32768 : 0;
            return (y - dimension * 32768, dimension);
        }
        bool HiddenAbsolute(double x, double y, double z)
        {
            var (localY, dimension) = Split(y);
            return hidden((int)Math.Floor(x), localY, (int)Math.Floor(z), dimension);
        }

        int samples = 0, actors = 0;
        for (int a = document.Actors.Count - 1; a >= 0; a--)
        {
            var actor = document.Actors[a];
            if (actor?.Samples is null) continue;
            if (!string.IsNullOrEmpty(recorderUid) && actor.PlayerUid == recorderUid) continue;
            int before = actor.Samples.Count;
            // Hidden when neither feet nor head are in visible space.
            actor.Samples.RemoveAll(sample => sample is not null
                && hidden((int)Math.Floor(sample.X), (int)Math.Floor(sample.Y + 0.1), (int)Math.Floor(sample.Z), sample.Dimension)
                && hidden((int)Math.Floor(sample.X), (int)Math.Floor(sample.Y + 1.5), (int)Math.Floor(sample.Z), sample.Dimension));
            samples += before - actor.Samples.Count;
            if (before > 0 && actor.Samples.Count == 0)
            {
                document.Actors.RemoveAt(a);
                actors++;
            }
        }
        int sounds = document.SoundEvents.RemoveAll(sound => sound is not null && !sound.RelativePosition
            && HiddenAbsolute(sound.X, sound.Y, sound.Z));
        int particles = document.ParticleEvents.RemoveAll(particle => particle is not null && !particle.IsWeatherParticle
            && !DirectorReplayModEffect.IsState(particle)
            && HiddenAbsolute((particle.MinX + particle.MaxX) / 2, (particle.MinY + particle.MaxY) / 2, (particle.MinZ + particle.MaxZ) / 2));
        return (samples, actors, sounds, particles);
    }

    private static bool IsOpaque(int solid, int fluid, bool[] opaque)
        => fluid == 0 && (uint)solid < (uint)opaque.Length && opaque[solid];

    private static bool TryLocate(
        Dictionary<(int, int, int, int), int> chunks,
        int x, int y, int z, int dimension,
        out int chunk, out int index)
    {
        index = 0;
        if (!chunks.TryGetValue((x >> 5, y >> 5, z >> 5, dimension), out chunk)) return false;
        index = ((y & 31) * Size + (z & 31)) * Size + (x & 31);
        return true;
    }
}
