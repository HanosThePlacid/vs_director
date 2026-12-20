namespace VSDirector.Runtime;

/// <summary>
/// Finished gun camera offsets (weapon-locked shots), per lens set: "" = FOV 40 top, "90"/"115" top,
/// "Blade40/90/115" = locked to blade. Were hidden config settings until 1.5.9; values are the tuned defaults.
/// </summary>
internal static class DirectorGunCameraTuning
{
    internal static readonly IReadOnlyDictionary<string, double> Values = new Dictionary<string, double>
    {
        ["LongPast"] = -0.135d,
        ["LongSide"] = 0.095d,
        ["LongHeight"] = 0.055d,
        ["SidearmPast"] = -0.09d,
        ["SidearmSide"] = 0.1d,
        ["SidearmHeight"] = 0.115d,
        ["SidearmTopTilt"] = 30d,
        ["90LongPast"] = -0.165d,
        ["90LongSide"] = 0.115d,
        ["90LongHeight"] = 0.06d,
        ["90SidearmPast"] = -0.15d,
        ["90SidearmSide"] = 0.17d,
        ["90SidearmHeight"] = 0.02d,
        ["90SidearmTopTilt"] = 40d,
        ["115LongPast"] = -0.18d,
        ["115LongSide"] = 0.13d,
        ["115LongHeight"] = 0.06d,
        ["115SidearmPast"] = -0.12d,
        ["115SidearmSide"] = 0.1d,
        ["115SidearmHeight"] = 0.22d,
        ["115SidearmTopTilt"] = 30.035d,
        ["Blade40LongPast"] = -0.07d,
        ["Blade40LongSide"] = 0.05d,
        ["Blade40LongHeight"] = 0.06d,
        ["Blade40SidearmPast"] = -0.07d,
        ["Blade40SidearmSide"] = 0.045d,
        ["Blade40SidearmHeight"] = 0.2d,
        ["Blade40SidearmTopTilt"] = -5d,
        ["Blade90LongPast"] = 0.12d,
        ["Blade90LongSide"] = 0.1d,
        ["Blade90LongHeight"] = 0.06d,
        ["Blade90SidearmPast"] = -0.12d,
        ["Blade90SidearmSide"] = 0.1d,
        ["Blade90SidearmHeight"] = -0.01d,
        ["Blade90SidearmTopTilt"] = 0d,
        ["Blade115LongPast"] = 0.1d,
        ["Blade115LongSide"] = 0.1d,
        ["Blade115LongHeight"] = 0.06d,
        ["Blade115SidearmPast"] = -0.17d,
        ["Blade115SidearmSide"] = 0.1d,
        ["Blade115SidearmHeight"] = -0.01d,
        ["Blade115SidearmTopTilt"] = 0d
    };
}
