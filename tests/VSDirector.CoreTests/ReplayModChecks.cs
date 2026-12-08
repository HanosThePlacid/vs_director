using VSDirector.Data;

/// <summary>
/// Each replay keeps the mod list it was recorded with. The list must be
/// readable from the file header alone (the replay list shows it without
/// loading the recording) and compared with the mods loaded now.
/// </summary>
internal static class ReplayModChecks
{
    internal static void Run()
    {
        var compared = DirectorReplayModCheck.Compare(
            ["game@1.21.6", "aegiscombat@0.1.39", "vsdirector@1.0.4-pre.3", "stonequarry@3.4.0", "bad", "aegiscombat@0.1.39"],
            ["game@1.21.6", "vsdirectorfork@1.0.4-pre.26", "stonequarry@3.5.0"]);
        Expect(compared.Count == 5, "duplicates collapse");
        Expect(compared[0].Id == "aegiscombat" && compared[0].Missing, "missing mods sort first");
        Expect(compared[1].Id == "bad" && compared[1].Missing && compared[1].RecordedVersion == "", "an entry without version still compares");
        Expect(compared.Single(m => m.Id == "vsdirector") is { Missing: false }, "the fork stands in for the original");
        Expect(compared.Single(m => m.Id == "stonequarry") is { Missing: false, VersionDiffers: true, LoadedVersion: "3.5.0" }, "version change is reported");
        Expect(compared.Single(m => m.Id == "game") is { Missing: false, VersionDiffers: false }, "same version is plain");
        Expect(DirectorReplayModCheck.Missing(null, ["game@1"]).Count == 0, "unknown list never warns");
        Expect(DirectorReplayModCheck.Missing(["GAME@1"], ["game@1"]).Count == 0, "ids ignore case");

        string folder = Path.Combine(Path.GetTempPath(), "director-mods-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string path = Path.Combine(folder, "take.vsdreplay.gz");
            var document = new DirectorReplayDocument
            {
                Name = "Take",
                WorldId = "server",
                World = new DirectorReplayWorldInfo { WorldId = "server", Label = "PvP", Mods = ["aegis@1.13.0", "game@1.21.6"] }
            };
            document.Ids = new DirectorReplayIdTable();
            for (int id = 1; id < 40000; id++) document.Ids.Blocks[id] = "game:block-" + id;
            DirectorReplayIO.Save(path, document);
            var header = DirectorReplayIO.TryReadWorldInfo(path);
            Expect(header?.Label == "PvP" && header.Mods.SequenceEqual(["aegis@1.13.0", "game@1.21.6"]), "world header read without the body");

            string bare = Path.Combine(folder, "old.vsdreplay.gz");
            DirectorReplayIO.Save(bare, new DirectorReplayDocument { Name = "Old", WorldId = "here" });
            Expect(DirectorReplayIO.TryReadWorldInfo(bare) is null, "replay without header gives null");

            string broken = Path.Combine(folder, "broken.vsdreplay.gz");
            File.WriteAllBytes(broken, [1, 2, 3]);
            Expect(DirectorReplayIO.TryReadWorldInfo(broken) is null, "damaged file gives null");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void Expect(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
