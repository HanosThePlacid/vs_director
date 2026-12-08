using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace VSDirector.Data;

public enum DirectorReplayCompressionProfile
{
    Fastest,
    Balanced,
    Smallest
}

public static class DirectorReplayIO
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        WriteIndented = false
    };

    public static DirectorReplayDocument Load(string path)
        => Load(path, CancellationToken.None);

    public static Task<DirectorReplayDocument> LoadPagedAsync(string path, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DirectorReplayPages.IsPrimary(path))
            {
                var indexed = DirectorReplayPages.TryOpen(path)!;
                if (indexed.ServerReplay is { Available: true, Materialized: false })
                {
                    indexed = DirectorReplayMath.Normalize(indexed, cancellationToken);
                    if (!DirectorServerReplayCompanion.TryMergeAdjacent(indexed, path, cancellationToken))
                        throw new FileNotFoundException("This replay requires its matching server companion.");
                }
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(1);
                return indexed;
            }
            DirectorReplayDocument? cached = null;
            try { cached = DirectorReplayPages.TryOpen(path); }
            catch (Exception e) when (e is InvalidDataException or JsonException or EndOfStreamException or IOException or UnauthorizedAccessException) { /* Rebuild a damaged or inaccessible optional cache from the native file. */ }
            if (cached is not null && cached.ServerReplay is not { Materialized: false }) { progress?.Report(1); return cached; }
            var document = Load(path, cancellationToken);
            if (document.ServerReplay is { Available: true, Materialized: false })
            {
                if (!DirectorServerReplayCompanion.TryMergeAdjacent(document, path, cancellationToken))
                    throw new FileNotFoundException("This replay requires its matching server companion.");
            }
            try
            {
                // The page file is an optional acceleration index. A read-only
                // replay directory, antivirus lock, or concurrent cache rebuild
                // must never make the valid native replay unplayable.
                DirectorReplayPages.Write(path, document, token: cancellationToken);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                progress?.Report(1);
                return document;
            }
            progress?.Report(1);
            try
            {
                return DirectorReplayPages.TryOpen(path) ?? document;
            }
            catch (Exception e) when (e is InvalidDataException or JsonException or EndOfStreamException or IOException or UnauthorizedAccessException)
            {
                return document;
            }
        }, cancellationToken);

    public static DirectorReplayDocument Load(string path, CancellationToken cancellationToken)
    {
        string fullPath = ValidatePath(path);
        if (DirectorReplayPages.IsPrimary(fullPath))
            return DirectorReplayMath.Normalize(DirectorReplayPages.TryOpen(fullPath), cancellationToken);
        using FileStream file = new(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using GZipStream gzip = new(file, CompressionMode.Decompress, leaveOpen: false);
        using var cancellable = new DirectorCancellationStream(gzip, cancellationToken);
        DirectorReplayDocument? document = JsonSerializer.Deserialize<DirectorReplayDocument>(cancellable, SerializerOptions);
        return document is null
            ? throw new InvalidDataException($"Replay '{fullPath}' did not contain a JSON document.")
            : DirectorReplayMath.Normalize(document, cancellationToken);
    }

    public static async Task<DirectorReplayDocument> LoadAsync(
        string path,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string fullPath = ValidatePath(path);
        if (DirectorReplayPages.IsPrimary(fullPath))
        {
            var result = await Task.Run(() => Load(fullPath, cancellationToken), cancellationToken).ConfigureAwait(false);
            progress?.Report(1);
            return result;
        }
        await using FileStream file = new(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using ProgressReadStream measured = new(file, progress);
        await using GZipStream gzip = new(measured, CompressionMode.Decompress, leaveOpen: false);
        DirectorReplayDocument? document = await JsonSerializer
            .DeserializeAsync<DirectorReplayDocument>(gzip, SerializerOptions, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(1d);
        return document is null
            ? throw new InvalidDataException($"Replay '{fullPath}' did not contain a JSON document.")
            : DirectorReplayMath.Normalize(document, cancellationToken);
    }

    /// <summary>
    /// Reads only the "world" header (world identity and recorded mod list)
    /// of a replay without decompressing the rest. The document serializes
    /// <see cref="DirectorReplayDocument.World"/> before the id table and the
    /// world snapshot, so this stays a few kilobytes of work per file.
    /// Returns null when the replay has no world header or cannot be read.
    /// </summary>
    public static DirectorReplayWorldInfo? TryReadWorldInfo(string path, int maxBytes = 4 * 1024 * 1024)
    {
        try
        {
            using FileStream file = new(ValidatePath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            using GZipStream gzip = new(file, CompressionMode.Decompress, leaveOpen: false);
            byte[] buffer = new byte[16 * 1024];
            int length = 0;
            bool finished = false;
            while (true)
            {
                while (!finished && length < buffer.Length)
                {
                    int read = gzip.Read(buffer, length, buffer.Length - length);
                    if (read == 0) finished = true;
                    else length += read;
                }

                switch (TryFindWorld(buffer.AsSpan(0, length), finished, out DirectorReplayWorldInfo? world))
                {
                    case HeaderScan.Found:
                        return world;
                    case HeaderScan.Absent:
                        return null;
                }

                if (finished || buffer.Length >= maxBytes)
                {
                    return null;
                }

                Array.Resize(ref buffer, Math.Min(maxBytes, buffer.Length * 2));
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private enum HeaderScan { Found, Absent, NeedMore }

    private static HeaderScan TryFindWorld(ReadOnlySpan<byte> data, bool final, out DirectorReplayWorldInfo? world)
    {
        world = null;
        Utf8JsonReader reader = new(data, final, default);
        if (!reader.Read()) return final ? HeaderScan.Absent : HeaderScan.NeedMore;
        if (reader.TokenType != JsonTokenType.StartObject) return HeaderScan.Absent;
        while (true)
        {
            if (!reader.Read()) return final ? HeaderScan.Absent : HeaderScan.NeedMore;
            if (reader.TokenType == JsonTokenType.EndObject) return HeaderScan.Absent;
            if (reader.TokenType != JsonTokenType.PropertyName) return HeaderScan.Absent;
            bool isWorld = reader.ValueTextEquals("world"u8) || reader.ValueTextEquals("World"u8);
            if (!reader.Read()) return final ? HeaderScan.Absent : HeaderScan.NeedMore;
            if (isWorld)
            {
                if (reader.TokenType == JsonTokenType.Null) return HeaderScan.Absent;
                long start = reader.TokenStartIndex;
                if (!reader.TrySkip()) return final ? HeaderScan.Absent : HeaderScan.NeedMore;
                ReadOnlySpan<byte> value = data[(int)start..(int)reader.BytesConsumed];
                world = JsonSerializer.Deserialize<DirectorReplayWorldInfo>(value, SerializerOptions);
                return world is null ? HeaderScan.Absent : HeaderScan.Found;
            }

            // Only scalars (schema, id, name, world id) come before the
            // header. The first object or array that is not "world" is the id
            // table or the body, so this replay has no world header.
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            {
                return HeaderScan.Absent;
            }
        }
    }

    public static void Save(
        string path,
        DirectorReplayDocument document,
        DirectorReplayCompressionProfile compression = DirectorReplayCompressionProfile.Balanced)
        => SaveCore(path, document, compression, normalize: true, CancellationToken.None);

    public static void Save(
        string path,
        DirectorReplayDocument document,
        DirectorReplayCompressionProfile compression,
        CancellationToken cancellationToken)
        => SaveCore(path, document, compression, normalize: true, cancellationToken);

    internal static void SaveNormalized(string path, DirectorReplayDocument document, DirectorReplayCompressionProfile compression, CancellationToken cancellationToken = default)
        => SaveCore(path, document, compression, normalize: false, cancellationToken);

    private static void SaveCore(string path, DirectorReplayDocument document, DirectorReplayCompressionProfile compression, bool normalize, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);
        string fullPath = ValidatePath(path);
        string temporaryPath = Path.Combine(
            Path.GetDirectoryName(fullPath)!,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        DirectorReplayDocument snapshot = normalize ? DirectorReplayMath.Normalize(document, cancellationToken) : document;
        if (DirectorReplayPages.IsPrimary(fullPath))
        {
            DirectorReplayPages.Write(fullPath, snapshot, token: cancellationToken, compression: ResolveCompressionLevel(compression));
            return;
        }

        try
        {
            using (FileStream file = new(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                options: FileOptions.WriteThrough))
            using (GZipStream gzip = new(file, ResolveCompressionLevel(compression), leaveOpen: false))
            {
                using var cancellable = new DirectorCancellationStream(gzip, cancellationToken);
                JsonSerializer.Serialize(cancellable, snapshot, SerializerOptions);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, fullPath, overwrite: true);
            // Build indexed playback data at save time, before the capture
            // document is released. Old files build this cache on first open.
            try { DirectorReplayPages.Write(fullPath, snapshot, token: cancellationToken); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* The native replay is safely saved; retry the optional cache on open. */ }

        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public static Task SaveAsync(
        string path,
        DirectorReplayDocument document,
        DirectorReplayCompressionProfile compression = DirectorReplayCompressionProfile.Balanced,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Save(path, document, compression, cancellationToken);
            },
            cancellationToken);
    }

    public static CompressionLevel ResolveCompressionLevel(DirectorReplayCompressionProfile profile)
        => profile switch
        {
            DirectorReplayCompressionProfile.Fastest => CompressionLevel.Fastest,
            DirectorReplayCompressionProfile.Smallest => CompressionLevel.SmallestSize,
            _ => CompressionLevel.Optimal
        };

    private static string ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        if (string.IsNullOrWhiteSpace(Path.GetFileName(fullPath))
            || string.IsNullOrWhiteSpace(Path.GetDirectoryName(fullPath)))
        {
            throw new ArgumentException("The replay path must include a file name.", nameof(path));
        }

        return fullPath;
    }

    private sealed class ProgressReadStream : Stream
    {
        private readonly Stream inner;
        private readonly IProgress<double>? progress;
        private readonly long length;

        public ProgressReadStream(Stream inner, IProgress<double>? progress)
        {
            this.inner = inner;
            this.progress = progress;
            length = Math.Max(1L, inner.Length);
            Report();
        }

        public override bool CanRead => inner.CanRead;

        public override bool CanSeek => inner.CanSeek;

        public override bool CanWrite => false;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = inner.Read(buffer, offset, count);
            Report();
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            int read = inner.Read(buffer);
            Report();
            return read;
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            int read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Report();
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }

        private void Report()
        {
            progress?.Report(Math.Clamp(inner.Position / (double)length, 0d, 1d));
        }
    }
}
