using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Vintagestory.API.Common;

namespace VSDirector.Rendering;

/// <summary>
/// Config switch ReviveGlow. For two in-game hours after a revive, vanilla's EntityPlayer.LightHsv
/// makes the body glow and gives off cyan light. While the switch is off, that getter reads
/// "never revived" on the client, so neither happens; held lanterns and torches still light up.
/// The stored revive time is not changed. Covers live players and replay ghosts.
/// </summary>
[HarmonyPatch(typeof(EntityPlayer), nameof(EntityPlayer.LightHsv), MethodType.Getter)]
internal static class DirectorReviveGlowPatch
{
    private static readonly MethodInfo? ReviveTimeGetter =
        AccessTools.PropertyGetter(typeof(EntityPlayer), nameof(EntityPlayer.LastReviveTotalHours));

    // Vanilla's own marker for "GlowLevel was raised by the revive glow".
    private static readonly FieldInfo? GlowActiveField = AccessTools.Field(typeof(EntityPlayer), "newSpawnGlow");

    /// <summary>Set by the mod system; the glow is shown by default.</summary>
    internal static Func<bool> Enabled { get; set; } = static () => true;

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        MethodInfo replacement = AccessTools.Method(typeof(DirectorReviveGlowPatch), nameof(ReviveTime));
        foreach (CodeInstruction instruction in instructions)
        {
            if (ReviveTimeGetter is not null && instruction.Calls(ReviveTimeGetter))
            {
                instruction.opcode = OpCodes.Call;
                instruction.operand = replacement;
            }
            yield return instruction;
        }
    }

    private static double ReviveTime(EntityPlayer player)
    {
        // Singleplayer runs the server in the same process: leave its players alone.
        if (Enabled() || player.Api?.Side != EnumAppSide.Client) return player.LastReviveTotalHours;
        // Switched off mid-glow: vanilla would leave the last glow level on the body.
        if (GlowActiveField?.GetValue(player) is true)
        {
            if (player.Properties?.Client is { } client) client.GlowLevel = 0;
            GlowActiveField.SetValue(player, false);
        }
        return double.NegativeInfinity;
    }
}
