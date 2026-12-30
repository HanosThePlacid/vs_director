using Vintagestory.API.Config;
using VSDirector.Data;

namespace VSDirector.Gui;

/// <summary>Warning and repair for hand-placed replay camera paths that go through terrain.</summary>
internal sealed partial class DirectorWorkspaceHud
{
    internal void MarkReplayTimelineDirty() => imGuiTimelineDirty = true;

    private void ImGuiReplayPathClips(DirectorImGuiForm form, Guid trackId)
    {
        int count = owner.ReplayPathClips(trackId).Count;
        if (count == 0) return;
        form.Note(Lang.Get("vsdirector:replay-path-clips", count));
        form.Button(ImGuiLabel("replay-path-clips-fix"), () => FixReplayPathClips(trackId), tone: "primary");
    }

    private void FixReplayPathClips(Guid trackId)
    {
        var timeline = owner.FixReplayPathClips(CurrentReplayViewportTimeline(), trackId, out int before, out int remaining);
        string message = timeline is null ? before == 0 ? "replay-path-clips-none" : "replay-path-clips-failed"
            : remaining == 0 ? "replay-path-clips-fixed" : "replay-path-clips-partly";
        if (timeline is not null && !CommitReplayViewportTimeline(timeline)) return;
        ShowWorkspaceNotification(Lang.Get("vsdirector:" + message, before, remaining));
        CloseReplayFloatingEditor();
        ComposeInspector();
        ComposeTimeline();
    }

    /// <summary>Red parts on a camera row: the camera is inside a block there.</summary>
    private void DrawReplayPathClips(Guid trackId, Func<double, double> x, double y, double rowHeight, double label, double width)
    {
        int index = 0;
        foreach (DirectorCameraClip clip in owner.ReplayPathClips(trackId))
        {
            double left = Math.Max(label, x(clip.Start) - 2d), right = Math.Min(width, x(clip.End) + 2d);
            if (right > left)
                imGuiTimeline!.Shape($"path-clip-{trackId:N}-{index}", "timeline-clip", left, y + rowHeight / 2 - 4, right - left, 8);
            index++;
        }
    }
}
