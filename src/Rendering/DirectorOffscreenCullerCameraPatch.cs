using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace VSDirector.Rendering;

/// <summary>
/// The native occlusion culler runs on a background thread and reads the
/// player's CameraPos. An offscreen (OBS) view moves CameraPos to its own
/// camera while it renders, so a culler pass that lands in that window marked
/// visibility from the offscreen camera: chunks around the real player were
/// hidden until the next pass, and the main window flickered whenever the
/// offscreen camera was far away. The culler now reads the main camera
/// position saved before the offscreen view moved it.
/// </summary>
internal static class DirectorOffscreenCullerCamera
{
    private static volatile Vec3d? mainCameraPosition;

    /// <summary>Called on the render thread before CameraPos is moved to an offscreen camera.</summary>
    internal static void Begin(Vec3d mainCamera) => mainCameraPosition = mainCamera.Clone();

    /// <summary>Called after CameraPos is restored.</summary>
    internal static void End() => mainCameraPosition = null;

    internal static Vec3d Resolve(Vec3d live) => mainCameraPosition ?? live;
}

[HarmonyPatch(typeof(ChunkCuller), nameof(ChunkCuller.CullInvisibleChunks))]
internal static class DirectorOffscreenCullerCameraPatch
{
    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo resolve = AccessTools.Method(typeof(DirectorOffscreenCullerCamera), nameof(DirectorOffscreenCullerCamera.Resolve));
        foreach (CodeInstruction instruction in instructions)
        {
            yield return instruction;
            bool readsCameraPos =
                (instruction.opcode == OpCodes.Ldfld && instruction.operand is FieldInfo { Name: "CameraPos" } field
                    && field.FieldType == typeof(Vec3d))
                || ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt)
                    && instruction.operand is MethodInfo { Name: "get_CameraPos", ReturnType: var type } && type == typeof(Vec3d));
            if (readsCameraPos)
                yield return new CodeInstruction(OpCodes.Call, resolve);
        }
    }
}
