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
        Check(merged.Actors[0].Lifetimes.Count == 2 && merged.Actors[0].Lifetimes[1].StartSeconds == 900, "lifetimes");
        Check(merged.WorldSnapshot.Chunks.Count == 3, "chunk union");
        Check(merged.WorldSnapshot.Chunks.Single(c => c.ChunkX == 1).CapturedAtSeconds == 900, "later chunk capture time");
        Check(merged.Markers.Any(m => m.TimeSeconds == 900 && m.Label == "Part 2"), "part border marker");
    }
}
