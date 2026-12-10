using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace VSDirector.Data;

/// <summary>
/// "First time" progress moments for auto highlights: the first copper, tin and clay a
/// player gets, the first chest they open and the first trader they meet.
/// </summary>
public static class DirectorDiscovery
{
    public const string Copper = "copper";
    public const string Tin = "tin";
    public const string Clay = "clay";
    public const string Chest = "chest";
    public const string Trader = "trader";

    public static readonly string[] Kinds = [Copper, Tin, Clay, Chest, Trader];

    /// <summary>Kind for a block or item code a player broke, picked up or got; null if none.</summary>
    public static string? ClassifyResource(string? code)
    {
        if (string.IsNullOrEmpty(code)) return null;
        string path = Path(code);
        if (path.Contains("nativecopper", StringComparison.Ordinal) || path.StartsWith("metalbit-copper", StringComparison.Ordinal)) return Copper;
        if (path.Contains("cassiterite", StringComparison.Ordinal) || path.StartsWith("metalbit-tin", StringComparison.Ordinal)) return Tin;
        // Raw clay blocks in the ground (rawclay-blue-none, ...) and the clay items they drop.
        if (path.StartsWith("rawclay-", StringComparison.Ordinal) || path is "clay-blue" or "clay-red" or "clay-fire") return Clay;
        return null;
    }

    /// <summary>True for loot containers found in the world: chests, trunks and loot vessels.</summary>
    public static bool IsChest(string? code)
    {
        if (string.IsNullOrEmpty(code)) return false;
        string path = Path(code);
        return path.StartsWith("chest", StringComparison.Ordinal) || path.StartsWith("trunk", StringComparison.Ordinal)
            || path.StartsWith("lootvessel", StringComparison.Ordinal) || path.StartsWith("labeledchest", StringComparison.Ordinal);
    }

    public static bool IsTrader(string? entityCode)
        => !string.IsNullOrEmpty(entityCode) && Path(entityCode).Contains("trader", StringComparison.Ordinal);

    public static string Label(string kind, string playerName)
    {
        string what = kind switch
        {
            Copper => "first copper",
            Tin => "first tin",
            Clay => "first clay",
            Chest => "first chest found",
            Trader => "first trader met",
            _ => kind
        };
        return string.IsNullOrWhiteSpace(playerName) ? what : $"{playerName} · {what}";
    }

    /// <summary>Reads a discovery marker label back ("Ana · first copper" -> Ana, copper).</summary>
    public static bool TryParseLabel(string? label, out string playerName, out string kind)
    {
        playerName = string.Empty;
        kind = string.Empty;
        if (string.IsNullOrWhiteSpace(label)) return false;
        int dot = label.LastIndexOf(" · ", StringComparison.Ordinal);
        string what = dot >= 0 ? label[(dot + 3)..] : label;
        foreach (string candidate in Kinds)
        {
            if (!string.Equals(Label(candidate, string.Empty), what, StringComparison.Ordinal)) continue;
            kind = candidate;
            playerName = dot >= 0 ? label[..dot] : string.Empty;
            return true;
        }
        return false;
    }

    private static string Path(string code)
    {
        int colon = code.IndexOf(':');
        return (colon >= 0 ? code[(colon + 1)..] : code).ToLowerInvariant();
    }
}

/// <summary>Which discoveries each player already had in one world; saved as a small JSON file.</summary>
public sealed class DirectorDiscoveryBook
{
    private readonly string? path;
    private readonly Dictionary<string, HashSet<string>> seen = new(StringComparer.Ordinal);
    private bool dirty;

    public DirectorDiscoveryBook(string? path)
    {
        this.path = path;
        if (path is null || !File.Exists(path)) return;
        try
        {
            var stored = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path));
            if (stored is null) return;
            foreach (var (uid, kinds) in stored) seen[uid] = new HashSet<string>(kinds ?? [], StringComparer.Ordinal);
        }
        catch (Exception)
        {
            // A broken file only means a discovery may be highlighted twice.
        }
    }

    /// <summary>True (and remembered) the first time this player makes this discovery.</summary>
    public bool TryFirst(string playerUid, string kind)
    {
        if (string.IsNullOrEmpty(playerUid)) return false;
        if (!seen.TryGetValue(playerUid, out var kinds)) seen[playerUid] = kinds = new HashSet<string>(StringComparer.Ordinal);
        if (!kinds.Add(kind)) return false;
        dirty = true;
        return true;
    }

    /// <summary>True once the player has an entry (seen at least once).</summary>
    public bool Known(string playerUid) => seen.ContainsKey(playerUid);

    /// <summary>First sighting: what they already have is not a discovery.</summary>
    public void Seed(string playerUid, IEnumerable<string> alreadyHas)
    {
        if (seen.ContainsKey(playerUid)) return;
        seen[playerUid] = new HashSet<string>(alreadyHas, StringComparer.Ordinal);
        dirty = true;
    }

    public bool Has(string playerUid, string kind) => seen.TryGetValue(playerUid, out var kinds) && kinds.Contains(kind);

    public void SaveIfChanged()
    {
        if (!dirty || path is null) return;
        dirty = false;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(seen.ToDictionary(p => p.Key, p => p.Value.OrderBy(k => k).ToArray())));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception)
        {
            dirty = true;
        }
    }
}
