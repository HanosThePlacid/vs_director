using VSDirector.Data;
using VSDirector.Runtime;

namespace VSDirector.Replay;

/// <summary>
/// Where replay sound is heard from. By default that is the camera, so sound fades as the
/// camera moves away. With "hear from the filmed player" on, the position is the subject of
/// the active camera element (the followed or tracked actor, or the middle of a group shot)
/// while the direction stays the camera's, so left/right still matches the picture. Used by
/// live playback, the sound range check and the video exporters alike.
/// </summary>
internal static class DirectorReplayAudioListener
{
    private sealed record Focus(double X, double Y, double Z, int Dimension, long SetAtMs);

    /// <summary>A focus older than this belongs to a camera element that is no longer evaluated.</summary>
    private const long FocusLifetimeMs = 1000;

    /// <summary>Follow targets report their feet; lift the ear to head height.</summary>
    private const double EarHeight = 1.5d;

    private static Focus? focus;

    /// <summary>Called once per replay camera evaluation with the active element's subject (or null).</summary>
    internal static void SetFocus(DirectorReplayCameraGuideTarget? target, bool targetIsFeet)
    {
        Volatile.Write(ref focus, target is { } value
            ? new Focus(value.X, value.Y + (targetIsFeet ? EarHeight : 0d), value.Z, value.Dimension, Environment.TickCount64)
            : null);
    }

    internal static void Clear() => Volatile.Write(ref focus, null);

    internal static bool ListenFromFocus
        => DirectorReplayVisualRuntime.Current?.Audio.ListenFromFocus == true;

    /// <summary>The camera pose with its position moved to the focus when that option is on.</summary>
    internal static CameraPreset Apply(CameraPreset pose)
    {
        if (!ListenFromFocus
            || Volatile.Read(ref focus) is not Focus current
            || Environment.TickCount64 - current.SetAtMs > FocusLifetimeMs)
        {
            return pose;
        }

        CameraPreset moved = pose.DeepClone();
        moved.X = current.X;
        moved.Y = current.Y;
        moved.Z = current.Z;
        moved.Dimension = current.Dimension;
        return moved;
    }
}
