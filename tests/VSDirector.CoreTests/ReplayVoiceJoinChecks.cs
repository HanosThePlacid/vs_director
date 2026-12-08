using VSDirector.Data;
using VSDirector;

/// <summary>
/// Own-voice frames picked up once per game frame arrived with jittered stamps and
/// left millisecond holes of silence inside words (heard as static). Playback and
/// export close those holes; capture no longer creates them.
/// </summary>
internal static class ReplayVoiceJoinChecks
{
    internal static void Run()
    {
        var joiner = new DirectorReplayVoiceJoiner();
        const double block = 0.02;
        Expect(joiner.Place("me", 10.000, block) == 10.000, "first frame plays at its time");
        Expect(Near(joiner.Place("me", 10.028, block), 10.020), "an 8 ms hole is closed");
        Expect(Near(joiner.Place("me", 10.048, block), 10.040), "the stretch keeps the shift");
        Expect(Near(joiner.Place("me", 10.063, block), 10.060), "a further hole is closed too");
        Expect(Near(joiner.Place("them", 10.070, block), 10.070), "speakers are independent");
        Expect(Near(joiner.Place("me", 11.000, block), 11.000), "a real pause starts a new stretch on time");
        Expect(Near(joiner.Place("me", 11.020, block), 11.020), "contiguous frames stay put");

        var drift = new DirectorReplayVoiceJoiner();
        double time = 0d;
        for (int i = 0; i < 40; i++, time += block + 0.009) drift.Place("me", time, block);
        double placed = drift.Place("me", time, block);
        Expect(time - placed <= DirectorReplayVoiceJoiner.MaxShiftSeconds + 1e-9, "shift never exceeds the lip-sync limit");

        var timeline = new DirectorReplayVoiceTimestampTimeline();
        Guid replay = Guid.NewGuid();
        int samples = 960;
        Expect(timeline.Resolve(replay, "me", 5.000, samples) == 5.000, "capture keeps the first stamp");
        Expect(Near(timeline.Resolve(replay, "me", 5.027, samples), 5.020), "capture closes a jitter hole");
        Expect(Near(timeline.Resolve(replay, "me", 5.030, samples), 5.040), "capture still never overlaps");
        Expect(Near(timeline.Resolve(replay, "me", 7.000, samples), 7.000), "capture keeps real pauses");
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
