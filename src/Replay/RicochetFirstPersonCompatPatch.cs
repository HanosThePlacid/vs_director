using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.GameContent;

namespace VSDirector.Replay;

/// <summary>
/// Ricochet (0.29+) bends the local player's model for its first-person gun effects (lowered
/// gun, kick, sway, sight alignment) whenever the player's camera is first person. When VS
/// Director draws that player whole from another camera (free/unlocked camera, replay that
/// reuses the live player, offscreen/export), those rotations tilt the full body: leaning,
/// or lying on the ground. Skip them while VS Director draws the player in third person.
/// </summary>
internal static class RicochetFirstPersonCompatPatch
{
    internal static void TryPatch(Harmony harmony, ILogger logger)
    {
        var target = AccessTools.Method("Ricochet.Weapons.ShootingSystem:afterLoadModelMatrix");
        if (target is null) return; // Ricochet not loaded, or a version without these effects.
        try
        {
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(RicochetFirstPersonCompatPatch), nameof(Prefix)));
            logger.Notification("VS Director: Ricochet first-person model effects skipped while VS Director draws the player in third person.");
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: Ricochet first-person compatibility patch failed: {0}", exception.Message);
        }
    }

    // The target is static and its first parameter is itself named "__instance", which Harmony
    // would bind to the (null) instance: read the renderer from the arguments instead. Never throw
    // here: an exception in a render patch crashes the game.
    private static bool Prefix(object[] __args)
    {
        try
        {
            return __args.Length == 0 || __args[0] is not EntityPlayerShapeRenderer renderer
                || renderer.entity is not EntityPlayer player || !ReplayPlayerRenderMode.UseThirdPerson(player);
        }
        catch
        {
            return true;
        }
    }
}
