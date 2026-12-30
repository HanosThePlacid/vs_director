using Vintagestory.API.MathTools;
using VSDirector.Data;
using VSDirector.Replay;
using VSDirector.Runtime;

namespace VSDirector;

/// <summary>Replay cameras and terrain: what comes next in the recording, and clips in hand-placed paths.</summary>
public sealed partial class VSDirectorModSystem
{
    private const double PathClipRefreshSeconds = 2d;
    private readonly Dictionary<Guid, IReadOnlyList<DirectorCameraClip>> replayPathClips = new();
    private long replayPathClipsNextCheck;

    /// <summary>How far a recorded subject moves and turns from now until <paramref name="seconds"/> later.</summary>
    private (double X, double Y, double Z, double TurnDegrees)? ReplayMoveAhead(string actorKey, double seconds)
    {
        if (replay?.ActiveDocument is not { } document || string.IsNullOrEmpty(actorKey)) return null;
        DirectorReplayActorTrack? actor = document.Actors.FirstOrDefault(item => item.ActorKey == actorKey);
        if (actor?.Samples is not { Count: > 1 } samples) return null;
        double now = replay.PreparedPlaybackTimeSeconds;
        if (SampleAt(samples, now) is not { } from || SampleAt(samples, now + seconds) is not { } to || from.Dimension != to.Dimension) return null;
        double dx = to.X - from.X, dy = to.Y - from.Y, dz = to.Z - from.Z;
        if (dx * dx + dy * dy + dz * dz > 30d * 30d) return null; // teleport
        return (dx, dy, dz, GameMath.AngleRadDistance(from.Yaw, to.Yaw) * GameMath.RAD2DEG);
    }

    private readonly Dictionary<(Guid Id, string Actor, double Start, double End), (string ActorKey, long EntityId)?> replayStandIns = new();

    /// <summary>
    /// A follow shot of a player who is not there (respawning, far away) films the closest player instead
    /// of a wall or the void. One choice for the whole shot.
    /// </summary>
    private DirectorReplayElementKeyframe WithStandIn(DirectorReplayElementKeyframe shot, double cameraTime, double end)
    {
        if (!shot.FollowAvoidTerrain || replay?.ActiveDocument is not { } document) return shot;
        double start = replay.PreparedPlaybackTimeSeconds - (cameraTime - shot.TimeSeconds);
        var key = (shot.Id, shot.EntityActorKey, Math.Round(start, 1), end);
        if (!replayStandIns.TryGetValue(key, out var standIn))
        {
            if (replayStandIns.Count >= 256) replayStandIns.Clear();
            DirectorReplayActorTrack? other = document.Actors.FirstOrDefault(item => item.ActorKey == shot.EntityActorKey) is { } actor
                ? DirectorReplaySubject.StandIn(document.Actors, actor, start, Math.Max(0d, end - shot.TimeSeconds)) : null;
            replayStandIns[key] = standIn = other is null ? null : (other.ActorKey, other.EntityId);
        }
        if (standIn is not { } chosen) return shot;
        DirectorReplayElementKeyframe result = shot.DeepClone();
        result.EntityActorKey = chosen.ActorKey;
        result.EntityId = chosen.EntityId;
        return result;
    }

    private (bool Lying, bool Absent) ReplaySubjectState(string actorKey)
    {
        if (replay?.ActiveDocument is not { } document || string.IsNullOrEmpty(actorKey)
            || document.Actors.FirstOrDefault(item => item.ActorKey == actorKey) is not { } actor) return default;
        return DirectorReplaySubject.StateAt(actor, replay.PreparedPlaybackTimeSeconds);
    }

    private static (double X, double Y, double Z, float Yaw, int Dimension)? SampleAt(IReadOnlyList<DirectorReplayActorSample> samples, double time)
    {
        int low = 0, high = samples.Count - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (samples[middle].TimeSeconds <= time) low = middle; else high = middle - 1;
        }
        DirectorReplayActorSample a = samples[low];
        if (Math.Abs(a.TimeSeconds - time) > 2d) return null;
        if (low + 1 >= samples.Count || time <= a.TimeSeconds) return (a.X, a.Y, a.Z, a.Yaw, a.Dimension);
        DirectorReplayActorSample b = samples[low + 1];
        double t = Math.Clamp((time - a.TimeSeconds) / Math.Max(1e-6d, b.TimeSeconds - a.TimeSeconds), 0d, 1d);
        if (a.Dimension != b.Dimension) t = 0d;
        return (a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, t < 0.5d ? a.Yaw : b.Yaw, a.Dimension);
    }

    private DirectorCameraShot? ReplayTrackingShotAt(DirectorReplayElementKeyframe tracking, CameraPreset pose,
        DirectorReplayCameraGuideTarget target, double seconds)
    {
        if (ReplayMoveAhead(tracking.EntityActorKey, seconds) is not { } move) return null;
        (double X, double Y, double Z) camera = (0d, 0d, 0d);
        if (tracking.TrackMode == DirectorReplayTrackMode.OverShoulder)
        {
            if (ReplayMoveAhead(tracking.SecondaryEntityActorKey, seconds) is not { } shoulder) return null;
            camera = (shoulder.X, shoulder.Y, shoulder.Z);
        }
        return new(pose.X + camera.X, pose.Y + camera.Y, pose.Z + camera.Z, target.X + move.X, target.Y + move.Y, target.Z + move.Z);
    }

    private static DirectorCameraShot? ReplayOrbitShotAt(DirectorReplayViewportTimeline timeline, DirectorReplayElementTrack track,
        double time, int dimension)
    {
        if (!DirectorReplayElementTimeline.TrySample(timeline.ElementKeyframes, track.TrackType, track.Id, time,
                out DirectorReplayElementKeyframe orbit) || orbit.Dimension != dimension) return null;
        CameraPreset pose = ReplayOrbitPose(orbit, 70f);
        return new(pose.X, pose.Y, pose.Z, orbit.X, orbit.Y, orbit.Z);
    }

    /// <summary>Parts of this hand-placed camera row that go through blocks, as they are at the current replay time.</summary>
    internal IReadOnlyList<DirectorCameraClip> ReplayPathClips(Guid trackId)
        => replayPathClips.GetValueOrDefault(trackId) ?? Array.Empty<DirectorCameraClip>();

    private IReadOnlyList<DirectorCameraClip> FindReplayPathClips(CameraPath path, IReadOnlyList<DirectorReplayViewportClip> clips)
        => controller is null || IsReplayExporting
            ? Array.Empty<DirectorCameraClip>()
            : DirectorCameraPathClips.Find(path, PathPointSolid, index => clips[index].EndsShot);

    private bool PathPointSolid(double x, double y, double z, int dimension)
        => controller?.CameraBallSolid(x, y, z, dimension) == true;

    /// <summary>Terrain loads and changes during a replay: checks the paths again now and then while the editor is open.</summary>
    private void RefreshReplayPathClips()
    {
        if (capi is null || pathPreview is null || workspace?.IsOpened() != true || replay?.IsPlaying != true || replay.IsLoading || IsReplayExporting) return;
        long now = capi.ElapsedMilliseconds;
        if (now < replayPathClipsNextCheck) return;
        var before = replayPathClips.ToDictionary(item => item.Key, item => item.Value);
        ReplayCameraElementPreviewPaths();
        // Very long paths are checked less often, so this never costs more than a little of the frame rate.
        long cost = capi.ElapsedMilliseconds - now;
        replayPathClipsNextCheck = now + Math.Max((long)(PathClipRefreshSeconds * 1000d), cost * 200L);
        if (before.Count == replayPathClips.Count
            && before.All(item => replayPathClips.TryGetValue(item.Key, out var clips) && clips.SequenceEqual(item.Value))) return;
        pathPreview.Refresh();
        workspace.MarkReplayTimelineDirty();
    }

    /// <summary>The timeline with this camera row moved out of the terrain, or null when nothing got better.</summary>
    internal DirectorReplayViewportTimeline? FixReplayPathClips(DirectorReplayViewportTimeline source, Guid trackId,
        out int before, out int remaining)
    {
        before = remaining = 0;
        DirectorReplayViewportTimeline timeline = source.DeepClone();
        if (controller is null || timeline.Tracks.FirstOrDefault(item => item.Id == trackId) is not { } track
            || !TryBuildReplayCameraElementPath(timeline, track, out CameraPath path, out List<DirectorReplayViewportClip> clips)) return null;
        before = remaining = FindReplayPathClips(path, clips).Count;
        CameraPath? result = DirectorCameraPathClips.Fix(path, PathPointSolid,
            (x, y, z, dimension) => controller.CameraBallSolid(x, y, z, dimension) == false,
            index => clips[index].EndsShot, out List<int> sources, out int left);
        if (result is null) return null;
        remaining = left;
        for (int i = 0; i < result.Keyframes.Count; i++)
        {
            CameraKeyframe frame = result.Keyframes[i];
            DirectorReplayViewportClip clip;
            if (sources[i] >= 0) clip = clips[sources[i]];
            else
            {
                // A new keyframe between two old ones.
                clip = clips[sources[i - 1] >= 0 ? sources[i - 1] : sources.Take(i).Last(index => index >= 0)].DeepClone();
                clip.Id = Guid.NewGuid();
                clip.EndsShot = false;
                clip.TransitionIn = null;
                clip.TimelineStartSeconds = frame.TimeSeconds;
                clip.TrackOrder = timeline.Clips.Max(item => item.TrackOrder) + 1;
                timeline.Clips.Add(clip);
            }
            clip.CameraPose = frame.ToPreset(clip.CameraPose?.Id ?? Guid.Empty, clip.Name);
            clip.CameraInterpolationToNext = frame.InterpolationToNext;
        }
        return timeline;
    }
}
