using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using ImGuiNET;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Common;
using VSImGui;
using VSImGui.API;

namespace VSDirector.Gui;

/// <summary>Supplements the game's default ImGui font before texture upload.</summary>
internal static class DirectorImGuiRuntime
{
    private static Harmony? initialization;
    private static string iconFontPath = "";
    private static nint iconRanges;
    private static int fontScopeDepth;

    internal static void Initialize(ICoreClientAPI api, Mod mod)
    {
        // VSImGui reads this in StartPre. Changing flags during Draw is too late:
        // mouse coordinates and native platform windows already use desktop space.
        var config = api.LoadModConfig<ImGuiConfig>("imgui.json") ?? new ImGuiConfig();
        config.Version = Math.Max(2, config.Version);
        config.MultiViewportSupport = false;
        api.StoreModConfig(config, "imgui.json");

        iconFontPath = Path.Combine(((ModContainer)mod).FolderPath, "assets", "vsdirector", "fonts", "tabler", "tabler-icons.ttf");
        if (!File.Exists(iconFontPath)) throw new FileNotFoundException("VS Director icon font is missing", iconFontPath);
        DirectorImGuiTextFont.Initialize(api);
        initialization = new Harmony("vscn.vsdirector.imgui-initialization");
        InstallFontPatches(initialization);
        InstallBackendPatches(initialization);
        if (api.ModLoader.IsModEnabled("komet")) InstallKometShaderPatch(initialization);
    }

    internal static void InstallKometShaderPatch(Harmony harmony)
    {
        var shader = typeof(ImGuiController_OpenTK.ImGuiController).Assembly.GetType("ImGuiController_OpenTK.ImGuiShader", true);
        harmony.Patch(AccessTools.Method(shader, "CreateProgram"),
            transpiler: new HarmonyMethod(typeof(DirectorImGuiRuntime), nameof(KeepShaderSources)));
    }

    private static IEnumerable<CodeInstruction> KeepShaderSources(IEnumerable<CodeInstruction> instructions)
        => instructions.MethodReplacer(
            AccessTools.Method(typeof(OpenTK.Graphics.OpenGL4.GL), "DetachShader", [typeof(int), typeof(int)]),
            AccessTools.Method(typeof(DirectorImGuiRuntime), nameof(KeepShaderAttached)));

    // Komet reads both attached stages on the first Vulkan draw. VSImGui's
    // DeleteShader still flags them for release when it deletes the program.
    private static void KeepShaderAttached(int program, int shader) { }

    internal static void InstallFontPatches(Harmony harmony)
    {
        // FontSettings rebuilds the shared atlas without calling LoadFonts.
        // Restore text and icons on initial creation and subsequent uploads.
        harmony.Patch(AccessTools.Method(ImGuiType("ImGuiController_OpenTK.ImGuiRenderer"), "RecreateFontDeviceTexture"),
            prefix: new HarmonyMethod(typeof(DirectorImGuiRuntime), nameof(PrepareFontTexture)));
    }

    /// <summary>
    /// Resolves a VSImGui/backend type, preferring the copy merged into this assembly.
    /// The game never unloads mod assemblies, so after joining a world that loaded the
    /// standalone vsimgui, AccessTools.TypeByName returns that copy's type instead.
    /// </summary>
    internal static Type ImGuiType(string fullName)
        => typeof(DirectorImGuiRuntime).Assembly.GetType(fullName) ?? AccessTools.TypeByName(fullName);

    internal static void InstallBackendPatches(Harmony harmony)
    {
        // Set the host order before VSImGui first registers/opens its dialog.
        harmony.Patch(AccessTools.PropertyGetter(typeof(GuiDialog), nameof(GuiDialog.DrawOrder)),
            postfix: new HarmonyMethod(typeof(DirectorImGuiRuntime), nameof(HostDrawOrder)));
        // Opening Replay constructs its timeline inside a draw callback. VSImGui
        // 1.2.7 enumerates the live dictionary; registration aborts Update before
        // ImGui.Render, then its swallowed exception leaves subsequent frames blank.
        harmony.Patch(AccessTools.Method(ImGuiType("VSImGui.DrawCallbacksManager"), "Draw"),
            transpiler: new HarmonyMethod(typeof(DirectorImGuiRuntime), nameof(StableDrawCallbacks)));
        // The backend queues physical keys but only assigns legacy modifier fields.
        // NewFrame replaces those fields from Mod* events, losing Ctrl+A/C/V/X.
        harmony.Patch(AccessTools.Method(ImGuiType("ImGuiController_OpenTK.ImGuiController"), "CollectKeysInputs"),
            postfix: new HarmonyMethod(typeof(DirectorImGuiRuntime), nameof(QueueModifierEvents)));
        foreach (string method in new[] { "KeyboardCaptured", "MouseCaptured", "MouseMovesCaptured" })
            harmony.Patch(AccessTools.Method(ImGuiType("VSImGui.Controller"), method),
                prefix: new HarmonyMethod(typeof(DirectorImGuiRuntime), nameof(PerformanceInput)));
        harmony.Patch(AccessTools.PropertyGetter(ImGuiType("VSImGui.VSImGuiDialog"), "PrefersUngrabbedMouse"),
            postfix: new HarmonyMethod(typeof(DirectorImGuiRuntime), nameof(PerformanceMouseGrab)));
        // VSImGui 1.2.7 always adds the native window's desktop location, even
        // with ViewportsEnable off. Normalize the shared origin in input,
        // projection and clipping so moving the game window cannot offset UI.
        foreach (var (type, method) in new[]
        {
            ("ImGuiController_OpenTK.ImGuiController", "CollectMousePosition"),
            ("ImGuiController_OpenTK.ImGuiRenderer", "SetupOrthographicProjection"),
            ("ImGuiController_OpenTK.ImGuiRenderer", "SetupScissor")
        })
            harmony.Patch(AccessTools.Method(ImGuiType(type), method),
                transpiler: new HarmonyMethod(typeof(DirectorImGuiRuntime), nameof(ClientCoordinates)));
    }

    private static bool PerformanceInput(ref bool __result)
    {
        var creation = VSDirector.Runtime.DirectorCreationRuntime.Current;
        if (creation?.ControllingActor != true && creation?.NativeAppearanceEditorOpen != true) return true;
        __result = false; return false;
    }
    private static void PerformanceMouseGrab(ref bool __result)
    { if (VSDirector.Runtime.DirectorCreationRuntime.Current?.ControllingActor == true) __result = false; }
    private static void QueueModifierEvents()
    {
        var io = ImGui.GetIO();
        io.AddKeyEvent(ImGuiKey.ModCtrl, io.KeyCtrl);
        io.AddKeyEvent(ImGuiKey.ModShift, io.KeyShift);
        io.AddKeyEvent(ImGuiKey.ModAlt, io.KeyAlt);
        io.AddKeyEvent(ImGuiKey.ModSuper, io.KeySuper);
    }

    private static IEnumerable<CodeInstruction> StableDrawCallbacks(IEnumerable<CodeInstruction> instructions)
    {
        var enumerate = AccessTools.Method(typeof(Dictionary<int, DrawCallbackDelegate>), "GetEnumerator");
        int replaced = 0;
        foreach (var instruction in instructions)
        {
            if (instruction.Calls(enumerate))
            {
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(DirectorImGuiRuntime), nameof(SnapshotDrawCallbacks)))
                    .WithLabels(instruction.ExtractLabels()).WithBlocks(instruction.ExtractBlocks());
                replaced++;
            }
            yield return instruction;
        }
        if (replaced != 1) throw new InvalidOperationException("VS Director: VSImGui callback dispatch has changed.");
    }

    private static Dictionary<int, DrawCallbackDelegate> SnapshotDrawCallbacks(Dictionary<int, DrawCallbackDelegate> callbacks)
    {
        var snapshot = new Dictionary<int, DrawCallbackDelegate>(callbacks.Count);
        foreach (var (id, draw) in callbacks)
        {
            snapshot.Add(id, delta =>
            {
                // Removed/disposed windows must not draw or update _wasClosed.
                // An unrecognized status is ignored by the backend's switch.
                if (!callbacks.ContainsKey(id)) return (CallbackGUIStatus)(-1);
                var status = draw(delta);
                return callbacks.ContainsKey(id) ? status : (CallbackGUIStatus)(-1);
            });
        }
        return snapshot;
    }

    private static IEnumerable<CodeInstruction> ClientCoordinates(IEnumerable<CodeInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (instruction.operand is MethodInfo { Name: "get_ClientLocation", DeclaringType.FullName: "OpenTK.Windowing.Desktop.NativeWindow" })
                yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(DirectorImGuiRuntime), nameof(ClientOrigin)));
        }
    }

    private static OpenTK.Mathematics.Vector2i ClientOrigin(OpenTK.Mathematics.Vector2i desktopLocation)
        => (ImGui.GetIO().ConfigFlags & ImGuiConfigFlags.ViewportsEnable) == 0 ? default : desktopLocation;

    // Above the workspace backdrop (.34), below the escape menu (.89).
    private static void HostDrawOrder(GuiDialog __instance, ref double __result)
    {
        if (__instance.GetType().FullName == "VSImGui.VSImGuiDialog") __result = .85;
    }

    private static unsafe void PrepareFontTexture()
    {
        ImGui.GetIO().ConfigFlags |= ImGuiConfigFlags.DockingEnable;
        var atlas = ImGui.GetIO().Fonts;
        if (!atlas.IsBuilt() && !atlas.Build()) throw new InvalidOperationException("Game font atlas build failed.");
        var font = CurrentDefaultFont();
        if (font.NativePtr == null) return;
        bool textAdded = DirectorImGuiTextFont.MergeMissingGlyphs(atlas, font);
        if (DirectorImGuiIcons.HasGlyphs(font))
        {
            if (textAdded && !atlas.Build()) throw new InvalidOperationException("VS Director font atlas build failed.");
            DirectorImGuiIcons.CenterGlyphs(font);
            return;
        }
        if (iconRanges == 0) iconRanges = DirectorImGuiIcons.CreateRanges();
        var config = new ImFontConfigPtr(CreateFontConfig());
        try
        {
            config.MergeMode = true;
            // Merge into the live default, not the last font in the atlas.
            config.NativePtr->DstFont = font.NativePtr;
            config.PixelSnapH = true;
            config.OversampleH = config.OversampleV = 1;
            config.GlyphMinAdvanceX = font.FontSize;
            config.GlyphMaxAdvanceX = font.FontSize;
            config.GlyphOffset = new Vector2(0, 2);
            atlas.AddFontFromFileTTF(iconFontPath, font.FontSize, config, iconRanges);
        }
        finally { config.Destroy(); }
        // Only icon quads are centered; the game's text metrics stay intact.
        if (!atlas.Build()) throw new InvalidOperationException("VS Director font atlas build failed.");
        DirectorImGuiIcons.CenterGlyphs(font);
    }

    // Foreground overlays also need the synchronized text font, without changing
    // the next window's position, viewport or style through UseFont().
    internal static unsafe ImFontPtr CurrentDefaultFont()
    {
        var io = ImGui.GetIO();
        var fonts = io.Fonts.Fonts;
        // Resolve afresh on every use. FontSettings can free/recreate every font
        // while keeping the same context and atlas, even reusing old addresses.
        // Check membership before using FontDefault, which may itself be stale.
        for (int i = 0; i < fonts.Size; i++)
            if (fonts[i].NativePtr == io.NativePtr->FontDefault) return fonts[i];
        return fonts.Size > 0 ? fonts[0] : default;
    }

    [DllImport("cimgui", EntryPoint = "ImFontConfig_ImFontConfig", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint CreateFontConfig();

    internal static unsafe FontScope UseFont(bool dialog = true)
    {
        ImGui.SetNextWindowViewport(ImGui.GetMainViewport().ID);
        if (dialog)
        {
            ImGui.SetNextWindowPos(ImGui.GetMainViewport().GetCenter(), ImGuiCond.Appearing, new Vector2(.5f));
        }
        var font = CurrentDefaultFont();
        var io = ImGui.GetIO();
        float previousScale = io.FontGlobalScale;
        bool pushed = font.NativePtr != null;
        if (pushed)
        {
            // PushFont snapshots the base size used by docking tabs, popups and child windows.
            if (fontScopeDepth++ == 0) io.FontGlobalScale *= DirectorImGuiTheme.Scale;
            ImGui.PushFont(font);
        }
        return new FontScope(pushed, previousScale, DirectorImGuiTheme.Use());
    }

    internal readonly struct FontScope(bool pushed, float previousScale, DirectorImGuiTheme.Scope theme) : IDisposable
    {
        public void Dispose()
        {
            theme.Dispose();
            if (!pushed) return;
            fontScopeDepth--;
            ImGui.GetIO().FontGlobalScale = previousScale;
            ImGui.PopFont();
        }
    }

    internal static void Dispose()
    {
        initialization?.UnpatchAll(initialization.Id);
        initialization = null;
        iconFontPath = "";
        DirectorImGuiTextFont.Dispose();
        if (iconRanges != 0) Marshal.FreeHGlobal(iconRanges);
        iconRanges = 0;
    }
}

/// <summary>Director dialogs share the same viewport/font and always balance Begin/End.</summary>
internal abstract class DirectorImGuiDialog : ImGuiDialogWindow
{
    protected DirectorImGuiDialog(ICoreClientAPI api, ImGuiWindowFlags flags, string title, string id = "", bool includeTitleIntoId = true)
        : base(api, flags | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoDocking, title, id, includeTitleIntoId) { }

    protected DirectorImGuiDialog(ICoreClientAPI api, string title, string id = "", bool includeTitleIntoId = true,
        ImGuiWindowFlags flags = ImGuiWindowFlags.None) : this(api, flags, title, id, includeTitleIntoId) { }

    /// <summary>
    /// Standalone dialogs (settings, export, server recordings, ...) need a free
    /// cursor of their own. Inside the F9 workspace the workspace already frees
    /// it, but opened on their own (for example from the pause menu) VSImGui
    /// kept the mouse on the camera: the window could not be clicked and the
    /// player could not get out of it. Workspace-docked windows and the
    /// timeline leave the cursor to the workspace, which also handles F8
    /// navigation mode.
    /// </summary>
    protected virtual bool NeedsFreeCursor => true;

    protected override CallbackGUIStatus Draw(float deltaSeconds)
    {
        if (!Opened) return DrawStatus();
        using var font = DirectorImGuiRuntime.UseFont();
        PrepareWindow();
        bool opened = Opened;
        bool visible = ImGui.Begin($"{WindowTitle}###vsdirector-{WindowId}", ref opened, Flags);
        bool keepOpen = true;
        try
        {
            if (visible) keepOpen = OnDraw();
            // Esc closes a standalone dialog: VSImGui keeps its own game dialog
            // open while any ImGui window is open, so the game's Esc does not.
            if (NeedsFreeCursor && keepOpen
                && ImGui.IsWindowFocused(ImGuiFocusedFlags.RootAndChildWindows)
                && ImGui.IsKeyPressed(ImGuiKey.Escape, false))
                keepOpen = false;
        }
        finally { ImGui.End(); }
        if (!opened || !keepOpen) Close();
        if (Opened && NeedsFreeCursor) return CallbackGUIStatus.GrabMouse;
        return DrawStatus();
    }

    protected virtual void PrepareWindow() { }
}
