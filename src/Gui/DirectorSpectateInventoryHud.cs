using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using VSDirector.Networking;

namespace VSDirector.Gui;

/// <summary>
/// Read-only view of a live-spectated player's hotbar (always) and backpack
/// (toggle). Draws item copies sent by the server; it takes no input at all,
/// so nothing here can move, use or drop the real items.
/// </summary>
internal sealed class DirectorSpectateInventoryHud : HudElement
{
    private readonly IClientNetworkChannel channel;
    private string targetUid = string.Empty;
    private string targetName = string.Empty;
    private int activeSlot;
    private DummySlot[] hotbar = Array.Empty<DummySlot>();
    private DummySlot[] backpack = Array.Empty<DummySlot>();

    public DirectorSpectateInventoryHud(ICoreClientAPI capi) : base(capi)
    {
        channel = capi.Network.GetChannel(DirectorNetwork.ChannelName)
            .SetMessageHandler<DirectorSpectateInventorySnapshot>(OnSnapshot);
    }

    public bool ShowBackpack { get; set; }

    public string Error { get; private set; } = string.Empty;

    public string TargetUid => targetUid;

    public override bool Focusable => false;
    public override bool ShouldReceiveKeyboardEvents() => false;
    public override bool ShouldReceiveMouseEvents() => false;
    public override double InputOrder => 1;
    public override EnumDialogType DialogType => EnumDialogType.HUD;

    /// <summary>Start (or switch) watching a player; empty stops.</summary>
    public void Watch(string playerUid, string displayName)
    {
        playerUid ??= string.Empty;
        if (playerUid == targetUid) return;
        targetUid = playerUid;
        targetName = displayName ?? string.Empty;
        hotbar = Array.Empty<DummySlot>();
        backpack = Array.Empty<DummySlot>();
        Error = string.Empty;
        channel.TrySendPacket(new DirectorSpectateInventoryRequest { TargetPlayerUid = playerUid });
        if (playerUid.Length == 0) TryClose();
        else if (!IsOpened()) TryOpen();
    }

    private void OnSnapshot(DirectorSpectateInventorySnapshot snapshot)
    {
        if (snapshot.TargetPlayerUid != targetUid) return;
        Error = snapshot.Error ?? string.Empty;
        if (Error.Length > 0) return;
        activeSlot = snapshot.ActiveHotbarSlot;
        hotbar = Resolve(snapshot.Hotbar);
        backpack = Resolve(snapshot.Backpack);
    }

    private DummySlot[] Resolve(List<DirectorSpectateInventorySlot>? slots)
    {
        if (slots is null) return Array.Empty<DummySlot>();
        var result = new DummySlot[slots.Count];
        for (int i = 0; i < slots.Count; i++)
        {
            ItemStack? stack = null;
            byte[] bytes = slots[i]?.Stack ?? Array.Empty<byte>();
            if (bytes.Length > 0)
            {
                try
                {
                    stack = new ItemStack(bytes);
                    if (!stack.ResolveBlockOrItem(capi.World)) stack = null;
                }
                catch { stack = null; }
            }
            result[i] = new DummySlot(stack);
        }
        return result;
    }

    public override void OnRenderGUI(float deltaTime)
    {
        if (targetUid.Length == 0 || hotbar.Length == 0 && backpack.Length == 0) return;
        float size = (float)GuiElement.scaled(44);
        float gap = (float)GuiElement.scaled(4);
        float pitch = size + gap;
        float screenW = capi.Render.FrameWidth, screenH = capi.Render.FrameHeight;

        // Hotbar row, above the game's own hotbar.
        float rowW = hotbar.Length * pitch - gap;
        float x0 = (screenW - rowW) / 2f;
        float y0 = screenH - (float)GuiElement.scaled(150);
        for (int i = 0; i < hotbar.Length; i++)
            DrawSlot(hotbar[i], x0 + i * pitch, y0, size, i == activeSlot, deltaTime);
        capi.Render.RenderRectangle(x0, y0 - (float)GuiElement.scaled(6), 50, rowW, (float)GuiElement.scaled(3),
            ColorUtil.ToRgba(160, 255, 210, 120));

        if (!ShowBackpack || backpack.Length == 0) return;
        // Backpack grid, centred above the hotbar.
        const int Columns = 8;
        int rows = (backpack.Length + Columns - 1) / Columns;
        float gridW = Math.Min(backpack.Length, Columns) * pitch - gap;
        float gx = (screenW - gridW) / 2f;
        float gy = y0 - gap * 4 - rows * pitch;
        capi.Render.RenderRectangle(gx - gap * 2, gy - gap * 2, 40, gridW + gap * 4, rows * pitch + gap * 3,
            ColorUtil.ToRgba(150, 20, 16, 12));
        for (int i = 0; i < backpack.Length; i++)
            DrawSlot(backpack[i], gx + i % Columns * pitch, gy + i / Columns * pitch, size, false, deltaTime);
    }

    private void DrawSlot(DummySlot slot, float x, float y, float size, bool active, float deltaTime)
    {
        capi.Render.RenderRectangle(x, y, 45, size, size,
            active ? ColorUtil.ToRgba(200, 90, 80, 40) : ColorUtil.ToRgba(150, 30, 26, 22));
        if (slot.Itemstack is null) return;
        capi.Render.RenderItemstackToGui(slot, x + size / 2, y + size / 2, 100, size * 0.55f, -1, deltaTime, showStackSize: true);
    }

    public override string ToggleKeyCombinationCode => null!;
}
