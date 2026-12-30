namespace VSDirector.Data;

/// <summary>
/// A recorder saves the terrain around it over the first seconds of a take, and further chunks
/// as they come into range. Until a chunk was saved nothing is known about it, and playback used
/// to show the live world there: a jump to the start of the replay then put thousands of chunks
/// back to live terrain, block by block, only to replace them again seconds later. A chunk
/// without recorded changes before it was saved is shown as saved from the start instead.
/// </summary>
public static class DirectorReplayEarlyTerrain
{
    /// <summary>Returns how many chunks now count as recorded from the start.</summary>
    public static int Apply(DirectorReplayDocument document)
    {
        if (!document.HasHistoricalBaselines) return 0;
        var late = document.WorldSnapshot.Chunks
            .GroupBy(c => (c.ChunkX, c.ChunkY, c.ChunkZ, c.Dimension))
            // Saved more than once: the versions belong to their own times.
            .Where(g => g.Count() == 1 && g.First().CapturedAtSeconds > 0)
            .ToDictionary(g => g.Key, g => g.First());
        if (late.Count == 0) return 0;

        if (document.Pages is { } pages)
        {
            // The position index answers this without reading the recorded changes themselves.
            var before = new Dictionary<double, int>();
            foreach (var position in pages.BlockPositions)
            {
                var key = (position.X >> 5, position.Y >> 5, position.Z >> 5, position.Dimension);
                if (position.Indices.Length == 0 || !late.TryGetValue(key, out var chunk)) continue;
                if (!before.TryGetValue(chunk.CapturedAtSeconds, out int first))
                    before[chunk.CapturedAtSeconds] = first = FirstEventAt(document.BlockEvents, chunk.CapturedAtSeconds);
                if (position.Indices[0] < first) late.Remove(key);
            }
        }
        else
        {
            double last = late.Values.Max(c => c.CapturedAtSeconds);
            foreach (var change in document.BlockEvents)
            {
                if (change.TimeSeconds >= last) break;
                var key = (change.X >> 5, change.Y >> 5, change.Z >> 5, change.Dimension);
                if (late.TryGetValue(key, out var chunk) && change.TimeSeconds < chunk.CapturedAtSeconds) late.Remove(key);
            }
        }

        foreach (var chunk in late.Values) chunk.CapturedAtSeconds = 0;
        return late.Count;
    }

    private static int FirstEventAt(DirectorReplayList<DirectorReplayBlockEvent> events, double time)
    {
        int low = 0, high = events.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (events[middle].TimeSeconds < time) low = middle + 1; else high = middle;
        }
        return low;
    }
}
