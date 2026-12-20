using Vintagestory.API.Config;
using VSDirector.Data;

namespace VSDirector.Gui;

/// <summary>
/// Smart preset length. Clicking a smart preset opens a small popup with its description and one
/// button per length; the preset group's name shows the length, and the group's menu (the row's
/// options button) has the same buttons to re-run it with another length.
/// </summary>
internal sealed partial class DirectorWorkspaceHud
{
    private ReplayPreset? pendingSmartPreset;

    /// <summary>0 = preset default, positive = seconds, infinity = playhead to end, -1 = whole recording.</summary>
    private static readonly double[] SmartSpanChoices = { 0d, 30d, 60d, 120d, 300d, 600d, double.PositiveInfinity, -1d };

    private static string SmartSpanShortName(double span)
    {
        if (span == 0d) return Lang.Get("vsdirector:smart-span-default");
        if (double.IsPositiveInfinity(span)) return Lang.Get("vsdirector:smart-span-end");
        if (span < 0d) return Lang.Get("vsdirector:smart-span-whole");
        return span < 60d
            ? Lang.Get("vsdirector:smart-span-seconds", (int)span)
            : Lang.Get("vsdirector:smart-span-minutes", (int)(span / 60d));
    }

    private bool OpenSmartApply(ReplayPreset preset)
    {
        pendingSmartPreset = preset;
        ShowReplayFloatingEditor(ReplayFloatingEditorKind.SmartApply);
        return true;
    }

    private void ImGuiSmartApply(DirectorImGuiForm form)
    {
        if (pendingSmartPreset is not { } preset) return;
        form.Note(PresetText(preset.Id, "-help", preset.Help));
        form.Note(Lang.Get("vsdirector:smart-span-pick"));
        SmartLengthButtons(form, null, span =>
        {
            pendingSmartPreset = null;
            ApplyReplayPreset(preset, span < 0d ? 0d : null, span < 0d ? double.PositiveInfinity : span);
        });
    }

    /// <summary>In a smart preset group's options menu: its current length and buttons to change it.</summary>
    private void ImGuiSmartGroupLength(DirectorImGuiForm form, DirectorReplayElementTrack track)
    {
        if (track.TrackType != DirectorReplayElementTrackType.PresetGroup || track.PresetId.Length == 0) return;
        ReplayPreset? preset = ReplayPresets().FirstOrDefault(item => item.Id == track.PresetId);
        if (preset is null || preset.Group != PresetSmartGroup) return;
        double current = track.PresetSpanSeconds >= 0d ? track.PresetSpanSeconds
            : track.PresetStartSeconds <= 0d ? -1d : double.PositiveInfinity;
        form.Note(Lang.Get("vsdirector:smart-span-change", SmartSpanShortName(current)));
        Guid groupId = track.Id;
        SmartLengthButtons(form, current, span => RerunSmartPreset(groupId, span));
    }

    private static void SmartLengthButtons(DirectorImGuiForm form, double? current, Action<double> pick)
    {
        (string, string, Action, bool, string, string) B(double span)
            => ("smart-span-" + span.ToString(System.Globalization.CultureInfo.InvariantCulture), SmartSpanShortName(span),
                () => pick(span), true, current == span ? "primary" : "normal", "");
        form.ButtonRow(B(0d), B(30d), B(60d), B(120d));
        form.ButtonRow(B(300d), B(600d), B(double.PositiveInfinity), B(-1d));
    }

    private bool RerunSmartPreset(Guid groupId, double span)
    {
        DirectorReplayViewportTimeline timeline = owner.ReplayViewportTimeline;
        DirectorReplayElementTrack? group = timeline.Tracks.FirstOrDefault(item => item.Id == groupId);
        if (group is null) return true;
        ReplayPreset? preset = ReplayPresets().FirstOrDefault(item => item.Id == group.PresetId);
        if (preset is null) return true;
        double start = span < 0d ? 0d : group.PresetStartSeconds;
        var tracks = timeline.Tracks.Where(item => item.Id == groupId || item.ParentGroupId == groupId)
            .Select(item => item.Id).ToHashSet();
        timeline.ElementKeyframes.RemoveAll(item => tracks.Contains(item.TrackId));
        timeline.Tracks.RemoveAll(item => tracks.Contains(item.Id));
        if (!CommitReplayViewportTimeline(timeline)) return true;
        return ApplyReplayPreset(preset, start, span < 0d ? double.PositiveInfinity : span);
    }
}
