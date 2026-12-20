using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Vintagestory.API.Client;
using VSDirector.Data;
using VSDirector.Recording;

namespace VSDirector.Replay;

internal sealed record DirectorReplayInfo(
    string Path,
    Guid Id,
    string Name,
    DateTimeOffset CreatedUtc,
    double DurationSeconds,
    int ActorCount)
{
    public string Description { get; init; } = string.Empty;

    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();

    /// <summary>The world the replay was recorded in.</summary>
    public string WorldId { get; init; } = string.Empty;

    /// <summary>Readable name of that world; empty for the current world.</summary>
    public string WorldLabel { get; init; } = string.Empty;

    /// <summary>True when the replay was recorded in a world other than the one that is open.</summary>
    public bool OtherWorld { get; init; }

    /// <summary>
    /// Mods loaded when the replay was recorded ("modid@version"); null when
    /// the replay predates the recorded mod list.
    /// </summary>
    public IReadOnlyList<string>? Mods { get; init; }

    /// <summary>Split-recording group (Guid.Empty: not part of a group).</summary>
    public Guid SegmentGroupId { get; init; }

    public int SegmentIndex { get; init; }

    /// <summary>
    /// For a split recording shown as one entry: every part file in order (this Path is the
    /// first). Null for a single file.
    /// </summary>
    public IReadOnlyList<string>? PartPaths { get; init; }

    public int PartCount => PartPaths?.Count ?? 1;

    /// <summary>The name to show in lists: other-world replays carry their world's label.</summary>
    public string ListName => OtherWorld && WorldLabel.Length > 0 ? $"{Name}  [{WorldLabel}]" : Name;
}

internal sealed class DirectorReplayStore : IDisposable
{
    // 3: the recorded mod list.
    private const int MetadataSchemaVersion = 3;

    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly ICoreClientAPI capi;
    private readonly string worldId;
    private readonly string root;
    private readonly string directory;
    private readonly bool includeOtherWorlds;
    private readonly object indexGate = new();
    private readonly Dictionary<string, DirectorReplayInfo> indexedByPath =
        new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource indexCancellation = new();
    private Task? indexTask;
    private int indexedFiles;
    private int totalFiles;
    private string indexError = string.Empty;
    private bool disposed;

    public DirectorReplayStore(
        ICoreClientAPI capi,
        string worldId,
        string outputDirectory = "",
        bool includeOtherWorlds = true,
        string worldLabel = "")
    {
        this.capi = capi;
        this.worldId = worldId;
        this.includeOtherWorlds = includeOtherWorlds;
        root = ResolveRoot(capi, outputDirectory);
        directory = ResolveWorldDirectory(root, worldId, worldLabel);
        Directory.CreateDirectory(directory);
        BeginIndexRefresh();
    }

    /// <summary>Folder that holds this world's replays and its world file.</summary>
    public string WorldDirectory => directory;

    public DirectorReplayWorldFile? LoadWorldFile()
        => DirectorReplayWorldFile.TryLoad(DirectorReplayWorldFile.PathIn(directory));

    public void SaveWorldFile(DirectorReplayWorldFile file)
        => DirectorReplayWorldFile.Save(DirectorReplayWorldFile.PathIn(directory), file);

    /// <summary>
    /// The world file that belongs to a replay: the one in its world folder.
    /// A replay sits either directly in that folder or in a session subfolder.
    /// </summary>
    public DirectorReplayWorldFile? LoadWorldFileFor(string replayPath)
    {
        string? folder = Path.GetDirectoryName(Path.GetFullPath(replayPath));
        string rootPath = Path.GetFullPath(root);
        while (!string.IsNullOrEmpty(folder)
            && folder.Length > rootPath.Length
            && folder.StartsWith(rootPath, StringComparison.OrdinalIgnoreCase))
        {
            if (DirectorReplayWorldFile.TryLoad(DirectorReplayWorldFile.PathIn(folder)) is { } file)
            {
                return file;
            }

            folder = Path.GetDirectoryName(folder);
        }

        return null;
    }

    /// <summary>Every world folder under the replay root that has a world file, newest first.</summary>
    public IReadOnlyList<(string Directory, DirectorReplayWorldFile File, int ReplayCount)> ListWorlds()
    {
        List<(string, DirectorReplayWorldFile, int)> worlds = new();
        if (!Directory.Exists(root))
        {
            return worlds;
        }

        foreach (string folder in Directory.EnumerateDirectories(root))
        {
            int replays;
            try
            {
                replays = ReplayFiles(folder).Count();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            DirectorReplayWorldFile? file = DirectorReplayWorldFile.TryLoad(DirectorReplayWorldFile.PathIn(folder));
            if (file is null && replays == 0)
            {
                continue;
            }

            worlds.Add((folder, file ?? new DirectorReplayWorldFile(), replays));
        }

        return worlds
            .OrderByDescending(world => world.Item2.World.CapturedUtc)
            .ThenBy(world => world.Item1, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
    internal static string ResolveRoot(ICoreClientAPI api, string configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) return Path.Combine(api.GetOrCreateDataPath("ModData"), "VSDirector", "Replays");
        string path = configured.Trim().Trim('"');
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Replay directory must be an absolute path.");
        return Path.GetFullPath(path);
    }

    public bool IsIndexing
    {
        get
        {
            lock (indexGate)
            {
                return indexTask is { IsCompleted: false };
            }
        }
    }

    public double IndexProgress
    {
        get
        {
            lock (indexGate)
            {
                return totalFiles <= 0 ? (IsIndexing ? 0d : 1d) : Math.Clamp(indexedFiles / (double)totalFiles, 0d, 1d);
            }
        }
    }

    public string IndexError
    {
        get
        {
            lock (indexGate)
            {
                return indexError;
            }
        }
    }

    public string Save(
        DirectorReplayDocument replay,
        DirectorReplayCompressionProfile compression = DirectorReplayCompressionProfile.Balanced)
        => SaveCore(replay, compression, CancellationToken.None, normalized: false);

    private string SaveCore(
        DirectorReplayDocument replay,
        DirectorReplayCompressionProfile compression,
        CancellationToken cancellationToken,
        bool normalized)
    {
        DirectorReplayDocument snapshot = normalized ? replay : DirectorReplayMath.Normalize(replay, cancellationToken);
        string name = DirectorRecordingFiles.SanitizeFilePart(snapshot.Name, "Replay");
        string targetDirectory = snapshot.ServerRecording is { } link
            ? Path.Combine(directory, "session-" + link.SessionId.ToString("N")) : directory;
        string path = Path.Combine(targetDirectory, $"{name}-{snapshot.Id:N}{DirectorReplayPages.PrimaryExtension}");
        DirectorReplayIO.SaveNormalized(path, snapshot, compression, cancellationToken);
        DirectorReplayInfo info = ToInfo(path, snapshot);
        try { File.Delete(TimelinePath(path)); WriteMetadata(path, info); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { capi.Logger.Warning("VS Director: replay saved, optional metadata cache failed: {0}", e.Message); }
        lock (indexGate)
        {
            indexedByPath[path] = info;
        }
        return path;
    }

    public Task<string> SaveAsync(
        DirectorReplayDocument replay,
        DirectorReplayCompressionProfile compression = DirectorReplayCompressionProfile.Balanced,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(replay);
        return Task.Run(() => SaveCore(replay, compression, cancellationToken, normalized: false), cancellationToken);
    }

    public IReadOnlyList<DirectorReplayInfo> List()
    {
        BeginIndexRefresh();
        lock (indexGate)
        {
            var unique = indexedByPath.Values.GroupBy(info => info.Id)
                .Select(group => group.OrderBy(info => IsLocal(info.Path) ? 0 : 1).First());
            return Ordered(GroupSegments(unique)).ToArray();
        }
    }

    /// <summary>
    /// Parts of one split recording (same SegmentGroupId) become one entry: the first part's
    /// name and path, total length, every part file in PartPaths. The files stay separate.
    /// </summary>
    internal static IEnumerable<DirectorReplayInfo> GroupSegments(IEnumerable<DirectorReplayInfo> replays)
    {
        foreach (var group in replays.GroupBy(r => r.SegmentGroupId == Guid.Empty ? Guid.NewGuid() : r.SegmentGroupId))
        {
            var parts = group.OrderBy(r => r.SegmentIndex).ThenBy(r => r.CreatedUtc).ToArray();
            if (parts.Length == 1)
            {
                yield return parts[0];
                continue;
            }
            yield return parts[0] with
            {
                DurationSeconds = parts.Sum(p => p.DurationSeconds),
                ActorCount = parts.Max(p => p.ActorCount),
                PartPaths = parts.Select(p => p.Path).ToArray()
            };
        }
    }

    public DirectorReplayInfo? Resolve(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            return null;
        }

        IReadOnlyList<DirectorReplayInfo> available = List();
        string trimmed = selector.Trim();
        if (int.TryParse(trimmed, out int index) && index >= 1 && index <= available.Count)
        {
            return available[index - 1];
        }

        if (Guid.TryParse(trimmed, out Guid id))
        {
            return available.FirstOrDefault(replay => replay.Id == id);
        }

        return available.FirstOrDefault(
            replay => string.Equals(replay.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public DirectorReplayDocument? Find(string selector)
    {
        DirectorReplayInfo? match = Resolve(selector);
        if (match is null)
        {
            return null;
        }

        DirectorReplayDocument replay = DirectorReplayIO.Load(match.Path);
        replay.Name = match.Name;
        ApplyTimelineEdits(match.Path, replay);
        return replay;
    }

    public bool UpdateMetadata(
        Guid id,
        string name,
        IEnumerable<string>? tags,
        string? description,
        out DirectorReplayInfo? updated,
        out string error)
    {
        updated = null;
        error = string.Empty;
        string normalizedName = name?.Trim() ?? string.Empty;
        if (normalizedName.Length == 0)
        {
            error = "replay-name-required";
            return false;
        }

        DirectorReplayInfo? current;
        lock (indexGate)
        {
            current = indexedByPath.Values.OrderBy(info => IsLocal(info.Path) ? 0 : 1).FirstOrDefault(info => info.Id == id);
        }
        if (current is null)
        {
            error = "replay-not-found";
            return false;
        }

        try
        {
            string fullPath = ValidateReplayPath(current.Path);
            if (!File.Exists(fullPath))
            {
                error = "replay-not-found";
                return false;
            }

            updated = current with
            {
                Name = normalizedName,
                Tags = NormalizeTags(tags),
                Description = description?.Trim() ?? string.Empty
            };
            WriteMetadata(fullPath, updated);
            lock (indexGate)
            {
                indexedByPath[fullPath] = updated;
            }
            return true;
        }
        catch (Exception exception)
        {
            updated = null;
            error = exception.Message;
            return false;
        }
    }

    public void SaveTimelineEdits(string replayPath, DirectorReplayDocument replay)
    {
        ArgumentNullException.ThrowIfNull(replay);
        string fullPath = ValidateReplayPath(replayPath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Replay source was not found.", fullPath);
        }

        DirectorReplayTimelineEditIO.Save(
            TimelinePath(fullPath),
            DirectorReplayTimelineEditIO.Create(replay));
    }

    public void ApplyTimelineEdits(string replayPath, DirectorReplayDocument replay)
    {
        try
        {
            DirectorReplayTimelineEditDocument? edits = DirectorReplayTimelineEditIO.Load(
                TimelinePath(ValidateReplayPath(replayPath)));
            if (edits is not null)
            {
                DirectorReplayTimelineEditIO.Apply(replay, edits);
            }
        }
        catch (Exception exception)
        {
            capi.Logger.Warning(
                "VS Director: ignored invalid replay timeline sidecar for {0}: {1}",
                replayPath,
                exception.Message);
        }
    }

    public bool Delete(Guid id, out string deletedName, out string error)
    {
        deletedName = string.Empty;
        error = string.Empty;
        DirectorReplayInfo? match;
        lock (indexGate)
        {
            match = indexedByPath.Values.OrderBy(info => IsLocal(info.Path) ? 0 : 1).FirstOrDefault(info => info.Id == id);
        }

        if (match is null)
        {
            error = "replay-not-found";
            return false;
        }

        try
        {
            string fullPath = Path.GetFullPath(match.Path);
            string root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                error = "replay-delete-path";
                return false;
            }

            // A split recording is one entry: delete every part of its group.
            List<string> paths = [fullPath];
            if (match.SegmentGroupId != Guid.Empty)
            {
                lock (indexGate)
                {
                    paths.AddRange(indexedByPath.Values
                        .Where(info => info.SegmentGroupId == match.SegmentGroupId && IsLocal(info.Path))
                        .Select(info => Path.GetFullPath(info.Path))
                        .Where(p => !string.Equals(p, fullPath, StringComparison.OrdinalIgnoreCase)));
                }
            }
            foreach (string partPath in paths)
            {
                File.Delete(partPath);
                File.Delete(partPath + ".session.json"); // Remove legacy optional session cache.
                File.Delete(partPath + DirectorReplayPages.Suffix);
                File.Delete(MetadataPath(partPath));
                File.Delete(TimelinePath(partPath));
                lock (indexGate)
                {
                    indexedByPath.Remove(partPath);
                }
            }
            BeginIndexRefresh(force: true);
            deletedName = match.Name;
            return true;
        }
        catch (Exception exception)
        {
            error = exception.Message;
            return false;
        }
    }

    public void BeginIndexRefresh(bool force = false)
    {
        lock (indexGate)
        {
            if (disposed || (!force && indexTask is not null))
            {
                return;
            }

            if (force)
            {
                indexCancellation.Cancel();
                indexCancellation.Dispose();
                indexCancellation = new CancellationTokenSource();
                indexedByPath.Clear();
            }

            indexedFiles = 0;
            totalFiles = 0;
            indexError = string.Empty;
            CancellationToken token = indexCancellation.Token;
            indexTask = Task.Run(() => BuildIndex(token), token);
        }
    }

    private void BuildIndex(CancellationToken token)
    {
        try
        {
            string[] files = Directory.EnumerateFiles(directory, "*.vsdreplay*", SearchOption.AllDirectories)
                .Where(path => DirectorReplayPages.IsPrimary(path) || path.EndsWith(".vsdreplay.gz", StringComparison.OrdinalIgnoreCase)).ToArray();
            lock (indexGate)
            {
                token.ThrowIfCancellationRequested();
                totalFiles = files.Length;
            }

            foreach (string path in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    DirectorReplayInfo? info = TryReadMetadata(path);
                    if (info is null)
                    {
                        DirectorReplayDocument replay = DirectorReplayPages.IsPrimary(path)
                            ? DirectorReplayPages.TryOpen(path)! : DirectorReplayIO.Load(path, token);
                        if (!string.Equals(replay.WorldId, worldId, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        info = ToInfo(path, replay);
                        WriteMetadata(path, info);
                    }

                    lock (indexGate)
                    {
                        token.ThrowIfCancellationRequested();
                        indexedByPath[path] = info;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    lock (indexGate) { if (!token.IsCancellationRequested) indexError = exception.Message; }
                    capi.Logger.Warning(
                        "VS Director: ignored unreadable replay {0}: {1}",
                        path,
                        exception.Message);
                }
                finally
                {
                    lock (indexGate)
                    {
                        if (!token.IsCancellationRequested) indexedFiles++;
                    }
                }
            }

            if (includeOtherWorlds)
            {
                IndexOtherWorlds(token);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            lock (indexGate)
            {
                indexError = exception.Message;
            }
            capi.Logger.Warning("VS Director: replay index refresh failed: {0}", exception.Message);
        }
    }

    /// <summary>
    /// Lists the replays of every other world folder under the replay root.
    /// They stay where they are: only their edits and cached details are kept
    /// in this world's folder.
    /// </summary>
    /// <summary>Old gzip replays and current indexed (.vsdreplay) replays alike.</summary>
    private static IEnumerable<string> ReplayFiles(string folder)
        => Directory.EnumerateFiles(folder, "*.vsdreplay*", SearchOption.AllDirectories)
            .Where(path => DirectorReplayPages.IsPrimary(path) || path.EndsWith(".vsdreplay.gz", StringComparison.OrdinalIgnoreCase));

    private void IndexOtherWorlds(CancellationToken token)
    {
        string current = Path.GetFullPath(directory);
        foreach (string folder in Directory.EnumerateDirectories(root))
        {
            token.ThrowIfCancellationRequested();
            if (string.Equals(Path.GetFullPath(folder), current, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string[] files;
            try
            {
                files = ReplayFiles(folder).ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if (files.Length == 0)
            {
                continue;
            }

            DirectorReplayWorldFile? world = DirectorReplayWorldFile.TryLoad(DirectorReplayWorldFile.PathIn(folder));
            string label = world?.World.Label is { Length: > 0 } named ? named : Path.GetFileName(folder);
            lock (indexGate)
            {
                token.ThrowIfCancellationRequested();
                totalFiles += files.Length;
            }

            foreach (string path in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    // Prefer this world's cached copy, then the details the
                    // recording world wrote beside the replay; reading the
                    // replay itself is the slow last resort.
                    DirectorReplayInfo? info = TryReadMetadata(path, anyWorld: true)
                        ?? TryReadMetadataFile(path + ".meta.json", path, anyWorld: true);
                    if (info is null)
                    {
                        DirectorReplayDocument replay = DirectorReplayPages.IsPrimary(path)
                            ? DirectorReplayPages.TryOpen(path)! : DirectorReplayIO.Load(path);
                        info = ToInfo(path, replay) with { WorldId = replay.WorldId };
                        WriteMetadata(path, info);
                    }

                    if (string.Equals(info.WorldId, worldId, StringComparison.Ordinal))
                    {
                        // Same world reached through another folder name; the
                        // local index already owns it when it is in this folder.
                        info = info with { OtherWorld = false, WorldLabel = string.Empty };
                    }
                    else
                    {
                        info = info with { OtherWorld = true, WorldLabel = label };
                    }

                    lock (indexGate)
                    {
                        token.ThrowIfCancellationRequested();
                        indexedByPath[path] = info;
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    capi.Logger.Warning(
                        "VS Director: ignored unreadable replay {0}: {1}",
                        path,
                        exception.Message);
                }
                finally
                {
                    lock (indexGate)
                    {
                        if (!token.IsCancellationRequested) indexedFiles++;
                    }
                }
            }
        }
    }

    private DirectorReplayInfo? TryReadMetadata(string replayPath, bool anyWorld = false)
        => TryReadMetadataFile(MetadataPath(replayPath), replayPath, anyWorld);

    private DirectorReplayInfo? TryReadMetadataFile(string metadataPath, string replayPath, bool anyWorld)
    {
        if (!File.Exists(metadataPath))
        {
            return null;
        }

        using FileStream stream = File.OpenRead(metadataPath);
        ReplayMetadata? metadata = JsonSerializer.Deserialize<ReplayMetadata>(stream, MetadataJsonOptions);
        FileInfo replayFile = new(replayPath);
        if (metadata is null
            || metadata.SourceLength != replayFile.Length
            || metadata.SourceLastWriteUtcTicks != replayFile.LastWriteTimeUtc.Ticks
            || string.IsNullOrEmpty(metadata.WorldId)
            || (!anyWorld && !string.Equals(metadata.WorldId, worldId, StringComparison.Ordinal)))
        {
            return null;
        }

        DirectorReplayInfo info = new(
            replayPath,
            metadata.Id,
            metadata.Name,
            metadata.CreatedUtc,
            metadata.DurationSeconds,
            metadata.ActorCount)
        {
            Description = metadata.Description?.Trim() ?? string.Empty,
            Tags = NormalizeTags(metadata.Tags),
            WorldId = metadata.WorldId,
            Mods = metadata.Mods,
            SegmentGroupId = metadata.SegmentGroupId,
            SegmentIndex = metadata.SegmentIndex
        };
        if (metadata.SchemaVersion < MetadataSchemaVersion)
        {
            // Older caches never stored the mod list. Only the replay's small
            // world header is read, never the whole recording.
            info = info with { Mods = DirectorReplayIO.TryReadWorldInfo(replayPath)?.Mods };
            try
            {
                WriteMetadata(replayPath, info);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A read-only store still lists the replay.
            }
        }

        return info;
    }

    private void WriteMetadata(string replayPath, DirectorReplayInfo info)
    {
        FileInfo replayFile = new(replayPath);
        ReplayMetadata metadata = new()
        {
            SchemaVersion = MetadataSchemaVersion,
            SourceLength = replayFile.Length,
            SourceLastWriteUtcTicks = replayFile.LastWriteTimeUtc.Ticks,
            WorldId = info.WorldId.Length > 0 ? info.WorldId : worldId,
            Id = info.Id,
            Name = info.Name,
            Description = info.Description,
            Tags = info.Tags.ToList(),
            CreatedUtc = info.CreatedUtc,
            DurationSeconds = info.DurationSeconds,
            ActorCount = info.ActorCount,
            Mods = info.Mods?.ToList(),
            SegmentGroupId = info.SegmentGroupId,
            SegmentIndex = info.SegmentIndex
        };
        string metadataPath = MetadataPath(replayPath);
        Directory.CreateDirectory(Path.GetDirectoryName(metadataPath)!);
        string temporary = metadataPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, metadata, MetadataJsonOptions);
            }

            File.Move(temporary, metadataPath, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (IOException)
            {
            }
        }
    }

    private static DirectorReplayInfo ToInfo(string path, DirectorReplayDocument replay)
        => new(path, replay.Id, replay.Name, replay.CreatedUtc, replay.DurationSeconds, replay.Actors.Count)
        { WorldId = replay.WorldId ?? string.Empty,
          SegmentGroupId = replay.Segment?.GroupId ?? Guid.Empty,
          SegmentIndex = replay.Segment?.Index ?? 0,
          Mods = replay.World?.Mods is { } mods ? mods.ToArray() : null,
          Tags = replay.SessionMerge is not null ? ["Director", "merged"] : [],
          Description = replay.SessionMerge is { } merge ? $"Session {merge.SessionId}; {merge.Replays.Count} sources; clock uncertainty {merge.MaxClockUncertaintyUs / 1000d:0.###} ms. "
              + string.Join(" ", merge.Warnings) : "" };

    private static IReadOnlyList<string> NormalizeTags(IEnumerable<string>? tags)
        => (tags ?? Array.Empty<string>())
            .Select(tag => tag?.Trim() ?? string.Empty)
            .Where(tag => tag.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static IOrderedEnumerable<DirectorReplayInfo> Ordered(IEnumerable<DirectorReplayInfo> replays)
        => replays
            .OrderByDescending(replay => replay.CreatedUtc)
            .ThenBy(replay => replay.Name, StringComparer.OrdinalIgnoreCase);

    private string MetadataPath(string replayPath) => SidecarBase(replayPath) + ".meta.json";

    private string TimelinePath(string replayPath) => SidecarBase(replayPath) + ".timeline.json";

    private bool IsLocal(string path) => Path.GetFullPath(path).StartsWith(
        Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private string SidecarBase(string path) => IsLocal(path) ? path : Path.Combine(directory, "edits",
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()))).ToLowerInvariant());

    private string ValidateReplayPath(string replayPath)
    {
        string fullPath = Path.GetFullPath(replayPath);
        string root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            lock (indexGate)
                if (!indexedByPath.ContainsKey(fullPath))
                    throw new InvalidOperationException("Replay timeline path is outside the current world store.");
        }
        return fullPath;
    }

    /// <summary>
    /// World folder name: "{label}_{yyyy-MM-dd_HHmm}_{id}". The time is when the folder was
    /// first made (first recording in that world); the id suffix (hash of the world id)
    /// finds the folder again even if the server is renamed. Old hash-named folders are
    /// renamed to this form the first time the world is joined.
    /// </summary>
    private static string ResolveWorldDirectory(string root, string worldId, string label)
    {
        Directory.CreateDirectory(root);
        string suffix = "_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(worldId)))[..10].ToLowerInvariant();
        try
        {
            foreach (string folder in Directory.EnumerateDirectories(root))
            {
                if (Path.GetFileName(folder).EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return folder;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }

        string legacy = Path.Combine(root, BuildWorldDirectory(worldId));
        DateTime created = DateTime.Now;
        if (Directory.Exists(legacy))
        {
            created = Directory.GetCreationTime(legacy);
            try
            {
                DateTime first = ReplayFiles(legacy).Select(File.GetLastWriteTime).DefaultIfEmpty(created).Min();
                if (first < created) created = first;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }

        string readable = DirectorRecordingFiles.SanitizeFilePart(label, "World");
        if (readable.Length > 40) readable = readable[..40].TrimEnd('.', ' ');
        string target = Path.Combine(root, $"{readable}_{created:yyyy-MM-dd_HHmm}{suffix}");
        if (!Directory.Exists(legacy)) return target;
        try
        {
            Directory.Move(legacy, target);
            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return legacy;
        }
    }

    private static string BuildWorldDirectory(string value)
    {
        string readable = DirectorRecordingFiles.SanitizeFilePart(value, "world");
        if (readable.Length > 24)
        {
            readable = readable[..24];
        }

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16]
            .ToLowerInvariant();
        return $"{readable}-{hash}";
    }

    public void Dispose()
    {
        lock (indexGate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            indexCancellation.Cancel();
            indexCancellation.Dispose();
        }
    }

    private sealed class ReplayMetadata
    {
        public int SchemaVersion { get; set; }

        public long SourceLength { get; set; }

        public long SourceLastWriteUtcTicks { get; set; }

        public string WorldId { get; set; } = string.Empty;

        public Guid Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public string Description { get; set; } = string.Empty;

        public List<string> Tags { get; set; } = new();

        public DateTimeOffset CreatedUtc { get; set; }

        public double DurationSeconds { get; set; }

        public int ActorCount { get; set; }

        public List<string>? Mods { get; set; }

        public Guid SegmentGroupId { get; set; }

        public int SegmentIndex { get; set; }
    }
}
