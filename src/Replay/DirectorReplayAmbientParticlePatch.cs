using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace VSDirector.Replay;

/// <summary>
/// Block ambient particles (torch/fire smoke, candle flames, waterfall mist,
/// chimney smoke ...) come from vanilla SystemClientTickingBlocks, which ticks
/// every emitter block within 37 blocks of the player on the async particle
/// thread. They depend only on terrain, which a replay already stores, so
/// recordings with AmbientCaptureVersion 1 skip them and playback lets the game
/// spawn them live, with the emitter scan centred on the replay camera.
/// </summary>
internal static class DirectorReplayAmbientParticlePatch
{
    private const double RescanIntervalSeconds = 5d;

    [ThreadStatic]
    private static int spawnScopeDepth;

    private static FieldInfo? currentPosField;
    private static FieldInfo? shouldStartScanningField;
    private static FieldInfo? shouldStartScanningLockField;
    private static object? tickingSystem;
    private static Vec3i? overrideCenter;
    private static double lastRescanSeconds = double.NegativeInfinity;

    /// <summary>True on the async particle thread while vanilla ticks block emitters.</summary>
    internal static bool IsAmbientParticleSpawnScope => spawnScopeDepth > 0;

    /// <summary>Set by playback for replays whose ambient particles were not stored.</summary>
    internal static volatile bool LiveAmbientDuringPlayback;

    internal static bool AllowsLiveParticleSpawns => spawnScopeDepth > 0 && LiveAmbientDuringPlayback;

    internal static void TryPatch(Harmony harmony, ILogger logger)
    {
        Type type = typeof(SystemClientTickingBlocks);
        MethodInfo? tick = AccessTools.Method(type, "onOffThreadParticleTick");
        currentPosField = AccessTools.Field(type, "currentPlayerPosDiv8");
        shouldStartScanningField = AccessTools.Field(type, "shouldStartScanning");
        shouldStartScanningLockField = AccessTools.Field(type, "shouldStartScanningLock");
        if (tick is null)
        {
            logger.Warning("VS Director: SystemClientTickingBlocks.onOffThreadParticleTick not found; block ambient particles stay recorded.");
            return;
        }
        harmony.Patch(
            tick,
            prefix: new HarmonyMethod(AccessTools.Method(typeof(DirectorReplayAmbientParticlePatch), nameof(Prefix))) { priority = Priority.First },
            finalizer: new HarmonyMethod(AccessTools.Method(typeof(DirectorReplayAmbientParticlePatch), nameof(Finalizer))) { priority = Priority.Last });
    }

    /// <summary>True when ambient particles can be regenerated, so recording may skip them.</summary>
    internal static bool IsAvailable => currentPosField is not null;

    private static void Prefix(object __instance, out bool __state)
    {
        tickingSystem ??= __instance;
        __state = true;
        spawnScopeDepth++;
    }

    private static Exception? Finalizer(bool __state, Exception? __exception)
    {
        if (__state && spawnScopeDepth > 0) spawnScopeDepth--;
        return __exception;
    }

    /// <summary>
    /// Main thread, every playback frame: keep the emitter scan around the
    /// replay camera instead of the (possibly far away) local player.
    /// </summary>
    internal static void FollowCamera(ClientMain game, double nowSeconds)
    {
        if (!LiveAmbientDuringPlayback || game.MainCamera?.CameraEyePos is not { } eye) return;
        Vec3i center = new((int)Math.Floor(eye.X) / 8, (int)Math.Floor(eye.Y) / 8, (int)Math.Floor(eye.Z) / 8);
        bool moved = overrideCenter is null
            || overrideCenter.X != center.X || overrideCenter.Y != center.Y || overrideCenter.Z != center.Z;
        // Replay block changes may not reach the scanner's block-changed hook, so rescan now and then.
        if (!moved && nowSeconds - lastRescanSeconds < RescanIntervalSeconds) return;
        if (TrySetCenter(center))
        {
            overrideCenter = center;
            lastRescanSeconds = nowSeconds;
        }
    }

    /// <summary>Playback ended: hand the scan back to the local player.</summary>
    internal static void Release(ClientMain game)
    {
        LiveAmbientDuringPlayback = false;
        if (overrideCenter is null) return;
        overrideCenter = null;
        lastRescanSeconds = double.NegativeInfinity;
        if (game.EntityPlayer?.Pos is { } pos)
        {
            TrySetCenter(new Vec3i((int)pos.X / 8, (int)pos.Y / 8, (int)pos.Z / 8));
        }
    }

    private static bool TrySetCenter(Vec3i center)
    {
        object? system = tickingSystem;
        if (system is null || currentPosField is null || shouldStartScanningField is null) return false;
        object sync = shouldStartScanningLockField?.GetValue(system) ?? system;
        lock (sync)
        {
            currentPosField.SetValue(system, center);
            shouldStartScanningField.SetValue(system, true);
        }
        return true;
    }
}
