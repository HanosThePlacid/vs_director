using System.Net.Http;
using System.Text.Json;

namespace VSDirector.Data;

/// <summary>One downloadable release of a mod on the official mod database.</summary>
internal sealed record DirectorModDbRelease(string ModId, string Version, string FileName, string Url, string[] GameVersions);

/// <summary>
/// Looks up and downloads mods from mods.vintagestory.at, so a replay recorded
/// with mods that are missing now can fetch them.
/// </summary>
internal static class DirectorModDbClient
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(60),
        DefaultRequestHeaders = { { "User-Agent", "VSDirectorFork/1.0" } }
    };

    /// <summary>
    /// The release to install for <paramref name="modId"/>: the recorded version if
    /// ModDB still has it, otherwise the newest release for this game version,
    /// otherwise the newest release. Null when the mod is not on ModDB.
    /// </summary>
    internal static async Task<(DirectorModDbRelease? Release, bool ExactVersion)> FindAsync(
        string modId, string recordedVersion, string gameVersion, CancellationToken token)
    {
        using HttpResponseMessage response = await Http.GetAsync(
            "https://mods.vintagestory.at/api/mod/" + Uri.EscapeDataString(modId), token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return (null, false);
        using JsonDocument json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
        JsonElement root = json.RootElement;
        if (Text(root, "statuscode") != "200"
            || !root.TryGetProperty("mod", out JsonElement mod)
            || !mod.TryGetProperty("releases", out JsonElement releases)
            || releases.ValueKind != JsonValueKind.Array) return (null, false);

        List<DirectorModDbRelease> list = new();
        foreach (JsonElement release in releases.EnumerateArray())
        {
            string url = Text(release, "mainfile");
            string fileName = Path.GetFileName(Text(release, "filename"));
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps
                || fileName.Length == 0 || !fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            string[] tags = release.TryGetProperty("tags", out JsonElement tagList) && tagList.ValueKind == JsonValueKind.Array
                ? tagList.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToArray()
                : [];
            string id = Text(release, "modidstr");
            list.Add(new DirectorModDbRelease(id.Length > 0 ? id : modId, Text(release, "modversion"), fileName, url, tags));
        }
        if (list.Count == 0) return (null, false);

        // ModDB lists releases newest first.
        DirectorModDbRelease? exact = list.FirstOrDefault(r =>
            string.Equals(r.Version, recordedVersion, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return (exact, true);
        DirectorModDbRelease? forGame = list.FirstOrDefault(r => r.GameVersions.Contains(gameVersion));
        return (forGame ?? list[0], false);
    }

    /// <summary>Downloads the release into <paramref name="modsDirectory"/>. Returns the file path.</summary>
    internal static async Task<string> DownloadAsync(DirectorModDbRelease release, string modsDirectory, CancellationToken token)
    {
        Directory.CreateDirectory(modsDirectory);
        string target = Path.Combine(modsDirectory, release.FileName);
        if (File.Exists(target)) return target;
        string partial = target + ".part";
        using (HttpResponseMessage response = await Http.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await using Stream source = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using FileStream file = new(partial, FileMode.Create, FileAccess.Write, FileShare.None);
            await source.CopyToAsync(file, token).ConfigureAwait(false);
        }
        File.Move(partial, target, overwrite: true);
        return target;
    }

    private static string Text(JsonElement element, string key) => element.TryGetProperty(key, out JsonElement value)
        ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty
        }
        : string.Empty;
}
