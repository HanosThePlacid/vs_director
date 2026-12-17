using System.Numerics;
using ImGuiNET;
using Vintagestory.API.Client;
using VSDirector.Rendering;
using VSImGui.API;

namespace VSDirector.Gui;

/// <summary>Replay load numbers drawn in the top right of the replay view, no window or input.</summary>
internal sealed class DirectorReplayDebugOverlay(ICoreClientAPI api, VSDirectorModSystem owner) : ImGuiDialogBase(api)
{
    private List<string> lines = new();
    private long nextRefreshMs;
    private float fps;

    protected override bool OnDraw() => true;

    internal void Update()
    {
        bool visible = owner.ReplayDebugOverlayWanted && !DirectorOffscreenRenderRuntime.IsRendering && !owner.IsShuttingDown;
        if (visible && !Opened) Open();
        else if (!visible && Opened) Close();
    }

    protected override CallbackGUIStatus Draw(float deltaSeconds)
    {
        if (!Opened || DirectorOffscreenRenderRuntime.IsRendering) return DrawStatus();
        if (deltaSeconds > 0) fps = fps <= 0 ? 1f / deltaSeconds : fps * .9f + .1f / deltaSeconds;
        long now = ClientApi.ElapsedMilliseconds;
        // Counting walks every recorded chunk: four times a second is plenty.
        if (now >= nextRefreshMs)
        {
            lines = owner.ReplayDebugOverlayLines();
            nextRefreshMs = now + 250;
        }
        if (lines.Count == 0) return DrawStatus();
        var (position, viewport) = owner.ReplayProgressViewport(ImGui.GetIO().DisplaySize);
        float scale = DirectorImGuiTheme.Scale;
        var font = DirectorImGuiRuntime.CurrentDefaultFont();
        float size = font.FontSize * scale * .85f;
        float lineHeight = size + 3 * scale, pad = 8 * scale;
        var shown = new List<string>(lines) { $"FPS {fps:0}" };
        ImGui.PushFont(font);
        try
        {
            float ratio = size / ImGui.GetFontSize();
            float width = shown.Max(l => ImGui.CalcTextSize(l).X * ratio) + pad * 2;
            float height = shown.Count * lineHeight + pad * 2;
            Vector2 max = new(position.X + viewport.X - 12 * scale, position.Y + 12 * scale + height);
            Vector2 min = new(max.X - width, position.Y + 12 * scale);
            var draw = ImGui.GetForegroundDrawList();
            draw.PushClipRect(position, position + viewport, true);
            draw.AddRectFilled(min, max, 0xb0101010u, 4 * scale);
            for (int i = 0; i < shown.Count; i++)
            {
                Vector2 at = new(min.X + pad, min.Y + pad + i * lineHeight);
                draw.AddText(font, size, at + new Vector2(scale), 0xee000000u, shown[i]);
                draw.AddText(font, size, at, 0xffffffffu, shown[i]);
            }
            draw.PopClipRect();
        }
        finally { ImGui.PopFont(); }
        return DrawStatus();
    }
}
