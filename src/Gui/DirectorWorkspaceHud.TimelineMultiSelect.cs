using Vintagestory.API.Client;
using VSDirector.Data;

namespace VSDirector.Gui;

/// <summary>
/// Box selection on the replay timeline: left-drag over empty timeline space to select
/// every element keyframe and camera element the box touches (Shift adds to the
/// selection), then drag any selected item to move them all together, or press Delete
/// to remove them all. Each move or delete is one timeline edit, so one undo.
/// </summary>
internal sealed partial class DirectorWorkspaceHud
{
    private readonly record struct ReplayTimelineHit(Guid Id, double X, double Top, double Bottom);

    /// <summary>Selected element keyframe and camera clip ids.</summary>
    private readonly HashSet<Guid> replayMultiSelection = new();
    private readonly HashSet<Guid> replayMarqueeBaseSelection = new();
    /// <summary>Where every key was drawn in the last timeline build, in local timeline units.</summary>
    private readonly List<ReplayTimelineHit> replayTimelineHits = new();
    private bool replayMarqueeActive;
    private double replayMarqueeStartX, replayMarqueeStartY, replayMarqueeX, replayMarqueeY;
    private bool replayGroupDragActive;
    private bool replayGroupDragMoved;
    private Guid replayGroupDragAnchorId;
    private double replayGroupDragStartMouseX;
    private double replayGroupDragOffsetSeconds;
    private double replayGroupDragMinOffset, replayGroupDragMaxOffset;

    private bool ReplayTimelineGroupDragging => replayGroupDragActive;

    private double ReplayTimelineLocalX(double mouseX)
        => (mouseX - replayTimelineBounds!.renderX) / Math.Max(.001, GuiElement.scaled(1));

    private double ReplayTimelineLocalYAbsolute(double mouseY)
        => (mouseY - replayTimelineBounds!.renderY) / Math.Max(.001, GuiElement.scaled(1));

    private void RecordReplayTimelineHit(Guid id, double x, double rowY, double rowHeight)
        => replayTimelineHits.Add(new ReplayTimelineHit(id, x, rowY, rowY + rowHeight));

    /// <summary>Time to draw a keyframe or clip at, following a group drag in progress.</summary>
    private double ReplayGroupDisplayTime(Guid id, double time)
        => replayGroupDragActive && replayMultiSelection.Contains(id) ? time + replayGroupDragOffsetSeconds : time;

    private Guid? ReplayTimelineHitAt(double mouseX, double mouseY)
    {
        if (replayTimelineBounds is null) return null;
        double x = ReplayTimelineLocalX(mouseX), y = ReplayTimelineLocalYAbsolute(mouseY);
        double radius = ReplayTimelineTrackHeight * .5d;
        ReplayTimelineHit? best = null;
        foreach (ReplayTimelineHit hit in replayTimelineHits)
        {
            if (y < hit.Top || y >= hit.Bottom || Math.Abs(hit.X - x) > radius) continue;
            if (best is null || Math.Abs(hit.X - x) < Math.Abs(best.Value.X - x)) best = hit;
        }
        return best?.Id;
    }

    /// <summary>
    /// Left press in the replay timeline content. Starts a group drag on a selected item,
    /// toggles an item with Shift, or starts a selection box on empty space. Returns false
    /// to let single-item clicks, the ruler and the export range behave as before.
    /// </summary>
    private bool TryBeginReplayTimelineMultiSelect(int mouseX, int mouseY)
    {
        if (replayTimelineBounds is null || ReplayTimelineRulerContains(mouseX, mouseY)) return false;
        double localY = ReplayTimelineLocalYAbsolute(mouseY);
        double contentBottom = replayTimelineBounds.OuterHeight / Math.Max(.001, GuiElement.scaled(1)) - TimelineFooterHeight;
        if (localY < ReplayTimelineHeaderHeight || localY >= contentBottom) return false;

        bool shift = IsShiftDown();
        if (ReplayTimelineHitAt(mouseX, mouseY) is Guid hit)
        {
            if (shift)
            {
                // Shift-click adds the item that is already selected on its own, then toggles.
                if (replayMultiSelection.Count == 0)
                {
                    if (selectedReplayElementKeyframeId != Guid.Empty) replayMultiSelection.Add(selectedReplayElementKeyframeId);
                    if (selectedReplayViewportClipId != Guid.Empty) replayMultiSelection.Add(selectedReplayViewportClipId);
                }
                if (!replayMultiSelection.Remove(hit)) replayMultiSelection.Add(hit);
                ComposeTimeline();
                return true;
            }
            if (replayMultiSelection.Count > 1 && replayMultiSelection.Contains(hit))
            {
                BeginReplayGroupDrag(hit, mouseX);
                return true;
            }
            replayMultiSelection.Clear();
            return false;
        }

        // A key near the cursor (wider grab zone than the hit box) is a drag, not a box select.
        if (!shift && FindReplayElementKeyframeAt(mouseX, mouseY) is not null) return false;
        if (!shift) replayMultiSelection.Clear();
        replayMarqueeBaseSelection.Clear();
        replayMarqueeBaseSelection.UnionWith(replayMultiSelection);
        replayMarqueeActive = true;
        replayMarqueeStartX = replayMarqueeX = ReplayTimelineLocalX(mouseX);
        replayMarqueeStartY = replayMarqueeY = localY;
        ComposeTimeline();
        return true;
    }

    private void UpdateReplayTimelineMarquee(int mouseX, int mouseY)
    {
        if (replayTimelineBounds is null) return;
        replayMarqueeX = ReplayTimelineLocalX(mouseX);
        replayMarqueeY = ReplayTimelineLocalYAbsolute(mouseY);
        double left = Math.Min(replayMarqueeStartX, replayMarqueeX), right = Math.Max(replayMarqueeStartX, replayMarqueeX);
        double top = Math.Min(replayMarqueeStartY, replayMarqueeY), bottom = Math.Max(replayMarqueeStartY, replayMarqueeY);
        replayMultiSelection.Clear();
        replayMultiSelection.UnionWith(replayMarqueeBaseSelection);
        foreach (ReplayTimelineHit hit in replayTimelineHits)
        {
            if (hit.X >= left - 6 && hit.X <= right + 6 && hit.Bottom > top && hit.Top < bottom)
            {
                replayMultiSelection.Add(hit.Id);
            }
        }
        ComposeTimeline();
    }

    private void FinishReplayTimelineMarquee()
    {
        replayMarqueeActive = false;
        replayMarqueeBaseSelection.Clear();
        if (replayMultiSelection.Count > 0)
        {
            // The box replaces the single selection so the inspector does not edit one of many.
            selectedReplayElementKeyframeId = Guid.Empty;
            selectedReplayViewportClipId = Guid.Empty;
            replayElementFieldsId = Guid.Empty;
            ComposeInspector();
        }
        ComposeTimeline();
    }

    private void BeginReplayGroupDrag(Guid anchor, int mouseX)
    {
        DirectorReplayViewportTimeline timeline = CurrentReplayViewportTimeline();
        var times = timeline.ElementKeyframes.Where(frame => replayMultiSelection.Contains(frame.Id)).Select(frame => frame.TimeSeconds)
            .Concat(timeline.Clips.Where(clip => replayMultiSelection.Contains(clip.Id)).Select(clip => clip.TimelineStartSeconds))
            .ToList();
        if (times.Count == 0)
        {
            replayMultiSelection.Clear();
            return;
        }
        replayGroupDragActive = true;
        replayGroupDragMoved = false;
        replayGroupDragAnchorId = anchor;
        replayGroupDragStartMouseX = mouseX;
        replayGroupDragOffsetSeconds = 0d;
        replayGroupDragMinOffset = -times.Min();
        replayGroupDragMaxOffset = Math.Max(0d, owner.ReplayDurationSeconds - times.Max());
    }

    private void UpdateReplayGroupDrag(int mouseX)
    {
        double pixelsPerSecond = GuiElement.scaled(ReplayTimelinePixelsPerTick) * ReplayTimelineTicksPerSecond;
        double delta = mouseX - replayGroupDragStartMouseX;
        if (!replayGroupDragMoved && Math.Abs(delta) < GuiElement.scaled(3)) return;
        replayGroupDragMoved = true;
        double offset = Math.Round(delta / Math.Max(.001, pixelsPerSecond) * ReplayTimelineTicksPerSecond) / ReplayTimelineTicksPerSecond;
        replayGroupDragOffsetSeconds = Math.Clamp(offset, replayGroupDragMinOffset, replayGroupDragMaxOffset);
        ComposeTimeline();
    }

    private void FinishReplayGroupDrag()
    {
        bool dragged = replayGroupDragMoved;
        bool moved = dragged && Math.Abs(replayGroupDragOffsetSeconds) > 1e-9;
        double offset = replayGroupDragOffsetSeconds;
        Guid anchor = replayGroupDragAnchorId;
        replayGroupDragActive = false;
        replayGroupDragMoved = false;
        replayGroupDragOffsetSeconds = 0d;
        replayGroupDragAnchorId = Guid.Empty;
        if (dragged && !moved)
        {
            ComposeTimeline();
            return;
        }
        if (!dragged)
        {
            // A plain click on one of the selected items picks just that one.
            replayMultiSelection.Clear();
            if (CurrentReplayViewportTimeline().ElementKeyframes.Any(frame => frame.Id == anchor))
            {
                BeginReplayAuxiliaryKeyframeDrag(ReplayAuxiliaryKeyframeDragKind.Element, anchor, replayGroupDragStartMouseX);
                FinishReplayAuxiliaryKeyframeDrag();
                return;
            }
            ComposeTimeline();
            return;
        }

        DirectorReplayViewportTimeline timeline = owner.ReplayViewportTimeline;
        foreach (DirectorReplayElementKeyframe frame in timeline.ElementKeyframes)
        {
            if (replayMultiSelection.Contains(frame.Id))
            {
                frame.TimeSeconds = ReplayTimelineTickAt(Math.Max(0d, frame.TimeSeconds + offset)) / ReplayTimelineTicksPerSecond;
            }
        }
        foreach (DirectorReplayViewportClip clip in timeline.Clips)
        {
            if (replayMultiSelection.Contains(clip.Id))
            {
                clip.TimelineStartSeconds = Math.Max(0d, clip.TimelineStartSeconds + offset);
            }
        }
        replayElementFieldsId = Guid.Empty;
        replayViewportFieldsId = Guid.Empty;
        CommitReplayViewportTimeline(timeline);
        ComposeInspector();
        ComposeTimeline();
    }

    /// <summary>Deletes every box-selected keyframe and camera element. True when handled.</summary>
    private bool DeleteReplayTimelineMultiSelection()
    {
        if (replayMultiSelection.Count == 0) return false;
        DirectorReplayViewportTimeline timeline = owner.ReplayViewportTimeline;
        var ids = new HashSet<Guid>(replayMultiSelection);
        foreach (DirectorReplayElementKeyframe frame in timeline.ElementKeyframes.Where(frame => ids.Contains(frame.Id)).ToList())
        {
            // A timelapse is a start/end pair; never leave half of one behind.
            if (frame.TrackType == DirectorReplayElementTrackType.Timelapse
                && DirectorReplayTimelapse.TryFindPair(timeline.ElementKeyframes, frame.TrackId, frame.Id, out DirectorReplayTimelapsePair pair))
            {
                ids.Add(pair.Start.Id);
                ids.Add(pair.End.Id);
            }
        }
        int removed = timeline.ElementKeyframes.RemoveAll(frame => ids.Contains(frame.Id))
            + timeline.Clips.RemoveAll(clip => ids.Contains(clip.Id));
        replayMultiSelection.Clear();
        if (removed == 0)
        {
            ComposeTimeline();
            return true;
        }
        if (ids.Contains(selectedReplayElementKeyframeId)) selectedReplayElementKeyframeId = Guid.Empty;
        if (ids.Contains(selectedReplayViewportClipId)) selectedReplayViewportClipId = Guid.Empty;
        replayElementFieldsId = Guid.Empty;
        replayViewportFieldsId = Guid.Empty;
        if (CommitReplayViewportTimeline(timeline))
        {
            ComposeInspector();
            ComposeTimeline();
            CloseReplayFloatingEditor();
        }
        return true;
    }

    private void DrawReplayTimelineMarquee()
    {
        if (!replayMarqueeActive || imGuiTimeline is null) return;
        double left = Math.Min(replayMarqueeStartX, replayMarqueeX), top = Math.Min(replayMarqueeStartY, replayMarqueeY);
        double width = Math.Abs(replayMarqueeX - replayMarqueeStartX), height = Math.Abs(replayMarqueeY - replayMarqueeStartY);
        if (width < 1 && height < 1) return;
        imGuiTimeline.Shape("marquee", "timeline-marquee selected", left, top, Math.Max(1, width), Math.Max(1, height));
    }
}
