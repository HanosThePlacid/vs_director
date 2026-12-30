namespace VSDirector.Data;

/// <summary>A camera spot and the point it looks at.</summary>
public readonly record struct DirectorCameraShot(double X, double Y, double Z, double TargetX, double TargetY, double TargetZ)
{
    /// <summary>The spot turned around the target, moved nearer to it (scale below 1) and raised.</summary>
    public (double X, double Y, double Z) Place(double yawDegrees, double up, double scale)
    {
        double r = yawDegrees * Math.PI / 180d, cos = Math.Cos(r), sin = Math.Sin(r);
        double ox = X - TargetX, oy = Y - TargetY, oz = Z - TargetZ;
        return (TargetX + (ox * cos - oz * sin) * scale, TargetY + oy * scale + up, TargetZ + (ox * sin + oz * cos) * scale);
    }

    /// <summary>The planned camera moved too far for one frame: a cut to another shot, or a teleport.</summary>
    public bool IsCutFrom(DirectorCameraShot previous, double elapsed)
        => Math.Abs(X - previous.X) + Math.Abs(Y - previous.Y) + Math.Abs(Z - previous.Z) > 3d + 40d * Math.Max(0d, elapsed);

    public DirectorCameraShot At((double X, double Y, double Z) camera) => this with { X = camera.X, Y = camera.Y, Z = camera.Z };
}

/// <summary>The camera as a ball. A point can sit outside a block while the picture already cuts into it.</summary>
public static class DirectorCameraBall
{
    /// <summary>Covers the corners of the near plane at every field of view (0.16 at 110 degrees), with room to spare.</summary>
    public const double Radius = 0.3d;

    public static bool Touches(double x, double y, double z, double radius,
        double x1, double y1, double z1, double x2, double y2, double z2)
    {
        double dx = x - Math.Clamp(x, Math.Min(x1, x2), Math.Max(x1, x2));
        double dy = y - Math.Clamp(y, Math.Min(y1, y2), Math.Max(y1, y2));
        double dz = z - Math.Clamp(z, Math.Min(z1, z2), Math.Max(z1, z2));
        return dx * dx + dy * dy + dz * dz < radius * radius;
    }
}

/// <summary>A distance that grows at once (the picture never shows the inside of a wall) and shrinks slowly.</summary>
public sealed class DirectorCameraPull
{
    private double lastTime = double.NaN;
    private DirectorCameraShot lastPlanned;

    public double Current { get; private set; }

    public double Update(double time, double needed, DirectorCameraShot planned)
    {
        double elapsed = time - lastTime;
        bool restart = !(elapsed >= -0.001d && elapsed <= 1d) || planned.IsCutFrom(lastPlanned, elapsed);
        lastPlanned = planned;
        lastTime = time;
        Current = restart || needed >= Current
            ? needed
            : needed + (Current - needed) * Math.Exp(-Math.Max(0d, elapsed) / 0.5d);
        if (Current < 0.01d) Current = 0d;
        return Current;
    }
}

/// <summary>
/// Keeps one follow, orbit or tracking camera out of terrain. The recording tells where the
/// subject goes next, so the camera starts moving before the view is blocked. One detour is
/// chosen and kept for a while; the camera eases to it and eases back. As a last resort it is
/// pulled toward the subject, so it is never inside a block.
/// </summary>
public sealed class DirectorReplayCameraPlanner
{
    // Seconds ahead that are checked. The last one leaves the glide time to finish.
    private static readonly double[] AheadSeconds = [0.4d, 0.8d, 1.2d];
    private const double CheckInterval = 0.1d;
    private const double IgnoreShorterThan = 0.3d;
    private const double HoldSeconds = 3d;
    private const double LeaveSmoothTime = 0.45d;
    private const double ReturnSmoothTime = 0.9d;

    private readonly record struct Detour(double Yaw, double Up, double Scale);
    private static readonly Detour Wanted = new(0d, 0d, 1d);
    private static readonly Detour[] Candidates = BuildCandidates();
    private static readonly Detour[] AllAround = BuildAllAround();
    private static readonly Detour[] Overviews = BuildOverviews();

    private static Detour[] BuildCandidates()
    {
        List<Detour> list = [Wanted];
        // Small changes first: raise a little, turn a little, come a little closer. Big swings read as jitter.
        foreach (double scale in new[] { 1d, 0.8d })
            foreach (double up in new[] { 0d, 1d, 2d })
                foreach (double yaw in new[] { 0d, 20d, -20d, 40d, -40d })
                    if (new Detour(yaw, up, scale) != Wanted) list.Add(new(yaw, up, scale));
        foreach (double yaw in new[] { 65d, -65d }) list.Add(new(yaw, 1.5d, 0.9d));
        list.Add(new(0d, 3.5d, 0.85d));
        return list.ToArray();
    }

    // Any side of the subject, high or near: pits, corners and small rooms.
    private static Detour[] BuildAllAround()
    {
        List<Detour> list = [];
        for (int step = 0; step <= 6; step++)
            foreach (double scale in new[] { 0.9d, 0.6d, 0.4d })
                foreach (double up in new[] { 0.3d, 1.5d, 3d })
                {
                    list.Add(new(step * 30d, up, scale));
                    if (step is > 0 and < 6) list.Add(new(step * -30d, up, scale));
                }
        return list.ToArray();
    }

    // The subject cannot be seen from anywhere (buried, in a closed hole): the place from above.
    private static Detour[] BuildOverviews()
    {
        List<Detour> list = [];
        foreach (double up in new[] { 3d, 4.5d, 6d, 8d, 11d, 15d, 20d, 26d })
            foreach (double yaw in new[] { 0d, 60d, -60d, 120d, -120d, 180d }) list.Add(new(yaw, up, 0.8d));
        return list.ToArray();
    }

    private readonly DirectorCameraPull pull = new();
    private DirectorCameraShot lastPlanned;
    private Detour chosen = Wanted;
    private double yaw, up, scale = 1d;
    private double yawSpeed, upSpeed, scaleSpeed;
    private double chosenAt, lastTime = double.NaN, lastCheck, blockedSince = double.NaN, hiddenSince = double.NaN;
    private bool overview, cut;

    /// <param name="now">The planned camera and its target.</param>
    /// <param name="ahead">The planned shot this many seconds later, or null when unknown.</param>
    /// <param name="viewClear">Nothing hides the target from the camera; true = a later moment.</param>
    /// <param name="open">The camera is not buried and has a few free blocks in front of it.</param>
    /// <param name="solid">The camera ball touches a block here.</param>
    public (double X, double Y, double Z) Update(
        double time,
        DirectorCameraShot now,
        Func<double, DirectorCameraShot?>? ahead,
        Func<DirectorCameraShot, bool, bool> viewClear,
        Func<DirectorCameraShot, bool> open,
        Func<double, double, double, bool> solid)
    {
        double elapsed = time - lastTime;
        bool first = !(elapsed >= -0.001d && elapsed <= 1d) || now.IsCutFrom(lastPlanned, elapsed);
        lastPlanned = now;
        lastTime = time;
        if (Distance(now) < 0.1d) return (now.X, now.Y, now.Z);
        if (first)
        {
            chosen = Wanted;
            chosenAt = time;
            blockedSince = hiddenSince = double.NaN;
            overview = false;
        }
        cut = first;
        if (first || time - lastCheck >= CheckInterval || solid2(chosen))
        {
            lastCheck = time;
            Choose(time, first, now, ahead, viewClear, open, solid);
        }
        double smooth = chosen == Wanted ? ReturnSmoothTime : LeaveSmoothTime;
        double dt = first ? 0d : Math.Max(0d, elapsed);
        if (!cut)
        {
            yaw = Ease(yaw, chosen.Yaw, ref yawSpeed, smooth, dt);
            up = Ease(up, chosen.Up, ref upSpeed, smooth, dt);
            scale = Ease(scale, chosen.Scale, ref scaleSpeed, smooth, dt);

            // The way to the chosen spot can lead through a wall. A cut looks better than the inside of it.
            DirectorCameraShot onTheWay = now.At(now.Place(yaw, up, scale));
            bool hidden = !overview && !viewClear(onTheWay, false) && viewClear(now.At(now.Place(chosen.Yaw, chosen.Up, chosen.Scale)), false);
            if (!hidden) hiddenSince = double.NaN;
            else if (double.IsNaN(hiddenSince)) hiddenSince = time;
            if (solid(onTheWay.X, onTheWay.Y, onTheWay.Z))
                cut = !(TryFree(onTheWay, Distance(onTheWay), 0d, solid, out double near) && near <= 0.7d
                    && viewClear(onTheWay.At(Toward(onTheWay, Distance(onTheWay), near)), false));
            else cut = hidden && time - hiddenSince >= 0.2d;
        }
        if (cut)
        {
            (yaw, up, scale) = (chosen.Yaw, chosen.Up, chosen.Scale);
            yawSpeed = upSpeed = scaleSpeed = 0d;
            hiddenSince = double.NaN;
        }
        return Guard(time, now.At(now.Place(yaw, up, scale)), solid);

        bool solid2(Detour d)
        {
            var (x, y, z) = now.Place(d.Yaw, d.Up, d.Scale);
            return solid(x, y, z);
        }
    }

    /// <summary>Only the last resort: pulls a camera that is inside a block toward its target.</summary>
    public (double X, double Y, double Z) Guard(double time, DirectorCameraShot shot, Func<double, double, double, bool> solid)
    {
        double length = Distance(shot);
        double needed = 0d;
        if (solid(shot.X, shot.Y, shot.Z) && !TryFree(shot, length, 0d, solid, out needed)) needed = 0d;
        double used = Math.Min(pull.Update(time, needed, shot), Math.Max(0d, length - 0.3d));
        // On the way back there may be another block between the free spot and the planned one.
        if (used > needed && !TryFree(shot, length, used, solid, out used)) used = needed;
        return Toward(shot, length, used);
    }

    private static bool TryFree(DirectorCameraShot shot, double length, double from,
        Func<double, double, double, bool> solid, out double distance)
    {
        for (distance = from; distance <= length - 0.3d; distance += 0.1d)
        {
            var (x, y, z) = Toward(shot, length, distance);
            if (!solid(x, y, z)) return true;
        }
        return false;
    }

    private static (double X, double Y, double Z) Toward(DirectorCameraShot shot, double length, double distance)
    {
        if (length < 1e-6d || distance <= 0d) return (shot.X, shot.Y, shot.Z);
        double k = distance / length;
        return (shot.X + (shot.TargetX - shot.X) * k, shot.Y + (shot.TargetY - shot.Y) * k, shot.Z + (shot.TargetZ - shot.Z) * k);
    }

    private static double Distance(DirectorCameraShot shot)
    {
        double dx = shot.X - shot.TargetX, dy = shot.Y - shot.TargetY, dz = shot.Z - shot.TargetZ;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private void Choose(double time, bool first, DirectorCameraShot now, Func<double, DirectorCameraShot?>? ahead,
        Func<DirectorCameraShot, bool, bool> viewClear, Func<DirectorCameraShot, bool> open, Func<double, double, double, bool> solid)
    {
        List<DirectorCameraShot> later = [];
        if (ahead is not null)
            foreach (double seconds in AheadSeconds)
            {
                if (ahead(seconds) is not { } shot) break;
                later.Add(shot);
            }

        DirectorCameraShot Spot(Detour d) => now.At(now.Place(d.Yaw, d.Up, d.Scale));
        bool ClearNow(Detour d) => viewClear(Spot(d), false);
        // A block passing for a moment is not worth a camera move, unless the camera itself would hit it.
        bool ClearLater(Detour d, bool clearNow)
        {
            bool before = clearNow;
            foreach (DirectorCameraShot shot in later)
            {
                var spot = shot.Place(d.Yaw, d.Up, d.Scale);
                bool clear = viewClear(shot.At(spot), true);
                if (!clear && (!before || solid(spot.X, spot.Y, spot.Z))) return false;
                before = clear;
            }
            return true;
        }

        bool chosenClear = ClearNow(chosen);
        if (chosenClear) overview = false;
        // An overview stays for a moment, then a real view of the subject is looked for again.
        if (overview && time - chosenAt < 1.5d && open(Spot(chosen))) return;
        if (chosenClear) blockedSince = double.NaN;
        else if (double.IsNaN(blockedSince)) blockedSince = time;
        var at = Spot(chosen);
        bool good = chosenClear
            ? ClearLater(chosen, true)
            : !first && !overview && !solid(at.X, at.Y, at.Z) && time - blockedSince < IgnoreShorterThan && ClearLater(chosen, true);

        if (good)
        {
            if (chosen != Wanted && time - chosenAt >= HoldSeconds && ClearNow(Wanted) && ClearLater(Wanted, true))
                Take(Wanted, time);
            return;
        }

        Detour? onlyNow = null;
        foreach (Detour candidate in Candidates)
        {
            if (!ClearNow(candidate)) continue;
            if (ClearLater(candidate, true)) { Take(candidate, time); return; }
            onlyNow ??= candidate;
        }
        if (chosenClear) return; // nothing better for later: stay until it is really blocked
        if (onlyNow is { } spotNow) { Take(spotNow, time); return; }

        double distance = Distance(now);
        foreach (Detour candidate in AllAround)
        {
            if (Distance(Spot(candidate)) < 1.3d || !ClearNow(candidate)) continue;
            if (ClearLater(candidate, true)) { Take(candidate, time); return; }
            onlyNow ??= candidate;
        }
        // A wide shot of somebody in a building or tunnel: go in to them.
        if (onlyNow is null)
            foreach (double close in new[] { 5d, 3d, 2d, 1.4d })
            {
                if (close >= distance * 0.4d) continue;
                foreach (double lift in new[] { 0d, -0.5d, 0.5d })
                    for (int step = 0; step < 12 && onlyNow is null; step++)
                    {
                        Detour candidate = new((step + 1) / 2 * (step % 2 == 0 ? 30d : -30d), lift, close / distance);
                        if (ClearNow(candidate)) onlyNow = candidate;
                    }
                if (onlyNow is not null) break;
            }
        if (onlyNow is { } around) { Take(around, time); return; }
        for (double nearer = 0.9d; nearer * distance >= 1.2d; nearer -= 0.1d)
            if (ClearNow(new(0d, 0d, nearer))) { Take(new(0d, 0d, nearer), time); return; }

        if (overview && open(Spot(chosen))) { chosenAt = time; return; }
        foreach (Detour candidate in Overviews)
        {
            if (!open(Spot(candidate))) continue;
            Take(candidate, time);
            overview = cut = true;
            return;
        }
    }

    private void Take(Detour detour, double time)
    {
        // Too far around to glide there: that would swing through the subject or the walls.
        if (overview || Math.Abs(detour.Yaw - chosen.Yaw) > 70d) cut = true;
        overview = false;
        chosenAt = time;
        if (detour == chosen) return;
        chosen = detour;
        chosenAt = time;
        blockedSince = double.NaN;
    }

    /// <summary>Critically damped easing: starts and stops gently and never overshoots.</summary>
    private static double Ease(double current, double target, ref double speed, double smoothTime, double dt)
    {
        double omega = 2d / smoothTime, decay = Math.Exp(-omega * dt), change = current - target;
        double carried = (speed + omega * change) * dt;
        speed = (speed - omega * carried) * decay;
        return target + (change + carried) * decay;
    }
}

/// <summary>
/// Moves any other camera (no subject to turn around) out of a block: up first, then the
/// nearest free side. Keeps its direction while it is blocked and glides back afterwards.
/// </summary>
public sealed class DirectorCameraNudge
{
    private const double MaxDistance = 8d;
    private static readonly (double X, double Y, double Z)[] Directions =
        [(0d, 1d, 0d), (1d, 0d, 0d), (-1d, 0d, 0d), (0d, 0d, 1d), (0d, 0d, -1d), (0d, -1d, 0d)];

    private int direction = -1;
    private double lastX, lastY, lastZ, offX, offY, offZ;

    public (double X, double Y, double Z) Update(double elapsed, double x, double y, double z, Func<double, double, double, bool> solid)
    {
        double jump = Math.Abs(x - lastX) + Math.Abs(y - lastY) + Math.Abs(z - lastZ);
        (lastX, lastY, lastZ) = (x, y, z);
        if (jump > 3d) { offX = offY = offZ = 0d; direction = -1; }

        double wantX = 0d, wantY = 0d, wantZ = 0d;
        if (solid(x, y, z))
        {
            if (!TryNearest(x, y, z, direction, solid, out direction, out double distance)) return (x, y, z);
            var d = Directions[direction];
            (wantX, wantY, wantZ) = (d.X * distance, d.Y * distance, d.Z * distance);
        }
        double amount = 1d - Math.Exp(-Math.Max(0d, elapsed) / 0.35d);
        double nx = offX + (wantX - offX) * amount, ny = offY + (wantY - offY) * amount, nz = offZ + (wantZ - offZ) * amount;
        if (solid(x + nx, y + ny, z + nz)) (nx, ny, nz) = (wantX, wantY, wantZ);
        if (wantX == 0d && wantY == 0d && wantZ == 0d && Math.Abs(nx) + Math.Abs(ny) + Math.Abs(nz) < 0.005d) (nx, ny, nz) = (0d, 0d, 0d);
        (offX, offY, offZ) = (nx, ny, nz);
        return (x + nx, y + ny, z + nz);
    }

    /// <summary>
    /// The nearest free spot. Up counts as half as far and the sides as half a block further, so a
    /// step is climbed instead of the camera hanging back at it. The direction in use is preferred.
    /// </summary>
    internal static bool TryNearest(double x, double y, double z, int current, Func<double, double, double, bool> solid,
        out int direction, out double distance)
    {
        direction = -1;
        distance = 0d;
        double best = double.MaxValue;
        for (int i = 0; i < Directions.Length; i++)
        {
            double keep = i == current ? 0.5d : 1d;
            double Cost(double d) => (i == 0 ? d * 0.5d : d + 0.5d) * keep;
            for (double d = 0.1d; d <= MaxDistance && Cost(d) < best; d += 0.1d)
            {
                if (solid(x + Directions[i].X * d, y + Directions[i].Y * d, z + Directions[i].Z * d)) continue;
                (best, direction, distance) = (Cost(d), i, d);
                break;
            }
        }
        return direction >= 0;
    }

    internal static (double X, double Y, double Z) Direction(int index) => Directions[index];
}
