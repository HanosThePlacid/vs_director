using VSDirector.Data;

/// <summary>Binary actor sample pages: compact, close to the original values, and old JSON pages still read.</summary>
internal static class ReplaySampleCodecChecks
{
    internal static void Run()
    {
        var samples = new DirectorReplayActorSample[300];
        var random = new Random(4);
        double x = 510270.48394114507, z = 511986.9763232851;
        float yaw = 4.83f;
        for (int i = 0; i < samples.Length; i++)
        {
            x += random.NextDouble() * 0.4; z -= random.NextDouble() * 0.3; yaw += (float)(random.NextDouble() - 0.5) * 0.1f;
            samples[i] = new DirectorReplayActorSample
            {
                TimeSeconds = i * 0.1, X = x, Y = 115.94690352678299, Z = z, Yaw = yaw, Pitch = 3.41f, HeadPitch = 0.2f,
                OnGround = i % 7 != 0, Controls = i % 3, HasPlayerState = true, RightHandItem = i < 150 ? [1, 2, 3] : [],
                EquipmentItems = [[9, 9], [8]], Animations = i % 50 < 10 ? ["walk"] : [],
                AnimationStates = i % 50 < 10 ? [new DirectorReplayAnimationSample { Code = "walk", Progress = (i % 50) / 10f, RecordedFrame = i % 50 * 1.5f,
                    ElementWeights = new() { ["Head"] = 0.25f } }] : [],
                ItemRenderElapsedMilliseconds = 1000 + i * 33,
                ClimbingOnFace = i == 200 ? "north" : string.Empty
            };
        }
        var times = samples.Select(s => s.TimeSeconds).ToArray();
        using var binary = new MemoryStream();
        DirectorReplaySampleCodec.WriteBinary(binary, samples);
        using var json = new MemoryStream();
        DirectorReplaySampleCodec.Write(json, samples);
        Expect(binary.Length * 4 < json.Length, $"binary page is far smaller than JSON ({binary.Length} vs {json.Length} bytes)");

        binary.Position = 0;
        var back = DirectorReplaySampleCodec.Read(binary, times);
        bool close = true;
        for (int i = 0; i < samples.Length; i++)
        {
            var a = samples[i]; var b = back[i];
            close &= Math.Abs(a.X - b.X) < 0.001 && Math.Abs(a.Z - b.Z) < 0.001 && Math.Abs(a.Y - b.Y) < 0.001
                && Math.Abs(a.Yaw - b.Yaw) < 0.001f && Math.Abs(a.Pitch - b.Pitch) < 0.001f
                && a.OnGround == b.OnGround && a.Controls == b.Controls && a.RightHandItem.SequenceEqual(b.RightHandItem)
                && a.EquipmentItems.Count == b.EquipmentItems.Count && a.Animations.SequenceEqual(b.Animations)
                && a.AnimationStates.Count == b.AnimationStates.Count && a.ClimbingOnFace == b.ClimbingOnFace
                && a.AnimationStates.Zip(b.AnimationStates).All(p => p.First.Code == p.Second.Code
                    && Math.Abs(p.First.Progress - p.Second.Progress) < 0.001f && Math.Abs(p.First.RecordedFrame!.Value - p.Second.RecordedFrame!.Value) < 0.001f
                    && p.Second.ElementWeights["Head"] == 0.25f)
                && Math.Abs(a.ItemRenderElapsedMilliseconds - b.ItemRenderElapsedMilliseconds) < 0.01
                && a.TimeSeconds == b.TimeSeconds;
        }
        Expect(close, "binary samples decode to the recorded poses, items and animations");

        if (!back[0].AnimationStates[0].ElementWeights.ContainsKey("head")) throw new InvalidOperationException("Animation element weights lost their case-insensitive lookup.");
        back[1].AnimationStates[0].ElementWeights["Head"] = 9f;
        Expect(back[2].AnimationStates[0].ElementWeights["Head"] == 0.25f, "decoded animations do not share mutable state");

        TrimChecks();
        var starts = new Dictionary<string, (double Time, int Start)>(StringComparer.OrdinalIgnoreCase);
        DirectorServerCaptureAnimation.ToStates(["swing"], 1d, starts);
        float held = DirectorServerCaptureAnimation.ToStates(["swing"], 3d, starts)[0].RecordedFrame!.Value;
        float restarted = DirectorServerCaptureAnimation.ToStates([DirectorServerCaptureAnimation.Encode("swing", "swing", 1f, 2)], 3.5d, starts)[0].RecordedFrame!.Value;
        Expect(held == 60f && restarted == 0f, "a repeated attack restarts its animation in server slices");
        Expect(DirectorSafeFileName.Clean("Server 2026-12-10 19:05 Bob|x?.vsdreplay") == "Server 2026-12-10 19-05 Bob-x-.vsdreplay", "slice names from Linux servers are valid on Windows");

        json.Position = 0;
        var legacy = DirectorReplaySampleCodec.Read(json, times);
        Expect(legacy.Length == samples.Length && legacy[^1].X == samples[^1].X, "JSON pages from older files still read");
    }

    private static void TrimChecks()
    {
        // 1 = rock, 2 = ore, 3 = glass (not opaque). Ore buried at (10,10,10); ore next to glass at (20,20,20).
        int[] blocks = Enumerable.Repeat(1, 32 * 32 * 32).ToArray();
        static int At(int x, int y, int z) => (y * 32 + z) * 32 + x;
        blocks[At(10, 10, 10)] = 2; blocks[At(20, 20, 20)] = 2; blocks[At(21, 20, 20)] = 3; blocks[At(5, 5, 5)] = 2;
        var snapshot = new DirectorReplayWorldSnapshot();
        snapshot.Chunks.Add(new DirectorReplayChunkSnapshot { ChunkX = 0, ChunkY = 0, ChunkZ = 0,
            SolidRuns = new(DirectorReplayChunkCodec.Encode(blocks)), FluidRuns = new(DirectorReplayChunkCodec.Encode(new int[32 * 32 * 32])) });
        var mined = new List<DirectorReplayBlockEvent> { new() { X = 6, Y = 5, Z = 5 } };
        long replaced = DirectorReplayTerrainTrim.Trim(snapshot, mined, [false, true, true, false]);
        int[] after = DirectorReplayChunkCodec.Decode(snapshot.Chunks[0].SolidRuns, 32 * 32 * 32);
        Expect(replaced == 1 && after[At(10, 10, 10)] == 1, "buried ore becomes rock");
        Expect(after[At(20, 20, 20)] == 2 && after[At(21, 20, 20)] == 3, "ore seen through glass is kept");
        Expect(after[At(5, 5, 5)] == 2, "ore next to a mined block is kept");
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
