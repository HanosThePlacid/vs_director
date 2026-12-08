namespace VSDirector.Data;

/// <summary>
/// Closes the short silent gaps between consecutive voice frames of one speaker.
///
/// Voice frames were stamped with the game-frame clock, not the audio clock. A
/// microphone delivers a steady 20 ms block every 20 ms, but the game picks them up
/// once per rendered frame, so their stamps jitter by a few milliseconds. Frames
/// stamped late leave a 1-40 ms hole of digital silence in the middle of a word,
/// several times a second, which is heard as crackle ("static"). Measured on a real
/// take: about six such holes per second of own speech.
///
/// Within one stretch of speech the audio itself is contiguous, so a gap up to
/// <see cref="MaxJoinSeconds"/> is closed by playing the frame right after the
/// previous one. Each closed gap moves the rest of that stretch earlier by the same
/// amount; a longer pause (real silence between sentences) starts a new stretch at
/// its recorded time, so lip sync never drifts by more than <see cref="MaxShiftSeconds"/>.
/// </summary>
public sealed class DirectorReplayVoiceJoiner
{
    public const double MaxJoinSeconds = 0.1;
    public const double MaxShiftSeconds = 0.25;
    private readonly Dictionary<string, (double End, double Shift)> sources = new(StringComparer.Ordinal);

    /// <summary>Start time to play <paramref name="frame"/> at. Call once per frame, in time order.</summary>
    public double Place(DirectorReplayVoiceFrame frame)
        => Place(Key(frame), frame.TimeSeconds, frame.Pcm16.Length / (2d * DirectorReplayVoiceFrame.SampleRate));

    public double Place(string key, double timeSeconds, double durationSeconds)
    {
        double start = timeSeconds;
        double shift = 0d;
        if (sources.TryGetValue(key, out var previous))
        {
            double shifted = timeSeconds - previous.Shift;
            double gap = shifted - previous.End;
            if (gap <= 0d)
            {
                // On time, or early by part of an earlier correction: never overlap.
                start = previous.End;
                shift = timeSeconds - start;
            }
            else if (gap <= MaxJoinSeconds && previous.Shift + gap <= MaxShiftSeconds)
            {
                start = previous.End;
                shift = previous.Shift + gap;
            }
        }

        sources[key] = (start + Math.Max(0d, durationSeconds), shift);
        return start;
    }

    public void Reset() => sources.Clear();

    public static string Key(DirectorReplayVoiceFrame frame)
        => string.IsNullOrEmpty(frame.SourceId) ? frame.SpeakerId : frame.SourceId;
}
