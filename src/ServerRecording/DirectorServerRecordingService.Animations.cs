using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using VSDirector.Data;

namespace VSDirector.ServerRecording;

/// <summary>
/// Counts every server-side animation start per entity. Modded weapons often restart the same
/// attack animation within one recording tick, so it never leaves the active list; without the
/// count a slice would play the first attack and then hold the last frame.
/// </summary>
internal sealed partial class DirectorServerRecordingService
{
    private static readonly ConcurrentDictionary<(long Entity, string Animation), int> animationStartCounts = new();
    private static readonly AccessTools.FieldRef<AnimationManager, Entity>? animationEntity =
        AccessTools.Field(typeof(AnimationManager), "entity") is null ? null : AccessTools.FieldRefAccess<AnimationManager, Entity>("entity");

    internal static void PatchAnimations(Harmony harmony, ILogger logger)
    {
        try
        {
            var start = AccessTools.Method(typeof(AnimationManager), nameof(AnimationManager.StartAnimation), [typeof(AnimationMetaData)]);
            if (start is null || animationEntity is null)
            {
                logger.Warning("VS Director: animation start hook unavailable; repeated attacks in server slices may hold their last frame.");
                return;
            }
            harmony.Patch(start, postfix: new HarmonyMethod(typeof(DirectorServerRecordingService), nameof(OnAnimationStarted)));
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: animation start hook failed: {0}", exception.Message);
        }
    }

    private static void OnAnimationStarted(AnimationManager __instance, AnimationMetaData animdata, bool __result)
    {
        try
        {
            if (!__result || active?.recorder is null || animdata?.Animation is null) return;
            Entity? entity = animationEntity!(__instance);
            if (entity is null || entity.World?.Side != EnumAppSide.Server) return;
            animationStartCounts.AddOrUpdate((entity.EntityId, animdata.Animation.ToLowerInvariant()), 1, (_, count) => count + 1);
        }
        catch (Exception) { }
    }

    private static int AnimationStartCount(long entityId, string animation)
        => animationStartCounts.TryGetValue((entityId, animation.ToLowerInvariant()), out int count) ? count : 0;
}
