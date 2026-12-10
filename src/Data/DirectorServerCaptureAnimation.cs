using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace VSDirector.Data;

/// <summary>
/// Server recordings store each active animation as its shape animation name, or as
/// "animation|code|speed" when the meta code or speed differ from the defaults.
/// </summary>
public static class DirectorServerCaptureAnimation
{
    public static string Encode(string animation, string code, float speed)
        => string.Concat(animation, "|", code, "|", speed.ToString("R", CultureInfo.InvariantCulture));

    public static (string Animation, string Code, float Speed) Decode(string value)
    {
        string[] parts = (value ?? string.Empty).Split('|');
        string animation = parts[0];
        string code = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : animation;
        float speed = parts.Length > 2
            && float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            && float.IsFinite(parsed) && parsed > 0f
                ? parsed
                : 1f;
        return (animation, code, speed);
    }

    /// <summary>The game's animator advances 30 frames per second times the animation speed.</summary>
    public const float FramesPerSecond = 30f;

    /// <param name="starts">Per-actor start times by animation name, carried across samples so each
    /// state gets the frame it had reached; playback otherwise pins every animation at frame 0.</param>
    public static List<DirectorReplayAnimationSample> ToStates(IEnumerable<string> values, double time = 0d,
        Dictionary<string, double>? starts = null)
    {
        var states = new List<DirectorReplayAnimationSample>();
        var present = starts is null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string value in values)
        {
            var (animation, code, speed) = Decode(value);
            if (animation.Length == 0) continue;
            float? frame = null;
            if (starts is not null)
            {
                present!.Add(animation);
                if (!starts.TryGetValue(animation, out double start)) starts[animation] = start = time;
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
