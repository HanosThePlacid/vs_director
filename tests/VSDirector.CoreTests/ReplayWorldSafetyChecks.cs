using VSDirector.Data;

/// <summary>
/// Watching a replay must never change the real world: world-changing client
/// packets are dropped only while a replay is active.
/// </summary>
internal static class ReplayWorldSafetyChecks
{
    internal static void Run()
    {
        int[] blocked = [3, 7, 8, 9, 10, 17, 22, 25, 27, 28, 31];
        foreach (int id in blocked)
        {
            Expect(DirectorReplayWorldSafety.ShouldDrop(id, replayActive: true), $"packet {id} dropped during replay");
            Expect(!DirectorReplayWorldSafety.ShouldDrop(id, replayActive: false), $"packet {id} passes without replay");
        }
        // Ping, chat, movement keys, mod channels, inventory open/close, UDP.
        foreach (int id in new[] { 1, 2, 4, 13, 14, 21, 23, 26, 29, 30, 32, 34, 35 })
        {
            Expect(!DirectorReplayWorldSafety.ShouldDrop(id, replayActive: true), $"packet {id} keeps flowing during replay");
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
