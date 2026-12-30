using VSDirector.Data;

/// <summary>Replay cameras in a small made-up block world.</summary>
internal static class CameraTerrainChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    private static bool Ball(Func<int, int, int, bool> world, double x, double y, double z, double radius = DirectorCameraBall.Radius)
    {
        for (int ix = (int)Math.Floor(x - radius); ix <= (int)Math.Floor(x + radius); ix++)
            for (int iy = (int)Math.Floor(y - radius); iy <= (int)Math.Floor(y + radius); iy++)
                for (int iz = (int)Math.Floor(z - radius); iz <= (int)Math.Floor(z + radius); iz++)
                    if (world(ix, iy, iz) && DirectorCameraBall.Touches(x, y, z, radius, ix, iy, iz, ix + 1, iy + 1, iz + 1)) return true;
        return false;
    }

    private static bool Sees(Func<int, int, int, bool> world, DirectorCameraShot s)
    {
        if (Ball(world, s.X, s.Y, s.Z)) return false;
        for (int i = 0; i <= 100; i++)
        {
            double t = i / 100d;
            if (world((int)Math.Floor(s.X + (s.TargetX - s.X) * t), (int)Math.Floor(s.Y + (s.TargetY - s.Y) * t), (int)Math.Floor(s.Z + (s.TargetZ - s.Z) * t)))
                return false;
        }
        return true;
    }

    private static bool Open(Func<int, int, int, bool> world, DirectorCameraShot s)
    {
        double length = Math.Sqrt((s.X - s.TargetX) * (s.X - s.TargetX) + (s.Y - s.TargetY) * (s.Y - s.TargetY) + (s.Z - s.TargetZ) * (s.Z - s.TargetZ));
        double t = Math.Min(1d, 3d / length);
        return Sees(world, s with { TargetX = s.X + (s.TargetX - s.X) * t, TargetY = s.Y + (s.TargetY - s.Y) * t, TargetZ = s.Z + (s.TargetZ - s.Z) * t });
    }

    /// <summary>Follows a player walking along X past <paramref name="world"/>, camera 4 blocks to the side.</summary>
    private static (double FirstMove, double FirstBlocked, double BiggestStep, int Inside, int Hidden, double EndOffset) Walk(
        Func<int, int, int, bool> world, bool knowsFuture, double seconds)
    {
        DirectorReplayCameraPlanner planner = new();
        DirectorCameraShot At(double time) => new(time * 4d, 1.7d, 4.5d, time * 4d, 1.7d, 0.5d);
        double firstMove = double.NaN, firstBlocked = double.NaN, biggest = 0d, lastX = 0d, lastY = 0d, lastZ = 0d, end = 0d;
        int inside = 0, hidden = 0;
        for (int frame = 0; frame <= seconds * 60; frame++)
        {
            double time = frame / 60d;
            DirectorCameraShot wanted = At(time);
            var (x, y, z) = planner.Update(time, wanted, knowsFuture ? s => At(time + s) : null,
                (shot, _) => Sees(world, shot), shot => Open(world, shot), (a, b, c) => Ball(world, a, b, c));
            double ox = x - wanted.X, oy = y - wanted.Y, oz = z - wanted.Z;
            end = Math.Abs(ox) + Math.Abs(oy) + Math.Abs(oz);
            if (double.IsNaN(firstMove) && end > 0.02d) firstMove = time;
            if (double.IsNaN(firstBlocked) && !Sees(world, wanted)) firstBlocked = time;
            if (frame > 0) biggest = Math.Max(biggest, Math.Sqrt((ox - lastX) * (ox - lastX) + (oy - lastY) * (oy - lastY) + (oz - lastZ) * (oz - lastZ)));
            (lastX, lastY, lastZ) = (ox, oy, oz);
            if (Ball(world, x, y, z)) inside++;
            if (!Sees(world, wanted.At((x, y, z)))) hidden++;
        }
        return (firstMove, firstBlocked, biggest, inside, hidden, end);
    }

    internal static void RunPlanner()
    {
        Check(DirectorCameraBall.Touches(0.5, 1.29, 0.5, 0.3, 0, 0, 0, 1, 1, 1), "a ball over a block touches it");
        Check(!DirectorCameraBall.Touches(0.5, 1.31, 0.5, 0.3, 0, 0, 0, 1, 1, 1), "a ball further away is free");

        // A low wall, 12 blocks long, between the camera line and the walker.
        static bool Wall(int x, int y, int z) => y < 0 || x is >= 20 and < 32 && y < 2 && z is >= 2 and < 6;
        var early = Walk(Wall, knowsFuture: true, 14d);
        Check(early.Inside == 0, $"camera inside a block in {early.Inside} frames");
        Check(early.FirstMove < early.FirstBlocked - 0.3d, $"moves at {early.FirstMove:0.00}, blocked at {early.FirstBlocked:0.00}");
        Check(early.Hidden <= 6, $"walker hidden in {early.Hidden} frames");
        Check(early.BiggestStep < 0.12d, $"jumps {early.BiggestStep:0.00} blocks in one frame");
        Check(early.EndOffset < 0.05d, $"returns to the planned view, still {early.EndOffset:0.00} off");
        var late = Walk(Wall, knowsFuture: false, 14d);
        Check(late.Inside == 0, "never inside a block without knowing the future");
        Check(late.BiggestStep > 1d, "without the future the camera has to jump, so the test wall is a real obstacle");

        // A cut to a clear shot starts clean: no leftover detour from the shot before.
        DirectorReplayCameraPlanner planner = new();
        (double X, double Y, double Z) at = default;
        for (int frame = 0; frame <= 120; frame++)
        {
            double time = frame / 60d;
            DirectorCameraShot shot = frame < 60 ? new(25d, 1.7d, 4.5d, 25d, 1.7d, 0.5d) : new(60d, 1.7d, 4.5d, 60d, 1.7d, 0.5d);
            at = planner.Update(time, shot, _ => shot, (s, _) => Sees(Wall, s), s => Open(Wall, s), (a, b, c) => Ball(Wall, a, b, c));
            if (frame == 59) Check(at != (25d, 1.7d, 4.5d), "the first shot needs a detour");
            if (frame >= 60) Check(at == (60d, 1.7d, 4.5d), "the second shot is exactly as planned");
        }

        // One thin post between them passes by in a moment: no camera move.
        static bool Post(int x, int y, int z) => y < 0 || x == 20 && y < 4 && z == 2;
        Check(double.IsNaN(Walk(Post, knowsFuture: true, 8d).FirstMove), "a thin post is ignored");
        Check(double.IsNaN(Walk((_, y, _) => y < 0, knowsFuture: true, 5d).FirstMove), "open ground keeps the planned view");
    }

    internal static void RunPit()
    {
        // The subject lies in a one block pit; more pits next to it (a lake floor from a real recording).
        static bool Pits(int x, int y, int z) => y < 5 && !(y == 4 && ((x + z) & 1) == 0);
        DirectorCameraShot shot = new(3.5d, 5.2d, 0.5d, 0.5d, 4.4d, 0.5d);
        var at = new DirectorReplayCameraPlanner().Update(0d, shot, _ => shot, (s, _) => Sees(Pits, s), s => Open(Pits, s), (a, b, c) => Ball(Pits, a, b, c));
        Check(Sees(Pits, shot.At(at)) && at.Y > 5d, $"sees into the pit from above, not from the next pit ({at})");

        // Buried: no view from anywhere. The place from above, never a wall.
        static bool Closed(int x, int y, int z) => y < 6 && !(x == 0 && y == 4 && z == 0);
        DirectorReplayCameraPlanner planner = new();
        for (int frame = 0; frame < 300; frame++)
        {
            at = planner.Update(frame / 60d, shot, _ => shot, (s, _) => Sees(Closed, s), s => Open(Closed, s), (a, b, c) => Ball(Closed, a, b, c));
            Check(at.Y > 6d && Open(Closed, shot.At(at)), $"above the ground in frame {frame} ({at})");
        }
    }

    internal static void RunSubjects()
    {
        DirectorReplayActorTrack actor = new();
        for (int i = 0; i <= 200; i++)
        {
            double time = i * 0.1d;
            if (time is > 10d and < 15d) continue; // respawning somewhere else
            DirectorReplayActorSample sample = new() { TimeSeconds = time };
            if (time is >= 6d and <= 10d) sample.Animations.Add("deathprone");
            actor.Samples.Add(sample);
        }
        Check(DirectorReplaySubject.StateAt(actor, 3d) == default, "standing");
        Check(DirectorReplaySubject.StateAt(actor, 8d) == (true, false), "dead on the ground");
        Check(DirectorReplaySubject.StateAt(actor, 12.5d) == (false, true), "not there");
        Check(DirectorReplaySubject.StateAt(actor, 40d) == (false, true), "after the last sample");
        Check(DirectorReplaySubject.CanFilm(actor, 1d, 4d), "a normal shot");
        Check(!DirectorReplaySubject.CanFilm(actor, 7d, 4d), "a dead player");
        Check(!DirectorReplaySubject.CanFilm(actor, 4d, 6d), "dead for most of the shot");
        Check(DirectorReplaySubject.CanFilm(actor, 1d, 5.5d), "dies at the very end");
        Check(!DirectorReplaySubject.CanFilm(new DirectorReplayActorTrack(), 0d, 1d), "never recorded");

        DirectorReplayActorTrack Standing(string uid, double x)
        {
            DirectorReplayActorTrack other = new() { ActorKey = uid, PlayerUid = uid };
            for (int i = 0; i <= 200; i++) other.Samples.Add(new() { TimeSeconds = i * 0.1d, X = x });
            return other;
        }
        actor.PlayerUid = "missing";
        DirectorReplayActorTrack far = Standing("far", 50d), near = Standing("near", 4d);
        Check(DirectorReplaySubject.StandIn([actor, far, near], actor, 12.2d, 2d) == near, "the closest player stands in");
        Check(DirectorReplaySubject.StandIn([actor, far, near], actor, 7d, 2d) is null, "a death shot stays on the dead player");
    }

    internal static void RunNudge()
    {
        // Flying low into a two block high step and over it.
        static bool World(int x, int y, int z) => y < 0 || x is >= 5 and < 10 && y < 2;
        DirectorCameraNudge nudge = new();
        double previous = 0d, biggestDrop = 0d, end = 0d;
        for (int frame = 0; frame < 60 * 8; frame++)
        {
            double x = frame / 60d * 2d;
            var at = nudge.Update(1d / 60d, x, 1.5d, 0.5d, (a, b, c) => Ball(World, a, b, c));
            Check(!Ball(World, at.X, at.Y, at.Z), $"inside at {x:0.0}");
            biggestDrop = Math.Max(biggestDrop, previous - (at.Y - 1.5d));
            previous = at.Y - 1.5d;
            end = Math.Abs(at.X - x) + Math.Abs(at.Y - 1.5d) + Math.Abs(at.Z - 0.5d);
        }
        Check(biggestDrop < 0.1d, $"glides back down, not {biggestDrop:0.00} in one frame");
        Check(end == 0d, "back on the planned path");
        var stuck = new DirectorCameraNudge().Update(1d / 60d, 0d, 0d, 0d, (_, _, _) => true);
        Check(stuck == (0d, 0d, 0d), "nowhere to go: stay");
    }

    internal static void RunPaths()
    {
        static CameraPath Path(CameraPathInterpolation interpolation, params (double Time, double X, double Y)[] keys) => new()
        {
            Interpolation = interpolation,
            Keyframes = keys.Select(k => new CameraKeyframe { TimeSeconds = k.Time, X = k.X, Y = k.Y, Z = 0.5d, InterpolationToNext = interpolation }).ToList()
        };
        static Func<double, double, double, int, bool> Solid(Func<int, int, int, bool> world) => (x, y, z, _) => Ball(world, x, y, z);
        static Func<double, double, double, int, bool> Free(Func<int, int, int, bool> world) => (x, y, z, _) => !Ball(world, x, y, z);

        static bool Hill(int x, int y, int z) => y < 0 || x is >= 8 and < 12 && y < 3;
        foreach (var interpolation in new[] { CameraPathInterpolation.Linear, CameraPathInterpolation.EaseInOut, CameraPathInterpolation.Bezier })
        {
            var path = Path(interpolation, (0, 0, 2), (5, 20, 2), (8, 30, 2));
            var clips = DirectorCameraPathClips.Find(path, Solid(Hill));
            Check(clips.Count == 1 && clips[0].Start is > 1d and < 2.5d && clips[0].End is > 2.5d and < 4d, $"{interpolation}: one clip at the hill");
            var fixedPath = DirectorCameraPathClips.Fix(path, Solid(Hill), Free(Hill), null, out var sources, out int left);
            Check(fixedPath is not null && left == 0, $"{interpolation}: the hill is cleared");
            Check(sources.SequenceEqual([0, 1, 2]) && fixedPath!.Keyframes[1].TimeSeconds == 5d, "timing kept, nothing added");
            Check(path.Keyframes[0].Y == 2d, "the source path is not changed");
        }

        // Too high for raising both ends: one keyframe goes over it.
        static bool Tower(int x, int y, int z) => y < 0 || x is >= 9 and < 11 && y < 8;
        var over = DirectorCameraPathClips.Fix(Path(CameraPathInterpolation.EaseInOut, (0, 0, 2), (5, 20, 2)), Solid(Tower), Free(Tower), null, out var added, out int rest);
        Check(over is not null && rest == 0 && added.Contains(-1) && added.Count == over.Keyframes.Count, "a new keyframe goes over a tower");

        // A keyframe under the ground comes up; what lies after the end of a shot does not count.
        var buried = Path(CameraPathInterpolation.Linear, (0, 0, -1.5), (4, 5, 2));
        var raised = DirectorCameraPathClips.Fix(buried, Solid(Hill), Free(Hill), null, out _, out int none);
        Check(raised is not null && none == 0 && raised.Keyframes[0].Y is > 0.29d and < 0.5d, "a buried keyframe comes up to the ground");
        Check(DirectorCameraPathClips.Find(Path(CameraPathInterpolation.Linear, (0, 0, 2), (5, 20, 2)), Solid(Hill), i => i == 0).Count == 0, "the camera is off after the end of the shot");
        Check(DirectorCameraPathClips.Fix(buried, (_, _, _, _) => true, (_, _, _, _) => false, null, out _, out int all) is null && all > 0, "no way out: nothing changes");
        Check(DirectorCameraPathClips.Fix(Path(CameraPathInterpolation.Linear, (0, 0, 9), (5, 20, 9)), Solid(Hill), Free(Hill), null, out _, out _) is null, "a clear path stays");
    }
}
