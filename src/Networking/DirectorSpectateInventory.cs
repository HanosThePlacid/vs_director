using ProtoBuf;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace VSDirector.Networking;

/// <summary>Spectator asks for a player's inventory; empty uid stops.</summary>
[ProtoContract]
public sealed class DirectorSpectateInventoryRequest
{
    [ProtoMember(1)] public string TargetPlayerUid = string.Empty;
}

[ProtoContract]
public sealed class DirectorSpectateInventorySlot
{
    /// <summary>ItemStack.ToBytes(); empty for an empty slot.</summary>
    [ProtoMember(1)] public byte[] Stack = Array.Empty<byte>();
}

/// <summary>Read-only copy of a player's hotbar and backpack for live spectating.</summary>
[ProtoContract]
public sealed class DirectorSpectateInventorySnapshot
{
    [ProtoMember(1)] public string TargetPlayerUid = string.Empty;
    [ProtoMember(2)] public int ActiveHotbarSlot;
    [ProtoMember(3)] public List<DirectorSpectateInventorySlot> Hotbar = new();
    [ProtoMember(4)] public List<DirectorSpectateInventorySlot> Backpack = new();
    [ProtoMember(5)] public string Error = string.Empty;
}

/// <summary>
/// Sends a spectated player's hotbar and backpack to spectators with the
/// SpectateInventory permission, four times a second while it changes. The
/// spectator only receives copies: nothing they do can touch the real items.
/// </summary>
internal sealed class DirectorSpectateInventoryServer : IDisposable
{
    private const int IntervalMs = 250;
    private readonly ICoreServerAPI sapi;
    private readonly IServerNetworkChannel channel;
    private readonly DirectorPermissionServer permissions;
    private readonly Dictionary<string, (string Target, int Hash)> watchers = new(StringComparer.Ordinal);
    private readonly long listener;

    public DirectorSpectateInventoryServer(ICoreServerAPI sapi, DirectorPermissionServer permissions)
    {
        this.sapi = sapi;
        this.permissions = permissions;
        channel = sapi.Network.GetChannel(DirectorNetwork.ChannelName)
            .SetMessageHandler<DirectorSpectateInventoryRequest>(OnRequest);
        listener = sapi.Event.RegisterGameTickListener(_ => Tick(), IntervalMs);
        sapi.Event.PlayerDisconnect += OnDisconnect;
    }

    public void Dispose()
    {
        sapi.Event.UnregisterGameTickListener(listener);
        sapi.Event.PlayerDisconnect -= OnDisconnect;
    }

    private void OnDisconnect(IServerPlayer player) => watchers.Remove(player.PlayerUID);

    private void OnRequest(IServerPlayer player, DirectorSpectateInventoryRequest request)
    {
        string target = request.TargetPlayerUid?.Trim() ?? string.Empty;
        if (target.Length == 0) { watchers.Remove(player.PlayerUID); return; }
        if (!permissions.Has(player, DirectorPermission.SpectateInventory))
        {
            channel.SendPacket(new DirectorSpectateInventorySnapshot { TargetPlayerUid = target, Error = "permission" }, player);
            return;
        }
        watchers[player.PlayerUID] = (target, 0);
        Send(player, target, force: true);
    }

    private void Tick()
    {
        foreach (string uid in watchers.Keys.ToList())
        {
            if (sapi.World.PlayerByUid(uid) is not IServerPlayer watcher || watcher.ConnectionState != EnumClientState.Playing
                || !permissions.Has(watcher, DirectorPermission.SpectateInventory))
            {
                watchers.Remove(uid);
                continue;
            }
            Send(watcher, watchers[uid].Target, force: false);
        }
    }

    private void Send(IServerPlayer watcher, string targetUid, bool force)
    {
        if (sapi.World.PlayerByUid(targetUid) is not IServerPlayer target || target.InventoryManager is null) return;
        var snapshot = new DirectorSpectateInventorySnapshot
        {
            TargetPlayerUid = targetUid,
            ActiveHotbarSlot = target.InventoryManager.ActiveHotbarSlotNumber,
            Hotbar = Slots(target.InventoryManager.GetHotbarInventory()),
            Backpack = Slots(target.InventoryManager.GetOwnInventory(GlobalConstants.backpackInvClassName)),
        };
        int hash = snapshot.ActiveHotbarSlot;
        foreach (var slot in snapshot.Hotbar.Concat(snapshot.Backpack))
            hash = HashCode.Combine(hash, slot.Stack.Length, slot.Stack.Length > 0 ? Fnv(slot.Stack) : 0);
        if (!force && watchers.TryGetValue(watcher.PlayerUID, out var state) && state.Hash == hash) return;
        watchers[watcher.PlayerUID] = (targetUid, hash);
        channel.SendPacket(snapshot, watcher);
    }

    private static List<DirectorSpectateInventorySlot> Slots(IInventory? inventory)
    {
        var slots = new List<DirectorSpectateInventorySlot>();
        if (inventory is null) return slots;
        for (int i = 0; i < inventory.Count; i++)
        {
            ItemStack? stack = inventory[i]?.Itemstack;
            slots.Add(new DirectorSpectateInventorySlot { Stack = stack is null ? Array.Empty<byte>() : stack.ToBytes() });
        }
        return slots;
    }

    private static int Fnv(byte[] data)
    {
        unchecked
        {
            int hash = (int)2166136261;
            foreach (byte value in data) hash = (hash ^ value) * 16777619;
            return hash;
        }
    }
}
