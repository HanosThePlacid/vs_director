using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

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

    /// <summary>Camera at the tip (pushed out by <paramref name="outward"/>), looking back down the shaft at the grip.</summary>
    public static bool TryResolve(ICoreClientAPI capi, Entity target, double outward,
        out double x, out double y, out double z, out double yawDegrees, out double pitchDegrees)
    {
        x = y = z = yawDegrees = pitchDegrees = 0d;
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
            float bestDistance = -1f;
            float tx = 0f, ty = 0f, tz = 0f;
            float[] values = matrix.Values;
            for (int i = 0; i + 2 < vertices.Length; i += 3)
            {
                float vx = vertices[i], vy = vertices[i + 1], vz = vertices[i + 2];
                float wx = values[0] * vx + values[4] * vy + values[8] * vz + values[12];
                float wy = values[1] * vx + values[5] * vy + values[9] * vz + values[13];
                float wz = values[2] * vx + values[6] * vy + values[10] * vz + values[14];
                float d = (wx - hand[0]) * (wx - hand[0]) + (wy - hand[1]) * (wy - hand[1]) + (wz - hand[2]) * (wz - hand[2]);
                if (d > bestDistance) { bestDistance = d; tx = wx; ty = wy; tz = wz; }
            }
            if (bestDistance < 0.01f) return false;

            // ModelMat was just rebuilt relative to the current camera position.
            Vec3d camera = capi.World.Player.Entity.CameraPos;
            // The matrix works in internal Y (dimension * 32768 + y); follow poses use local Y.
            double baseX = camera.X, baseY = camera.Y - target.Pos.Dimension * 32768d, baseZ = camera.Z;
            double length = Math.Sqrt(bestDistance);
            double ox = (tx - hand[0]) / length, oy = (ty - hand[1]) / length, oz = (tz - hand[2]) / length;
            x = baseX + tx + ox * outward;
            y = baseY + ty + oy * outward;
            z = baseZ + tz + oz * outward;
            // Look from the tip back at the middle of the shaft.
            double mx = baseX + (tx + hand[0]) / 2d, my = baseY + (ty + hand[1]) / 2d, mz = baseZ + (tz + hand[2]) / 2d;
            double dx = mx - x, dy = my - y, dz = mz - z;
            double horizontal = Math.Sqrt(dx * dx + dz * dz);
            yawDegrees = Math.Atan2(-dx, -dz) * GameMath.RAD2DEG;
            pitchDegrees = Math.Atan2(dy, horizontal) * GameMath.RAD2DEG;
            return double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
        }
        catch (Exception)
        {
            return false;
        }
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
