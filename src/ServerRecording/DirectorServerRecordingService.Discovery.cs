using Vintagestory.API.MathTools;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using VSDirector.Data;

namespace VSDirector.ServerRecording;

/// <summary>
/// First copper, tin, clay, chest and trader per player. Tracked whether or not the server
/// records (so "first" stays true), written into the recording when it does, and turned into
/// timeline markers when a slice is cut.
/// </summary>
internal sealed partial class DirectorServerRecordingService
{
    private DirectorDiscoveryBook? discoveries;
    private readonly HashSet<(int X, int Y, int Z, int Dim)> playerPlacedChests = new();
    private long discoveryListener;
    private const float TraderMeetBlocks = 12f;

    private void StartDiscoveries()
    {
        string folder = Path.Combine(GamePaths.DataPath, "ModData", "VSDirector", "Discoveries");
        discoveries = new DirectorDiscoveryBook(Path.Combine(folder, Safe(sapi.World.SavegameIdentifier) + ".json"));
        sapi.Event.DidBreakBlock += OnDidBreakBlock;
        sapi.Event.DidUseBlock += OnDidUseBlock;
        sapi.Event.DidPlaceBlock += OnDidPlaceBlock;
        discoveryListener = sapi.Event.RegisterGameTickListener(_ => ScanDiscoveries(), 2000);
    }

    private void StopDiscoveries()
    {
        sapi.Event.DidBreakBlock -= OnDidBreakBlock;
        sapi.Event.DidUseBlock -= OnDidUseBlock;
        sapi.Event.DidPlaceBlock -= OnDidPlaceBlock;
        if (discoveryListener != 0) sapi.Event.UnregisterGameTickListener(discoveryListener);
        discoveries?.SaveIfChanged();
    }

    private static string Safe(string name)
    {
        foreach (char bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '-');
        return name;
    }

    private void OnDidBreakBlock(IServerPlayer player, int oldBlockId, BlockSelection selection)
    {
        string? code = sapi.World.GetBlock(oldBlockId)?.Code?.ToString();
        if (DirectorDiscovery.ClassifyResource(code) is { } kind) Discover(player, kind, selection.Position);
        else if (code is not null && code.Contains("lootvessel", StringComparison.Ordinal)) Discover(player, DirectorDiscovery.Chest, selection.Position);
    }

    private void OnDidUseBlock(IServerPlayer player, BlockSelection selection)
    {
        BlockPos pos = selection.Position;
        string? code = sapi.World.BlockAccessor.GetBlock(pos)?.Code?.ToString();
        if (!DirectorDiscovery.IsChest(code)) return;
        // A chest someone placed this session is not a find.
        if (playerPlacedChests.Contains((pos.X, pos.Y, pos.Z, pos.dimension))) return;
        Discover(player, DirectorDiscovery.Chest, pos);
    }

    private void OnDidPlaceBlock(IServerPlayer player, int oldBlockId, BlockSelection selection, ItemStack stack)
    {
        if (!DirectorDiscovery.IsChest(stack?.Collectible?.Code?.ToString())) return;
        BlockPos pos = selection.Position;
        if (playerPlacedChests.Count < 100_000) playerPlacedChests.Add((pos.X, pos.Y, pos.Z, pos.dimension));
    }

    /// <summary>Items that reach the inventory any way (panning, loot, trade) and traders nearby.</summary>
    private void ScanDiscoveries()
    {
        if (discoveries is null) return;
        foreach (IServerPlayer player in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
        {
            if (player.Entity is not { } entity || player.ConnectionState != EnumClientState.Playing) continue;
            string uid = player.PlayerUID;
            if (!discoveries.Known(uid))
            {
                discoveries.Seed(uid, CarriedKinds(player));
                continue;
            }
            bool needsItems = !discoveries.Has(uid, DirectorDiscovery.Copper) || !discoveries.Has(uid, DirectorDiscovery.Tin)
                || !discoveries.Has(uid, DirectorDiscovery.Clay);
            if (needsItems)
            {
                foreach (string inventoryClass in new[] { GlobalConstants.hotBarInvClassName, GlobalConstants.backpackInvClassName })
                {
                    IInventory? inventory = player.InventoryManager?.GetOwnInventory(inventoryClass);
                    if (inventory is null) continue;
                    foreach (ItemSlot slot in inventory)
                        if (DirectorDiscovery.ClassifyResource(slot?.Itemstack?.Collectible?.Code?.ToString()) is { } kind)
                            Discover(player, kind, entity.Pos.AsBlockPos);
                }
            }
            if (!discoveries.Has(uid, DirectorDiscovery.Trader))
            {
                Entity? trader = sapi.World.GetNearestEntity(entity.Pos.XYZ, TraderMeetBlocks, TraderMeetBlocks / 2,
                    candidate => DirectorDiscovery.IsTrader(candidate.Code?.ToString()));
                if (trader is not null) Discover(player, DirectorDiscovery.Trader, trader.Pos.AsBlockPos);
            }
        }
        discoveries.SaveIfChanged();
    }

    private static IEnumerable<string> CarriedKinds(IServerPlayer player)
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

    private void Discover(IServerPlayer player, string kind, BlockPos at)
    {
        if (discoveries is not null && !discoveries.Known(player.PlayerUID)) discoveries.Seed(player.PlayerUID, CarriedKinds(player));
        if (discoveries is null || !discoveries.TryFirst(player.PlayerUID, kind)) return;
        sapi.Logger.Notification("VS Director: {0} {1}", player.PlayerName, DirectorDiscovery.Label(kind, string.Empty));
        recorder?.AddDiscovery(new DirectorServerCaptureDiscovery
        {
            TimeSeconds = clock.Elapsed.TotalSeconds,
            PlayerUid = player.PlayerUID,
            PlayerName = player.PlayerName,
            Kind = kind,
            X = at.X + 0.5, Y = at.Y, Z = at.Z + 0.5,
            Dimension = at.dimension
        });
    }
}
