using ImGuiNET;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace VSDirector.Gui;

/// <summary>
/// Option descriptions. Every lang key "X-help" describes the option whose label is key "X";
/// controls look the help up by their shown label text and draw a "(?)" marker after the control
/// that shows the description on hover.
/// </summary>
internal static class DirectorOptionHelp
{
    private const string Domain = "vsdirector";
    private static ICoreClientAPI? capi;
    private static Dictionary<string, string>? byLabel;
    private static string language = string.Empty;

    internal static void Init(ICoreClientAPI api) => capi = api;

    /// <summary>Description for a shown label, or null.</summary>
    internal static string? For(string? label)
    {
        if (string.IsNullOrWhiteSpace(label)) return null;
        var map = Map();
        string clean = label;
        int hidden = clean.IndexOf("##", StringComparison.Ordinal);
        if (hidden >= 0) clean = clean[..hidden];
        clean = clean.Trim();
        return map.TryGetValue(clean, out string? help) ? help : null;
    }

    internal static float MarkerWidth(string? label)
        => For(label) is null ? 0f : ImGui.CalcTextSize("(?)").X + ImGui.GetStyle().ItemSpacing.X;

    /// <summary>Draws " (?)" on the same line after the last item when the label has a description.</summary>
    internal static void Marker(string? label) => MarkerText(For(label));

    internal static void MarkerText(string? help)
    {
        if (string.IsNullOrWhiteSpace(help)) return;
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered()) DirectorImGuiTooltip.Show(help);
    }

    private static Dictionary<string, string> Map()
    {
        string current = Lang.CurrentLocale ?? string.Empty;
        if (byLabel is not null && current == language) return byLabel;
        language = current;
        byLabel = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string key in Keys())
        {
            if (!key.EndsWith("-help", StringComparison.Ordinal)) continue;
            string baseKey = Domain + ":" + key[..^5];
            if (!Lang.HasTranslation(baseKey)) continue;
            string label = Lang.Get(baseKey).Trim();
            string help = Lang.Get(Domain + ":" + key);
            if (label.Length == 0 || help.Contains("{0}", StringComparison.Ordinal)) continue;
            byLabel.TryAdd(label, help);
        }
        return byLabel;
    }

    private static IEnumerable<string> Keys()
    {
        try
        {
            IAsset? asset = capi?.Assets.TryGet(new AssetLocation(Domain, "lang/en.json"));
            if (asset is null) return Array.Empty<string>();
            return JObject.Parse(asset.ToText()).Properties().Select(p => p.Name).ToList();
        }
        catch (Exception exception)
        {
            capi?.Logger.Warning("VS Director: option help index failed: {0}", exception.Message);
            return Array.Empty<string>();
        }
    }
}
