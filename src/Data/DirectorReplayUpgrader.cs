using System.IO.Compression;

namespace VSDirector.Data;

/// <summary>
/// Rewrites replays saved in container version 1 (one page per block entity
/// and per chunk) into the batched version 2 layout. Each file is read fully,
/// written to a temporary file, read back and compared, and only then swapped
/// in; the original is moved to an "_upgrade-backup" folder, never deleted.
/// </summary>
public static class DirectorReplayUpgrader
{
    /// <summary>Sibling of the replay root, so the library never lists backups as a world.</summary>
    public static string BackupRoot(string root)
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))!,
            Path.GetFileName(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) + "-upgrade-backup");

    public sealed record Result(string Path, bool Converted, long BytesBefore, long BytesAfter, string Error);

    /// <summary>Container version of a .vsdreplay file, or 0 when it is not an indexed replay.</summary>
    public static int ContainerVersion(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            using var reader = new BinaryReader(file);
            if (file.Length < 16 || reader.ReadUInt32() != 0x52445356) return 0;
            reader.ReadInt64();
            return reader.ReadInt32();
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    public static IReadOnlyList<string> FindOldReplays(string root)
    {
        if (!Directory.Exists(root)) return Array.Empty<string>();
        return Directory.EnumerateFiles(root, "*" + DirectorReplayPages.PrimaryExtension, SearchOption.AllDirectories)
            .Where(path => ContainerVersion(path) == 1)
            .OrderBy(path => new FileInfo(path).Length)
            .ToList();
    }

    public static Result Upgrade(string root, string path, CompressionLevel compression, CancellationToken token)
    {
        long before = new FileInfo(path).Length;
        string relative = Path.GetRelativePath(root, path);
        string backupRoot = BackupRoot(root);
        Directory.CreateDirectory(backupRoot);
        // Outside the replay root: the library indexer must not see a half-written file.
        string temp = Path.Combine(backupRoot, "converting-" + Guid.NewGuid().ToString("N") + DirectorReplayPages.PrimaryExtension);
        try
        {
            DirectorReplayDocument source = DirectorReplayPages.TryOpen(path)
                ?? throw new InvalidDataException("not an indexed replay");
            if (source.Pages is { } sourcePages) sourcePages.PrefetchEnabled = false;
            DirectorReplayPages.Write(temp, source, token: token, compression: compression);
            DirectorReplayDocument copy = DirectorReplayPages.TryOpen(temp)
                ?? throw new InvalidDataException("converted file did not open");
            if (copy.Pages is { } copyPages) copyPages.PrefetchEnabled = false;
            Verify(source, copy, token);

            string backup = Path.Combine(backupRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            if (File.Exists(backup)) backup = backup + "." + DateTime.UtcNow.Ticks;
            File.Move(path, backup);
            try { File.Move(temp, path); }
            catch { File.Move(backup, path); throw; }
            return new Result(path, true, before, new FileInfo(path).Length, string.Empty);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            return new Result(path, false, before, before, exception.GetBaseException().Message);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }

    private static void Verify(DirectorReplayDocument a, DirectorReplayDocument b, CancellationToken token)
    {
        void Require(bool ok, string what) { if (!ok) throw new InvalidDataException("verification failed: " + what); }
        Require(a.Actors.Count == b.Actors.Count, "actor count");
        for (int i = 0; i < a.Actors.Count; i++)
            Require(a.Actors[i].Samples.Count == b.Actors[i].Samples.Count && a.Actors[i].States.Count == b.Actors[i].States.Count, $"actor {i}");
        Require(a.BlockEvents.Count == b.BlockEvents.Count && a.ParticleEvents.Count == b.ParticleEvents.Count
            && a.SoundEvents.Count == b.SoundEvents.Count && a.VoiceFrames.Count == b.VoiceFrames.Count
            && a.ClockSamples.Count == b.ClockSamples.Count, "event counts");
        var entities = a.WorldSnapshot.BlockEntities;
        Require(entities.Count == b.WorldSnapshot.BlockEntities.Count, "block entity count");
        for (int i = 0; i < entities.Count; i++)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            Require((entities[i].Data ?? []).AsSpan().SequenceEqual(b.WorldSnapshot.BlockEntities[i].Data ?? []), $"block entity {i}");
        }
        Require(a.WorldSnapshot.Chunks.Count == b.WorldSnapshot.Chunks.Count, "chunk count");
        for (int i = 0; i < a.WorldSnapshot.Chunks.Count; i++)
        {
            if ((i & 255) == 0) token.ThrowIfCancellationRequested();
            var x = a.WorldSnapshot.Chunks[i]; var y = b.WorldSnapshot.Chunks[i];
            Require(x.ChunkX == y.ChunkX && x.ChunkY == y.ChunkY && x.ChunkZ == y.ChunkZ
                && x.SolidRuns.Count == y.SolidRuns.Count && x.FluidRuns.Count == y.FluidRuns.Count, $"chunk {i}");
            for (int r = 0; r < x.SolidRuns.Count; r++)
                Require(x.SolidRuns[r].BlockId == y.SolidRuns[r].BlockId && x.SolidRuns[r].Length == y.SolidRuns[r].Length, $"chunk {i} terrain");
            for (int r = 0; r < x.FluidRuns.Count; r++)
                Require(x.FluidRuns[r].BlockId == y.FluidRuns[r].BlockId && x.FluidRuns[r].Length == y.FluidRuns[r].Length, $"chunk {i} fluid");
        }
    }
}
