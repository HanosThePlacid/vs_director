using VSDirector.Data;

internal static class ReplayGroupMergeChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    private static DirectorReplayDocument Part(int index, double duration, Guid group)
    {
        var doc = new DirectorReplayDocument { Id = Guid.NewGuid(), Name = "R", DurationSeconds = duration,
            Segment = new DirectorReplaySegment { GroupId = group, Index = index } };
        doc.BlockEvents = new List<DirectorReplayBlockEvent> { new() { TimeSeconds = 1 }, new() { TimeSeconds = duration - 1 } };
        var actor = new DirectorReplayActorTrack { ActorKey = "player:a", EntityId = 7 };
        actor.Samples = new List<DirectorReplayActorSample> { new() { TimeSeconds = 0 }, new() { TimeSeconds = duration } };
        actor.Lifetimes.Add(new DirectorReplayActorLifetime { StartSeconds = 0, EndSeconds = duration });
        doc.Actors.Add(actor);
        doc.WorldSnapshot.Chunks.Add(new DirectorReplayChunkSnapshot { ChunkX = index, CapturedAtSeconds = 0 });
        doc.WorldSnapshot.Chunks.Add(new DirectorReplayChunkSnapshot { ChunkX = 100, CapturedAtSeconds = 0 });
        return doc;
    }

    internal static void Run()
    {
        Guid group = Guid.NewGuid();
        var a = Part(0, 900, group);
        var b = Part(1, 300, group);
        var merged = DirectorReplayGroupMerge.Merge([a, b]);
        Check(merged.DurationSeconds == 1200, "merged duration");
        Check(merged.BlockEvents.Count == 4 && merged.BlockEvents[2].TimeSeconds == 901 && merged.BlockEvents[3].TimeSeconds == 1199, "block events not shifted");
        Check(b.BlockEvents[0].TimeSeconds == 1, "source item mutated");
        Check(merged.Actors.Count == 1, "same actor not joined");
        var samples = merged.Actors[0].Samples;
        Check(samples.Count == 4 && samples[2].TimeSeconds == 900 && samples[3].TimeSeconds == 1200, "actor samples not joined");
        Check(samples.TrySearchTime(950, true, out int found) && found == 3, "time search across parts");
        Check(merged.Actors[0].Lifetimes.Count == 1 && merged.Actors[0].Lifetimes[0].EndSeconds == 1200, "lifetimes not continuous across the part border");
        Check(merged.WorldSnapshot.Chunks.Count == 3, "chunk union");
        Check(merged.WorldSnapshot.Chunks.Single(c => c.ChunkX == 1).CapturedAtSeconds == 900, "later chunk capture time");
        Check(merged.Markers.Any(m => m.TimeSeconds == 900 && m.Label == "Part 2"), "part border marker");

        // Two parts number their actors alike: every joined actor still needs its own id.
        var c = Part(0, 10, group); var e = Part(1, 10, group);
        c.Actors.Add(Gun("entity:1", 1, 10, (0, 10))); e.Actors.Add(Gun("entity:2", 2, 10, (0, 10)));
        c.Actors[0].ReplayEntityId = e.Actors[0].ReplayEntityId = long.MinValue + 1;
        c.Actors[1].ReplayEntityId = e.Actors[1].ReplayEntityId = long.MinValue + 2;
        var ids = DirectorReplayGroupMerge.Merge([c, e]).Actors.Select(x => x.ReplayEntityId).ToArray();
        Check(ids.Length == 3 && ids.Distinct().Count() == 3 && ids.All(id => id < 0), "replay ids collide across parts");
    }

    private static DirectorReplayActorTrack Gun(string key, long id, double x, params (double Start, double End)[] lives)
    {
        var gun = new DirectorReplayActorTrack { ActorKey = key, EntityId = id, EntityCode = "ricochet:pushgun" };
        var samples = new List<DirectorReplayActorSample>();
        foreach (var (start, end) in lives)
        {
            gun.Lifetimes.Add(new DirectorReplayActorLifetime { StartSeconds = start, EndSeconds = end, EndedByDespawn = true });
            for (double t = start; t <= end; t += 0.5) samples.Add(new() { TimeSeconds = t, X = x });
        }
        gun.Samples = samples;
        gun.States = new List<DirectorReplayActorState> { new() { TimeSeconds = lives[0].Start, Data = [1] } };
        return gun;
    }

    internal static void RunLaterSpeakers()
    {
        Guid group = Guid.NewGuid();
        static DirectorReplayVoiceFrame Voice(string id) => new() { SpeakerId = id, SpeakerName = id, Pcm16 = new byte[4] };
        DirectorReplayDocument Merged()
        {
            var a = Part(0, 60, group); var b = Part(1, 60, group);
            DirectorReplayVoiceTrackPolicy.EnsureTracks(a.ViewportTimeline, new[] { Voice("early") });
            DirectorReplayVoiceTrackPolicy.EnsureTracks(b.ViewportTimeline, new[] { Voice("early"), Voice("late") });
            return DirectorReplayGroupMerge.Merge([a, b]);
        }
        static DirectorReplayElementTrack[] Rows(DirectorReplayDocument replay)
            => replay.ViewportTimeline.Tracks.Where(t => t.TrackType == DirectorReplayElementTrackType.VoiceAudio).ToArray();

        var merged = Merged();
        Check(Rows(merged).Select(t => t.SpeakerId).SequenceEqual(["early", "late"]), "one row for each speaker of all parts");
        Check(Rows(merged).All(t => t.Enabled), "new rows are audible");

        // Edits saved without the late speaker's row: muted when all others were, else audible.
        foreach (bool audible in new[] { false, true })
        {
            merged = Merged();
            var saved = merged.ViewportTimeline.DeepClone();
            saved.SyncActiveSceneFromTimeline();
            foreach (var tracks in saved.Scenes.Select(s => s.Tracks).Append(saved.Tracks))
            {
                tracks.RemoveAll(t => t.SpeakerId == "late");
                foreach (var t in tracks.Where(t => t.SpeakerId == "early")) t.Enabled = audible;
            }
            DirectorReplayTimelineEditIO.Apply(merged, new DirectorReplayTimelineEditDocument { ReplayId = merged.Id, ViewportTimeline = saved });
            Check(Rows(merged).Length == 2, "saved edits get the missing row");
            foreach (string id in new[] { "early", "late" })
                Check(DirectorReplayVoiceTrackPolicy.IsEnabled(merged.ViewportTimeline, Voice(id)) == audible, $"{id} audible {audible}");
        }
    }

    internal static void RunViewerFog()
    {
        // The fog shader's mist amount at y 100 in a 2048 block high world (sea level 883).
        static double Mist(float density) => 1d - Math.Exp(-(100d - 883d) * density);
        Check(Mist(-60f / 250f) > 0.99d, "that world's sea level mist hides everything there");
        Check(Mist(DirectorReplayFog.ForReplay(0.01f, clear: true).Mist) == 0d, "a replay has no mist of the viewing world");
        Check(DirectorReplayFog.ForReplay(0.01f, clear: true).Fog == DirectorReplayFog.ClearSkyDensity, "clear replay weather has clear sky fog");
        Check(DirectorReplayFog.ForReplay(0.0005f, clear: true).Fog == 0.0005f, "thinner fog stays thin");
        Check(DirectorReplayFog.ForReplay(0.01f, clear: false).Fog == 0.01f, "rain keeps its haze");
    }

    internal static void RunHiddenBody()
    {
        static byte[] State(bool? hidden) => hidden is null
            ? new byte[24]
            : [.. new byte[8], 9, 14, .. System.Text.Encoding.ASCII.GetBytes("deadBodyHidden"), (byte)(hidden.Value ? 1 : 0), 0];
        static DirectorReplayActorSample Pose(double time, string animation)
            => new() { TimeSeconds = time, Animations = [animation] };
        DirectorReplayActorTrack player = new() { PlayerUid = "a" };
        foreach (var (time, hidden) in new (double, bool?)[] { (0, null), (1, null), (2, true), (3, true), (4, false) })
            player.States.Add(new DirectorReplayActorState { TimeSeconds = time, Data = State(hidden) });
        foreach (var (time, animation) in new[] { (0d, "idle"), (1.4d, "deathprone"), (3.3d, "idle") })
            player.Samples.Add(Pose(time, animation));

        DirectorReplayHiddenBody body = new();
        foreach (var (time, expected) in new[]
        {
            (0.5d, false), (1.2d, false), (1.5d, true), (2d, true), (2.9d, true), (3.2d, true), (3.4d, false), (9d, false),
            (2.5d, true), (0d, false) // seeking back
        })
            Check(body.IsHidden(player, time) == expected, $"body hidden at {time} s");

        // The corpse appears at 1.2 s, the flag is first saved at 2 s: the body goes with the corpse.
        DirectorReplayActorTrack Corpse(string owner) => new()
        {
            EntityCode = "dead:playercorpse",
            InitialState = [.. new byte[8], 5, 8, .. System.Text.Encoding.ASCII.GetBytes("ownerUID"), (byte)owner.Length, .. System.Text.Encoding.ASCII.GetBytes(owner), 0],
            Lifetimes = [new DirectorReplayActorLifetime { StartSeconds = 1.2d, EndSeconds = 9d }]
        };
        Check(DirectorReplayHiddenBody.OwnerOf(Corpse("a")) == "a", "the corpse knows its owner");
        body = new();
        foreach (var (time, hidden, dressed) in new[]
        {
            (0.9d, false, false), (1.1d, false, true), (1.21d, false, true), (1.22d, false, true), (1.23d, true, false),
            (1.3d, true, false), (1.9d, true, false), (2.5d, true, false), (3.4d, false, false), (1.6d, true, false)
        })
            Check(body.Update(player, [Corpse("a")], time) == (hidden, dressed), $"one body at {time} s");
        Check(!new DirectorReplayHiddenBody().Update(player, [Corpse("b")], 1.3d).Hidden, "another player's corpse changes nothing");
        player.PlayerUid = "";
        Check(!new DirectorReplayHiddenBody().IsHidden(player, 2d), "only players are hidden");
    }

    internal static void RunExportProgress()
    {
        Check(DirectorReplayExportProgress.Working(0, 4030, 0d) == 0d, "starts at 0 %");
        double previous = -1d;
        for (int step = 0; step <= 4030 + 100; step++)
        {
            double value = DirectorReplayExportProgress.Working(Math.Min(step, 4030), 4030, Math.Max(0, step - 4030) / 100d);
            Check(value > previous, "keeps rising through video and sound");
            previous = value;
        }
        Check(Math.Abs(previous - 0.99d) < 1e-9, "stays at 99 % until the file is finished");
        Check(DirectorReplayExportProgress.Working(4030, 4030, double.NaN) == 0.98d, "video alone ends at 98 %");
    }

    internal static void RunExportMemory()
    {
        DirectorReplayExportSettings defaults = new() { VideoQuality = 20, OutputDirectory = "A" };
        DirectorReplayExportMemory memory = new();
        Check((defaults) == memory.Resolve(defaults), "nothing remembered uses the defaults");

        DirectorReplayExportSettings used = defaults with
        { FramesPerSecond = 24, Height = 720, TimeScale = 0.5d, IncludeAudio = false, IncludePlayerNames = false, Encoder = VSDirector.DirectorOffscreenEncoder.Libx264 };
        Check(defaults.IncludePlayerNames, "names are in the video unless turned off");
        Check(memory.Remember(used, defaults), "a change is saved");
        Check(!memory.Remember(used, defaults), "nothing to save");
        Check(!memory.Remember(used with { Width = 1921 }, defaults), "nothing to save");

        // Survives being written to a file and read back.
        memory = System.Text.Json.JsonSerializer.Deserialize<DirectorReplayExportMemory>(
            System.Text.Json.JsonSerializer.Serialize(memory))!;
        Check((used) == memory.Resolve(defaults), "remembered after a save and load");

        // A default changed in Settings afterwards replaces only that value.
        Check((used with { OutputDirectory = "B" }) == memory.Resolve(defaults with { OutputDirectory = "B" }), "a changed default replaces only its value");

        memory.Last = used with { FramesPerSecond = 0 };
        Check((defaults) == memory.Resolve(defaults), "an invalid file falls back to the defaults");
    }

    internal static void RunClosestPlayer()
    {
        // b walks past a, who stands at 10; the camera is at 0.
        var a = Gun("player:a", 1, 10, (0, 100));
        var b = Gun("player:b", 2, 0, (0, 100));
        foreach (var sample in b.Samples) sample.X = 30 - sample.TimeSeconds;
        var gone = Gun("player:c", 3, 1, (0, 5));
        var elsewhere = Gun("player:d", 4, 1, (0, 100)); foreach (var sample in elsewhere.Samples) sample.Dimension = 1;
        DirectorReplayActorTrack[] all = [a, b, gone, elsewhere];
        string At(double time, string current = "", string exclude = "")
            => DirectorReplayClosestActor.Find(all, time, 0, 0, 0, 0, current, exclude)?.ActorKey ?? "";
        Check(At(2) == "player:c" && At(8) == "player:a" && At(25) == "player:b", "closest player");
        // b at 9.5 is only just closer: whoever was watched stays; at 8 b takes over.
        Check(At(20.5) == "player:b" && At(20.5, "player:a") == "player:a" && At(22, "player:a") == "player:b", "switches too easily");
        Check(At(8, "player:c") == "player:a", "keeps a player who left");
        Check(At(25, exclude: "player:b") == "player:a", "excluded player");
        Check(DirectorReplayClosestActor.Find([], 1, 0, 0, 0, 0) is null, "nobody");
    }

    internal static void RunEarlyTerrain()
    {
        DirectorReplayDocument Doc()
        {
            var doc = new DirectorReplayDocument { DurationSeconds = 100, IncludesWorldSnapshot = true };
            doc.WorldSnapshot.FollowCaptureArea = true;
            foreach (var (x, at) in new[] { (0, 0d), (1, 3d), (2, 3d), (3, 50d) })
                doc.WorldSnapshot.Chunks.Add(new() { ChunkX = x, CapturedAtSeconds = at, SolidRuns = [new() { BlockId = 1, Length = 32768 }] });
            doc.BlockEvents.Add(new() { TimeSeconds = 2, X = 64 }); // chunk 2, before it was saved
            doc.BlockEvents.Add(new() { TimeSeconds = 3, X = 33 }); // chunk 1, not before it was saved
            doc.BlockEvents.Add(new() { TimeSeconds = 60, X = 97 }); // chunk 3, after it was saved
            return doc;
        }
        void Verify(DirectorReplayDocument doc, string kind)
        {
            Check(DirectorReplayEarlyTerrain.Apply(doc) == 2, kind + " count");
            double At(int x) => doc.WorldSnapshot.Chunks.Single(c => c.ChunkX == x).CapturedAtSeconds;
            Check(At(0) == 0 && At(1) == 0 && At(2) == 3 && At(3) == 0, kind + " times");
            Check(DirectorReplayEarlyTerrain.Apply(doc) == 0, kind + " twice");
        }
        Verify(Doc(), "in memory");
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".vsdreplay");
        try
        {
            DirectorReplayIO.Save(path, Doc());
            var paged = DirectorReplayIO.LoadPagedAsync(path).GetAwaiter().GetResult();
            Check(paged.Pages is not null, "not paged");
            Verify(paged, "paged");
        }
        finally { File.Delete(path); }
        // A chunk saved twice keeps its versions; old recordings without historical terrain are left alone.
        var twice = Doc(); twice.WorldSnapshot.Chunks.Add(new() { ChunkX = 3, CapturedAtSeconds = 70 });
        Check(DirectorReplayEarlyTerrain.Apply(twice) == 1, "chunk saved twice");
        var old = Doc(); old.WorldSnapshot.FollowCaptureArea = false;
        Check(DirectorReplayEarlyTerrain.Apply(old) == 0, "old recording");
    }

    internal static void RunContinuity()
    {
        DirectorReplayDocument Doc(params DirectorReplayActorTrack[] actors)
        {
            var doc = new DirectorReplayDocument { DurationSeconds = 100 };
            foreach (var actor in actors) doc.Actors.Add(actor);
            return doc;
        }

        // Same gun, same place: one actor without holes, however long it was away.
        var still = Doc(Gun("entity:5", 5, 1000, (0, 9)), Gun("entity:5#2", 5, 1000, (10, 12)), Gun("entity:5#3", 5, 1000, (60, 70)));
        still.Actors[1].Samples[1].X = 3; // slides in from the world origin after it spawns
        Check(DirectorReplayActorContinuity.Apply(still) == 2 && still.Actors.Count == 1, "gun not joined");
        var gun = still.Actors[0];
        Check(gun.Lifetimes.Count == 1 && gun.Lifetimes[0].EndSeconds == 70 && gun.Lifetimes[0].EndedByDespawn, "gun lifetimes");
        Check(gun.States.Count == 3, "gun states");
        for (double t = 0; t < 70; t += 0.25)
        {
            Check(DirectorReplayMath.IsActorVisible(gun, t), "gun blinks at " + t);
            Check(DirectorReplayMath.TrySamplePosition(gun, t, out var at) && Math.Abs(at.X - 1000) < 0.01, "gun jumps at " + t);
        }

        // Gone for long and back elsewhere: really away meanwhile.
        var away = Doc(Gun("entity:5", 5, 1000, (0, 9)), Gun("entity:5#2", 5, 1020, (30, 40)));
        Check(DirectorReplayActorContinuity.Apply(away) == 0 && away.Actors.Count == 2, "moved gun joined");
        // A short hole while driving is bridged; a different entity never is.
        var driving = Doc(Gun("entity:5", 5, 1000, (0, 9)), Gun("entity:5#2", 5, 1020, (11, 20)), Gun("entity:6", 6, 1020, (21, 30)));
        Check(DirectorReplayActorContinuity.Apply(driving) == 1 && driving.Actors.Count == 2, "driving hole");
        // A player who was sent again slides in from the origin in the middle of their track.
        var player = Gun("player:a", 8, 1000, (0, 20)); player.PlayerUid = "a";
        player.Samples[10].X = 0; player.Samples[11].X = 300;
        for (int i = 30; i < player.Samples.Count; i++) player.Samples[i].X = 5000; // a real teleport stays
        DirectorReplayActorContinuity.Apply(Doc(player));
        Check(player.Samples[10].X == 1000 && player.Samples[11].X == 1000 && player.Samples[29].X == 1000
            && player.Samples[30].X == 5000, "player strays");
        // Another track of the same truck already fills the hole: do not draw it twice.
        var truck = Gun("entity:9", 9, 1000, (0, 10), (20, 30));
        var other = Gun("entity:9#2", 9, 1000, (15, 20));
        var both = Doc(truck, other);
        DirectorReplayActorContinuity.BridgeAll(both);
        Check(truck.Lifetimes.Count == 2, "truck drawn twice");
        // Item tracks are reused for unrelated items.
        var item = Gun("entity:7", 7, 1000, (0, 1), (2, 3)); item.EntityCode = "item";
        Check(DirectorReplayActorContinuity.Apply(Doc(item)) == 0 && item.Lifetimes.Count == 2, "item bridged");
    }
}
