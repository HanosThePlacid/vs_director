using VSDirector.Data;

internal static class SurfaceTerrainChecks
{
    private const int Size = 32;
    private static int I(int x, int y, int z) => (y * Size + z) * Size + x;

    public static void Run()
    {
        // Chunk (0,0,0): rock (1) everywhere, with
        //  - a closed cave around (10,10,10) holding a chest,
        //  - a vertical shaft at x=z=20 from y=5 up to the top, open to the sky,
        //  - ore (2) at (21,8,20) beside the shaft and ore at (5,5,5) deep inside.
        // Chunk (0,1,0) above: all air (sky).
        int[] lower = Enumerable.Repeat(1, Size * Size * Size).ToArray();
        for (int x = 9; x <= 11; x++) for (int y = 9; y <= 11; y++) for (int z = 9; z <= 11; z++) lower[I(x, y, z)] = 0;
        for (int y = 5; y < Size; y++) lower[I(20, y, 20)] = 0;
        lower[I(21, 8, 20)] = 2;
        lower[I(5, 5, 5)] = 2;
        int[] upper = new int[Size * Size * Size];

        var snapshot = new DirectorReplayWorldSnapshot
        {
            Chunks = new List<DirectorReplayChunkSnapshot>
            {
                Chunk(0, lower), Chunk(1, upper),
            },
            BlockEntities = new List<DirectorReplayBlockEntitySnapshot>
            {
                new() { X = 10, Y = 10, Z = 10, ClassName = "chest" },
                new() { X = 20, Y = 6, Z = 20, ClassName = "chest" },
            },
        };
        var events = new DirectorReplayList<DirectorReplayBlockEvent>(new List<DirectorReplayBlockEvent>
        {
            new() { X = 10, Y = 9, Z = 10 },
            new() { X = 20, Y = 7, Z = 20 },
        });
        bool[] opaque = { false, true, true };

        var result = DirectorReplaySurfaceTerrain.Apply(snapshot, Array.Empty<(int, int, int, int)>(), opaque, events);
        int[] after = DirectorReplayChunkCodec.Decode(snapshot.Chunks[0].SolidRuns, Size * Size * Size);

        Check.Equal(1, after[I(10, 10, 10)]); // closed cave filled
        Check.Equal(1, after[I(5, 5, 5)]);    // buried ore hidden
        Check.Equal(0, after[I(20, 6, 20)]);  // shaft stays open
        Check.Equal(2, after[I(21, 8, 20)]);  // ore beside the shaft stays visible
        Check.Equal(1, snapshot.BlockEntities.Count);
        Check.Equal(6, snapshot.BlockEntities[0].Y);
        Check.Equal(1, events.Count);
        Check.Equal(1, result.BlockEventsRemoved);

        // A player standing in the closed cave saw it: nothing there is hidden.
        lower[I(10, 10, 10)] = 0;
        var cave = new DirectorReplayWorldSnapshot { Chunks = new List<DirectorReplayChunkSnapshot> { Chunk(0, lower), Chunk(1, upper) } };
        DirectorReplaySurfaceTerrain.Apply(cave, new[] { (10, 9, 10, 0) }, opaque);
        int[] seen = DirectorReplayChunkCodec.Decode(cave.Chunks[0].SolidRuns, Size * Size * Size);
        Check.Equal(0, seen[I(10, 10, 10)]);
    }

    private static DirectorReplayChunkSnapshot Chunk(int chunkY, int[] solid) => new()
    {
        ChunkX = 0, ChunkY = chunkY, ChunkZ = 0,
        SolidRuns = DirectorReplayChunkCodec.Encode(solid),
        FluidRuns = DirectorReplayChunkCodec.Encode(new int[solid.Length]),
    };
}
