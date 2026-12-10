namespace VSDirector.Data;

/// <summary>
/// File names that are valid on every OS. A Linux server's Path.GetInvalidFileNameChars allows
/// ':' and friends; on Windows "19:05" then becomes an NTFS side stream and an empty file.
/// </summary>
public static class DirectorSafeFileName
{
    private static readonly char[] Invalid = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static string Clean(string name)
    {
        var chars = name.Select(c => c < 32 || Invalid.Contains(c) ? '-' : c).ToArray();
        string clean = new string(chars).Trim().TrimEnd('.');
        return clean.Length == 0 ? "replay" : clean;
    }
}
