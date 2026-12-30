using Vintagestory.GameContent;
using Vintagestory.API.MathTools;
using Vintagestory.API.Client;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using VSDirector.Data;
using Vintagestory.API.Common.Entities;
using VSDirector.Runtime;

namespace VSDirector.Replay;

internal static class DirectorReplayWorldRenderPatch
{
    private static readonly MethodInfo SkipSolidPrefix = AccessTools.Method(
        typeof(DirectorReplayWorldRenderPatch),
        nameof(PrefixSolid))!;
    private static readonly MethodInfo SkipLiquidPrefix = AccessTools.Method(
        typeof(DirectorReplayWorldRenderPatch),
        nameof(PrefixLiquid))!;

    internal static IReadOnlyList<MethodBase> TryPatch(Harmony harmony, ILogger logger)
    {
        List<MethodBase> patched = new();
        AddPatch(
            harmony,
            logger,
            patched,
            "Vintagestory.Client.NoObf.SystemRenderTerrain",
            "OnRenderOpaque",
            SkipSolidPrefix);
        AddPatch(
            harmony,
            logger,
            patched,
            "Vintagestory.Client.NoObf.SystemRenderTerrain",
            "OnRenderOIT",
            SkipLiquidPrefix);
        AddPatch(
            harmony,
            logger,
            patched,
            "Vintagestory.Client.NoObf.SystemRenderTerrain",
            "OnRenderAfterOIT",
            SkipLiquidPrefix);
        return patched;
    }

    private static void AddPatch(
        Harmony harmony,
        ILogger logger,
        ICollection<MethodBase> patched,
        string typeName,
        string methodName,
        MethodInfo prefix)
    {
        Type? type = AccessTools.TypeByName(typeName);
        MethodInfo? target = type is null
            ? null
            : AccessTools.Method(type, methodName, new[] { typeof(float) })
                ?? AccessTools.Method(type, methodName);
        if (target is null)
        {
            logger.Debug("VS Director: replay visual hook {0}.{1} was not found.", typeName, methodName);
            return;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(prefix) { priority = Priority.First });
        patched.Add(target);
    }

    private static bool PrefixSolid()
        => DirectorReplayVisualRuntime.Current?.World is not { } world
            || world.ShowTerrain;

    private static bool PrefixLiquid()
        => DirectorReplayVisualRuntime.Current is not { } visuals
            || visuals.World.ShowTerrain;
}

internal static class DirectorReplayVisualEffectsPatch
{
    private static readonly MethodInfo RenderNameTagsPrefix = AccessTools.Method(
        typeof(DirectorReplayVisualEffectsPatch),
        nameof(PrefixRenderNameTags))!;

    internal static IReadOnlyList<MethodBase> TryPatch(Harmony harmony, ILogger logger)
    {
        List<MethodBase> patched = new();
        Add(harmony, logger, patched, "Vintagestory.Client.NoObf.SystemRenderEntities", "OnRenderFrame2D", RenderNameTagsPrefix);
        Add(harmony, logger, patched, "Vintagestory.GameContent.EntityBehaviorNameTag", "OnRenderFrame", AccessTools.Method(typeof(DirectorReplayVisualEffectsPatch), nameof(PrefixEntityNameTag)));
        // Second prefix, after other mods' nametag prefixes (Ricochet hides tags the live
        // body cannot see): replay ghost players get their tag drawn here.
        if (AccessTools.Method(typeof(EntityBehaviorNameTag), nameof(EntityBehaviorNameTag.OnRenderFrame)) is { } nameTagRender)
            harmony.Patch(nameTagRender, prefix: new HarmonyMethod(AccessTools.Method(
                typeof(DirectorReplayGhostNameTag), nameof(DirectorReplayGhostNameTag.Prefix))) { priority = Priority.Last - 1 });
        return patched;
    }

    private static void Add(
        Harmony harmony,
        ILogger logger,
        ICollection<MethodBase> patched,
        string typeName,
        string methodName,
        MethodInfo? prefix = null,
        MethodInfo? postfix = null)
    {
        Type? type = AccessTools.TypeByName(typeName);
        MethodInfo? target = type is null ? null : AccessTools.Method(type, methodName);
        if (target is null)
        {
            logger.Debug("VS Director: replay effect hook {0}.{1} was not found.", typeName, methodName);
            return;
        }
        harmony.Patch(
            target,
            prefix is null ? null : new HarmonyMethod(prefix) { priority = Priority.First },
            postfix is null ? null : new HarmonyMethod(postfix) { priority = Priority.Last });
        patched.Add(target);
    }

    private static bool PrefixRenderNameTags()
        => DirectorReplayVisualRuntime.Current?.World.ShowNameTags != false;
    private static bool PrefixEntityNameTag(EntityBehavior __instance) => ShouldRenderNameTag(__instance.entity);
    internal static bool ShouldRenderNameTag(Entity entity)
        => PrefixRenderNameTags() && DirectorCreationRuntime.Current?.ShouldHideEntity(entity) != true
            && DirectorReplayRuntime.Manager?.IsLiveEntitySuppressed(entity) != true
            && DirectorReplayRuntime.Manager?.IsReplacedByCreation(entity.EntityId) != true
            && DirectorReplayRuntime.Manager?.ShouldRenderReplayEntity(entity.EntityId) != false;
}

/// <summary>
/// Draws nametags of replay ghost players. Vanilla skips players who are not online
/// (so recorded players in another world never get a tag) and reads the live player's
/// game mode and sneak state; mods such as Ricochet set the range to 0 when the live
/// body has no line of sight. A replay is watched from its camera, so none of that applies.
/// </summary>
internal static class DirectorReplayGhostNameTag
{
    private static readonly AccessTools.FieldRef<EntityBehaviorNameTag, LoadedTexture?> Texture =
        AccessTools.FieldRefAccess<EntityBehaviorNameTag, LoadedTexture?>("nameTagTexture");
    private static readonly AccessTools.FieldRef<EntityBehaviorNameTag, NameTagRendererDelegate?> Handler =
        AccessTools.FieldRefAccess<EntityBehaviorNameTag, NameTagRendererDelegate?>("nameTagRenderHandler");
    private static readonly MethodInfo? GetRenderer = AccessTools.Method(typeof(EntityNameTagRendererRegistry), "GetNameTagRenderer");
    private static readonly MethodInfo? NameChanged = AccessTools.Method(typeof(EntityBehaviorNameTag), "OnNameChanged");

    internal static bool Prefix(EntityBehaviorNameTag __instance)
    {
        Entity entity = __instance.entity;
        if (entity is not EntityPlayer
            || DirectorReplayRuntime.Manager?.IsReplayGhost(entity.EntityId) != true
            || entity.Api is not ICoreClientAPI capi)
            return true;
        Draw(__instance, capi);
        return false;
    }

    /// <summary>
    /// Draws the names of all visible replay players for a video export. The exporter takes
    /// its picture before the game draws nametags, so they are drawn here just ahead of it.
    /// </summary>
    internal static void DrawForExport(ICoreClientAPI capi, IEnumerable<EntityPlayer> players, Vec3d? camera)
    {
        foreach (EntityPlayer player in players)
        {
            // First-person shot: the camera is in this player's head.
            if (camera is not null
                && camera.SquareDistanceTo(player.Pos.X + player.LocalEyePos.X,
                    player.Pos.Y + player.LocalEyePos.Y, player.Pos.Z + player.LocalEyePos.Z) < 0.36d)
                continue;
            if (player.GetBehavior<EntityBehaviorNameTag>() is { } tag) Draw(tag, capi);
        }
    }

    private static void Draw(EntityBehaviorNameTag __instance, ICoreClientAPI capi)
    {
        Entity entity = __instance.entity;
        try
        {
            if (!DirectorReplayVisualEffectsPatch.ShouldRenderNameTag(entity)) return;
            if (Handler(__instance) is null)
            {
                Handler(__instance) = GetRenderer?.Invoke(capi.ModLoader.GetModSystem<EntityNameTagRendererRegistry>(), new object[] { entity })
                    as NameTagRendererDelegate;
                NameChanged?.Invoke(__instance, null);
            }
            // The game throws the texture away when the body dies; it is needed again after a respawn.
            if (Texture(__instance) is null && entity.Alive && !string.IsNullOrEmpty(__instance.DisplayName))
                NameChanged?.Invoke(__instance, null);
            if (Texture(__instance) is not { } texture || texture.TextureId == 0) return;
            if (entity.Properties.Client.Renderer is not EntityShapeRenderer shapeRenderer) return;
            if (__instance.ShowOnlyWhenTargeted && capi.World.Player.CurrentEntitySelection?.Entity != entity) return;

            IRenderAPI render = capi.Render;
            Vec3d screen = MatrixToolsd.Project(shapeRenderer.getAboveHeadPosition(capi.World.Player.Entity),
                render.PerspectiveProjectionMat, render.PerspectiveViewMat, render.FrameWidth, render.FrameHeight);
            if (screen.Z < 0) return;
            float scale = Math.Min(1f, 4f / Math.Max(1f, (float)screen.Z));
            if (scale > 0.75f) scale = 0.75f + (scale - 0.75f) / 2f;
            float x = (float)screen.X - scale * texture.Width / 2f;
            float y = render.FrameHeight - (float)screen.Y - texture.Height * Math.Max(0f, scale);
            render.Render2DTexture(texture.TextureId, x, y, scale * texture.Width, scale * texture.Height, 20f);
        }
        catch (Exception exception)
        {
            capi.Logger.VerboseDebug("VS Director: replay nametag failed: {0}", exception.Message);
        }
    }
}
