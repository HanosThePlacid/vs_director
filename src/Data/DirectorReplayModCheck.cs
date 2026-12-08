namespace VSDirector.Data;

/// <summary>One mod from a replay's recorded mod list, compared with the mods loaded now.</summary>
public sealed record DirectorReplayModEntry(string Id, string RecordedVersion, string LoadedVersion)
{
    public bool Missing => LoadedVersion.Length == 0;

    public bool VersionDiffers => !Missing && RecordedVersion.Length > 0
        && !string.Equals(RecordedVersion, LoadedVersion, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Compares the mods a replay was recorded with ("modid@version", as stored in
/// <see cref="DirectorReplayWorldInfo.Mods"/>) against the mods loaded now.
/// Blocks, items and block entities from a mod that is not loaded cannot be
/// shown, so a replay opened without them looks different from the recording.
/// </summary>
public static class DirectorReplayModCheck
{
    // The original VS Director and this fork read the same replays.
    private static readonly string[][] Equivalent = [["vsdirector", "vsdirectorfork"]];

    public static (string Id, string Version) Split(string? entry)
    {
        string text = entry?.Trim() ?? string.Empty;
        int at = text.IndexOf('@');
        return at < 0 ? (text, string.Empty) : (text[..at].Trim(), text[(at + 1)..].Trim());
    }

    /// <summary>Every recorded mod, missing ones first, then by id.</summary>
    public static IReadOnlyList<DirectorReplayModEntry> Compare(
        IEnumerable<string>? recorded,
        IEnumerable<string> loaded)
    {
        Dictionary<string, string> loadedVersions = new(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in loaded)
        {
            (string id, string version) = Split(entry);
            if (id.Length > 0)
            {
                loadedVersions[id] = version;
            }
        }

        Dictionary<string, DirectorReplayModEntry> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string entry in recorded ?? [])
        {
            (string id, string version) = Split(entry);
            if (id.Length == 0 || result.ContainsKey(id))
            {
                continue;
            }

            result[id] = new DirectorReplayModEntry(id, version, LoadedVersion(id, loadedVersions));
        }

        return result.Values
            .OrderBy(mod => mod.Missing ? 0 : 1)
            .ThenBy(mod => mod.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>Ids of recorded mods that are not loaded now.</summary>
    public static IReadOnlyList<string> Missing(IEnumerable<string>? recorded, IEnumerable<string> loaded)
        => Compare(recorded, loaded).Where(mod => mod.Missing).Select(mod => mod.Id).ToArray();

    private static string LoadedVersion(string id, Dictionary<string, string> loaded)
    {
        if (loaded.TryGetValue(id, out string? version))
        {
            return version.Length > 0 ? version : "?";
        }

        foreach (string[] group in Equivalent)
        {
            if (!group.Contains(id, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (string other in group)
            {
                if (loaded.TryGetValue(other, out string? otherVersion))
                {
                    return otherVersion.Length > 0 ? $"{other}@{otherVersion}" : other;
                }
            }
        }

        return string.Empty;
    }
}
