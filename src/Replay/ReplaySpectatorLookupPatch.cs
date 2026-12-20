using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace VSDirector.Replay;

/// <summary>
/// EntityShapeRenderer.BeforeRender looks the player up by PlayerUID and skips the body and name
/// tag when that player is in spectator mode. A replay copy of a player who is online right now
/// resolves to the live player, so whoever is spectating today vanished from every old replay.
/// Replay copies (negative entity ids) ignore the live game mode; View > World hides by the
/// recorded one.
/// </summary>
internal static class ReplaySpectatorLookupPatch
{
    private static AccessTools.FieldRef<EntityShapeRenderer, bool>? isSpectator;

    internal static void TryPatch(Harmony harmony, ILogger logger)
    {
        try
        {
            var target = AccessTools.Method(typeof(EntityShapeRenderer), nameof(EntityShapeRenderer.BeforeRender));
            if (target is null) return;
            isSpectator = AccessTools.FieldRefAccess<EntityShapeRenderer, bool>("isSpectator");
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(ReplaySpectatorLookupPatch), nameof(Postfix)));
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: replay spectator lookup patch failed: {0}", exception.Message);
        }
    }

    private static void Postfix(EntityShapeRenderer __instance)
    {
        if (isSpectator is null || __instance.entity is not EntityPlayer player || player.EntityId >= 0) return;
        isSpectator(__instance) = false;
    }
}
