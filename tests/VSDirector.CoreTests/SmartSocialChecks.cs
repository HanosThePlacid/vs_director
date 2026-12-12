using VSDirector.Data;

/// <summary>Social smart-preset detectors: group arrival, laugh/shout peaks, duels.</summary>
internal static class SmartSocialChecks
{
    public static void Run()
    {
        GroupArrivesWhenThirdPlayerWalksIn();
        GroupAlreadyTogetherIsNoArrival();
        BriefStepOutIsNoArrival();
        VoicePeakAboveUsualLevel();
        DuelNeedsBothHurtAndClose();
    }

    private static IReadOnlyList<SmartPlayerAt> Walkers(double t, double arriveAt)
    {
        double x = Math.Max(0d, 40d - Math.Max(0d, t) * 40d / arriveAt);
        return [new("a", 0, 70, 0, 0), new("b", 2, 70, 1, 0), new("c", x, 70, 0, 0)];
    }

    private static void GroupArrivesWhenThirdPlayerWalksIn()
    {
        var found = DirectorSmartSocial.Gatherings(t => Walkers(t, 10d), 0d, 30d, 3);
        Check.Equal(1, found.Count);
        Check.True(found[0].Time is > 7d and < 10.5d, "arrival when c is within the group radius");
        Check.Equal(3, found[0].Members.Count);
    }

    private static void GroupAlreadyTogetherIsNoArrival()
    {
        var found = DirectorSmartSocial.Gatherings(_ => [new("a", 0, 70, 0, 0), new("b", 1, 70, 0, 0), new("c", 2, 70, 0, 0)], 0d, 30d, 3);
        Check.Equal(0, found.Count);
    }

    private static void BriefStepOutIsNoArrival()
    {
        var found = DirectorSmartSocial.Gatherings(t =>
            [new("a", 0, 70, 0, 0), new("b", 1, 70, 0, 0), new("c", t is > 5d and < 6d ? 20d : 2d, 70, 0, 0)], 0d, 30d, 3);
        Check.Equal(0, found.Count);
    }

    private static void VoicePeakAboveUsualLevel()
    {
        var values = Enumerable.Repeat(0.05d, 40).ToArray();
        values[20] = 0.4d; values[21] = 0.3d;
        var quiet = Enumerable.Repeat(0.05d, 40).ToArray();
        var peaks = DirectorSmartSocial.VoicePeaks(new Dictionary<string, double[]> { ["a"] = values, ["b"] = quiet }, 10d, 0.25d);
        Check.Equal(1, peaks.Count);
        Check.Equal("a", peaks[0].ActorKey);
        Check.NearlyEqual(15d, peaks[0].Time);
    }

    private static void DuelNeedsBothHurtAndClose()
    {
        double? Near(string x, string y, double t) => (x, y) is ("c", _) or (_, "c") ? 50d : 3d;
        var duels = DirectorSmartSocial.Duels([(1d, "a"), (2d, "c"), (3d, "b"), (6d, "a"), (20d, "b")], Near);
        Check.Equal(1, duels.Count);
        Check.Equal("a", duels[0].A);
        Check.Equal("b", duels[0].B);
        Check.NearlyEqual(1d, duels[0].Start);
        Check.NearlyEqual(6d, duels[0].End);
        Check.Equal(3, duels[0].Hits.Count);
        Check.Equal(0, DirectorSmartSocial.Duels([(1d, "a"), (2d, "a")], Near).Count);
    }
}
