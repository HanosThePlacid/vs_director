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
                AnimationStates = i % 50 < 10 ? [new DirectorReplayAnimationSample { Code = "walk", Progress = 0.5f }] : [],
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
                && a.TimeSeconds == b.TimeSeconds;
        }
        Expect(close, "binary samples decode to the recorded poses, items and animations");

        json.Position = 0;
        var legacy = DirectorReplaySampleCodec.Read(json, times);
        Expect(legacy.Length == samples.Length && legacy[^1].X == samples[^1].X, "JSON pages from older files still read");
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
