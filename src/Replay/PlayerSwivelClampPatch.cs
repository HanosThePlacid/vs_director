using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace VSDirector.Replay;

/// <summary>
/// Vanilla EntityPlayerShapeRenderer.determineSidewaysSwivel decays the swivel with
/// <c>nowSwivelRad *= Math.Min(0.99, 1 - 6 * dt)</c> after clamping it to +-0.3. A frame step
/// over 1/3 s (replay seek / catch-up / speed change / export, rarely drawn far actors) makes that
/// factor below -1, so the angle flips and grows every frame: replay players leaned 20-70 degrees
/// or were drawn upside down (invisible). Clamp dt going in and the angle coming out.
/// </summary>
internal static class PlayerSwivelClampPatch
{
    private static AccessTools.FieldRef<EntityPlayerShapeRenderer, float>? swivel;

    internal static void TryPatch(Harmony harmony, ILogger logger)
    {
        try
        {
            var target = AccessTools.Method(typeof(EntityPlayerShapeRenderer), "determineSidewaysSwivel");
            if (target is null) return;
            swivel = AccessTools.FieldRefAccess<EntityPlayerShapeRenderer, float>("nowSwivelRad");
            harmony.Patch(target,
                prefix: new HarmonyMethod(typeof(PlayerSwivelClampPatch), nameof(Prefix)),
                postfix: new HarmonyMethod(typeof(PlayerSwivelClampPatch), nameof(Postfix)));
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: player swivel clamp patch failed: {0}", exception.Message);
        }
    }

    private static void Prefix(ref float dt)
    {
        if (!float.IsFinite(dt) || dt < 0f) dt = 0f;
        else if (dt > 0.1f) dt = 0.1f;
    }

    private static void Postfix(EntityPlayerShapeRenderer __instance)
    {
        if (swivel is null) return;
        ref float angle = ref swivel(__instance);
        if (!float.IsFinite(angle)) angle = 0f;
        else if (angle > 0.3f) angle = 0.3f;
        else if (angle < -0.3f) angle = -0.3f;
        if (__instance.entity is EntityAgent agent) agent.sidewaysSwivelAngle = angle;
    }
}
