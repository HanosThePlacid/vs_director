using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using VSDirector.Data;
using VSDirector.Runtime;

namespace VSDirector.Replay;

/// <summary>
/// Vanilla uploads tessellated chunk meshes nearest the real player's body first
/// (TesselatedChunk.RecalcPriority), with a per-frame vertex budget. While a replay
/// plays with a detached camera, the body can be far away, so terrain far from the
/// camera appeared before terrain next to it. Rank by distance to the replay camera.
/// </summary>
internal static class ReplayMeshUploadPriorityPatch
{
    internal static void TryPatch(Harmony harmony, ILogger logger)
    {
        try
        {
            Type? type = AccessTools.TypeByName("Vintagestory.Client.NoObf.TesselatedChunk");
            MethodInfo? target = type is null ? null : AccessTools.Method(type, "RecalcPriority");
            if (target is null)
            {
                logger.Debug("VS Director: mesh upload priority hook not found.");
                return;
            }
            harmony.Patch(target, prefix: new HarmonyMethod(AccessTools.Method(typeof(ReplayMeshUploadPriorityPatch), nameof(Prefix))));
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: mesh upload priority patch failed: {0}", exception.Message);
        }
    }

    private static bool Prefix(ref int ___priority, int ___positionX, int ___positionYAndDimension, int ___positionZ)
    {
        if (DirectorReplayRuntime.Manager is not { IsWorldPlaybackActive: true, CurrentTerrainFocus: { } focus })
            return true;
        // Ring by ring from the recording player (way ahead counts nearer); higher chunks slightly first (surface).
        double rings = Math.Floor(focus.RingDistance((___positionX + 16) / 32d, (___positionZ + 16) / 32d));
        ___priority = (int)Math.Min(int.MaxValue / 2, rings * 3200) - (___positionYAndDimension % 32768) / 32;
        return false;
    }
}
