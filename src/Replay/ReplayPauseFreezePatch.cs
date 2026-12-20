using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;
using VSDirector.Runtime;

namespace VSDirector.Replay;

/// <summary>
/// While replay playback is paused: foliage, water and fog waves stop (shader counters frozen),
/// ambient particles stop spawning and moving (the off-thread particle tick is skipped, the
/// main-thread pools advance by zero time). Particles already alive stay where they are.
/// </summary>
internal static class ReplayPauseFreezePatch
{
    private static bool Paused => DirectorReplayRuntime.Manager is { IsPlaying: true, IsPaused: true, IsLoading: false };

    // The particle tick runs on the async particle thread. Reading replay state there raced the
    // main thread (HashSet modified while enumerated, crashed the game), so it uses the value the
    // main thread last computed.
    private static volatile bool pausedOnMainThread;

    internal static void TryPatch(Harmony harmony, ILogger logger)
    {
        Patch(harmony, logger, AccessTools.Method(typeof(DefaultShaderUniforms), nameof(DefaultShaderUniforms.Update)), nameof(ZeroDeltaPrefix));
        Patch(harmony, logger, AccessTools.Method(typeof(SystemRenderParticles), nameof(SystemRenderParticles.OnSeperateThreadGameTick)), nameof(SkipWhilePausedPrefix));
        Patch(harmony, logger, AccessTools.Method(typeof(SystemRenderParticles), "Render"), nameof(ZeroDtPrefix));
    }

    private static void Patch(Harmony harmony, ILogger logger, System.Reflection.MethodInfo? target, string prefix)
    {
        try
        {
            if (target is null) { logger.Debug("VS Director: pause freeze hook {0} not found.", prefix); return; }
            harmony.Patch(target, prefix: new HarmonyMethod(AccessTools.Method(typeof(ReplayPauseFreezePatch), prefix)));
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: pause freeze patch {0} failed: {1}", prefix, exception.Message);
        }
    }

    private static void ZeroDeltaPrefix(ref float dt)
    {
        pausedOnMainThread = Paused;
        if (pausedOnMainThread) dt = 0f;
    }

    private static void ZeroDtPrefix(ref float dt) { if (Paused) dt = 0f; }

    private static bool SkipWhilePausedPrefix() => !pausedOnMainThread;
}
