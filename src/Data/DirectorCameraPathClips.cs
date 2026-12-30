namespace VSDirector.Data;

/// <summary>A part of a camera path where the camera is inside a block.</summary>
public readonly record struct DirectorCameraClip(double Start, double End);

/// <summary>
/// Finds and repairs the parts of a hand-placed camera path that go through blocks. Nothing is
/// changed unless the user asks for it.
/// </summary>
public static class DirectorCameraPathClips
{
    private const double SamplesPerSecond = 20d;
    private const double SampleBlocks = 0.25d;
    private const int MaxSamplesPerSegment = 1500;
    private const double MaxLift = 8d;
    private const double LiftStep = 0.25d;

    /// <param name="solid">The camera ball touches a block here; false for terrain that is not loaded.</param>
    /// <param name="endsShot">Whether the camera is off after this keyframe.</param>
    public static List<DirectorCameraClip> Find(CameraPath path, Func<double, double, double, int, bool> solid,
        Func<int, bool>? endsShot = null)
    {
        List<DirectorCameraClip> clips = [];
        for (int i = 0; i < path.Keyframes.Count; i++)
        {
            CameraKeyframe from = path.Keyframes[i];
            if (endsShot?.Invoke(i) == true) continue;
            if (i + 1 == path.Keyframes.Count)
            {
                if (solid(from.X, from.Y, from.Z, from.Dimension)) Add(clips, from.TimeSeconds, from.TimeSeconds);
                break;
            }
            Scan(path, i, solid, (start, end) => Add(clips, start, end));
        }
        return clips;
    }

    private static void Add(List<DirectorCameraClip> clips, double start, double end)
    {
        if (clips.Count > 0 && start - clips[^1].End < 0.0001d) clips[^1] = clips[^1] with { End = Math.Max(end, clips[^1].End) };
        else clips.Add(new(start, end));
    }

    private static void Scan(CameraPath path, int segment, Func<double, double, double, int, bool> solid, Action<double, double> found)
    {
        double start = path.Keyframes[segment].TimeSeconds, length = path.Keyframes[segment + 1].TimeSeconds - start;
        if (length <= 0d) return;
        // The path can move fast in a short time: sample by time and by distance.
        double blocks = 0d;
        CameraKeyframe? previous = null;
        for (int i = 0; i <= 16; i++)
        {
            if (!CameraPathSampler.TryEvaluate(path, start + length * i / 16d, out CameraKeyframe at)) return;
            if (previous is not null && previous.Dimension == at.Dimension)
                blocks += Math.Sqrt(Square(at.X - previous.X) + Square(at.Y - previous.Y) + Square(at.Z - previous.Z));
            previous = at;
        }
        // Easing moves up to twice as fast in the middle.
        int count = (int)Math.Clamp(Math.Max(length * SamplesPerSecond, blocks * 2d / SampleBlocks), 1d, MaxSamplesPerSegment);
        double clipStart = double.NaN;
        for (int i = 0; i <= count; i++)
        {
            double time = start + length * i / count;
            bool hit = CameraPathSampler.TryEvaluate(path, time, out CameraKeyframe at) && solid(at.X, at.Y, at.Z, at.Dimension);
            if (hit && double.IsNaN(clipStart)) clipStart = time;
            else if (!hit && !double.IsNaN(clipStart)) { found(clipStart, time); clipStart = double.NaN; }
        }
        if (!double.IsNaN(clipStart)) found(clipStart, start + length);
    }

    private static double Square(double value) => value * value;

    /// <summary>
    /// Moves keyframes out of blocks (up first), then raises the path over what is left. A keyframe
    /// is added only when raising both ends is not enough. Null when that leaves no fewer clips.
    /// </summary>
    /// <param name="free">The camera ball is certainly free here (false when terrain is not loaded).</param>
    /// <param name="sources">For every keyframe of the result: its old index, or -1 when it is new.</param>
    public static CameraPath? Fix(CameraPath path, Func<double, double, double, int, bool> solid,
        Func<double, double, double, int, bool> free, Func<int, bool>? endsShot, out List<int> sources, out int remaining)
    {
        CameraPath result = path.DeepClone();
        List<int> origins = Enumerable.Range(0, path.Keyframes.Count).ToList();
        bool Ends(int index) => origins[index] >= 0 && endsShot?.Invoke(origins[index]) == true;
        sources = origins;
        List<DirectorCameraClip> clips = Find(result, solid, Ends);
        int before = clips.Count;
        double timeBefore = clips.Sum(clip => clip.End - clip.Start);
        remaining = before;
        if (before == 0) return null;

        for (int i = 0; i < result.Keyframes.Count; i++)
        {
            CameraKeyframe frame = result.Keyframes[i];
            if (Ends(i) || !solid(frame.X, frame.Y, frame.Z, frame.Dimension)) continue;
            if (!DirectorCameraNudge.TryNearest(frame.X, frame.Y, frame.Z, -1, (x, y, z) => !free(x, y, z, frame.Dimension),
                    out int direction, out double distance)) continue;
            var d = DirectorCameraNudge.Direction(direction);
            frame.X += d.X * distance; frame.Y += d.Y * distance; frame.Z += d.Z * distance;
        }

        HashSet<double> skipped = [];
        for (int pass = 0; pass < 24; pass++)
        {
            clips = Find(result, solid, Ends);
            int index = clips.FindIndex(clip => clip.End > clip.Start && !skipped.Contains(clip.Start));
            if (index < 0) break;
            DirectorCameraClip clip = clips[index];
            double middle = (clip.Start + clip.End) / 2d;
            int segment = result.Keyframes.FindLastIndex(frame => frame.TimeSeconds <= middle);
            if (segment < 0 || segment + 1 >= result.Keyframes.Count || !Raise(result, origins, segment, middle, solid, free))
                skipped.Add(clip.Start);
        }

        clips = Find(result, solid, Ends);
        remaining = clips.Count;
        bool better = clips.Count < before
            || clips.Count == before && clips.Sum(clip => clip.End - clip.Start) < timeBefore - 0.05d;
        return better ? result : null;
    }

    private static double Clipped(CameraPath path, int from, int to, Func<double, double, double, int, bool> solid)
    {
        double total = 0d;
        for (int i = Math.Max(0, from); i <= to && i + 1 < path.Keyframes.Count; i++)
            Scan(path, i, solid, (start, end) => total += end - start);
        return total;
    }

    private static bool Raise(CameraPath path, List<int> origins, int segment, double middle,
        Func<double, double, double, int, bool> solid, Func<double, double, double, int, bool> free)
    {
        CameraKeyframe a = path.Keyframes[segment], b = path.Keyframes[segment + 1];
        if (a.Dimension != b.Dimension) return false;
        double before = Clipped(path, segment - 2, segment + 2, solid);

        // Raising both ends keeps the timing and the shape of the move.
        double ay = a.Y, by = b.Y;
        bool RaiseBoth(double from, double to)
        {
            for (double lift = from; lift <= to; lift += LiftStep)
            {
                (a.Y, b.Y) = (ay + lift, by + lift);
                if (free(a.X, a.Y, a.Z, a.Dimension) && free(b.X, b.Y, b.Z, b.Dimension)
                    && Clipped(path, segment, segment, solid) == 0d && Clipped(path, segment - 2, segment + 2, solid) < before) return true;
            }
            (a.Y, b.Y) = (ay, by);
            return false;
        }
        if (RaiseBoth(LiftStep, 3d)) return true;

        // Too high for that: one new keyframe above the obstacle, on a smooth curve.
        if (middle - a.TimeSeconds > 0.2d && b.TimeSeconds - middle > 0.2d
            && CameraPathSampler.TryEvaluate(path, middle, out CameraKeyframe added))
        {
            var interpolation = a.InterpolationToNext;
            double duration = a.DurationSeconds, y = added.Y;
            added.InterpolationToNext = a.InterpolationToNext = CameraPathInterpolation.Bezier;
            added.DurationSeconds = b.TimeSeconds - middle;
            added.TimeSeconds = middle;
            a.DurationSeconds = middle - a.TimeSeconds;
            path.Keyframes.Insert(segment + 1, added);
            origins.Insert(segment + 1, -1);
            for (double lift = LiftStep; lift <= MaxLift; lift += LiftStep)
            {
                added.Y = y + lift;
                if (free(added.X, added.Y, added.Z, added.Dimension) && Clipped(path, segment, segment + 1, solid) == 0d
                    && Clipped(path, segment - 2, segment + 3, solid) < before) return true;
            }
            path.Keyframes.RemoveAt(segment + 1);
            origins.RemoveAt(segment + 1);
            a.InterpolationToNext = interpolation;
            a.DurationSeconds = duration;
        }
        return RaiseBoth(3d + LiftStep, MaxLift);
    }
}
