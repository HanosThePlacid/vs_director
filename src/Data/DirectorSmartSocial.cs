namespace VSDirector.Data;

/// <summary>A player position at one moment, as the social detectors see it.</summary>
public readonly record struct SmartPlayerAt(string ActorKey, double X, double Y, double Z, int Dimension);

/// <summary>Players coming together: <see cref="Time"/> is the moment the group is complete.</summary>
public sealed record SmartGathering(double Time, IReadOnlyList<string> Members, double CenterX, double CenterY, double CenterZ,
    int Dimension, double Radius);

/// <summary>A sudden loud moment in one speaker's voice (laugh, shout, scream).</summary>
public readonly record struct SmartVoicePeak(double Time, string ActorKey, double Strength);

/// <summary>Two players hurting each other. <see cref="Hits"/> holds (time, victim key).</summary>
public sealed record SmartDuel(double Start, double End, string A, string B, IReadOnlyList<(double Time, string Victim)> Hits);

/// <summary>
/// Social beats for smart presets (research/smart-presets-directing-research.md, social table):
/// group arrival, laugh/reaction and duel detection. Pure functions so they can be tested
/// without a replay.
/// </summary>
public static class DirectorSmartSocial
{
    /// <summary>Horizontal radius of one group around its centre.</summary>
    public const double GroupRadius = 8d;

    /// <summary>The biggest group at one moment: every player within <see cref="GroupRadius"/> of a seed, grown from the best seed.</summary>
    public static List<SmartPlayerAt> LargestGroup(IReadOnlyList<SmartPlayerAt> players, double radius = GroupRadius)
    {
        var best = new List<SmartPlayerAt>();
        foreach (SmartPlayerAt seed in players)
        {
            var group = players.Where(p => p.Dimension == seed.Dimension && Math.Abs(p.Y - seed.Y) <= 4d
                && Horizontal(p.X - seed.X, p.Z - seed.Z) <= radius).ToList();
            if (group.Count > best.Count) best = group;
        }
        return best;
    }

    /// <summary>
    /// Moments a group of at least <paramref name="minCount"/> forms after nobody was gathered
    /// for <paramref name="quietSeconds"/>, and that then stays together for 2 s.
    /// <paramref name="sample"/> gives every recorded player at a time.
    /// </summary>
    public static List<SmartGathering> Gatherings(Func<double, IReadOnlyList<SmartPlayerAt>> sample, double from, double to,
        int minCount, double step = 0.5d, double quietSeconds = 10d)
    {
        var result = new List<SmartGathering>();
        minCount = Math.Max(2, minCount);
        // Null = the group already stood together at the start, which is not an arrival.
        double? apartSince = null;
        bool together = true;
        for (double t = from; t <= to + 1e-9; t += step)
        {
            List<SmartPlayerAt> group = LargestGroup(sample(t));
            if (group.Count < minCount)
            {
                if (together) apartSince = t;
                together = false;
                continue;
            }
            if (together) continue;
            together = true;
            // Apart for at least 2 s before, so one player stepping out and back is not an arrival.
            bool wasApart = apartSince is double since && t - since >= 2d;
            bool lasts = true;
            for (double hold = t + step; hold <= Math.Min(to, t + 2d); hold += step)
            {
                if (LargestGroup(sample(hold)).Count < minCount) { lasts = false; break; }
            }
            bool quiet = result.Count == 0 || t - result[^1].Time >= quietSeconds;
            if (!wasApart || !lasts || !quiet) continue;
            double cx = group.Average(p => p.X), cy = group.Average(p => p.Y), cz = group.Average(p => p.Z);
            double radius = group.Max(p => Horizontal(p.X - cx, p.Z - cz));
            result.Add(new SmartGathering(t, group.Select(p => p.ActorKey).ToList(), cx, cy, cz, group[0].Dimension, radius));
        }
        return result;
    }

    /// <summary>
    /// Loud spikes per speaker: a bin at least 2.5x the speaker's usual talking level (median of
    /// voiced bins) and above <paramref name="minimum"/>, a local maximum, 4 s apart per speaker
    /// and 2.5 s apart overall (the stronger one wins).
    /// </summary>
    public static List<SmartVoicePeak> VoicePeaks(IReadOnlyDictionary<string, double[]> loudness, double from, double bin,
        double noiseFloor = 0.02d, double minimum = 0.15d)
    {
        var candidates = new List<SmartVoicePeak>();
        foreach ((string key, double[] values) in loudness)
        {
            double[] voiced = values.Where(v => v > noiseFloor).OrderBy(v => v).ToArray();
            if (voiced.Length < 4) continue;
            double usual = voiced[voiced.Length / 2];
            double threshold = Math.Max(minimum, usual * 2.5d);
            double lastTime = double.NegativeInfinity;
            for (int i = 0; i < values.Length; i++)
            {
                double v = values[i];
                if (v < threshold) continue;
                if (i > 0 && values[i - 1] > v) continue;
                if (i + 1 < values.Length && values[i + 1] > v) continue;
                double time = from + i * bin;
                if (time - lastTime < 4d) continue;
                lastTime = time;
                candidates.Add(new SmartVoicePeak(time, key, v / Math.Max(usual, noiseFloor)));
            }
        }
        var result = new List<SmartVoicePeak>();
        foreach (SmartVoicePeak peak in candidates.OrderByDescending(p => p.Strength))
        {
            if (result.All(other => Math.Abs(other.Time - peak.Time) >= 2.5d)) result.Add(peak);
        }
        return result.OrderBy(p => p.Time).ToList();
    }

    /// <summary>
    /// Duels: two players each hurt within <paramref name="pairSeconds"/> of the other while at most
    /// <paramref name="maxDistance"/> apart. The duel grows with every further hit on either of them
    /// up to <paramref name="gapSeconds"/> after the last one. <paramref name="hits"/> are (time, victim);
    /// <paramref name="distance"/> gives the distance between two players at a time (null = unknown).
    /// </summary>
    public static List<SmartDuel> Duels(IReadOnlyList<(double Time, string Victim)> hits, Func<string, string, double, double?> distance,
        double pairSeconds = 5d, double maxDistance = 6d, double gapSeconds = 6d)
    {
        var result = new List<SmartDuel>();
        var ordered = hits.OrderBy(h => h.Time).ToList();
        int i = 0;
        while (i < ordered.Count)
        {
            (double time, string victim) = ordered[i];
            int partner = -1;
            for (int j = i + 1; j < ordered.Count && ordered[j].Time - time <= pairSeconds; j++)
            {
                if (ordered[j].Victim == victim) continue;
                if (distance(victim, ordered[j].Victim, ordered[j].Time) is double d && d <= maxDistance) { partner = j; break; }
            }
            if (partner < 0) { i++; continue; }
            string a = victim, b = ordered[partner].Victim;
            var duelHits = new List<(double, string)>();
            double last = time;
            int k = i;
            for (; k < ordered.Count && ordered[k].Time - last <= gapSeconds; k++)
            {
                if (ordered[k].Victim != a && ordered[k].Victim != b) continue;
                duelHits.Add(ordered[k]);
                last = ordered[k].Time;
            }
            result.Add(new SmartDuel(time, last, a, b, duelHits));
            i = k;
        }
        return result;
    }

    private static double Horizontal(double dx, double dz) => Math.Sqrt(dx * dx + dz * dz);
}
