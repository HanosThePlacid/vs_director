using VSDirector.Data;

/// <summary>Shared smart-preset directing rules: lead/hold, minimum shot, no flip-flop, priority, gaps, 180° side.</summary>
internal static class SmartDirectionChecks
{
    public static void Run()
    {
        LeadAndHoldAroundEvent();
        WeakerBeatDoesNotStealShot();
        DeathCutsInAfterMinimumShot();
        GapsBecomeCalmFillerWithoutSlivers();
        SideAndMirror();
        EffectBudgetSpacesEffects();
    }

    private static void LeadAndHoldAroundEvent()
    {
        var plan = DirectorSmartDirection.Plan([new SmartBeat(10d, 1d, "fight", "a")], 0d, 20d);
        SmartPlannedShot shot = plan.Single(item => item.Beat is not null);
        Check.NearlyEqual(7.5d, shot.Start);
        Check.NearlyEqual(11.5d, shot.End);
        Check.NearlyEqual(0d, plan[0].Start);
        Check.NearlyEqual(20d, plan[^1].End);
        for (int i = 1; i < plan.Count; i++) Check.NearlyEqual(plan[i - 1].End, plan[i].Start);
    }

    private static void WeakerBeatDoesNotStealShot()
    {
        var plan = DirectorSmartDirection.Plan(
            [new SmartBeat(10d, 1d, "fight", "a"), new SmartBeat(10.5d, 1d, "speech", "b", 3d)], 0d, 20d);
        Check.False(plan.Any(item => item.Beat?.ActorKey == "b"), "speech must not cut away from a fight");
    }

    private static void DeathCutsInAfterMinimumShot()
    {
        var plan = DirectorSmartDirection.Plan(
            [new SmartBeat(10d, 1d, "speech", "a", 6d), new SmartBeat(9d, 1d, "death", "b")], 0d, 30d);
        SmartPlannedShot death = plan.Single(item => item.Beat?.Kind == "death");
        Check.True(death.Start <= 9d, "death shot must be on screen when the death happens");
        Check.True(plan.All(item => item.Length >= 2d - 1e-9), "every shot at least the minimum length");
    }

    private static void GapsBecomeCalmFillerWithoutSlivers()
    {
        var plan = DirectorSmartDirection.Plan([new SmartBeat(3d, 1d, "fight", "a"), new SmartBeat(40d, 1d, "fight", "a")], 0d, 45d);
        Check.True(plan.All(item => item.Length >= 2d - 1e-9), "no slivers");
        Check.True(plan.Where(item => item.Beat is null).All(item => item.Length <= 7d + 1e-9), "filler split at max calm length");
        Check.NearlyEqual(45d, plan[^1].End);
    }

    private static void SideAndMirror()
    {
        Check.Equal(1, DirectorSmartDirection.Side(90d, 0d));
        Check.Equal(-1, DirectorSmartDirection.Side(-60d, 0d));
        Check.Equal(0, DirectorSmartDirection.Side(0d, 0d));
        Check.Equal(1, DirectorSmartDirection.Side(0d, 0.6d));
        (double angle, double offset) = DirectorSmartDirection.Mirror(165d, 0.4d);
        Check.Equal(-DirectorSmartDirection.Side(165d, 0.4d), DirectorSmartDirection.Side(angle, offset));
        // Facing -Z is yaw 0 in the follow convention; facing +X is -90.
        Check.NearlyEqual(0d, DirectorSmartDirection.YawToward(0d, 0d, 0d, -5d), 1e-9);
        Check.NearlyEqual(-90d, DirectorSmartDirection.YawToward(0d, 0d, 5d, 0d), 1e-9);
    }

    private static void EffectBudgetSpacesEffects()
    {
        var budget = new SmartEffectBudget(1.5d);
        Check.True(budget.TryClaim(10d));
        Check.False(budget.TryClaim(11d));
        Check.True(budget.TryClaim(11.6d));
    }
}
