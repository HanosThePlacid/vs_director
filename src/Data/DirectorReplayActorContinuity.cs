namespace VSDirector.Data;

/// <summary>
/// Repairs recorded actors that a server dropped and sent again. Servers do that to entities a
/// player cannot currently see, so a field gun that never moved is recorded as several short
/// actors with holes between them and blinks in the replay. Run once when a replay is opened,
/// on every part of a split recording before the parts are joined.
/// </summary>
public static class DirectorReplayActorContinuity
{
    /// <summary>An entity that comes back this close to where it vanished was standing there all along.</summary>
    public const double StationaryDistance = 1.5d;
    /// <summary>Longest hole bridged for an entity that moved meanwhile.</summary>
    public const double MovingGapSeconds = DirectorReplayMath.PlayerLifetimeGapBridgeSeconds;
    public const double MovingGapDistance = 32d;
    private const double SpawnJumpDistance = 50d;
    private const int SpawnJumpSamples = 6;

    /// <summary>Joins and bridges the actors of one recording. Returns how many holes were closed.</summary>
    public static int Apply(DirectorReplayDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        foreach (var actor in document.Actors)
        {
            RemoveSpawnJumps(actor);
            // A player keeps one track, so their re-appearances are inside it.
            if (actor.PlayerUid.Length > 0) actor.Samples = WithoutStrays(actor.Samples);
        }
        JoinTracks(document);
        return BridgeAll(document);
    }

    /// <summary>Closes the holes between the lifetimes of every actor.</summary>
    public static int BridgeAll(DirectorReplayDocument document)
    {
        var byEntity = document.Actors.ToLookup(a => a.EntityId);
        return document.Actors.Sum(actor => BridgeLifetimes(actor, byEntity[actor.EntityId]));
    }

    // Another track of the same entity may already fill the hole; bridging would draw it twice.
    private static int BridgeLifetimes(DirectorReplayActorTrack actor, IEnumerable<DirectorReplayActorTrack> sameEntity)
    {
        if (actor.Lifetimes.Count < 2 || IsTransient(actor)) return 0;
        var result = new List<DirectorReplayActorLifetime>();
        int closed = 0;
        foreach (var next in actor.Lifetimes.OrderBy(l => l.StartSeconds))
        {
            if (result.Count > 0
                && !sameEntity.Any(o => !ReferenceEquals(o, actor) && o.EntityCode == actor.EntityCode && o.Lifetimes.Any(l =>
                    l.StartSeconds < next.StartSeconds && l.EndSeconds > result[^1].EndSeconds))
                && CanBridge(actor, result[^1].EndSeconds, actor, next.StartSeconds))
            {
                if (next.EndSeconds >= result[^1].EndSeconds)
                {
                    result[^1].EndSeconds = next.EndSeconds;
                    result[^1].EndedByDespawn = next.EndedByDespawn;
                }
                closed++;
            }
            else result.Add(next.DeepClone());
        }
        actor.Lifetimes = result;
        return closed;
    }

    // Non-player entities get a new track each time they reappear. The hole between the joined
    // lifetimes is closed by BridgeLifetimes.
    private static void JoinTracks(DirectorReplayDocument document)
    {
        var removed = new HashSet<DirectorReplayActorTrack>();
        foreach (var group in document.Actors
            .Where(a => a.PlayerUid.Length == 0 && !a.ForceGhost && a.EntityId != 0 && a.Lifetimes.Count > 0
                && a.Samples.Count > 0 && !IsTransient(a))
            .GroupBy(a => (a.EntityId, a.EntityCode)))
        {
            DirectorReplayActorTrack? current = null;
            foreach (var next in group.OrderBy(a => a.Lifetimes[0].StartSeconds).ToList())
            {
                if (current is not null && CanBridge(current, current.Lifetimes[^1].EndSeconds, next, next.Lifetimes[0].StartSeconds)
                    && current.Samples[^1].TimeSeconds <= next.Samples[0].TimeSeconds)
                {
                    current.Samples = Append(current.Samples, next.Samples, static s => s.TimeSeconds);
                    current.States = Append(current.States, next.States, static s => s.TimeSeconds);
                    current.Lifetimes = current.Lifetimes.Concat(next.Lifetimes).ToList();
                    removed.Add(next);
                }
                else current = next;
            }
        }
        if (removed.Count > 0) document.Actors.RemoveAll(removed.Contains);
    }

    private static bool CanBridge(DirectorReplayActorTrack from, double end, DirectorReplayActorTrack to, double start)
    {
        double gap = start - end;
        if (gap <= 0) return true;
        if (from.PlayerUid.Length > 0) return gap <= MovingGapSeconds;
        if (!DirectorReplayMath.TrySamplePosition(from, end, interpolate: false, out var a)
            || !DirectorReplayMath.TrySamplePosition(to, start, interpolate: false, out var b)
            || a.Dimension != b.Dimension) return false;
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z, distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        return distance <= StationaryDistance || gap <= MovingGapSeconds && distance <= MovingGapDistance;
    }

    // Their tracks are reused for unrelated items and falling blocks.
    private static bool IsTransient(DirectorReplayActorTrack actor)
    {
        string path = actor.EntityCode[(actor.EntityCode.IndexOf(':') + 1)..];
        return path == "item" || path.StartsWith("blockfalling", StringComparison.Ordinal);
    }

    /// <summary>
    /// Right after an entity arrives the client slides it in from the world origin, so its second
    /// recorded position can be thousands of blocks away. Such samples get the position before them.
    /// </summary>
    private static void RemoveSpawnJumps(DirectorReplayActorTrack actor)
    {
        var samples = actor.Samples;
        var replaced = new Dictionary<int, DirectorReplayActorSample>();
        foreach (var life in actor.Lifetimes)
        {
            int first = DirectorReplayTimeSearch.LowerBound(samples, life.StartSeconds - 0.0001d, static s => s.TimeSeconds);
            int last = Math.Min(samples.Count, first + SpawnJumpSamples);
            // The very first position can already be a bad one.
            if (first + 2 < last && Distance(samples[first], samples[first + 1]) > SpawnJumpDistance
                && Distance(samples[first + 1], samples[first + 2]) <= SpawnJumpDistance)
            {
                replaced[first] = At(samples[first], samples[first + 1]);
            }
            for (int i = first + 1; i < last - 1; i++)
            {
                var before = replaced.GetValueOrDefault(i - 1) ?? samples[i - 1];
                var sample = samples[i];
                if (Distance(before, sample) <= SpawnJumpDistance) continue;
                bool returns = false;
                for (int j = i + 1; j < last && !returns; j++) returns = Distance(before, samples[j]) <= SpawnJumpDistance;
                if (!returns) break; // A real teleport.
                replaced[i] = At(sample, before);
            }
        }
        if (replaced.Count == 0) return;
        actor.Samples = samples.IsPaged
            ? new DirectorReplayList<DirectorReplayActorSample>(samples.Count, i => replaced.GetValueOrDefault(i) ?? samples[i],
                (time, inclusive) => Bound(samples, time, inclusive, static s => s.TimeSeconds))
            : samples.Select((s, i) => replaced.GetValueOrDefault(i) ?? s).ToList();
    }

    private static DirectorReplayActorSample At(DirectorReplayActorSample sample, DirectorReplayActorSample place)
    {
        var copy = sample.DeepClone();
        copy.X = place.X; copy.Y = place.Y; copy.Z = place.Z; copy.Dimension = place.Dimension;
        return copy;
    }

    /// <summary>The list with one to three far-away samples between two nearby ones moved back, checked as they are read.</summary>
    private static DirectorReplayList<DirectorReplayActorSample> WithoutStrays(DirectorReplayList<DirectorReplayActorSample> samples)
    {
        const int reach = 3;
        DirectorReplayActorSample Read(int index)
        {
            var sample = samples[index];
            for (int before = index - 1; before >= Math.Max(0, index - reach); before--)
            {
                var left = samples[before];
                if (Distance(left, sample) <= SpawnJumpDistance) continue;
                for (int after = index + 1; after <= Math.Min(samples.Count - 1, index + reach); after++)
                {
                    var right = samples[after];
                    if (Distance(right, sample) > SpawnJumpDistance && Distance(left, right) <= SpawnJumpDistance)
                        return At(sample, left);
                }
            }
            return sample;
        }
        return samples.IsPaged
            ? new DirectorReplayList<DirectorReplayActorSample>(samples.Count, Read,
                (time, inclusive) => Bound(samples, time, inclusive, static s => s.TimeSeconds))
            : Enumerable.Range(0, samples.Count).Select(Read).ToList();
    }

    private static double Distance(DirectorReplayActorSample a, DirectorReplayActorSample b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static int Bound<T>(DirectorReplayList<T> list, double time, bool inclusive, Func<T, double> timeOf)
        => inclusive ? DirectorReplayTimeSearch.UpperBound(list, time, timeOf) : DirectorReplayTimeSearch.LowerBound(list, time, timeOf);

    /// <summary>Two time-ordered lists as one; paged lists stay on disk.</summary>
    private static DirectorReplayList<T> Append<T>(DirectorReplayList<T> first, DirectorReplayList<T> second, Func<T, double> timeOf)
    {
        if (second.Count == 0) return first;
        if (first.Count == 0) return second;
        if (!first.IsPaged && !second.IsPaged) return first.Concat(second).ToList();
        int split = first.Count;
        double border = timeOf(second[0]);
        return new DirectorReplayList<T>(split + second.Count, i => i < split ? first[i] : second[i - split],
            (time, inclusive) => time < border || time == border && !inclusive
                ? Bound(first, time, inclusive, timeOf)
                : split + Bound(second, time, inclusive, timeOf));
    }
}
