using VSDirector.Data;

/// <summary>
/// Server-wide recording: the compact segment format round-trips, a slice
/// around one player becomes an ordinary replay, retention prunes the oldest,
/// and a synthetic 100-player recording stays within the size budget.
/// </summary>
internal static class ServerCaptureChecks
{
    internal static void Run()
    {
        RoundTrip();
        Effects();
        AnimationCodes();
        Voices();
        Discoveries();
        Clocks();
        string root = Path.Combine(Path.GetTempPath(), "director-servercap-" + Guid.NewGuid().ToString("N"));
        try
        {
            Synthetic(root);
            Retention(root);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void Clocks()
    {
        static DirectorServerCaptureClock Clock(double time, string uid, double hours, float rain) => new()
        {
            PlayerUid = uid, HasWeather = true,
            Sample = new DirectorReplayClockSample { TimeSeconds = time, TotalHours = hours, HoursPerDay = 24f, DaysPerMonth = 9, SeasonRel = 0.4f, PrecipitationType = 1, PrecipitationIntensity = rain, LightningRate = 0.01f }
        };
        var writer = new DirectorServerCaptureStreamWriter(0d);
        for (int t = 0; t <= 20; t += 2)
        {
            writer.WriteClock(Clock(t, "a", 100 + t, 0.25f));
            if (t < 10) writer.WriteClock(Clock(t, "b", 100 + t, 0.75f));
        }
        var data = new DirectorServerCaptureSegmentData();
        DirectorServerCaptureStreamReader.Read(new MemoryStream(writer.ToCompressed()), data);
        var read = data.Clocks[1];
        Expect(data.Clocks.Count == 16 && read is { PlayerUid: "b", HasWeather: true } && read.Sample is { TotalHours: 100, HoursPerDay: 24f, DaysPerMonth: 9,
            SeasonRel: 0.4f, SeasonOverride: null, PrecipitationType: 1, PrecipitationIntensity: 0.75f, LightningRate: 0.01f }, "clock records round-trip");

        var doc = new DirectorReplayDocument();
        DirectorServerCaptureSlice.AddClocks(doc, data.Clocks, 5d, 15d, new[] { "b" });
        Expect(doc.WeatherCaptureVersion == DirectorReplayDocument.CurrentWeatherCaptureVersion && doc.ClockSamples[0].TimeSeconds == 0d
            && doc.ClockSamples[^1].TimeSeconds == 10d, "slice clocks span the slice");
        Expect(DirectorReplayMath.TrySampleClock(doc.ClockSamples, 1d, out var early) && Math.Abs(early.TotalHours - 106d) < 0.01 && early.PrecipitationIntensity == 0.75f,
            "slice time and weather come from the chosen player");
        Expect(DirectorReplayMath.TrySampleClock(doc.ClockSamples, 7d, out var late) && Math.Abs(late.TotalHours - 112d) < 0.01 && late.PrecipitationIntensity == 0.25f,
            "after the chosen player left, someone else's sky is used");
        var none = new DirectorReplayDocument();
        DirectorServerCaptureSlice.AddClocks(none, [], 0d, 10d, []);
        Expect(none.ClockSamples.Count == 0 && none.WeatherCaptureVersion == 0, "older recordings without clocks still open");

        // Watching in a world with other day and month lengths.
        double Year(double days, int month) => days / (month * 12d) % 1d;
        Expect(DirectorReplayCalendar.ViewerTotalDays(60.5 * 24, 24f, 9, 24d, 9) == 60.5, "same calendar changes nothing");
        Expect(DirectorReplayCalendar.ViewerTotalDays(60.5 * 24, 0f, 0, 24d, 30) == 60.5, "unknown calendar is taken as the viewer's");
        foreach (var (from, to) in new[] { (9, 30), (30, 9), (9, 1), (12, 7) })
            for (double day = 0.25; day < from * 36; day += 1)
            {
                double mapped = DirectorReplayCalendar.ViewerTotalDays(day * 48, 48f, from, 24d, to);
                Expect(Math.Abs(mapped - Math.Floor(mapped) - 0.25) < 1e-9, "hour of day is kept");
                Expect(Math.Floor(mapped / (to * 12)) == Math.Floor(day / (from * 12)), "year is kept");
                Expect(DirectorReplayCalendar.SeasonDistance(Year(mapped, to), Year(day, from)) <= 1d / (12 * Math.Min(from, to)), "date is kept to the day");
            }
        Expect(Math.Abs(DirectorReplayCalendar.SeasonDistance(0.95, 0.05) - 0.1) < 1e-9, "season distance wraps at new year");
    }

    private static void Discoveries()
    {
        Expect(DirectorDiscovery.ClassifyResource("game:nugget-nativecopper") == DirectorDiscovery.Copper
            && DirectorDiscovery.ClassifyResource("game:looseores-nativecopper-granite-free") == DirectorDiscovery.Copper
            && DirectorDiscovery.ClassifyResource("game:ore-poor-cassiterite-granite") == DirectorDiscovery.Tin
            && DirectorDiscovery.ClassifyResource("game:rawclay-blue-none") == DirectorDiscovery.Clay
            && DirectorDiscovery.ClassifyResource("game:clay-fire") == DirectorDiscovery.Clay
            && DirectorDiscovery.ClassifyResource("game:clayworkitem") is null
            && DirectorDiscovery.ClassifyResource("game:soil-medium-none") is null,
            "discovery classifier knows copper, tin and clay codes");
        Expect(DirectorDiscovery.IsChest("game:chest-east") && DirectorDiscovery.IsChest("game:lootvessel-seed")
            && DirectorDiscovery.IsChest("game:trunk-north") && !DirectorDiscovery.IsChest("game:storagevessel-fancy")
            && DirectorDiscovery.IsTrader("game:humanoid-trader-commodities"), "chests and traders are recognised");

        var book = new DirectorDiscoveryBook(null);
        book.Seed("a", [DirectorDiscovery.Copper]);
        Expect(!book.TryFirst("a", DirectorDiscovery.Copper) && book.TryFirst("a", DirectorDiscovery.Tin)
            && !book.TryFirst("a", DirectorDiscovery.Tin), "what a player already carried is not a first; each first fires once");

        var writer = new DirectorServerCaptureStreamWriter(0d);
        writer.WriteDiscovery(new DirectorServerCaptureDiscovery { TimeSeconds = 12, PlayerUid = "a", PlayerName = "Ana", Kind = DirectorDiscovery.Trader, X = 5, Y = 70, Z = 6 });
        var data = new DirectorServerCaptureSegmentData();
        DirectorServerCaptureStreamReader.Read(new MemoryStream(writer.ToCompressed()), data);
        Expect(data.Discoveries.Count == 1 && data.Discoveries[0].PlayerName == "Ana" && data.Discoveries[0].Kind == DirectorDiscovery.Trader,
            "discoveries round-trip");
        Expect(DirectorDiscovery.Label(DirectorDiscovery.Trader, "Ana") == "Ana · first trader met", "discovery marker label");
        Expect(DirectorDiscovery.TryParseLabel("Ana · first copper", out string who, out string what) && who == "Ana" && what == DirectorDiscovery.Copper
            && !DirectorDiscovery.TryParseLabel("Kill · Bob", out _, out _), "discovery markers are read back for presets");
    }

    private static void Voices()
    {
        var writer = new DirectorServerCaptureStreamWriter(0d);
        // 10 ms of 24 kHz stereo raw PCM ("Dummy" codec): left 1000, right 3000.
        var raw = new byte[240 * 2 * 2];
        for (int i = 0; i < 240; i++)
        {
            BitConverter.GetBytes((short)1000).CopyTo(raw, i * 4);
            BitConverter.GetBytes((short)3000).CopyTo(raw, i * 4 + 2);
        }
        writer.WriteVoice(new DirectorServerCaptureVoice { TimeSeconds = 2.5, PlayerUid = "u", PlayerName = "P", Codec = "Dummy",
            Frequency = 24000, Channels = 2, Range = 25, X = 1, Y = 70.5, Z = -3, Dimension = 2, Data = raw });
        writer.WriteVoice(new DirectorServerCaptureVoice { TimeSeconds = 3, PlayerUid = "u", Codec = "Opus", Frequency = 48000, Data = [1, 2, 3] });
        var data = new DirectorServerCaptureSegmentData();
        DirectorServerCaptureStreamReader.Read(new MemoryStream(writer.ToCompressed()), data);
        Expect(data.Voices.Count == 2 && data.Voices[0].Range == 25 && data.Voices[0].Dimension == 2 && data.Voices[0].Data.Length == raw.Length,
            "voice packets round-trip");
        var doc = new DirectorReplayDocument();
        int decoded = 0;
        DirectorServerCaptureSlice.AddVoices(doc, data.Voices, 2d, 10d, _ => true,
            (codec, rate, channels) => codec == "Opus" ? bytes => { decoded++; return new byte[960 * 2]; } : null);
        Expect(doc.VoiceFrames.Count == 2 && decoded == 1, "raw voice is kept as is, Opus goes through the decoder");
        var first = doc.VoiceFrames[0];
        Expect(first.Pcm16.Length == 480 * 2 && BitConverter.ToInt16(first.Pcm16, 100) == 2000
            && Math.Abs(first.TimeSeconds - 0.5) < 1e-9 && first.MaxDistance == 25 && first.Dimension == 2,
            "voice becomes 48 kHz mono replay frames at the speaker");
    }

    private static void AnimationCodes()
    {
        var sample = new DirectorServerCaptureSample { TimeSeconds = 1, EntityId = 2,
            Animations = ["Attack|attack|2.5", "idle"] };
        var replay = DirectorServerCaptureSlice.ToReplaySample(sample, 0d, player: false);
        Expect(replay.Animations.SequenceEqual(["Attack", "idle"]), "animation names drop the code and speed");
        Expect(replay.AnimationStates.Count == 2
            && replay.AnimationStates[0].StateCode == "Attack" && replay.AnimationStates[0].Code == "attack"
            && replay.AnimationStates[0].AnimationSpeed == 2.5f
            && replay.AnimationStates[1].Code == "idle" && replay.AnimationStates[1].AnimationSpeed == 1f,
            "AI-task animations replay with their shape name, code and speed");

        var starts = new Dictionary<string, (double Time, int Start)>(StringComparer.OrdinalIgnoreCase);
        var first = DirectorServerCaptureSlice.ToReplaySample(new DirectorServerCaptureSample { TimeSeconds = 10, EntityId = 2,
            Animations = ["die|die|1.25"] }, 0d, player: false, animationStarts: starts);
        var later = DirectorServerCaptureSlice.ToReplaySample(new DirectorServerCaptureSample { TimeSeconds = 11, EntityId = 2,
            Animations = ["die|die|1.25"] }, 0d, player: false, animationStarts: starts);
        Expect(first.AnimationStates[0].RecordedFrame == 0f && later.AnimationStates[0].RecordedFrame == 37.5f,
            "server slice animations advance 30 frames a second times their speed");

        // Pitch PI = level; the capture wraps 3.23 (slightly down) to -3.05.
        var look = DirectorServerCaptureSlice.ToReplaySample(new DirectorServerCaptureSample { TimeSeconds = 1, EntityId = 1,
            Pitch = MathF.PI + 0.1f - 2f * MathF.PI }, 0d, player: true);
        Expect(MathF.Abs(look.HeadPitch - 0.075f) < 0.001f, "wrapped player pitch gives a small head tilt, not a clamped one");
        Expect(MathF.Abs(look.Pitch - (MathF.PI + 0.1f)) < 0.001f, "player pitch is unwrapped to the game's PI-centred range for first-person views");
    }

    private static void Effects()
    {
        var writer = new DirectorServerCaptureStreamWriter(0d);
        var p = new DirectorServerCaptureEntity { EntityId = 1, Code = "game:player", PlayerUid = "u", PlayerName = "P" };
        writer.WriteEntity(p);
        List<byte[]> gear = [[1], [], [2, 3]];
        writer.WriteSample(new DirectorServerCaptureSample { TimeSeconds = 0.1, EntityId = 1, Equipment = gear,
            Flags = DirectorServerCaptureSampleFlags.Hurt });
        writer.WriteSample(new DirectorServerCaptureSample { TimeSeconds = 0.2, EntityId = 1, Equipment = gear,
            Flags = DirectorServerCaptureSampleFlags.Dead });
        writer.WriteSound(new DirectorServerCaptureSound { TimeSeconds = 0.3, Location = "game:sounds/block/plant", X = 10.5, Y = 32868.25, Z = -4, Pitch = 1.1f, Volume = 0.5f, Range = 16f, SoundType = 1 });
        writer.WriteParticle(new DirectorServerCaptureParticle { TimeSeconds = 0.4, ProviderType = "X.Y, Z", Data = [5, 6], X = 1, Y = 2, Z = 3 });
        var data = new DirectorServerCaptureSegmentData();
        DirectorServerCaptureStreamReader.Read(new MemoryStream(writer.ToCompressed()), data);
        Expect(data.Samples.Count == 2 && data.Samples[1].Equipment.Count == 3 && data.Samples[1].Equipment[2][1] == 3, "equipment round-trips and carries over");
        Expect(data.Samples[0].Flags == DirectorServerCaptureSampleFlags.Hurt && data.Samples[1].Flags == DirectorServerCaptureSampleFlags.Dead, "hurt and dead flags round-trip");
        var sound = data.Sounds.Single();
        Expect(sound.Location == "game:sounds/block/plant" && Math.Abs(sound.Y - 32868.25) < 0.07 && sound.SoundType == 1 && Math.Abs(sound.Volume - 0.5f) < 1e-6, "sounds round-trip");
        Expect(data.Particles.Single().ProviderType == "X.Y, Z" && data.Particles[0].Data.Length == 2, "particles round-trip");

        var dead = DirectorServerCaptureSlice.ToReplaySample(data.Samples[1], 0, player: true, 0.25);
        Expect(dead.Animations.SequenceEqual(["die"]), "dead entities play the death pose");
        Expect(dead.EquipmentItems.Count == 3, "player armor reaches the replay");
        Expect(dead.HasThirdPersonPose && dead.HasRenderColor && dead.RenderColor != -1, "head pose and hurt tint are set");
        Expect(DirectorServerCaptureSlice.HurtTint(0) == unchecked((int)0xFFFF6464) && DirectorServerCaptureSlice.HurtTint(0.6) == -1, "hurt tint fades to white");
    }

    private static void RoundTrip()
    {
        var writer = new DirectorServerCaptureStreamWriter(60d);
        var a = new DirectorServerCaptureEntity { EntityId = 7, Code = "game:player", PlayerUid = "uid-a", PlayerName = "Anna" };
        var b = new DirectorServerCaptureEntity { EntityId = -3, Code = "game:wolf-male" };
        writer.WriteEntity(a);
        writer.WriteEntity(b);
        var first = new DirectorServerCaptureSample
        {
            TimeSeconds = 60.1, EntityId = 7, X = 512000.25, Y = 110.5, Z = -511999.75, Dimension = 0, Yaw = 1.2f, Pitch = -0.3f,
            HeadYaw = 3.1f, HeadPitch = 0.1f, BodyYaw = -2.9f, Controls = 5, Flags = DirectorServerCaptureSampleFlags.OnGround,
            Animations = ["walk", "holdbothhands"], RightHand = [1, 2, 3]
        };
        writer.WriteSample(first);
        writer.WriteSample(new DirectorServerCaptureSample { TimeSeconds = 60.2, EntityId = -3, X = 1, Y = 2, Z = 3, Animations = ["idle"] });
        writer.WriteSample(new DirectorServerCaptureSample
        {
            TimeSeconds = 60.2, EntityId = 7, X = 512000.5, Y = 110.5, Z = -511999.5, Yaw = 1.25f, Controls = 5,
            Flags = DirectorServerCaptureSampleFlags.OnGround, Animations = ["walk", "holdbothhands"], RightHand = [1, 2, 3]
        });
        writer.WriteState(new DirectorServerCaptureState { TimeSeconds = 60.3, EntityId = 7, Data = [9, 9] });
        writer.WriteGone(new DirectorServerCaptureGone { TimeSeconds = 61, EntityId = -3 });
        writer.WriteBlock(new DirectorServerCaptureBlock { TimeSeconds = 61.5, X = 512010, Y = 100, Z = -512000, SolidBlockId = 42, BlockEntityClass = "Chest", BlockEntityData = [4] });
        writer.WriteChunk(new DirectorServerCaptureChunk
        {
            TimeSeconds = 62, ChunkX = 16000, ChunkY = 3, ChunkZ = -16000,
            SolidRuns = [new DirectorReplayBlockRun { BlockId = 1, Length = 32768 }],
            FluidRuns = [new DirectorReplayBlockRun { BlockId = 0, Length = 32768 }],
            BlockEntities = [new DirectorReplayBlockEntitySnapshot { X = 512000, Y = 100, Z = -512000, ClassName = "Chest", Data = [1] }]
        });

        var data = new DirectorServerCaptureSegmentData();
        DirectorServerCaptureStreamReader.Read(new MemoryStream(writer.ToCompressed()), data);
        Expect(data.Entities.Count == 2 && data.Entities[7].PlayerName == "Anna" && data.Entities[-3].Code == "game:wolf-male", "entities round-trip");
        Expect(data.Samples.Count == 3, "samples round-trip");
        var s0 = data.Samples[0];
        Expect(Math.Abs(s0.X - first.X) < 0.001 && Math.Abs(s0.Z - first.Z) < 0.001 && Math.Abs(s0.Y - first.Y) < 0.001, "positions within a millimetre");
        Expect(Math.Abs(s0.Yaw - first.Yaw) < 0.001 && Math.Abs(s0.BodyYaw - first.BodyYaw) < 0.001 && Math.Abs(s0.HeadYaw - first.HeadYaw) < 0.001, "angles within 0.1 mrad");
        Expect(Math.Abs(s0.TimeSeconds - 60.1) < 0.0011, "sample time in ms");
        Expect(s0.Controls == 5 && s0.Animations.SequenceEqual(["walk", "holdbothhands"]) && s0.RightHand.SequenceEqual(new byte[] { 1, 2, 3 }), "controls, animations, hands");
        var s2 = data.Samples[2];
        Expect(s2.EntityId == 7 && s2.Animations.Length == 2 && s2.RightHand.Length == 3 && Math.Abs(s2.X - 512000.5) < 0.001, "unchanged fields carry over");
        Expect(data.Samples[1].EntityId == -3 && Math.Abs(data.Samples[1].X - 1) < 0.001, "negative entity ids");
        Expect(data.States.Single().Data.SequenceEqual(new byte[] { 9, 9 }) && data.Gone.Single().EntityId == -3, "states and despawns");
        Expect(data.Blocks.Single() is { X: 512010, Z: -512000, SolidBlockId: 42, BlockEntityClass: "Chest" }, "block change");
        var chunk = data.Chunks.Single();
        Expect(chunk.ChunkZ == -16000 && chunk.SolidRuns.Single().Length == 32768 && chunk.BlockEntities.Single().ClassName == "Chest", "chunk baseline");
    }

    private static void Synthetic(string root)
    {
        // 100 players, 3 wandering mobs each, 10 samples/s, 4 minutes; extrapolated to an hour.
        const int players = 100, mobsPerPlayer = 3, rate = 10, seconds = 240;
        string folder = Path.Combine(root, "rec");
        var manifest = new DirectorServerCaptureManifest
        {
            SessionId = Guid.NewGuid(), WorldId = "w", WorldName = "Test", StartedUtc = DateTimeOffset.UtcNow.AddDays(-1),
            SampleRate = rate, SegmentSeconds = 60, BlockCodes = { [1] = "game:rock-granite", [2] = "game:soil-medium-none" }
        };
        var recorder = new DirectorServerCaptureRecorder(folder, manifest);
        var random = new Random(4);
        var entities = new List<(DirectorServerCaptureEntity Entity, double X, double Z, double Heading)>();
        for (int p = 0; p < players; p++)
        {
            double px = 512000 + p % 10 * 400, pz = 512000 + p / 10 * 400;
            entities.Add((new DirectorServerCaptureEntity { EntityId = p + 1, Code = "game:player", PlayerUid = "uid" + p, PlayerName = "P" + p }, px, pz, random.NextDouble() * 6));
            for (int m = 0; m < mobsPerPlayer; m++)
                entities.Add((new DirectorServerCaptureEntity { EntityId = 10_000 + p * 10 + m, Code = "game:drifter-normal" }, px + 10 + m, pz + 10, random.NextDouble() * 6));
        }
        foreach (var e in entities) recorder.SaveEntityState(e.Entity.EntityId, new byte[2048]);
        var solid = new int[32768];
        for (int i = 0; i < solid.Length; i++) solid[i] = i < 32768 / 2 ? 1 : 0;
        var runs = DirectorReplayChunkCodec.Encode(solid).ToList();
        for (int p = 0; p < players; p++)
        {
            int cx = (512000 + p % 10 * 400) >> 5, cz = (512000 + p / 10 * 400) >> 5;
            for (int dx = -3; dx <= 3; dx++)
                for (int dz = -3; dz <= 3; dz++)
                    for (int cy = 2; cy <= 5; cy++)
                        recorder.AddChunk(new DirectorServerCaptureChunk { TimeSeconds = 0, ChunkX = cx + dx, ChunkY = cy, ChunkZ = cz + dz, SolidRuns = runs, FluidRuns = [new() { BlockId = 0, Length = 32768 }] });
        }
        for (int tick = 0; tick < seconds * rate; tick++)
        {
            double time = tick / (double)rate;
            for (int i = 0; i < entities.Count; i++)
            {
                var (entity, x, z, heading) = entities[i];
                if (entity.IsPlayer)
                {
                    heading += (random.NextDouble() - 0.5) * 0.1;
                    x += Math.Cos(heading) * 0.43; z += Math.Sin(heading) * 0.43;
                }
                else
                {
                    // Mobs chase the player they spawned beside.
                    var owner = entities[i - 1 - (int)(entity.EntityId % 10)];
                    x = owner.X + 6 + entity.EntityId % 10; z = owner.Z + 6; heading = owner.Heading;
                }
                entities[i] = (entity, x, z, heading);
                recorder.AddSample(entity, new DirectorServerCaptureSample
                {
                    TimeSeconds = time, EntityId = entity.EntityId, X = x, Y = 110 + Math.Sin(time) * 0.2, Z = z,
                    Yaw = (float)heading, BodyYaw = (float)heading, HeadYaw = (float)heading, Pitch = 0.1f,
                    Controls = 1, Flags = DirectorServerCaptureSampleFlags.OnGround,
                    Animations = tick / 50 % 2 == 0 ? ["walk"] : ["idle"], RightHand = entity.IsPlayer ? [1, 2, 3, 4] : []
                });
            }
            if (tick % 2 == 0)
                for (int p = 0; p < players; p++)
                    recorder.AddBlock(new DirectorServerCaptureBlock { TimeSeconds = time, X = 512000 + p % 10 * 400 + tick % 20, Y = 120, Z = 512000 + p / 10 * 400, SolidBlockId = 2 });
        }
        recorder.Stop(seconds);
        Expect(recorder.LastWriteError is null, "segments written: " + recorder.LastWriteError?.Message);

        var read = DirectorServerCaptureLibrary.TryReadManifest(folder)!;
        Expect(read.Status == "complete" && read.Segments.Count == 4 && read.Players.Count == players, "manifest lists segments and players");
        long bytes = read.Segments.Sum(s => s.Bytes);
        double perHourMb = bytes / (double)seconds * 3600 / (1024 * 1024);
        Console.WriteLine($"    server capture: {players} players + {players * mobsPerPlayer} mobs at {rate} Hz = {perHourMb:0} MB/hour (+{players * 196 * 0.001:0.0} MB one-time chunk baselines incl.)");
        Expect(perHourMb < 1500, $"100 players stay under 1.5 GB/hour ({perHourMb:0} MB)");

        var slice = DirectorServerCaptureSlice.Build(folder, read, 90, 150, "uid12", radiusBlocks: 64);
        Expect(Math.Abs(slice.DurationSeconds - 60) < 0.001, "slice duration");
        Expect(slice.Actors.Any(a => a.PlayerUid == "uid12" && a.ForceGhost && a.ReplayEntityId < 0 && a.InitialState.Length == 2048), "focus player is a ghost with appearance");
        Expect(slice.Actors.Count(a => a.PlayerUid.Length > 0) == 1, "players far away are left out");
        Expect(slice.Actors.Count(a => a.EntityCode == "game:drifter-normal") == mobsPerPlayer, "nearby mobs are kept");
        var pair = DirectorServerCaptureSlice.Build(folder, read, 90, 150, new[] { "uid12", "uid40" }, radiusBlocks: 64);
        Expect(pair.Actors.Count(a => a.PlayerUid.Length > 0) == 2
            && pair.Actors.Count(a => a.EntityCode == "game:drifter-normal") == 2 * mobsPerPlayer,
            "several far-apart players merge into one slice with each one's surroundings");
        var all = DirectorServerCaptureSlice.Build(folder, read, 90, 150, Array.Empty<string>());
        Expect(all.Actors.Count(a => a.PlayerUid.Length > 0) == players, "everyone keeps every player");
        var focus = slice.Actors.Single(a => a.PlayerUid == "uid12");
        Expect(focus.Samples.Count >= 599 && focus.Samples[0].TimeSeconds < 0.11 && focus.Samples[0].HasPlayerState, "samples rebased to the slice start");
        Expect(slice.WorldSnapshot.Chunks.Count > 0 && slice.WorldSnapshot.Chunks.All(c => c.CapturedAtSeconds == 0), "terrain at the slice start");
        Expect(slice.BlockEvents.Count > 0 && slice.BlockEvents.All(e => e.TimeSeconds > 0 && e.TimeSeconds <= 60), "block changes inside the slice");
        Expect(slice.WorldSnapshot.FollowCaptureArea && slice.Ids!.Blocks[1] == "game:rock-granite", "historical baselines and id table");

        // The slice is an ordinary replay: it saves and loads.
        string path = Path.Combine(root, "slice.vsdreplay");
        DirectorReplayIO.Save(path, slice);
        var loaded = DirectorReplayIO.Load(path);
        Expect(loaded.Actors.Count == slice.Actors.Count && loaded.BlockEvents.Count == slice.BlockEvents.Count, "slice saves and loads as a replay");

        bool threw = false;
        try { DirectorServerCaptureSlice.Build(folder, read, 0, 10, "nobody"); } catch (InvalidDataException) { threw = true; }
        Expect(threw, "unknown player is reported");
    }

    private static void Retention(string root)
    {
        string old = Path.Combine(root, "old");
        var manifest = new DirectorServerCaptureManifest { SessionId = Guid.NewGuid(), StartedUtc = DateTimeOffset.UtcNow.AddDays(-40) };
        new DirectorServerCaptureRecorder(old, manifest).Stop(1);
        var listed = DirectorServerCaptureLibrary.List(root);
        Expect(listed.Count == 2, "library lists recordings");
        var deleted = DirectorServerCaptureLibrary.Prune(root, maxAgeDays: 30, maxTotalBytes: 0, DateTimeOffset.UtcNow);
        Expect(deleted.Count == 1 && !Directory.Exists(old) && Directory.Exists(Path.Combine(root, "rec")), "only recordings past the age limit are deleted");
        deleted = DirectorServerCaptureLibrary.Prune(root, 0, maxTotalBytes: 1, DateTimeOffset.UtcNow, keep: Path.Combine(root, "rec"));
        Expect(deleted.Count == 0, "the recording in progress is never deleted");
        deleted = DirectorServerCaptureLibrary.Prune(root, 0, maxTotalBytes: 1, DateTimeOffset.UtcNow);
        Expect(deleted.Count == 1, "size cap deletes the oldest");
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
