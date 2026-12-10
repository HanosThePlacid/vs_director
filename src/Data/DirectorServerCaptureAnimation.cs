using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace VSDirector.Data;

/// <summary>
/// Server recordings store each active animation as its shape animation name, or as
/// "animation|code|speed[|start]" when the meta code or speed differ from the defaults or the
/// animation has been (re)started more than once. The start count lets a slice restart an attack
/// that a mod replays faster than the server samples (it never leaves the active list).
/// </summary>
public static class DirectorServerCaptureAnimation
{
    public static string Encode(string animation, string code, float speed, int start = 0)
        => start > 0
            ? string.Concat(animation, "|", code, "|", speed.ToString("R", CultureInfo.InvariantCulture), "|", start.ToString(CultureInfo.InvariantCulture))
            : string.Concat(animation, "|", code, "|", speed.ToString("R", CultureInfo.InvariantCulture));

    public static (string Animation, string Code, float Speed) Decode(string value)
    {
        var (animation, code, speed, _) = DecodeWithStart(value);
        return (animation, code, speed);
    }

    public static (string Animation, string Code, float Speed, int Start) DecodeWithStart(string value)
    {
        string[] parts = (value ?? string.Empty).Split('|');
        string animation = parts[0];
        string code = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : animation;
        float speed = parts.Length > 2
            && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            && float.IsFinite(parsed) && parsed > 0f
                ? parsed
                : 1f;
        int start = parts.Length > 3 && int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) ? count : 0;
        return (animation, code, speed, start);
    }

    /// <summary>The game's animator advances 30 frames per second times the animation speed.</summary>
    public const float FramesPerSecond = 30f;

    /// <param name="starts">Per-actor start times by animation name, carried across samples so each
    /// state gets the frame it had reached; playback otherwise pins every animation at frame 0.</param>
    public static List<DirectorReplayAnimationSample> ToStates(IEnumerable<string> values, double time = 0d,
        Dictionary<string, (double Time, int Start)>? starts = null)
    {
        var states = new List<DirectorReplayAnimationSample>();
        var present = starts is null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string value in values)
        {
            var (animation, code, speed, serial) = DecodeWithStart(value);
            if (animation.Length == 0) continue;
            float? frame = null;
            if (starts is not null)
            {
                present!.Add(animation);
                if (!starts.TryGetValue(animation, out var known) || known.Start != serial) starts[animation] = known = (time, serial);
                double start = known.Time;
                frame = (float)Math.Max(0d, time - start) * FramesPerSecond * speed;
            }
            states.Add(new DirectorReplayAnimationSample
            {
                Code = code,
                StateCode = animation,
                AnimationSpeed = speed,
                RecordedFrame = frame,
                Weight = 1f,
                BlendedWeight = 1f,
                EasingFactor = 1f
            });
        }
        if (starts is not null)
        {
            foreach (string ended in starts.Keys.Where(key => !present!.Contains(key)).ToList()) starts.Remove(ended);
        }
        return states;
    }

    public static string Name(string value)
    {
        int bar = (value ?? string.Empty).IndexOf('|');
        return bar < 0 ? value ?? string.Empty : value![..bar];
    }
}
