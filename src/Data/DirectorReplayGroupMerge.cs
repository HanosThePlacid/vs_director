using System.Reflection;

namespace VSDirector.Data;

/// <summary>Which split recording a replay file belongs to. Parts of one group play as one replay.</summary>
public sealed class DirectorReplaySegment
{
    /// <summary>Shared by every part of one recording (manual Start ... Stop).</summary>
    public Guid GroupId { get; set; }

    /// <summary>0 for the first part, then 1, 2, ...</summary>
    public int Index { get; set; }

    public DirectorReplaySegment Copy() => new() { GroupId = GroupId, Index = Index };
}

/// <summary>
/// Joins the parts of a split recording (ReplaySegmentMinutes) into one replay without loading
/// them: every list stays lazy and reads from its own part file, items of later parts are
/// shifted by the length of the parts before them as they are read. The files stay separate.
/// </summary>
public static class DirectorReplayGroupMerge
{
    public const string PartMarkerPrefix = "Part ";

    public static DirectorReplayDocument Merge(IReadOnlyList<DirectorReplayDocument> parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0) throw new ArgumentException("No replay parts.", nameof(parts));
        if (parts.Count == 1) return parts[0];

        double[] offsets = new double[parts.Count];
        for (int i = 1; i < parts.Count; i++)
            offsets[i] = offsets[i - 1] + Math.Max(0, parts[i - 1].DurationSeconds);

        DirectorReplayDocument first = parts[0];
        var merged = new DirectorReplayDocument
        {
            SchemaVersion = first.SchemaVersion,
            RecordedGameVersion = first.RecordedGameVersion,
            RecorderPlayerUid = first.RecorderPlayerUid,
            NativePayloadVersion = first.NativePayloadVersion,
            Id = first.Id,
            Name = first.Name,
            WorldId = first.WorldId,
            World = first.World,
            Ids = first.Ids,
            CreatedUtc = first.CreatedUtc,
            SampleRate = first.SampleRate,
            DurationSeconds = offsets[^1] + Math.Max(0, parts[^1].DurationSeconds),
            CaptureScope = first.CaptureScope,
            Segment = first.Segment?.Copy(),
            IncludesWorldSnapshot = parts.Any(p => p.IncludesWorldSnapshot),
            ParticleCaptureVersion = first.ParticleCaptureVersion,
            WeatherCaptureVersion = first.WeatherCaptureVersion,
            AmbientCaptureVersion = first.AmbientCaptureVersion,
            ViewportTimeline = first.ViewportTimeline,
            SpeedKeyframes = first.SpeedKeyframes,
            IncludedPreloadColumns = parts.SelectMany(p => p.IncludedPreloadColumns).Distinct().ToList(),
            ExcludedPreloadColumns = first.ExcludedPreloadColumns,
        };

        // Players who first speak in a later part need a voice row as well.
        DirectorReplayVoiceTrackPolicy.EnsureTracks(merged.ViewportTimeline,
            parts.Skip(1).SelectMany(p => p.ViewportTimeline.Tracks));

        // World: the first part's snapshot is the baseline; chunks and block entities a later
        // part saw first are added as captured at that part's start (their earlier state was
        // never recorded). Block changes during every part come from the block events.
        var snapshot = first.WorldSnapshot;
        merged.WorldSnapshot = new DirectorReplayWorldSnapshot
        {
            FollowCaptureArea = snapshot.FollowCaptureArea,
            Dimension = snapshot.Dimension,
            CenterChunkX = snapshot.CenterChunkX,
            CenterChunkZ = snapshot.CenterChunkZ,
            RadiusChunks = snapshot.RadiusChunks,
            MapSizeY = snapshot.MapSizeY,
        };
        var chunkKeys = new HashSet<(int, int, int, int)>();
        var entityKeys = new HashSet<(int, int, int, int)>();
        for (int i = 0; i < parts.Count; i++)
        {
            foreach (var chunk in parts[i].WorldSnapshot.Chunks)
                if (chunkKeys.Add((chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ, chunk.Dimension)))
                    merged.WorldSnapshot.Chunks.Add(Shift(chunk, offsets[i]));
            foreach (var entity in parts[i].WorldSnapshot.BlockEntities)
                if (entityKeys.Add((entity.X, entity.Y, entity.Z, entity.Dimension)))
                    merged.WorldSnapshot.BlockEntities.Add(entity);
        }

        merged.BlockEvents = Concat(parts, offsets, p => p.BlockEvents);
        merged.ParticleEvents = Concat(parts, offsets, p => p.ParticleEvents);
        merged.SoundEvents = Concat(parts, offsets, p => p.SoundEvents);
        merged.VoiceFrames = Concat(parts, offsets, p => p.Pages?.OpenVoiceView() is { } voice
            ? new DirectorReplayList<DirectorReplayVoiceFrame>(voice.Count, index => voice[index]) : p.VoiceFrames);
        merged.ClockSamples = Concat(parts, offsets, p => p.ClockSamples);

        // Markers of every part, plus one at each border so the parts show on the timeline.
        for (int i = 0; i < parts.Count; i++)
        {
            foreach (var marker in parts[i].Markers) merged.Markers.Add(Shift(marker, offsets[i]));
            if (i > 0)
                merged.Markers.Add(new DirectorReplayMarker { TimeSeconds = offsets[i], Label = PartMarkerPrefix + (i + 1) });
        }
        merged.Markers.Sort((a, b) => a.TimeSeconds.CompareTo(b.TimeSeconds));

        // Actors: the same actor (ActorKey) continues across parts; its lists are joined.
        var tracks = new Dictionary<string, (DirectorReplayActorTrack Track, List<(int Part, DirectorReplayActorTrack Source)> Sources)>();
        var order = new List<string>();
        for (int i = 0; i < parts.Count; i++)
        {
            foreach (var actor in parts[i].Actors)
            {
                string key = actor.ActorKey.Length > 0 ? actor.ActorKey : "entity:" + actor.EntityId;
                if (!tracks.TryGetValue(key, out var entry))
                {
                    var track = new DirectorReplayActorTrack
                    {
                        ActorKey = actor.ActorKey,
                        EntityId = actor.EntityId,
                        PlayerUid = actor.PlayerUid,
                        ForceGhost = actor.ForceGhost,
                        EntityCode = actor.EntityCode,
                        DisplayName = actor.DisplayName,
                        ReplayEntityId = actor.ReplayEntityId,
                        SimulationRange = actor.SimulationRange,
                        EquipmentSlotCapacity = actor.EquipmentSlotCapacity,
                        BackpackSlotCapacity = actor.BackpackSlotCapacity,
                    };
                    track.InitialStateReader = () => actor.InitialState;
                    entry = (track, new());
                    tracks[key] = entry;
                    order.Add(key);
                }
                entry.Sources.Add((i, actor));
            }
        }
        // Every part numbers its replay entities from the start, so different actors of different
        // parts can carry the same id; the second one could then not be created at all.
        var usedIds = new HashSet<long>();
        long nextId = tracks.Values.Select(t => t.Track.ReplayEntityId).Where(id => id < 0).DefaultIfEmpty(long.MinValue).Max() + 1;
        foreach (string key in order)
        {
            var (track, sources) = tracks[key];
            if (!usedIds.Add(track.ReplayEntityId))
            {
                track.ReplayEntityId = nextId++;
                usedIds.Add(track.ReplayEntityId);
            }
            var partDocs = sources.Select(s => s.Source).ToArray();
            var partOffsets = sources.Select(s => offsets[s.Part]).ToArray();
            track.Samples = Concat(partDocs, partOffsets, a => a.Samples);
            track.States = Concat(partDocs, partOffsets, a => a.States);
            for (int s = 0; s < partDocs.Length; s++)
                foreach (var life in partDocs[s].Lifetimes) track.Lifetimes.Add(Shift(life, partOffsets[s]));
            merged.Actors.Add(track);
        }
        DirectorReplayActorContinuity.BridgeAll(merged);
        return merged;
    }

    private static DirectorReplayList<T> Concat<TSource, T>(IReadOnlyList<TSource> sources, double[] offsets,
        Func<TSource, DirectorReplayList<T>> select)
    {
        var lists = sources.Select(select).ToArray();
        int[] starts = new int[lists.Length + 1];
        for (int i = 0; i < lists.Length; i++) starts[i + 1] = starts[i] + lists[i].Count;
        int total = starts[^1];
        int PartOf(int index)
        {
            int k = Array.BinarySearch(starts, index);
            return k >= 0 ? k : ~k - 1;
        }
        T Read(int index)
        {
            int part = PartOf(index);
            return Shift(lists[part][index - starts[part]], offsets[part]);
        }
        int Search(double time, bool inclusive)
        {
            // The first part that has not ended before this time, then search inside it.
            int part = 0;
            while (part < lists.Length - 1 && time >= offsets[part + 1]) part++;
            var list = lists[part];
            double local = time - offsets[part];
            if (list.TrySearchTime(local, inclusive, out int found)) return starts[part] + found;
            int low = 0, high = list.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (TimeOf(list[middle]) < local || (inclusive && TimeOf(list[middle]) == local)) low = middle + 1; else high = middle;
            }
            return starts[part] + low;
        }
        return new DirectorReplayList<T>(total, Read, Search);
    }

    // ---------------------------------------------------------------- time shift

    private static readonly string[] TimeFields = ["TimeSeconds", "StartSeconds", "EndSeconds", "CapturedAtSeconds"];
    private static readonly Dictionary<Type, PropertyInfo[]> TimeProperties = new();
    private static readonly MethodInfo CloneMethod = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static PropertyInfo[] PropertiesOf(Type type)
    {
        lock (TimeProperties)
        {
            if (!TimeProperties.TryGetValue(type, out var props))
            {
                props = TimeFields.Select(name => type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public))
                    .Where(p => p is not null && p.PropertyType == typeof(double) && p.CanWrite && p.CanRead)
                    .ToArray()!;
                TimeProperties[type] = props;
            }
            return props;
        }
    }

    private static double TimeOf<T>(T item)
    {
        var props = PropertiesOf(typeof(T));
        return props.Length == 0 || item is null ? 0 : (double)props[0].GetValue(item)!;
    }

    /// <summary>A copy of the item with its absolute times moved by offset (the original, cached by its page, stays untouched).</summary>
    internal static T Shift<T>(T item, double offset)
    {
        if (offset == 0 || item is null) return item;
        var props = PropertiesOf(item.GetType());
        if (props.Length == 0) return item;
        object copy = CloneMethod.Invoke(item, null)!;
        foreach (var p in props)
        {
            double value = (double)p.GetValue(copy)!;
            if (double.IsFinite(value)) p.SetValue(copy, value + offset);
        }
        return (T)copy;
    }
}
