using VSDirector.Data;

/// <summary>
/// A take can begin in the normal world and teleport into a modded arena. The
/// snapshot stays at dimension 0, but every pose, voice packet and preload
/// column from the arena must be flattened when the replay is watched in a
/// world that cannot load that dimension — including the views export uses.
/// </summary>
internal static class ReplayDimensionChecks
{
    internal static void Run()
    {
        string folder = Path.Combine(Path.GetTempPath(), "director-dimension-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "arena.vsdreplay.gz");
            var document = new DirectorReplayDocument { Name = "Arena", WorldId = "test" };
            // Captured once at the start, at spawn.
            document.WorldSnapshot.Dimension = 0;

            var actor = new DirectorReplayActorTrack
            {
                ActorKey = "player:one",
                EntityCode = "game:player",
                InitialState = [1]
            };
            actor.Samples.Add(new() { TimeSeconds = 0, Dimension = 0, X = 1, Y = 2, Z = 3 });
            actor.Samples.Add(new() { TimeSeconds = 10, Dimension = 16, X = 4, Y = 5, Z = 6 });
            document.Actors.Add(actor);
            document.VoiceFrames.Add(new()
            {
                TimeSeconds = 10,
                SourceId = "voice",
                Dimension = 16,
                X = 4,
                Y = 5,
                Z = 6,
                Pcm16 = new byte[64]
            });
            document.BlockEvents.Add(new()
            {
                TimeSeconds = 10,
                Dimension = 16,
                X = 4,
                Y = 5,
                Z = 6,
                SolidBlockId = 1
            });
            document.IncludedPreloadColumns.Add(new(1, 2, 16));
            document.ExcludedPreloadColumns.Add(new(3, 4, 16));
            DirectorReplayIO.Save(path, document);

            var loaded = DirectorReplayIO.LoadPagedAsync(path).GetAwaiter().GetResult();
            DirectorReplayDimensionNormalizer.Apply(loaded, 0);

            Require(loaded.WorldSnapshot.Dimension == 0, "Snapshot dimension was not flattened.");
            Require(loaded.Actors[0].Samples[1].Dimension == 0, "Arena actor pose kept its dimension.");
            Require(loaded.VoiceFrames[0].Dimension == 0, "Arena voice packet kept its dimension.");
            Require(loaded.BlockEvents[0].Dimension == 0, "Arena block event kept its dimension.");
            Require(loaded.IncludedPreloadColumns[0].Dimension == 0, "Included preload column kept its dimension.");
            Require(loaded.ExcludedPreloadColumns[0].Dimension == 0, "Excluded preload column kept its dimension.");
            // Playback and export reopen voice from the page cache; those views
            // must carry the same translation as the in-memory document.
            Require(loaded.Pages!.OpenVoiceView()[0].Dimension == 0, "Export voice view kept the arena dimension.");
            Require(loaded.Pages.BlockPositions.Single().Dimension == 0, "Block index kept the arena dimension.");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    /// <summary>Terrain captured after a teleport must survive save/load, loading
    /// trim, normalization and the delayed-baseline expansion used by playback.</summary>
    internal static void TerrainChecks()
    {
        string folder = Path.Combine(Path.GetTempPath(), "director-terrain-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "arena.vsdreplay.gz");
            var document = new DirectorReplayDocument { Name = "Arena terrain", WorldId = "test", DurationSeconds = 20 };
            document.WorldSnapshot.Dimension = 0;
            document.WorldSnapshot.CenterChunkX = 16000;
            document.WorldSnapshot.CenterChunkZ = 15999;
            document.WorldSnapshot.RadiusChunks = 1;
            document.WorldSnapshot.Chunks.Add(new()
            {
                ChunkX = 16000, ChunkY = 2, ChunkZ = 15999, Dimension = 0,
                SolidRuns = [new() { BlockId = 1, Length = 32768 }],
                FluidRuns = [new() { Length = 32768 }]
            });
            document.WorldSnapshot.Chunks.Add(new()
            {
                ChunkX = 15, ChunkY = 2, ChunkZ = 16, Dimension = 16,
                PreserveOnTrim = true, CapturedAtSeconds = 5d,
                SolidRuns = [new() { BlockId = 2, Length = 32768 }],
                FluidRuns = [new() { Length = 32768 }]
            });
            DirectorReplayIO.Save(path, document);

            var loaded = DirectorReplayIO.LoadPagedAsync(path).GetAwaiter().GetResult();
            Require(loaded.WorldSnapshot.Chunks.Count == 2, "Arena terrain was lost on save/load.");
            var arena = loaded.WorldSnapshot.Chunks.Single(chunk => chunk.ChunkX == 15);
            Require(arena.Dimension == 16, "Chunk lost its dimension.");
            Require(arena.PreserveOnTrim, "Chunk lost its trim exemption.");

            DirectorReplayWorldBand.Trim(loaded.WorldSnapshot, 16000 * 32 + 16, 73d, 15999 * 32 + 16,
                100, 100, 0, 32);
            Require(loaded.WorldSnapshot.Chunks.Count == 2, "Loading trim deleted the arena terrain.");

            var delayed = DirectorReplayDeferredChunks.Events(loaded.WorldSnapshot).ToArray();
            Require(delayed.Length > 0 && delayed.All(item => item.Dimension == 16),
                "Delayed arena terrain was tagged with the spawn dimension.");

            DirectorReplayDimensionNormalizer.Apply(loaded, 0);
            Require(loaded.WorldSnapshot.Chunks.Single(chunk => chunk.ChunkX == 15).Dimension == 0,
                "Normalization left arena terrain in an unloadable dimension.");
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new Exception(message);
    }
}
