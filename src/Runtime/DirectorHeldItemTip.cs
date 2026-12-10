using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using VSDirector.Data;

namespace VSDirector.Runtime;

/// <summary>
/// Where the tip of an entity's right-hand item is, for the "weapon tip" follow camera.
/// Rebuilds the game's held-item transform (EntityShapeRenderer.RenderItem): model matrix,
/// right-hand attachment pose and the item's third-person hand transform. The tip is the item
/// mesh vertex farthest from the grip, so spears, swords and modded guns all work.
/// </summary>
internal static class DirectorHeldItemTip
{
    private const int MaxCachedVertices = 512;
    private static readonly Dictionary<string, float[]?> meshes = new(StringComparer.Ordinal);
    private static readonly Matrixf matrix = new();

    /// <summary>World positions (local Y) of the grip and of the tip of the right-hand item.</summary>
    private static bool TryMeasure(ICoreClientAPI capi, Entity target, out Vec3d grip, out Vec3d tip, out Vec3d flat)
    {
        grip = tip = flat = new Vec3d();
        try
        {
            if (target is not EntityAgent agent || agent.RightHandItemSlot?.Itemstack is not { } stack) return false;
            if (target.Properties?.Client?.Renderer is not EntityShapeRenderer renderer || renderer.ModelMat is null) return false;
            // ModelMat is relative to wherever the camera was at the last draw. With the camera riding
            // the tip that origin moves every frame, and adding the current camera position fed the
            // camera's own motion back in: it drifted off and the replay kept buffering terrain there.
            // Rebuild it against the current camera first (shadow-pass mode: no step pitch or bobbing update).
            renderer.loadModelMatrix(target, 0f, true);
            AttachmentPointAndPose? pose = target.AnimManager?.Animator?.GetAttachmentPointPose("RightHand");
            if (pose?.AttachPoint is not { } point || pose.AnimModelMatrix is null) return false;
            ItemRenderInfo? info = capi.Render.GetItemStackRenderInfo(agent.RightHandItemSlot, EnumItemRenderTarget.HandTp, 0f);
            if (info?.Transform is null) return false;
            float[]? vertices = Mesh(capi, stack);
            if (vertices is null || vertices.Length < 3) return false;

            ModelTransform transform = info.Transform.EnsureDefaultValues();
            FastVec3f origin = transform.Origin, translation = transform.Translation, rotation = transform.Rotation, scale = transform.ScaleXYZ;
            matrix.Set(renderer.ModelMat).Mul(pose.AnimModelMatrix)
                .Translate(origin.X, origin.Y, origin.Z)
                .Scale(scale.X, scale.Y, scale.Z)
                .Translate(point.PosX / 16.0 + translation.X, point.PosY / 16.0 + translation.Y, point.PosZ / 16.0 + translation.Z)
                .Rotate((float)(point.RotationX + rotation.X) * GameMath.DEG2RAD, (float)(point.RotationY + rotation.Y) * GameMath.DEG2RAD,
                    (float)(point.RotationZ + rotation.Z) * GameMath.DEG2RAD)
                .Translate(-origin.X, -origin.Y, -origin.Z);

            // The grip is the attachment point itself.
            float[] hand = Transform(renderer.ModelMat, pose.AnimModelMatrix, (float)(point.PosX / 16d), (float)(point.PosY / 16d), (float)(point.PosZ / 16d));
            float[] values = matrix.Values;
            // Work in the item's own space, which is rigid with the weapon: the long axis of its
            // bounding box is the handle/blade line, the end farthest from the hand is the tip, and the
            // thinnest axis is the flat side. Nothing here can jump between frames as the weapon turns.
            double minX = double.MaxValue, minY = double.MaxValue, minZ = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue, maxZ = double.MinValue;
            for (int i = 0; i + 2 < vertices.Length; i += 3)
            {
                minX = Math.Min(minX, vertices[i]); maxX = Math.Max(maxX, vertices[i]);
                minY = Math.Min(minY, vertices[i + 1]); maxY = Math.Max(maxY, vertices[i + 1]);
                minZ = Math.Min(minZ, vertices[i + 2]); maxZ = Math.Max(maxZ, vertices[i + 2]);
            }
            if (!TryToLocal(values, hand[0], hand[1], hand[2], out double hx, out double hy, out double hz)) return false;
            double[] lo = [minX, minY, minZ], hi = [maxX, maxY, maxZ], h = [hx, hy, hz];
            int longAxis = 0, thinAxis = 0;
            for (int axis = 1; axis < 3; axis++)
            {
                if (hi[axis] - lo[axis] > hi[longAxis] - lo[longAxis]) longAxis = axis;
                if (hi[axis] - lo[axis] < hi[thinAxis] - lo[thinAxis]) thinAxis = axis;
            }
            if (thinAxis == longAxis) thinAxis = (longAxis + 1) % 3;
            // Tip: on the hand's line through the item, at the far end of the long axis.
            double[] tipLocal = [Math.Clamp(h[0], lo[0], hi[0]), Math.Clamp(h[1], lo[1], hi[1]), Math.Clamp(h[2], lo[2], hi[2])];
            tipLocal[longAxis] = Math.Abs(hi[longAxis] - h[longAxis]) >= Math.Abs(lo[longAxis] - h[longAxis]) ? hi[longAxis] : lo[longAxis];
            double tx = values[0] * tipLocal[0] + values[4] * tipLocal[1] + values[8] * tipLocal[2] + values[12];
            double ty = values[1] * tipLocal[0] + values[5] * tipLocal[1] + values[9] * tipLocal[2] + values[13];
            double tz = values[2] * tipLocal[0] + values[6] * tipLocal[1] + values[10] * tipLocal[2] + values[14];
            double reachSq = (tx - hand[0]) * (tx - hand[0]) + (ty - hand[1]) * (ty - hand[1]) + (tz - hand[2]) * (tz - hand[2]);
            if (reachSq < 0.01d) return false;
            {
                double ax = values[thinAxis * 4], ay = values[thinAxis * 4 + 1], az = values[thinAxis * 4 + 2];
                double alen = Math.Sqrt(ax * ax + ay * ay + az * az);
                if (alen < 1e-6) return false;
                flat = new Vec3d(ax / alen, ay / alen, az / alen);
            }

            // ModelMat was just rebuilt relative to the current camera position.
            Vec3d camera = capi.World.Player.Entity.CameraPos;
            // The matrix works in internal Y (dimension * 32768 + y); follow poses use local Y.
            double baseX = camera.X, baseY = camera.Y - target.Pos.Dimension * 32768d, baseZ = camera.Z;
            grip = new Vec3d(baseX + hand[0], baseY + hand[1], baseZ + hand[2]);
            tip = new Vec3d(baseX + tx, baseY + ty, baseZ + tz);
            return double.IsFinite(tip.X) && double.IsFinite(tip.Y) && double.IsFinite(tip.Z);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ----- Weapon shots ---------------------------------------------------------------------

    private sealed class Steady
    {
        public double X, Y, Z, BX, BY, BZ, Length;
        public long LastMs;
    }

    private static readonly Dictionary<long, Steady> steady = new();
    private static readonly Dictionary<long, double> lockedRollSign = new();
    private const double SteadySeconds = 0.35d;
    /// <summary>How far the face sits from the frame centre (towards a third), in degrees of yaw.</summary>
    private const double ThirdsYawDegrees = 11d;

    /// <summary>
    /// Camera for one of the weapon shots. The weapon is measured in the body's own frame and
    /// smoothed there (steady: the camera follows the arm loosely, so a swing sweeps the blade
    /// through the frame instead of shaking the camera), then the camera is placed relative to
    /// the blade and aimed at the eyes, turned so the face sits on one third and the weapon
    /// fills the other side. Falls back (false) when the hand is empty.
    /// </summary>
    public static bool TryResolveShot(ICoreClientAPI capi, Entity target, CameraFollowAnchor shot,
        out double x, out double y, out double z, out double yawDegrees, out double pitchDegrees, out double rollDegrees)
    {
        if (!ResolveRaw(capi, target, shot, out x, out y, out z, out yawDegrees, out pitchDegrees, out rollDegrees)) return false;
        // Never inside terrain: slide the camera back towards the hand until it is in open air.
        if (!TryMeasure(capi, target, out Vec3d grip, out _, out _)) return true;
        IBlockAccessor blocks = capi.World.BlockAccessor;
        int dimension = target.Pos.Dimension;
        double sx = x, sy = y, sz = z;
        for (int step = 0; step <= 20 && Solid(blocks, x, y, z, dimension); step++)
        {
            double t = step / 20d;
            x = sx + (grip.X - sx) * t; y = sy + (grip.Y - sy) * t; z = sz + (grip.Z - sz) * t;
        }
        return true;
    }

    private static bool Solid(IBlockAccessor blocks, double x, double y, double z, int dimension)
    {
        BlockPos pos = new((int)Math.Floor(x), (int)Math.Floor(y), (int)Math.Floor(z), dimension);
        Block block = blocks.GetBlock(pos);
        Cuboidf[]? boxes = block?.GetCollisionBoxes(blocks, pos);
        if (boxes is null) return false;
        double lx = x - pos.X, ly = y - pos.Y, lz = z - pos.Z;
        const double pad = 0.12d; // near plane margin
        foreach (Cuboidf box in boxes)
        {
            if (lx > box.X1 - pad && lx < box.X2 + pad && ly > box.Y1 - pad && ly < box.Y2 + pad && lz > box.Z1 - pad && lz < box.Z2 + pad)
                return true;
        }
        return false;
    }

    private static bool ResolveRaw(ICoreClientAPI capi, Entity target, CameraFollowAnchor shot,
        out double x, out double y, out double z, out double yawDegrees, out double pitchDegrees, out double rollDegrees)
    {
        x = y = z = yawDegrees = pitchDegrees = rollDegrees = 0d;
        if (!TryMeasure(capi, target, out Vec3d grip, out Vec3d tip, out Vec3d flat)) return false;
        if (shot == CameraFollowAnchor.WeaponHip) shot = CameraFollowAnchor.WeaponTip;
        if (shot == CameraFollowAnchor.WeaponLocked)
        {
            bool ok = Locked(target.EntityId, grip, tip, flat, out x, out y, out z, out yawDegrees, out pitchDegrees, out rollDegrees);
            return ok;
        }
        if (!DirectorEntityViewResolver.TryResolveHeadPosition(target, out double eyeX, out double eyeY, out double eyeZ)) return false;

        // Body frame: yaw only, so walking and turning carry the camera without lag.
        double bodyYaw = DirectorEntityViewResolver.ResolveBodyYaw(target);
        double sin = Math.Sin(bodyYaw), cos = Math.Cos(bodyYaw);
        (double, double, double) ToLocal(double wx, double wy, double wz)
        {
            double dx = wx - target.Pos.X, dz = wz - target.Pos.Z;
            return (dx * cos - dz * sin, wy - target.Pos.Y, dx * sin + dz * cos);
        }
        (double, double, double) ToWorld(double lx, double ly, double lz)
            => (target.Pos.X + lx * cos + lz * sin, target.Pos.Y + ly, target.Pos.Z - lx * sin + lz * cos);

        double bx = tip.X - grip.X, by = tip.Y - grip.Y, bz = tip.Z - grip.Z;
        double length = Math.Sqrt(bx * bx + by * by + bz * bz);
        if (length < 0.1d) return false;
        var (gx, gy, gz) = ToLocal(grip.X, grip.Y, grip.Z);
        var (dirX, dirY, dirZ) = ToLocal(grip.X + bx / length, grip.Y + by / length, grip.Z + bz / length);
        dirX -= gx; dirY -= gy; dirZ -= gz;

        long now = capi.ElapsedMilliseconds;
        if (!steady.TryGetValue(target.EntityId, out Steady? state) || now - state.LastMs > 500 || now < state.LastMs)
        {
            state = new Steady { X = gx, Y = gy, Z = gz, BX = dirX, BY = dirY, BZ = dirZ, Length = length };
            steady[target.EntityId] = state;
            if (steady.Count > 64) steady.Clear();
        }
        double blend = 1d - Math.Exp(-Math.Max(0d, now - state.LastMs) / 1000d / SteadySeconds);
        state.LastMs = now;
        state.X += (gx - state.X) * blend; state.Y += (gy - state.Y) * blend; state.Z += (gz - state.Z) * blend;
        state.BX += (dirX - state.BX) * blend; state.BY += (dirY - state.BY) * blend; state.BZ += (dirZ - state.BZ) * blend;
        state.Length += (length - state.Length) * blend;
        double norm = Math.Sqrt(state.BX * state.BX + state.BY * state.BY + state.BZ * state.BZ);
        if (norm < 1e-6) return false;

        var (sgx, sgy, sgz) = ToWorld(state.X, state.Y, state.Z);
        var (ex, ey, ez) = ToWorld(state.X + state.BX / norm, state.Y + state.BY / norm, state.Z + state.BZ / norm);
        double ux = ex - sgx, uy = ey - sgy, uz = ez - sgz; // blade direction, unit
        // Long weapons (spears): frame part of the shaft so the face does not end up far away.
        double reach = Math.Min(state.Length, 1.1d);
        double px = sgx + ux * reach, py = sgy + uy * reach, pz = sgz + uz * reach;

        // Side vector: horizontal, across the blade (falls back to the body's right for vertical blades).
        double sx = -uz, sz = ux, side = Math.Sqrt(sx * sx + sz * sz);
        if (side < 0.2d) { sx = cos; sz = -sin; side = 1d; }
        sx /= side; sz /= side;
        // Put the camera on the side of the blade away from the face, so the blade leads to it.
        if ((eyeX - px) * sx + (eyeZ - pz) * sz > 0) { sx = -sx; sz = -sz; }

        (x, y, z) = shot switch
        {
            CameraFollowAnchor.WeaponDownBlade => (px + ux * 0.35d, py + uy * 0.35d + 0.04d, pz + uz * 0.35d),
            CameraFollowAnchor.WeaponLowHero => (px + ux * 0.3d + sx * 0.15d, py + uy * 0.3d - 0.35d, pz + uz * 0.3d + sz * 0.15d),
            // Low beside and slightly behind the weapon hand, looking up the body.
            CameraFollowAnchor.WeaponHip => (sgx + sx * 0.45d - ux * 0.25d, sgy - 0.55d, sgz + sz * 0.45d - uz * 0.25d),
            _ => (px + ux * 0.45d + sx * 0.35d, py + uy * 0.45d + 0.1d, pz + uz * 0.45d + sz * 0.35d)
        };

        double dx = eyeX - x, dy = eyeY - y, dz = eyeZ - z;
        double horizontal = Math.Sqrt(dx * dx + dz * dz);
        if (horizontal < 1e-4 && Math.Abs(dy) < 1e-4) return false;
        yawDegrees = Math.Atan2(-dx, -dz) * GameMath.RAD2DEG;
        pitchDegrees = Math.Atan2(dy, horizontal) * GameMath.RAD2DEG;

        // Rule of thirds: turn towards the blade so the face sits on the far third.
        double mx = sgx + ux * reach * 0.5d - x, mz = sgz + uz * reach * 0.5d - z;
        double cross = dx * mz - dz * mx;
        if (shot != CameraFollowAnchor.WeaponDownBlade && Math.Abs(cross) > 1e-6)
            yawDegrees += Math.Sign(cross) * ThirdsYawDegrees;
        return double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z) && double.IsFinite(yawDegrees) && double.IsFinite(pitchDegrees);
    }

    /// <summary>Roll sign of the game camera; flip if the locked shot rolls the wrong way.</summary>
    private const double RollSign = 1d;

    /// <summary>
    /// Camera bolted to the weapon: placed and aimed in the weapon's own frame with no smoothing,
    /// so the weapon stays put on screen and the world moves around it.
    /// </summary>
    private static bool Locked(long entityId, Vec3d grip, Vec3d tip, Vec3d flat,
        out double x, out double y, out double z, out double yawDegrees, out double pitchDegrees, out double rollDegrees)
    {
        x = y = z = yawDegrees = pitchDegrees = rollDegrees = 0d;
        double ux = tip.X - grip.X, uy = tip.Y - grip.Y, uz = tip.Z - grip.Z;
        double length = Math.Sqrt(ux * ux + uy * uy + uz * uz);
        if (length < 0.1d) return false;
        ux /= length; uy /= length; uz /= length;
        // Make "flat" exactly perpendicular to the blade.
        double along = flat.X * ux + flat.Y * uy + flat.Z * uz;
        double fx = flat.X - ux * along, fy = flat.Y - uy * along, fz = flat.Z - uz * along;
        double flen = Math.Sqrt(fx * fx + fy * fy + fz * fz);
        if (flen < 1e-6) return false;
        fx /= flen; fy /= flen; fz /= flen;
        double reach = Math.Min(length, 1.1d);
        // Just past the tip and a little off the blade's flat side, looking back along it towards the hand.
        x = grip.X + ux * (reach + 0.35d) + fx * 0.18d;
        y = grip.Y + uy * (reach + 0.35d) + fy * 0.18d;
        z = grip.Z + uz * (reach + 0.35d) + fz * 0.18d;
        double lx = grip.X + ux * 0.2d - x, ly = grip.Y + uy * 0.2d - y, lz = grip.Z + uz * 0.2d - z;
        double horizontal = Math.Sqrt(lx * lx + lz * lz);
        if (horizontal < 1e-6 && Math.Abs(ly) < 1e-6) return false;
        double yaw = Math.Atan2(-lx, -lz), pitch = Math.Atan2(ly, horizontal);
        yawDegrees = yaw * GameMath.RAD2DEG;
        pitchDegrees = pitch * GameMath.RAD2DEG;
        // Roll so the blade's flat side keeps the same screen direction.
        double len = Math.Sqrt(lx * lx + ly * ly + lz * lz);
        double dx = lx / len, dy = ly / len, dz = lz / len;
        double rx = -dz, rz = dx, rlen = Math.Sqrt(rx * rx + rz * rz);   // camera right with no roll (horizontal)
        if (rlen < 1e-6) return double.IsFinite(x);
        rx /= rlen; rz /= rlen;
        double upX = dy * rz, upY = dx * rz - dz * rx, upZ = -dy * rx;   // screen up with no roll (forward x right)
        double ulen = Math.Sqrt(upX * upX + upY * upY + upZ * upZ);
        if (ulen > 1e-6) { upX /= ulen; upY /= ulen; upZ /= ulen; }
        // Desired up: the weapon's own "up" (across both the blade and its flat side). Its sign is
        // fixed once per entity so a level weapon starts level, and never flips mid-swing.
        double cx = uy * fz - uz * fy, cy = uz * fx - ux * fz, cz = ux * fy - uy * fx;
        if (!lockedRollSign.TryGetValue(entityId, out double sign))
        {
            sign = cy >= 0 ? 1d : -1d;
            if (lockedRollSign.Count > 256) lockedRollSign.Clear();
            lockedRollSign[entityId] = sign;
        }
        double wx = cx * sign, wy = cy * sign, wz = cz * sign;
        double wd = wx * dx + wy * dy + wz * dz;
        wx -= dx * wd; wy -= dy * wd; wz -= dz * wd;
        rollDegrees = RollSign * Math.Atan2(wx * rx + wz * rz, wx * upX + wy * upY + wz * upZ) * GameMath.RAD2DEG;
        return double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z) && double.IsFinite(rollDegrees);
    }

    /// <summary>World (model-space) point back into item space through the affine item matrix.</summary>
    private static bool TryToLocal(float[] m, double wx, double wy, double wz, out double x, out double y, out double z)
    {
        x = y = z = 0d;
        double a = m[0], b = m[4], c = m[8], d = m[1], e = m[5], f = m[9], g = m[2], hh = m[6], i = m[10];
        double det = a * (e * i - f * hh) - b * (d * i - f * g) + c * (d * hh - e * g);
        if (Math.Abs(det) < 1e-12) return false;
        double px = wx - m[12], py = wy - m[13], pz = wz - m[14];
        x = ((e * i - f * hh) * px - (b * i - c * hh) * py + (b * f - c * e) * pz) / det;
        y = (-(d * i - f * g) * px + (a * i - c * g) * py - (a * f - c * d) * pz) / det;
        z = ((d * hh - e * g) * px - (a * hh - b * g) * py + (a * e - b * d) * pz) / det;
        return true;
    }

    private static float[] Transform(float[] model, float[] anim, float x, float y, float z)
    {
        float[] combined = Mat4f.Mul(new float[16], model, anim);
        return
        [
            combined[0] * x + combined[4] * y + combined[8] * z + combined[12],
            combined[1] * x + combined[5] * y + combined[9] * z + combined[13],
            combined[2] * x + combined[6] * y + combined[10] * z + combined[14]
        ];
    }

    /// <summary>Item mesh positions (block units), thinned to at most 512 vertices, cached per item code.</summary>
    private static float[]? Mesh(ICoreClientAPI capi, ItemStack stack)
    {
        string key = stack.Collectible.Code?.ToString() ?? string.Empty;
        if (meshes.TryGetValue(key, out float[]? cached)) return cached;
        float[]? result = null;
        try
        {
            MeshData? mesh = null;
            if (stack.Class == EnumItemClass.Item && stack.Item is { } item) capi.Tesselator.TesselateItem(item, out mesh);
            else if (stack.Block is { } block) mesh = capi.TesselatorManager.GetDefaultBlockMesh(block);
            if (mesh?.xyz is { } xyz && mesh.VerticesCount > 0)
            {
                int count = mesh.VerticesCount;
                int step = Math.Max(1, count / MaxCachedVertices);
                var list = new List<float>(Math.Min(count, MaxCachedVertices) * 3);
                for (int v = 0; v < count; v += step) { list.Add(xyz[v * 3]); list.Add(xyz[v * 3 + 1]); list.Add(xyz[v * 3 + 2]); }
                result = list.ToArray();
            }
        }
        catch (Exception)
        {
            result = null;
        }
        meshes[key] = result;
        return result;
    }
}
