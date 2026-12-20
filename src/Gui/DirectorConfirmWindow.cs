using ImGuiNET;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using VSImGui.API;

namespace VSDirector.Gui;

/// <summary>Native ImGui confirmation dialog used for destructive actions.</summary>
internal sealed class DirectorConfirmWindow : IDisposable
{
    private readonly ICoreClientAPI api;
    private readonly string title;
    private readonly string message;
    private readonly Action onConfirm;
    private readonly string confirmLabel;
    private readonly string confirmTone;
    private readonly string? cancelLabel;
    private DirectorConfirmDialog? window;

    internal DirectorConfirmWindow(ICoreClientAPI api, string title, string message, Action onConfirm,
        string? confirmLabel = null, string confirmTone = "danger", string? cancelLabel = null)
    {
        this.api = api;
        this.cancelLabel = cancelLabel;
        this.title = title;
        this.message = message;
        this.onConfirm = onConfirm;
        this.confirmLabel = confirmLabel ?? Lang.Get("vsdirector:confirm-delete");
        this.confirmTone = confirmTone;
    }

    internal bool IsOpened => window?.IsVisible == true;

    internal void TryOpen()
    {
        window ??= new DirectorConfirmDialog(api, title, message, onConfirm, confirmLabel, confirmTone, cancelLabel);
        window.Open();
    }

    internal bool TryClose()
    {
        if (window is null) return true;
        window.Close();
        return true;
    }

    public void Dispose()
    {
        window?.Dispose();
        window = null;
    }

    private sealed class DirectorConfirmDialog : DirectorImGuiDialog
    {
        private readonly string message;
        private readonly Action onConfirm;
        private readonly string confirmLabel;
        private readonly string confirmTone;
        private readonly string cancelLabel;
        private bool visible;

        internal DirectorConfirmDialog(ICoreClientAPI api, string title, string message, Action onConfirm,
            string confirmLabel, string confirmTone, string? cancelLabel = null)
            : base(api, ImGuiWindowFlags.AlwaysAutoResize, title, "vsdirector-confirm", false)
        {
            this.cancelLabel = cancelLabel ?? Lang.Get("vsdirector:cancel");
            this.message = message;
            this.onConfirm = onConfirm;
            this.confirmLabel = confirmLabel;
            this.confirmTone = confirmTone;
        }

        internal bool IsVisible => visible;

        protected override bool OnOpen()
        {
            visible = true;
            return true;
        }

        protected override bool OnClose()
        {
            visible = false;
            return true;
        }

        protected override CallbackGUIStatus Draw(float deltaSeconds)
        {
            if (!Opened) return DrawStatus();
            using var font = DirectorImGuiRuntime.UseFont();

            ImGui.SetNextWindowSize(new System.Numerics.Vector2(520 * DirectorImGuiTheme.Scale, 0), ImGuiCond.FirstUseEver);
            bool opened = Opened;
            bool drawContents = ImGui.Begin($"{WindowTitle}###vsdirector-confirm", ref opened, Flags);
            try
            {
                if (drawContents) OnDraw();
            }
            finally
            {
                ImGui.End();
            }
            if (!opened) Close();
            return DrawStatus();
        }

        protected override bool OnDraw()
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 480 * DirectorImGuiTheme.Scale);
            ImGui.TextWrapped(message);
            ImGui.PopTextWrapPos();
            ImGui.Spacing();

            float buttonWidth = MathF.Max(100 * DirectorImGuiTheme.Scale, MathF.Max(
                ImGui.CalcTextSize(cancelLabel).X, ImGui.CalcTextSize(confirmLabel).X) + 32 * DirectorImGuiTheme.Scale);
            using var cancelTone = DirectorImGuiTheme.Button();
            if (ImGui.Button(cancelLabel, new System.Numerics.Vector2(buttonWidth, 0)))
            {
                Close();
            }
            ImGui.SameLine();
            using var deleteTone = DirectorImGuiTheme.Button(confirmTone);
            if (ImGui.Button(confirmLabel, new System.Numerics.Vector2(buttonWidth, 0)))
            {
                Close();
                onConfirm();
            }

            return true;
        }
    }
}
