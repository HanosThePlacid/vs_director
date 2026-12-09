using System.Runtime.CompilerServices;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace VSDirector.Compat;

/// <summary>
/// Vintage Story 1.21 port: supplies the 1.22 API members VS Director uses
/// as C# 14 extension members on top of the 1.21 game types.
/// </summary>
internal static class Compat121
{
    private static readonly ConditionalWeakTable<FrameBufferRef, object> disposedFrameBuffers = new();
    private static readonly AccessTools.FieldRef<RenderAPIGame, ClientMain> renderGame =
        AccessTools.FieldRefAccess<RenderAPIGame, ClientMain>("game");
    private static Harmony? harmony;

    /// <summary>1.21 has no FrameBufferRef.Disposed; track disposals instead.</summary>
    internal static void Install()
    {
        if (harmony is not null) return;
        harmony = new Harmony("vsdirectorfork.compat121");
        harmony.Patch(
            AccessTools.Method(typeof(ClientPlatformWindows), nameof(ClientPlatformWindows.DisposeFrameBuffer)),
            postfix: new HarmonyMethod(typeof(Compat121), nameof(AfterDisposeFrameBuffer)));
    }

    private static void AfterDisposeFrameBuffer(FrameBufferRef frameBuffer)
    {
        if (frameBuffer is not null) disposedFrameBuffers.AddOrUpdate(frameBuffer, frameBuffer);
    }

    extension(IShaderProgram program)
    {
        public void Uniform(string name, float x, float y) => program.Uniform(name, new Vec2f(x, y));
        public void Uniform(string name, float x, float y, float z) => program.Uniform(name, new Vec3f(x, y, z));
        public void Uniform(string name, float x, float y, float z, float w) => program.Uniform(name, new Vec4f(x, y, z, w));
    }

    extension(ClientPlatformAbstract platform)
    {
        public FrameBufferRef CurrentFrameBuffer
        {
            get => ((ClientPlatformWindows)platform).CurrentFrameBuffer;
            set => ((ClientPlatformWindows)platform).CurrentFrameBuffer = value;
        }
    }

    extension(IRenderAPI render)
    {
        public FrameBufferRef CurrentFrameBuffer => ((ClientPlatformWindows)renderGame((RenderAPIGame)render).Platform).CurrentFrameBuffer;

        public BitmapRef GrabScreenshot(int width, int height, bool scaleScreenshot, bool flip, bool withAlpha = false)
            => renderGame((RenderAPIGame)render).Platform.GrabScreenshot(width, height, scaleScreenshot, flip, withAlpha);
    }

    extension(FrameBufferRef frameBuffer)
    {
        public bool Disposed => disposedFrameBuffers.TryGetValue(frameBuffer, out _);
    }

    extension(ClientWorldMap map)
    {
        public bool IsChunkRendered(EntityPos pos)
        {
            const int size = Vintagestory.API.Config.GlobalConstants.ChunkSize;
            return map.IsChunkRendered((int)pos.X / size, (int)pos.InternalY / size, (int)pos.Z / size);
        }
    }

    extension(MeshData mesh)
    {
        public MeshData Rotate(float radX, float radY, float radZ) => mesh.Rotate(new Vec3f(0.5f, 0.5f, 0.5f), radX, radY, radZ);
    }

    extension(EntityHeadController controller)
    {
        public float YawOffset { get => controller.yawOffset; set => controller.yawOffset = value; }
        public float PitchOffset { get => controller.pitchOffset; set => controller.pitchOffset = value; }
    }

    private static readonly AccessTools.FieldRef<GuiElementItemSlotGridBase, OrderedDictionary<int, ItemSlot>> renderedSlotsRef =
        AccessTools.FieldRefAccess<GuiElementItemSlotGridBase, OrderedDictionary<int, ItemSlot>>("renderedSlots");
    private static readonly AccessTools.FieldRef<GuiElementItemSlotGridBase, OrderedDictionary<int, ItemSlot>> availableSlotsRef =
        AccessTools.FieldRefAccess<GuiElementItemSlotGridBase, OrderedDictionary<int, ItemSlot>>("availableSlots");
    private static readonly AccessTools.FieldRef<GuiElementItemSlotGridBase, int> hoverSlotIdRef =
        AccessTools.FieldRefAccess<GuiElementItemSlotGridBase, int>("hoverSlotId");

    extension(GuiElementItemSlotGridBase grid)
    {
        public OrderedDictionary<int, ItemSlot> RenderedSlots => renderedSlotsRef(grid);
        public OrderedDictionary<int, ItemSlot> AvailableSlots => availableSlotsRef(grid);
        public int HoverSlotId { get => hoverSlotIdRef(grid); set => hoverSlotIdRef(grid) = value; }
    }

    private static readonly System.Reflection.FieldInfo mouseX = AccessTools.Field(typeof(MouseEvent), "<X>k__BackingField");
    private static readonly System.Reflection.FieldInfo mouseY = AccessTools.Field(typeof(MouseEvent), "<Y>k__BackingField");

    /// <summary>1.21's MouseEvent.X/Y have no setter.</summary>
    internal static void SetPosition(MouseEvent args, int x, int y)
    {
        mouseX.SetValue(args, x);
        mouseY.SetValue(args, y);
    }
}
