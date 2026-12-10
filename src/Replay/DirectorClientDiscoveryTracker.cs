using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using VSDirector.Data;

namespace VSDirector.Replay;

/// <summary>
/// Auto highlights for ordinary (client) recordings: your first copper, tin and clay, the
/// first chest you open and the first trader you meet become timeline markers while you
/// record. "First" is remembered per world on this computer, recording or not.
/// </summary>
internal sealed class DirectorClientDiscoveryTracker : IDisposable
{
    private const float TraderMeetBlocks = 12f;
    private readonly ICoreClientAPI capi;
    private readonly DirectorReplayManager replay;
    private readonly long listener;
    private DirectorDiscoveryBook? book;

    public DirectorClientDiscoveryTracker(ICoreClientAPI capi, DirectorReplayManager replay)
    {
        this.capi = capi;
        this.replay = replay;
        listener = capi.Event.RegisterGameTickListener(_ => Scan(), 1000);
    }

    public void Dispose()
    {
        capi.Event.UnregisterGameTickListener(listener);
        book?.SaveIfChanged();
    }

    private void Scan()
    {
        IClientPlayer? player = capi.World?.Player;
        if (player?.Entity is not { } entity) return;
        if (book is null)
        {
            string id = capi.World.SavegameIdentifier ?? "world";
            foreach (char bad in Path.GetInvalidFileNameChars()) id = id.Replace(bad, '-');
            book = new DirectorDiscoveryBook(Path.Combine(GamePaths.DataPath, "ModData", "VSDirector", "Discoveries", "client-" + id + ".json"));
        }
        string uid = player.PlayerUID;
        if (!book.Known(uid))
        {
            book.Seed(uid, Carried(player));
            book.SaveIfChanged();
            return;
        }
        foreach (string kind in Carried(player)) Discover(uid, player.PlayerName, kind);
        if (!book.Has(uid, DirectorDiscovery.Chest))
        {
            foreach (IInventory inventory in player.InventoryManager?.OpenedInventories ?? [])
                if (inventory is not null && !IsOwn(inventory, uid) && DirectorDiscovery.IsChest(inventory.ClassName))
                {
                    Discover(uid, player.PlayerName, DirectorDiscovery.Chest);
                    break;
                }
        }
        if (!book.Has(uid, DirectorDiscovery.Trader)
            && capi.World.GetNearestEntity(entity.Pos.XYZ, TraderMeetBlocks, TraderMeetBlocks / 2,
                candidate => DirectorDiscovery.IsTrader(candidate.Code?.ToString())) is not null)
            Discover(uid, player.PlayerName, DirectorDiscovery.Trader);
        book.SaveIfChanged();
    }

    private static bool IsOwn(IInventory inventory, string uid)
        => inventory.InventoryID?.Contains(uid, StringComparison.Ordinal) == true;

    private static HashSet<string> Carried(IClientPlayer player)
    {
        var kinds = new HashSet<string>(StringComparer.Ordinal);
        foreach (string inventoryClass in new[] { GlobalConstants.hotBarInvClassName, GlobalConstants.backpackInvClassName })
        {
            IInventory? inventory = player.InventoryManager?.GetOwnInventory(inventoryClass);
            if (inventory is null) continue;
            foreach (ItemSlot slot in inventory)
                if (DirectorDiscovery.ClassifyResource(slot?.Itemstack?.Collectible?.Code?.ToString()) is { } kind) kinds.Add(kind);
        }
        return kinds;
    }

    private void Discover(string uid, string name, string kind)
    {
        if (book is null || book.Has(uid, kind)) return;
        book.TryFirst(uid, kind);
        replay.AddRecordingMarker(DirectorDiscovery.Label(kind, name));
    }
}
