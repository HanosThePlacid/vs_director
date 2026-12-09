using HarmonyLib;
using Vintagestory.Client.NoObf;
using VSDirector.Data;

namespace VSDirector.Replay;

/// <summary>
/// Last line of defense for "watching a replay never changes the real world":
/// while an ordinary replay is loaded, world-changing client packets (block
/// break/place, hand use, inventory moves, entity and block-entity packets)
/// are not sent. Movement, chat and mod channels still go through.
/// </summary>
[HarmonyPatch(typeof(ClientMain), nameof(ClientMain.SendPacketClient))]
internal static class DirectorReplayWorldSafetyPatch
{
    private static long dropped;
    private static long lastLogMs;

    internal static long DroppedPackets => Interlocked.Read(ref dropped);

    internal static bool ReplayActive
    {
        get
        {
            DirectorReplayManager? manager = DirectorReplayRuntime.OrdinaryManager;
            return manager is not null && (manager.IsPlaying || manager.IsLoading);
        }
    }

    [HarmonyPrefix]
    private static bool Prefix(ClientMain __instance, Packet_Client packetClient)
    {
        if (packetClient is null) return true;
        bool active;
        try
        {
            active = ReplayActive;
        }
        catch
        {
            return true;
        }
        if (!DirectorReplayWorldSafety.ShouldDrop(packetClient.Id, active)) return true;

        long total = Interlocked.Increment(ref dropped);
        long now = Environment.TickCount64;
        if (now - lastLogMs > 5000)
        {
            lastLogMs = now;
            __instance.Logger?.Notification(
                $"[VS Director] Replay is playing: blocked world-changing packet id {packetClient.Id} ({total} so far).");
        }
        return false;
    }
}
