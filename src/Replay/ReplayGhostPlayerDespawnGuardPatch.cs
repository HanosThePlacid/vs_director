using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.Client.NoObf;

namespace VSDirector.Replay;

/// <summary>
/// The client's entity system clears <c>worlddata.EntityPlayer</c> of the player whose
/// UID matches any despawned <see cref="EntityPlayer"/>. Replay actors are EntityPlayer
/// copies that carry the recorded player's UID, so when one of them is despawned, for
/// example because the server unloads the chunk it stands in while the replay camera
/// moves, the live local player loses its entity. The chunk culler and the particle
/// thread then crash on the null entity.
///
/// Only the real current entity of a player may clear that player's entity. Any other
/// EntityPlayer with the same UID is despawned without touching the player.
/// </summary>
[HarmonyPatch(typeof(ClientSystemEntities), "OnEntityDespawn")]
internal static class ReplayGhostPlayerDespawnGuardPatch
{
    private static readonly FieldInfo? GameField = AccessTools.Field(typeof(ClientSystem), "game");

    [HarmonyPrefix]
    private static bool Prefix(ClientSystemEntities __instance, Entity __0, EntityDespawnData __1)
    {
        if (__0 is not EntityPlayer despawned
            || string.IsNullOrEmpty(despawned.PlayerUID)
            || GameField?.GetValue(__instance) is not ClientMain game)
        {
            return true;
        }

        EntityPlayer? current = game.PlayerByUid(despawned.PlayerUID)?.Entity;
        if (current is null || ReferenceEquals(current, despawned))
        {
            return true;
        }

        // Same as vanilla, minus clearing the real player's entity and firing the
        // player-entity-despawn event for a player who is still there.
        __0.OnEntityDespawn(__1);
        game.RemoveEntityRenderer(__0);
        if (__0.Properties?.Client is { } client)
        {
            client.Renderer = null;
        }
        return false;
    }
}
