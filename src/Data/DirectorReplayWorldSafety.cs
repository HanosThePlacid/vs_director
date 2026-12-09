namespace VSDirector.Data;

/// <summary>
/// Decides which outgoing client packets may change the real world. While a
/// replay plays, the client world holds replay blocks and ghosts; a click,
/// inventory move or block-entity packet sent then would act on the real
/// server world at the replay's positions. Those packets are dropped.
/// </summary>
public static class DirectorReplayWorldSafety
{
    // Values of the game's Packet_ClientIdEnum.
    public const int BlockPlaceOrBreak = 3;
    public const int ActivateInventorySlot = 7;
    public const int MoveItemstack = 8;
    public const int FlipItemstacks = 9;
    public const int CreateItemstack = 10;
    public const int EntityInteraction = 17;
    public const int BlockEntityPacket = 22;
    public const int HandInteraction = 25;
    public const int SetToolMode = 27;
    public const int BlockDamage = 28;
    public const int EntityPacket = 31;

    private static readonly HashSet<int> WorldChangingIds = new()
    {
        BlockPlaceOrBreak,
        ActivateInventorySlot,
        MoveItemstack,
        FlipItemstacks,
        CreateItemstack,
        EntityInteraction,
        BlockEntityPacket,
        HandInteraction,
        SetToolMode,
        BlockDamage,
        EntityPacket
    };

    public static bool IsWorldChanging(int packetId) => WorldChangingIds.Contains(packetId);

    /// <summary>True when the packet must not leave the client.</summary>
    public static bool ShouldDrop(int packetId, bool replayActive)
        => replayActive && IsWorldChanging(packetId);
}
