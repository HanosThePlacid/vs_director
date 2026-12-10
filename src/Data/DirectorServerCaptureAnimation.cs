using System;
using System.Collections.Generic;
using System.Globalization;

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

    public static List<DirectorReplayAnimationSample> ToStates(IEnumerable<string> values)
    {
        var states = new List<DirectorReplayAnimationSample>();
        foreach (string value in values)
        {
            var (animation, code, speed) = Decode(value);
            if (animation.Length == 0) continue;
            states.Add(new DirectorReplayAnimationSample
            {
                Code = code,
                StateCode = animation,
                AnimationSpeed = speed,
                Weight = 1f,
                BlendedWeight = 1f,
                EasingFactor = 1f
            });
        }
        return states;
    }

    public static string Name(string value)
    {
        int bar = (value ?? string.Empty).IndexOf('|');
        return bar < 0 ? value ?? string.Empty : value![..bar];
    }
}
