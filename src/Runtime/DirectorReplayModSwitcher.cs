using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.Common;
using VSDirector.Data;

namespace VSDirector.Runtime;

/// <summary>An installed mod file found in one of the game's mod folders.</summary>
internal sealed record DirectorInstalledMod(string Id, string Version, string Path);

/// <summary>
/// Switches the game's enabled mod set to the one a replay was recorded with,
/// keeps a backup of the player's own set, and reopens the current singleplayer
/// world so the new set loads (Vintage Story loads mods per world, so no game
/// restart is needed).
/// </summary>
internal static class DirectorReplayModSwitcher
{
    private const string BackupFileName = "mods-before-replay.json";
    private const string PendingFileName = "pending-replay-reload.json";
    private const string MenuHarmonyId = "vsdirectorfork.replay-mod-reload";

    private sealed class PendingReload
    {
        public string SaveFile { get; set; } = string.Empty;
        public string ReplaySelector { get; set; } = string.Empty;
        public bool Attempted { get; set; }
    }

    private static string DataDirectory
    {
        get
        {
            string path = Path.Combine(GamePaths.DataPath, "ModData", "VSDirector");
            Directory.CreateDirectory(path);
            return path;
        }
    }

    internal static bool HasBackup => File.Exists(Path.Combine(DataDirectory, BackupFileName));

    internal static IReadOnlyList<string> ModFolders()
    {
        List<string> folders = new() { GamePaths.DataPathMods };
        try
        {
            foreach (string path in ClientSettings.ModPaths ?? new List<string>())
            {
                string full = Path.IsPathRooted(path) ? path : Path.Combine(GamePaths.Binaries, path);
                if (!folders.Contains(full, StringComparer.OrdinalIgnoreCase)) folders.Add(full);
            }
        }
        catch (Exception)
        {
            // Settings not available: the data folder alone still works.
        }
        return folders;
    }

    /// <summary>Every installed mod with a modinfo.json, from all mod folders.</summary>
    internal static IReadOnlyList<DirectorInstalledMod> ScanInstalled(ILogger? logger = null)
    {
        List<DirectorInstalledMod> mods = new();
        foreach (string folder in ModFolders())
        {
            if (!Directory.Exists(folder)) continue;
            foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
            {
                try
                {
                    string? json = null;
                    if (entry.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(entry))
                    {
                        using var zip = System.IO.Compression.ZipFile.OpenRead(entry);
                        var info = zip.Entries.FirstOrDefault(e =>
                            string.Equals(e.FullName, "modinfo.json", StringComparison.OrdinalIgnoreCase));
                        if (info is not null)
                        {
                            using var reader = new StreamReader(info.Open());
                            json = reader.ReadToEnd();
                        }
                    }
                    else if (Directory.Exists(entry) && File.Exists(Path.Combine(entry, "modinfo.json")))
                    {
                        json = File.ReadAllText(Path.Combine(entry, "modinfo.json"));
                    }
                    if (json is null) continue;
                    (string id, string version) = ReadModInfo(json);
                    if (id.Length > 0) mods.Add(new DirectorInstalledMod(id, version, entry));
                }
                catch (Exception exception)
                {
                    logger?.Debug("VS Director: could not read mod info of {0}: {1}", entry, exception.Message);
                }
            }
        }
        return mods;
    }

    internal static (string Id, string Version) ReadModInfo(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        string id = string.Empty, version = string.Empty;
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String) continue;
            if (string.Equals(property.Name, "modid", StringComparison.OrdinalIgnoreCase)) id = property.Value.GetString()!.Trim();
            else if (string.Equals(property.Name, "version", StringComparison.OrdinalIgnoreCase)) version = property.Value.GetString()!.Trim();
        }
        return (id, version);
    }

    /// <summary>The installed file for the recorded version of a mod, if there is one.</summary>
    internal static DirectorInstalledMod? FindInstalled(IReadOnlyList<DirectorInstalledMod> installed, string id, string version)
        => installed.FirstOrDefault(mod => string.Equals(mod.Id, id, StringComparison.OrdinalIgnoreCase)
            && (version.Length == 0 || string.Equals(mod.Version, version, StringComparison.OrdinalIgnoreCase)));

    internal static bool IsDisabled(string id, string version)
        => ClientSettings.DisabledMods.Contains(id + "@" + version, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Enables the recorded version of every given mod and disables every other
    /// installed version of the same mod id. The player's own set is backed up
    /// once, so <see cref="Restore"/> can put it back. Returns how many entries changed.
    /// </summary>
    internal static int EnableForReplay(IEnumerable<(string Id, string Version)> wanted, IReadOnlyList<DirectorInstalledMod> installed)
    {
        List<string> disabled = new(ClientSettings.DisabledMods);
        string backupPath = Path.Combine(DataDirectory, BackupFileName);
        if (!File.Exists(backupPath))
        {
            File.WriteAllText(backupPath, JsonSerializer.Serialize(disabled));
        }

        int changes = 0;
        foreach ((string id, string version) in wanted)
        {
            DirectorInstalledMod? target = FindInstalled(installed, id, version);
            if (target is null) continue;
            changes += disabled.RemoveAll(entry => string.Equals(entry, target.Id + "@" + target.Version, StringComparison.OrdinalIgnoreCase));
            foreach (DirectorInstalledMod other in installed.Where(mod =>
                         string.Equals(mod.Id, target.Id, StringComparison.OrdinalIgnoreCase)
                         && !string.Equals(mod.Version, target.Version, StringComparison.OrdinalIgnoreCase)))
            {
                string key = other.Id + "@" + other.Version;
                if (!disabled.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    disabled.Add(key);
                    changes++;
                }
            }
        }

        Save(disabled);
        return changes;
    }

    /// <summary>Puts the mod set from before the first replay switch back.</summary>
    internal static bool Restore()
    {
        string backupPath = Path.Combine(DataDirectory, BackupFileName);
        if (!File.Exists(backupPath)) return false;
        List<string>? disabled = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(backupPath));
        if (disabled is null) return false;
        Save(disabled);
        File.Delete(backupPath);
        return true;
    }

    private static void Save(List<string> disabled)
    {
        ClientSettings.DisabledMods = disabled;
        ClientSettings.Inst.Save(force: true);
    }

    /// <summary>
    /// Leaves the current singleplayer world and opens it again with the new mod
    /// set; once loaded, the replay opens by itself. False on multiplayer.
    /// </summary>
    internal static bool ReloadWorld(ICoreClientAPI capi, string replaySelector, out string error)
    {
        error = string.Empty;
        if (capi.World is not ClientMain game || !game.IsSingleplayer)
        {
            error = "multiplayer";
            return false;
        }
        StartServerArgs? args = RunningGameArgs(game);
        if (args is null || string.IsNullOrWhiteSpace(args.SaveFileLocation))
        {
            error = "no-save";
            return false;
        }

        lastArgs = args.Clone();
        File.WriteAllText(Path.Combine(DataDirectory, PendingFileName), JsonSerializer.Serialize(new PendingReload
        {
            SaveFile = args.SaveFileLocation,
            ReplaySelector = replaySelector
        }));
        InstallMenuHook();
        capi.Event.EnqueueMainThreadTask(() =>
        {
            game.SendLeave(0);
            game.DestroyGameSession(gotDisconnected: false, EnumExitMode.SoftExit);
        }, "vsdirector-replay-mod-reload");
        return true;
    }

    /// <summary>
    /// On world join after a reload: the replay to open, if one is pending. The
    /// pending file is removed so it opens only once.
    /// </summary>
    internal static string? TakePendingReplay()
    {
        string path = Path.Combine(DataDirectory, PendingFileName);
        if (!File.Exists(path)) return null;
        try
        {
            PendingReload? pending = JsonSerializer.Deserialize<PendingReload>(File.ReadAllText(path));
            File.Delete(path);
            return pending?.ReplaySelector is { Length: > 0 } selector ? selector : null;
        }
        catch (Exception)
        {
            File.Delete(path);
            return null;
        }
    }

    private static StartServerArgs? RunningGameArgs(ClientMain game)
    {
        foreach (FieldInfo field in typeof(ClientMain).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.GetValue(game) is GuiScreenRunningGame running)
            {
                return running.serverargs;
            }
        }
        return null;
    }

    private static bool menuHookInstalled;
    private static StartServerArgs? lastArgs;

    private static void SetIfPresent(object target, string name, object value)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        if (target.GetType().GetField(name, flags) is { } field && field.FieldType.IsInstanceOfType(value)) field.SetValue(target, value);
        else if (target.GetType().GetProperty(name, flags) is { CanWrite: true } property
                 && property.PropertyType.IsInstanceOfType(value)) property.SetValue(target, value);
    }

    // The main menu runs no mod code, but this assembly stays loaded after
    // leaving a world, so a patch installed here (and never unpatched) still
    // runs when the menu appears and can start the world again.
    private static void InstallMenuHook()
    {
        if (menuHookInstalled) return;
        menuHookInstalled = true;
        new Harmony(MenuHarmonyId).Patch(
            AccessTools.Method(typeof(ScreenManager), "StartMainMenu"),
            postfix: new HarmonyMethod(typeof(DirectorReplayModSwitcher), nameof(AfterMainMenu)));
    }

    private static void AfterMainMenu(ScreenManager __instance)
    {
        string path = Path.Combine(DataDirectory, PendingFileName);
        if (!File.Exists(path)) return;
        PendingReload? pending;
        try
        {
            pending = JsonSerializer.Deserialize<PendingReload>(File.ReadAllText(path));
        }
        catch (Exception)
        {
            return;
        }
        if (pending is null || pending.Attempted || !File.Exists(pending.SaveFile))
        {
            // Already tried once (the world failed to load): never loop.
            File.Delete(path);
            return;
        }
        pending.Attempted = true;
        File.WriteAllText(path, JsonSerializer.Serialize(pending));

        __instance.loadMods();
        StartServerArgs args = lastArgs?.Clone() ?? new StartServerArgs();
        args.SaveFileLocation = pending.SaveFile;
        args.Language = ClientSettings.Language;
        args.IsNew = false;
        // Vanilla builds carry the mod set in the start arguments; Optimum's do not.
        SetIfPresent(args, "DisabledMods", new List<string>(ClientSettings.DisabledMods));
        SetIfPresent(args, "ClientModPaths", new List<string>(ClientSettings.ModPaths));
        __instance.ConnectToSingleplayer(args);
    }
}
