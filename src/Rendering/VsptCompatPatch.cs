using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;
using VSDirector.Replay;
using Vintagestory.API.Common.Entities;

namespace VSDirector.Rendering;

/// <summary>
/// VSPT (path tracing, modid "vspt") compatibility.
///
/// 1. GUI: VSPT captures the Ortho stage into its own GUI layer, but drops that layer whenever
///    ICoreClientAPI.HideGuis is true (= !ShouldRender2DOverlays). VS Director's "Hide HUD"
///    clears ShouldRender2DOverlays and keeps its own windows (and VSImGui) drawing through
///    filters, so under VSPT the Director UI vanished. While Director keeps the interface
///    drawing, report HideGuis = false; the game HUD stays hidden by Director's own filters.
///
/// 2. Own body: VS Director's free camera keeps the camera mode first person. VSPT's entity
///    pass then adds a first-person copy of the local player at the camera, next to the real
///    body. While Director draws the local player third person, run that pass with a
///    third-person camera mode override so VSPT poses the body once, where it stands.
/// </summary>
internal static class VsptCompatPatch
{
    [ThreadStatic]
    private static bool overriding;

    [ThreadStatic]
    private static EnumCameraMode? savedOverride;

    private static ICoreClientAPI? capi;

    internal static void TryPatch(Harmony harmony, ICoreClientAPI api)
    {
        if (!api.ModLoader.IsModEnabled("vspt")) return;
        capi = api;
        ILogger logger = api.Logger;
        try
        {
            var hideGuis = AccessTools.PropertyGetter(typeof(ClientCoreAPI), nameof(ClientCoreAPI.HideGuis));
            if (hideGuis is not null)
            {
                harmony.Patch(hideGuis, postfix: new HarmonyMethod(typeof(VsptCompatPatch), nameof(HideGuisPostfix)));
            }
            var frame = AccessTools.Method("VsRtx.Scene.EntityLink:Frame");
            if (frame is not null)
            {
                harmony.Patch(frame,
                    prefix: new HarmonyMethod(typeof(VsptCompatPatch), nameof(FramePrefix)),
                    finalizer: new HarmonyMethod(typeof(VsptCompatPatch), nameof(FrameFinalizer)));
            }
            logger.Notification("VS Director: VSPT compatibility on (GUI layer {0}, own body {1}).",
                hideGuis is not null ? "patched" : "missing", frame is not null ? "patched" : "missing");
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: VSPT compatibility patch failed: {0}", exception.Message);
        }
    }

    private static void HideGuisPostfix(ClientCoreAPI __instance, ref bool __result)
    {
        try
        {
            if (__result && __instance.World is ClientMain game
                && DirectorWorkspaceViewportRuntime.KeepsInterfaceDrawing(game))
            {
                __result = false;
            }
        }
        catch
        {
            // Never throw from a render-path patch.
        }
    }

    private static void FramePrefix()
    {
        overriding = false;
        try
        {
            if (capi?.World?.Player is not ClientPlayer capiPlayer) return;
            if (capiPlayer.Entity is not EntityPlayer self
                || !ReplayPlayerRenderMode.UseThirdPerson(self)
                || capiPlayer.CameraMode != EnumCameraMode.FirstPerson) return;
            savedOverride = capiPlayer.OverrideCameraMode;
            capiPlayer.OverrideCameraMode = EnumCameraMode.ThirdPerson;
            overriding = true;
        }
        catch
        {
            overriding = false;
        }
    }

    private static Exception? FrameFinalizer(Exception? __exception)
    {
        if (overriding)
        {
            overriding = false;
            try
            {
                if (capi?.World?.Player is ClientPlayer player)
                {
                    player.OverrideCameraMode = savedOverride;
                }
            }
            catch
            {
            }
            savedOverride = null;
        }
        return __exception;
    }
}
