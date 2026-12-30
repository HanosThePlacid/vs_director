using System.Text.Json;

namespace VSDirector.Data;

/// <summary>
/// Owns one server recording folder while it is written. Records are encoded
/// on the caller's thread into in-memory segment streams; finished segments
/// are compressed and written on a background task, one at a time, so the
/// server tick only pays for encoding.
/// </summary>
public sealed class DirectorServerCaptureRecorder : IDisposable
{
    private readonly string folder;
    private readonly object manifestLock = new();
    private readonly HashSet<long> savedEntityStates = new();
    private Task writes = Task.CompletedTask;
    private DirectorServerCaptureStreamWriter actors;
    private DirectorServerCaptureStreamWriter world;
    private int segmentIndex;
    private double segmentStart;
    private int segmentSamples, segmentBlocks, segmentChunks;
    private bool stopped;

    public DirectorServerCaptureRecorder(string folder, DirectorServerCaptureManifest manifest)
    {
        this.folder = Path.GetFullPath(folder);
        Manifest = manifest;
        Directory.CreateDirectory(this.folder);
        Directory.CreateDirectory(Path.Combine(this.folder, "entities"));
        actors = new DirectorServerCaptureStreamWriter(0d);
        world = new DirectorServerCaptureStreamWriter(0d);
        SaveManifest();
    }

    public DirectorServerCaptureManifest Manifest { get; }
    public string Folder => folder;
    public Exception? LastWriteError { get; private set; }
    public long PendingBytes => actors.Length + world.Length;

    /// <summary>Starts a new segment when <paramref name="now"/> is past the current one.</summary>
    public void Advance(double now)
    {
        if (stopped) return;
        while (now >= segmentStart + Manifest.SegmentSeconds) Rotate(segmentStart + Manifest.SegmentSeconds);
    }

    public void AddSample(DirectorServerCaptureEntity entity, DirectorServerCaptureSample sample)
    {
        if (stopped) return;
        Advance(sample.TimeSeconds);
        actors.WriteEntity(entity);
        actors.WriteSample(sample);
        segmentSamples++;
        if (entity.IsPlayer) NotePlayer(entity, sample.TimeSeconds);
    }

    public void AddState(DirectorServerCaptureEntity entity, DirectorServerCaptureState state)
    {
        if (stopped) return;
        Advance(state.TimeSeconds);
        actors.WriteEntity(entity);
        actors.WriteState(state);
    }

    public void AddGone(DirectorServerCaptureGone gone)
    {
        if (stopped) return;
        Advance(gone.TimeSeconds);
        actors.WriteGone(gone);
    }

    public void AddSound(DirectorServerCaptureSound sound)
    {
        if (stopped) return;
        Advance(sound.TimeSeconds);
        actors.WriteSound(sound);
    }

    public void AddDiscovery(DirectorServerCaptureDiscovery discovery)
    {
        if (stopped) return;
        Advance(discovery.TimeSeconds);
        actors.WriteDiscovery(discovery);
    }

    public void AddClock(DirectorServerCaptureClock clock)
    {
        if (stopped) return;
        Advance(clock.Sample.TimeSeconds);
        actors.WriteClock(clock);
    }

    public void AddVoice(DirectorServerCaptureVoice voice)
    {
        if (stopped) return;
        Advance(voice.TimeSeconds);
        actors.WriteVoice(voice);
    }

    public void AddParticle(DirectorServerCaptureParticle particle)
    {
        if (stopped) return;
        Advance(particle.TimeSeconds);
        actors.WriteParticle(particle);
    }

    public void AddBlock(DirectorServerCaptureBlock block)
    {
        if (stopped) return;
        Advance(block.TimeSeconds);
        world.WriteBlock(block);
        segmentBlocks++;
    }

    public void AddChunk(DirectorServerCaptureChunk chunk)
    {
        if (stopped) return;
        Advance(chunk.TimeSeconds);
        world.WriteChunk(chunk);
        segmentChunks++;
    }

    public bool HasEntityState(long entityId) => savedEntityStates.Contains(entityId);

    /// <summary>
    /// Closes the open segment early so a live slice can read everything up to
    /// <paramref name="now"/>; the returned task finishes once it is on disk.
    /// </summary>
    public Task Flush(double now)
    {
        if (!stopped && now > segmentStart + 0.5d) Rotate(now);
        return writes;
    }

    public const string IdsFileName = "ids.json";
    public const string CompressedIdsFileName = "ids.json.gz";

    /// <summary>Block and item id table, written once beside the manifest, gzipped (~800 KB of JSON otherwise).</summary>
    public void SaveIds(DirectorReplayIdTable ids)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(ids, DirectorServerJson.CompactOptions);
        Queue(() =>
        {
            using var memory = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(memory, System.IO.Compression.CompressionLevel.Optimal, true)) gzip.Write(json);
            WriteAtomic(Path.Combine(folder, CompressedIdsFileName), memory.ToArray());
        });
    }

    /// <summary>Keeps the first appearance of an entity for slices that start before any state refresh.</summary>
    public void SaveEntityState(long entityId, byte[] data)
    {
        if (stopped || data.Length == 0 || !savedEntityStates.Add(entityId)) return;
        string path = EntityStatePath(folder, entityId);
        Queue(() => File.WriteAllBytes(path, data));
    }

    public static string EntityStatePath(string folder, long entityId)
        => Path.Combine(folder, "entities", entityId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".bin");

    /// <summary>Closes the last segment and marks the recording complete. Blocks until files are written.</summary>
    public void Stop(double now)
    {
        if (stopped) return;
        Rotate(Math.Max(now, segmentStart), final: true);
        stopped = true;
        lock (manifestLock)
        {
            Manifest.Status = "complete";
            Manifest.StoppedUtc = DateTimeOffset.UtcNow;
            Manifest.DurationSeconds = Math.Max(Manifest.DurationSeconds, now);
        }
        Queue(SaveManifest);
        try { writes.Wait(TimeSpan.FromSeconds(30)); } catch (AggregateException) { }
    }

    public void Dispose()
    {
        if (!stopped) Stop(segmentStart + Manifest.SegmentSeconds);
    }

    private void NotePlayer(DirectorServerCaptureEntity entity, double time)
    {
        lock (manifestLock)
        {
            DirectorServerCapturePlayer? player = Manifest.Players.FirstOrDefault(p => p.Uid == entity.PlayerUid);
            if (player is null)
            {
                Manifest.Players.Add(new DirectorServerCapturePlayer
                {
                    Uid = entity.PlayerUid, Name = entity.PlayerName, EntityId = entity.EntityId,
                    FirstSeconds = time, LastSeconds = time
                });
                return;
            }
            player.Name = entity.PlayerName;
            player.EntityId = entity.EntityId;
            player.LastSeconds = Math.Max(player.LastSeconds, time);
        }
    }

    private void Rotate(double end, bool final = false)
    {
        DirectorServerCaptureStreamWriter finishedActors = actors, finishedWorld = world;
        var info = new DirectorServerCaptureSegment
        {
            Index = segmentIndex,
            FromSeconds = segmentStart,
            ToSeconds = end,
            ActorsFile = $"seg-{segmentIndex:00000}.actors.gz",
            WorldFile = $"seg-{segmentIndex:00000}.world.gz",
            Samples = segmentSamples,
            BlockChanges = segmentBlocks,
            Chunks = segmentChunks
        };
        segmentIndex++;
        segmentStart = end;
        segmentSamples = segmentBlocks = segmentChunks = 0;
        if (!final)
        {
            actors = new DirectorServerCaptureStreamWriter(segmentStart);
            world = new DirectorServerCaptureStreamWriter(segmentStart);
        }
        Queue(() =>
        {
            byte[] a = finishedActors.ToCompressed();
            byte[] w = finishedWorld.ToCompressed();
            WriteAtomic(Path.Combine(folder, info.ActorsFile), a);
            WriteAtomic(Path.Combine(folder, info.WorldFile), w);
            info.Bytes = a.Length + w.Length;
            lock (manifestLock)
            {
                Manifest.Segments.Add(info);
                Manifest.DurationSeconds = Math.Max(Manifest.DurationSeconds, info.ToSeconds);
                Manifest.Bytes += info.Bytes;
            }
            SaveManifest();
        });
    }

    private void Queue(Action work)
    {
        writes = writes.ContinueWith(_ =>
        {
            try { work(); }
            catch (Exception exception) { LastWriteError = exception; }
        }, TaskScheduler.Default);
    }

    private void SaveManifest()
    {
        byte[] bytes;
        lock (manifestLock) bytes = JsonSerializer.SerializeToUtf8Bytes(Manifest, DirectorServerJson.Options);
        WriteAtomic(Path.Combine(folder, DirectorServerCaptureManifest.FileName), bytes);
    }

    private static void WriteAtomic(string path, byte[] bytes)
    {
        string temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>Lists, reads and prunes server recordings below one root folder.</summary>
public static class DirectorServerCaptureLibrary
{
    public static DirectorServerCaptureManifest? TryReadManifest(string folder)
    {
        try
        {
            string path = Path.Combine(folder, DirectorServerCaptureManifest.FileName);
            if (!File.Exists(path)) return null;
            var manifest = JsonSerializer.Deserialize<DirectorServerCaptureManifest>(File.ReadAllBytes(path), DirectorServerJson.Options);
            return manifest is { Version: DirectorServerCaptureManifest.CurrentVersion } ? manifest : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static List<(string Folder, DirectorServerCaptureManifest Manifest)> List(string root)
    {
        var result = new List<(string, DirectorServerCaptureManifest)>();
        if (!Directory.Exists(root)) return result;
        foreach (string folder in Directory.EnumerateDirectories(root))
            if (TryReadManifest(folder) is { } manifest) result.Add((folder, manifest));
        return result.OrderByDescending(item => item.Item2.StartedUtc).ToList();
    }

    /// <summary>
    /// Deletes the oldest finished recordings until the rest fit: older than
    /// <paramref name="maxAgeDays"/> (0 = keep forever) or beyond
    /// <paramref name="maxTotalBytes"/> (0 = no cap). Never deletes <paramref name="keep"/>.
    /// </summary>
    public static List<string> Prune(string root, int maxAgeDays, long maxTotalBytes, DateTimeOffset now, string? keep = null)
    {
        var deleted = new List<string>();
        var all = List(root).OrderBy(item => item.Manifest.StartedUtc).ToList();
        string? keepFull = keep is null ? null : Path.GetFullPath(keep);
        long total = all.Sum(item => item.Manifest.Bytes);
        foreach (var (folder, manifest) in all)
        {
            if (keepFull is not null && string.Equals(Path.GetFullPath(folder), keepFull, StringComparison.OrdinalIgnoreCase)) continue;
            bool tooOld = maxAgeDays > 0 && now - manifest.StartedUtc > TimeSpan.FromDays(maxAgeDays);
            bool tooBig = maxTotalBytes > 0 && total > maxTotalBytes;
            if (!tooOld && !tooBig) continue;
            try
            {
                Directory.Delete(folder, recursive: true);
                total -= manifest.Bytes;
                deleted.Add(folder);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return deleted;
    }
}

/// <summary>Turns a time range of a server recording into an ordinary replay document.</summary>
/// <summary>Makes a stateful decoder for one speaker's packets (codec name, sample rate, channels);
/// null when the codec is unknown here. Returns little-endian PCM16.</summary>
public delegate Func<byte[], byte[]?>? DirectorServerVoiceDecoderFactory(string codec, int sampleRate, int channels);

public static class DirectorServerCaptureSlice
{
    public const int DefaultRadiusBlocks = 96;

    /// <param name="focusPlayerUid">Player the slice follows; null or empty keeps everyone and every chunk.</param>
    public static DirectorReplayDocument Build(string folder, DirectorServerCaptureManifest manifest, double from, double to,
        string? focusPlayerUid, int radiusBlocks = DefaultRadiusBlocks, CancellationToken token = default)
        => Build(folder, manifest, from, to,
            string.IsNullOrWhiteSpace(focusPlayerUid) ? Array.Empty<string>() : new[] { focusPlayerUid! }, radiusBlocks, token: token);

    /// <param name="focusPlayerUids">Players the slice follows: everything near any of them is kept,
    /// wherever each one is (other dimensions, far apart). Empty keeps everyone and every chunk.</param>
    public static DirectorReplayDocument Build(string folder, DirectorServerCaptureManifest manifest, double from, double to,
        IReadOnlyCollection<string> focusPlayerUids, int radiusBlocks = DefaultRadiusBlocks,
        DirectorServerVoiceDecoderFactory? createVoiceDecoder = null, CancellationToken token = default)
    {
        var focusUids = new HashSet<string>(focusPlayerUids.Where(uid => !string.IsNullOrWhiteSpace(uid)), StringComparer.Ordinal);
        from = Math.Clamp(from, 0d, Math.Max(0d, manifest.DurationSeconds));
        to = Math.Clamp(to, from, Math.Max(from, manifest.DurationSeconds));
        radiusBlocks = Math.Clamp(radiusBlocks, 16, 512);
        var segments = manifest.Segments.OrderBy(s => s.Index).ToList();

        // ----- Actors in range ------------------------------------------------
        // Two passes keep memory bounded: first only the focus player's path,
        // then only samples near it. A 100-player server never sits in memory whole.
        bool focused = focusUids.Count > 0;
        var actorSegments = segments.Where(s => s.ToSeconds >= from - 1d && s.FromSeconds <= to).ToList();
        var pathData = new DirectorServerCaptureSegmentData();
        if (focused)
            foreach (var segment in actorSegments)
            {
                token.ThrowIfCancellationRequested();
                DirectorServerCaptureStreamReader.ReadFile(Path.Combine(folder, segment.ActorsFile), pathData,
                    (entity, sample) => entity.PlayerUid is { } uid && focusUids.Contains(uid)
                        && sample.TimeSeconds >= from - 1d && sample.TimeSeconds <= to + 1d);
            }
        // One path per focus player (by entity: a player who dies and respawns gets a new entity,
        // but the paths are only used for "where was someone at this time").
        List<List<DirectorServerCaptureSample>> paths = pathData.Samples.GroupBy(s => s.EntityId)
            .Select(g => g.OrderBy(s => s.TimeSeconds).ToList()).ToList();
        List<DirectorServerCaptureSample> path = paths.SelectMany(p => p).ToList();
        if (focused && path.Count == 0)
            throw new InvalidDataException(focusUids.Count == 1
                ? "The chosen player was not recorded in that time range."
                : "None of the chosen players were recorded in that time range.");
        double r2 = (double)radiusBlocks * radiusBlocks;

        bool Near(double x, double z, int dimension, double time)
        {
            if (!focused) return true;
            foreach (var p in paths)
            {
                // A path that has not started yet or already ended (left, died) does not count.
                if (time < p[0].TimeSeconds - 1d || time > p[^1].TimeSeconds + 1d) continue;
                DirectorServerCaptureSample at = Nearest(p, time);
                if (at.Dimension != dimension) continue;
                double dx = at.X - x, dz = at.Z - z;
                if (dx * dx + dz * dz <= r2) return true;
            }
            return false;
        }

        var actorData = new DirectorServerCaptureSegmentData();
        foreach (var segment in actorSegments)
        {
            token.ThrowIfCancellationRequested();
            DirectorServerCaptureStreamReader.ReadFile(Path.Combine(folder, segment.ActorsFile), actorData,
                (entity, sample) => sample.TimeSeconds >= from && sample.TimeSeconds <= to
                    && ((entity.PlayerUid is { } uid && focusUids.Contains(uid)) || Near(sample.X, sample.Z, sample.Dimension, sample.TimeSeconds)));
        }
        // Appearance refreshes from before the range: the latest one wins.
        var latestStateBefore = new Dictionary<long, byte[]>();
        foreach (var state in actorData.States.Where(s => s.TimeSeconds <= from)) latestStateBefore[state.EntityId] = state.Data;

        int radiusChunks = (radiusBlocks + 31) / 32;
        var columns = new HashSet<(int Dim, int X, int Z)>();
        foreach (var sample in path)
        {
            int cx = (int)Math.Floor(sample.X / 32d), cz = (int)Math.Floor(sample.Z / 32d);
            for (int dx = -radiusChunks; dx <= radiusChunks; dx++)
                for (int dz = -radiusChunks; dz <= radiusChunks; dz++)
                    columns.Add((sample.Dimension, cx + dx, cz + dz));
        }
        bool InArea(int dimension, int cx, int cz) => !focused || columns.Contains((dimension, cx, cz));

        var document = new DirectorReplayDocument
        {
            Id = Guid.NewGuid(),
            WorldId = manifest.WorldId,
            CreatedUtc = manifest.StartedUtc.AddSeconds(from),
            SampleRate = manifest.SampleRate,
            DurationSeconds = to - from,
            CaptureScope = "server-recording",
            IncludesWorldSnapshot = true,
            World = new DirectorReplayWorldInfo { WorldId = manifest.WorldId, Label = manifest.WorldName, GameVersion = manifest.GameVersion, Mods = manifest.Mods.ToList() },
            Ids = ReadIds(folder, manifest)
        };
        List<string> focusNames = actorData.Entities.Values
            .Where(e => e.PlayerUid is { } uid && focusUids.Contains(uid))
            .Select(e => e.PlayerName).Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        string focusName = !focused ? "everyone"
            : focusNames.Count == 0 ? "player"
            : focusNames.Count <= 3 ? string.Join(", ", focusNames)
            : $"{focusNames.Count} players";
        document.Name = $"Server {manifest.StartedUtc.AddSeconds(from).ToLocalTime():yyyy-MM-dd HH-mm} {focusName}";

        // ----- Actors ------------------------------------------------------------
        long nextGhostId = -2_000_000_000L;
        foreach (var group in actorData.Samples.Where(s => s.TimeSeconds >= from && s.TimeSeconds <= to)
                     .GroupBy(s => s.EntityId))
        {
            token.ThrowIfCancellationRequested();
            if (!actorData.Entities.TryGetValue(group.Key, out DirectorServerCaptureEntity? entity)) continue;
            var samples = group.OrderBy(s => s.TimeSeconds).ToList();
            byte[] state = latestStateBefore.GetValueOrDefault(entity.EntityId)
                ?? actorData.States.Where(s => s.EntityId == entity.EntityId).OrderBy(s => s.TimeSeconds).FirstOrDefault()?.Data
                ?? ReadEntityState(folder, entity.EntityId);
            if (state.Length == 0) continue;
            var track = new DirectorReplayActorTrack
            {
                ActorKey = entity.IsPlayer ? "server:" + entity.PlayerUid : "server:entity:" + entity.EntityId,
                EntityId = entity.EntityId,
                PlayerUid = entity.PlayerUid,
                ForceGhost = true,
                EntityCode = entity.Code,
                DisplayName = entity.IsPlayer ? entity.PlayerName : entity.Code,
                ReplayEntityId = nextGhostId--,
                SimulationRange = 128,
                InitialState = state
            };
            double lastHurt = double.NegativeInfinity;
            var animationStarts = new Dictionary<string, (double Time, int Start)>(StringComparer.OrdinalIgnoreCase);
            foreach (var sample in samples)
            {
                if ((sample.Flags & DirectorServerCaptureSampleFlags.Hurt) != 0) lastHurt = sample.TimeSeconds;
                track.Samples.Add(ToReplaySample(sample, from, entity.IsPlayer, sample.TimeSeconds - lastHurt, animationStarts));
            }
            double end = actorData.Gone.Where(g => g.EntityId == entity.EntityId && g.TimeSeconds >= samples[^1].TimeSeconds)
                .Select(g => g.TimeSeconds - from).DefaultIfEmpty(samples[^1].TimeSeconds - from).Min();
            track.Lifetimes.Add(new DirectorReplayActorLifetime
            {
                StartSeconds = samples[0].TimeSeconds - from,
                EndSeconds = Math.Min(to - from, end),
                EndedByDespawn = end < to - from
            });
            document.Actors.Add(track);
        }

        AddClocks(document, actorData.Clocks, from, to, focusPlayerUids);

        // ----- Discoveries become timeline markers ------------------------------------------
        foreach (var discovery in actorData.Discoveries.OrderBy(d => d.TimeSeconds))
        {
            if (discovery.TimeSeconds < from || discovery.TimeSeconds > to) continue;
            if (!(discovery.PlayerUid.Length > 0 && focusUids.Contains(discovery.PlayerUid))
                && !Near(discovery.X, discovery.Z, discovery.Dimension, discovery.TimeSeconds)) continue;
            document.Markers.Add(new DirectorReplayMarker
            {
                TimeSeconds = discovery.TimeSeconds - from,
                Label = DirectorDiscovery.Label(discovery.Kind, discovery.PlayerName)
            });
        }

        // ----- Voice (RP Voice Chat relayed by the server) -------------------------------
        AddVoices(document, actorData.Voices, from, to, (voice) => Near(voice.X, voice.Z, voice.Dimension, voice.TimeSeconds)
            || (voice.PlayerUid.Length > 0 && focusUids.Contains(voice.PlayerUid)), createVoiceDecoder);

        // ----- Sounds and particles near the focus ---------------------------------
        long soundId = 1;
        foreach (var sound in actorData.Sounds)
        {
            if (sound.TimeSeconds < from || sound.TimeSeconds > to) continue;
            int dim = (int)Math.Floor(sound.Y / DimensionSizeInBlocks);
            if (!Near(sound.X, sound.Z, dim, sound.TimeSeconds)) continue;
            document.SoundEvents.Add(new DirectorReplaySoundEvent
            {
                TimeSeconds = sound.TimeSeconds - from,
                Location = sound.Location,
                InstanceId = -(soundId++),
                Action = DirectorReplaySoundAction.Play,
                X = sound.X, Y = sound.Y, Z = sound.Z,
                Volume = sound.Volume, Pitch = sound.Pitch, Range = sound.Range,
                ReferenceDistance = 3f,
                SoundType = sound.SoundType
            });
        }
        foreach (var particle in actorData.Particles)
        {
            if (particle.TimeSeconds < from || particle.TimeSeconds > to || particle.ProviderType.Length == 0) continue;
            int dim = (int)Math.Floor(particle.Y / DimensionSizeInBlocks);
            if (!Near(particle.X, particle.Z, dim, particle.TimeSeconds)) continue;
            document.ParticleEvents.Add(new DirectorReplayParticleEvent
            {
                TimeSeconds = particle.TimeSeconds - from,
                Kind = DirectorReplayParticleKind.Provider,
                ProviderType = particle.ProviderType,
                ProviderData = particle.Data
            });
        }
        if (document.ParticleEvents.Count > 0) document.ParticleCaptureVersion = DirectorReplayDocument.CurrentParticleCaptureVersion;

        // ----- World -------------------------------------------------------------
        var baselines = new Dictionary<(int, int, int, int), (int[] Solid, int[] Fluid, Dictionary<(int, int, int), DirectorReplayBlockEntitySnapshot> Entities)>();
        var later = new HashSet<(int, int, int, int)>();
        foreach (var segment in segments.Where(s => s.FromSeconds <= to))
        {
            token.ThrowIfCancellationRequested();
            var worldData = new DirectorServerCaptureSegmentData();
            DirectorServerCaptureStreamReader.ReadFile(Path.Combine(folder, segment.WorldFile), worldData);
            var records = worldData.Chunks.Select(c => (c.TimeSeconds, Chunk: (DirectorServerCaptureChunk?)c, Block: (DirectorServerCaptureBlock?)null))
                .Concat(worldData.Blocks.Select(b => (b.TimeSeconds, Chunk: (DirectorServerCaptureChunk?)null, Block: (DirectorServerCaptureBlock?)b)))
                .OrderBy(item => item.TimeSeconds);
            foreach (var (time, chunk, block) in records)
            {
                if (time > to) break;
                if (chunk is not null)
                {
                    var key = (chunk.Dimension, chunk.ChunkX, chunk.ChunkY, chunk.ChunkZ);
                    if (!InArea(chunk.Dimension, chunk.ChunkX, chunk.ChunkZ) || baselines.ContainsKey(key) || later.Contains(key)) continue;
                    if (time <= from)
                    {
                        baselines[key] = (DirectorReplayChunkCodec.Decode(chunk.SolidRuns, 32768), DirectorReplayChunkCodec.Decode(chunk.FluidRuns, 32768),
                            chunk.BlockEntities.GroupBy(e => (e.X, e.Y, e.Z)).ToDictionary(g => g.Key, g => g.Last()));
                    }
                    else
                    {
                        later.Add(key);
                        document.WorldSnapshot.Chunks.Add(new DirectorReplayChunkSnapshot
                        {
                            CapturedAtSeconds = time - from, Dimension = chunk.Dimension, PreserveOnTrim = true,
                            ChunkX = chunk.ChunkX, ChunkY = chunk.ChunkY, ChunkZ = chunk.ChunkZ,
                            SolidRuns = new DirectorReplayList<DirectorReplayBlockRun>(chunk.SolidRuns),
                            FluidRuns = new DirectorReplayList<DirectorReplayBlockRun>(chunk.FluidRuns)
                        });
                        document.WorldSnapshot.BlockEntities.AddRange(chunk.BlockEntities);
                    }
                    continue;
                }
                var change = block!;
                if (!InArea(change.Dimension, change.X >> 5, change.Z >> 5)) continue;
                if (time <= from)
                {
                    if (!baselines.TryGetValue((change.Dimension, change.X >> 5, change.Y >> 5, change.Z >> 5), out var state)) continue;
                    int i = ((change.Y & 31) * 32 + (change.Z & 31)) * 32 + (change.X & 31);
                    state.Solid[i] = change.SolidBlockId;
                    state.Fluid[i] = change.FluidBlockId;
                    state.Entities.Remove((change.X, change.Y, change.Z));
                    if (change.BlockEntityClass.Length > 0)
                        state.Entities[(change.X, change.Y, change.Z)] = new DirectorReplayBlockEntitySnapshot
                        { X = change.X, Y = change.Y, Z = change.Z, Dimension = change.Dimension, ClassName = change.BlockEntityClass, Data = change.BlockEntityData };
                    continue;
                }
                document.BlockEvents.Add(new DirectorReplayBlockEvent
                {
                    TimeSeconds = time - from, X = change.X, Y = change.Y, Z = change.Z, Dimension = change.Dimension,
                    SolidBlockId = change.SolidBlockId, FluidBlockId = change.FluidBlockId,
                    BlockEntityCaptured = true, BlockEntityClass = change.BlockEntityClass, BlockEntityData = change.BlockEntityData
                });
            }
        }
        foreach (var (key, state) in baselines)
        {
            document.WorldSnapshot.Chunks.Add(new DirectorReplayChunkSnapshot
            {
                CapturedAtSeconds = 0d, Dimension = key.Item1, ChunkX = key.Item2, ChunkY = key.Item3, ChunkZ = key.Item4, PreserveOnTrim = true,
                SolidRuns = new DirectorReplayList<DirectorReplayBlockRun>(DirectorReplayChunkCodec.Encode(state.Solid)),
                FluidRuns = new DirectorReplayList<DirectorReplayBlockRun>(DirectorReplayChunkCodec.Encode(state.Fluid))
            });
            document.WorldSnapshot.BlockEntities.AddRange(state.Entities.Values);
        }

        DirectorServerCaptureSample? start = path.FirstOrDefault(s => s.TimeSeconds >= from) ?? path.FirstOrDefault();
        document.WorldSnapshot.Dimension = start?.Dimension ?? 0;
        document.WorldSnapshot.CenterChunkX = start is null ? 0 : (int)Math.Floor(start.X / 32d);
        document.WorldSnapshot.CenterChunkZ = start is null ? 0 : (int)Math.Floor(start.Z / 32d);
        document.WorldSnapshot.RadiusChunks = radiusChunks;
        document.WorldSnapshot.MapSizeY = manifest.MapSizeY;
        // Chunks first seen after the slice start carry their capture time.
        document.WorldSnapshot.FollowCaptureArea = true;
        document.BlockEvents = new DirectorReplayList<DirectorReplayBlockEvent>(document.BlockEvents.OrderBy(e => e.TimeSeconds).ToList());
        return document;
    }

    /// <summary>
    /// World time and weather for the slice. A replay has one sky, so it follows the first chosen
    /// player who was online at each moment (nobody chosen: the player seen the longest).
    /// </summary>
    internal static void AddClocks(DirectorReplayDocument document, IReadOnlyList<DirectorServerCaptureClock> clocks,
        double from, double to, IReadOnlyCollection<string> focusPlayerUids)
    {
        const double margin = 2.5d; // clock records are a few seconds apart; keep the ones just outside
        var inRange = clocks.Where(c => c.Sample.TimeSeconds >= from - margin && c.Sample.TimeSeconds <= to + margin).ToList();
        if (inRange.Count == 0) return;
        List<string> order = focusPlayerUids.Where(uid => !string.IsNullOrWhiteSpace(uid)).ToList();
        order.AddRange(inRange.GroupBy(c => c.PlayerUid).OrderByDescending(g => g.Count()).Select(g => g.Key));
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string uid in order) rank.TryAdd(uid, rank.Count);

        var samples = new SortedDictionary<double, DirectorReplayClockSample>();
        foreach (var moment in inRange.GroupBy(c => c.Sample.TimeSeconds).OrderBy(g => g.Key))
        {
            DirectorServerCaptureClock best = moment.MinBy(c => rank[c.PlayerUid])!;
            DirectorReplayClockSample sample = best.Sample.DeepClone();
            sample.TimeSeconds = Math.Clamp(moment.Key - from, 0d, to - from);
            // At the end keep the first one past it, at the start the last one before it.
            if (moment.Key > to) samples.TryAdd(sample.TimeSeconds, sample);
            else samples[sample.TimeSeconds] = sample;
        }
        document.ClockSamples = new DirectorReplayList<DirectorReplayClockSample>(samples.Values.ToList());
        if (inRange.Any(c => c.HasWeather)) document.WeatherCaptureVersion = DirectorReplayDocument.CurrentWeatherCaptureVersion;
    }

    private static DirectorReplayIdTable ReadIds(string folder, DirectorServerCaptureManifest manifest)
    {
        if (manifest.BlockCodes.Count > 0 || manifest.ItemCodes.Count > 0)
            return new DirectorReplayIdTable { Blocks = new(manifest.BlockCodes), Items = new(manifest.ItemCodes) };
        string path = Path.Combine(folder, DirectorServerCaptureRecorder.IdsFileName);
        string compressed = Path.Combine(folder, DirectorServerCaptureRecorder.CompressedIdsFileName);
        try
        {
            if (File.Exists(compressed))
            {
                using var gzip = new System.IO.Compression.GZipStream(File.OpenRead(compressed), System.IO.Compression.CompressionMode.Decompress);
                return JsonSerializer.Deserialize<DirectorReplayIdTable>(gzip, DirectorServerJson.Options) ?? new();
            }
            return File.Exists(path)
                ? JsonSerializer.Deserialize<DirectorReplayIdTable>(File.ReadAllBytes(path), DirectorServerJson.Options) ?? new()
                : new();
        }
        catch (Exception exception) when (exception is IOException or JsonException) { return new(); }
    }

    private static byte[] ReadEntityState(string folder, long entityId)
    {
        string path = DirectorServerCaptureRecorder.EntityStatePath(folder, entityId);
        try { return File.Exists(path) ? File.ReadAllBytes(path) : []; }
        catch (IOException) { return []; }
    }

    private static DirectorServerCaptureSample Nearest(List<DirectorServerCaptureSample> path, double time)
    {
        int lo = 0, hi = path.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (path[mid].TimeSeconds < time) lo = mid + 1; else hi = mid;
        }
        if (lo > 0 && Math.Abs(path[lo - 1].TimeSeconds - time) < Math.Abs(path[lo].TimeSeconds - time)) lo--;
        return path[lo];
    }

    private const double DimensionSizeInBlocks = 32768d;
    private const double HurtFlashSeconds = 0.5d;
    private const int HurtColor = unchecked((int)0xFFFF6464); // the game's ColorUtil.ToRgba(255, 255, 100, 100)
    private const float HeadYawLimit = 43f * MathF.PI / 180f;
    private const float HeadPitchLimit = 69f * MathF.PI / 180f;

    /// <summary>The game's damage tint: full hurt colour on the hit, fading to white over half a second.</summary>
    internal static int HurtTint(double secondsSinceHurt)
    {
        if (secondsSinceHurt < 0d || secondsSinceHurt >= HurtFlashSeconds) return -1;
        double t = secondsSinceHurt / HurtFlashSeconds;
        int Mix(int shift) => (int)Math.Round(((HurtColor >> shift) & 0xFF) * (1d - t) + 255d * t) << shift;
        return unchecked((int)0xFF000000) | Mix(16) | Mix(8) | Mix(0);
    }

    private static float AngleDistance(float from, float to)
    {
        float d = (to - from) % (2f * MathF.PI);
        if (d > MathF.PI) d -= 2f * MathF.PI;
        if (d < -MathF.PI) d += 2f * MathF.PI;
        return d;
    }

    /// <summary>Decodes voice packets per speaker (decoders keep state between packets) into 48 kHz mono frames.</summary>
    internal static void AddVoices(DirectorReplayDocument document, IEnumerable<DirectorServerCaptureVoice> voices, double from, double to,
        Func<DirectorServerCaptureVoice, bool> keep, DirectorServerVoiceDecoderFactory? createDecoder)
    {
        var decoders = new Dictionary<(string Uid, string Codec, int Rate, int Channels), Func<byte[], byte[]?>?>();
        foreach (var voice in voices.OrderBy(v => v.TimeSeconds))
        {
            if (voice.TimeSeconds < from || voice.TimeSeconds > to || voice.Data.Length == 0 || !keep(voice)) continue;
            int rate = voice.Frequency > 0 ? voice.Frequency : DirectorReplayVoiceFrame.SampleRate;
            int channels = Math.Clamp(voice.Channels, 1, 2);
            byte[]? pcm;
            if (string.Equals(voice.Codec, "Dummy", StringComparison.OrdinalIgnoreCase)) pcm = voice.Data;
            else
            {
                var key = (voice.PlayerUid, voice.Codec, rate, channels);
                if (!decoders.TryGetValue(key, out var decode)) decoders[key] = decode = createDecoder?.Invoke(voice.Codec, rate, channels);
                if (decode is null) continue;
                try { pcm = decode(voice.Data); } catch { pcm = null; }
            }
            if (pcm is null || pcm.Length < 2) continue;
            document.VoiceFrames.Add(new DirectorReplayVoiceFrame
            {
                TimeSeconds = voice.TimeSeconds - from,
                SourceId = "rpvoicechat",
                SpeakerId = voice.PlayerUid,
                SpeakerName = voice.PlayerName,
                X = voice.X, Y = voice.Y, Z = voice.Z, Dimension = voice.Dimension,
                MaxDistance = voice.Range > 0 ? voice.Range : DirectorVoiceSpatialization.DefaultMaxDistance,
                Pcm16 = ToMono48k(pcm, rate, channels)
            });
        }
    }

    internal static byte[] ToMono48k(byte[] pcm16, int rate, int channels)
    {
        int frames = pcm16.Length / 2 / channels;
        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            int sum = 0;
            for (int c = 0; c < channels; c++) sum += BitConverter.ToInt16(pcm16, (i * channels + c) * 2);
            mono[i] = sum / (float)channels;
        }
        int target = DirectorReplayVoiceFrame.SampleRate;
        int outFrames = rate == target ? frames : (int)Math.Round(frames * (double)target / rate);
        var result = new byte[outFrames * 2];
        for (int i = 0; i < outFrames; i++)
        {
            double at = rate == target ? i : i * (double)rate / target;
            int a = Math.Min(frames - 1, (int)at);
            int b = Math.Min(frames - 1, a + 1);
            float value = mono[a] + (mono[b] - mono[a]) * (float)(at - a);
            short sample = (short)Math.Clamp((int)Math.Round(value), short.MinValue, short.MaxValue);
            result[i * 2] = (byte)sample;
            result[i * 2 + 1] = (byte)(sample >> 8);
        }
        return result;
    }

    internal static DirectorReplayActorSample ToReplaySample(DirectorServerCaptureSample s, double from, bool player,
        double secondsSinceHurt = double.PositiveInfinity, Dictionary<string, (double Time, int Start)>? animationStarts = null)
    {
        var sample = new DirectorReplayActorSample
        {
            TimeSeconds = s.TimeSeconds - from,
            X = s.X, Y = s.Y, Z = s.Z, Dimension = s.Dimension,
            Yaw = s.Yaw, Pitch = s.Pitch, HeadYaw = s.HeadYaw, HeadPitch = s.HeadPitch, BodyYaw = s.BodyYaw,
            OnGround = (s.Flags & DirectorServerCaptureSampleFlags.OnGround) != 0,
            FeetInLiquid = (s.Flags & DirectorServerCaptureSampleFlags.FeetInLiquid) != 0,
            Swimming = (s.Flags & DirectorServerCaptureSampleFlags.Swimming) != 0,
            HasAgentState = true,
            Controls = s.Controls,
            ServerControls = s.Controls,
            BodyYawServer = s.BodyYaw,
            Animations = s.Animations.Select(DirectorServerCaptureAnimation.Name).ToList(),
            AnimationStates = DirectorServerCaptureAnimation.ToStates(s.Animations, s.TimeSeconds, animationStarts),
            HasRenderColor = true,
            RenderColor = HurtTint(secondsSinceHurt)
        };
        if ((s.Flags & DirectorServerCaptureSampleFlags.Dead) != 0 && !sample.Animations.Contains("die"))
        {
            sample.Animations.Clear();
            sample.Animations.Add("die");
            sample.AnimationStates = DirectorServerCaptureAnimation.ToStates(["die"], s.TimeSeconds, animationStarts);
        }
        if (player)
        {
            // The server never computes where a player's head points; the game's
            // head controller derives it on each client from look and body yaw.
            float body = s.BodyYaw == 0f ? s.Yaw : s.BodyYaw;
            float headYaw = Math.Clamp(AngleDistance(body, s.Yaw), -HeadYawLimit, HeadYawLimit);
            // Player pitch is centred on PI (level look) and the capture stores it wrapped
            // to -PI..PI, so take the shortest distance from PI, never the raw difference.
            float headPitch = Math.Clamp(AngleDistance(MathF.PI, s.Pitch) * 0.75f, -HeadPitchLimit, HeadPitchLimit);
            sample.HeadYaw = headYaw;
            sample.HeadPitch = headPitch;
            // Back to the game's 0..2PI player pitch (PI = level): first-person views and
            // aim read it as a native pitch, and a wrapped -3.05 fell back to the head tilt.
            sample.Pitch = s.Pitch < 0f ? s.Pitch + 2f * MathF.PI : s.Pitch;
            sample.HasThirdPersonPose = true;
            sample.ThirdPersonBodyYaw = body;
            sample.ThirdPersonHeadYaw = headYaw;
            sample.ThirdPersonHeadPitch = headPitch;
            sample.EquipmentItems = s.Equipment.Select(item => item).ToList();
            sample.HasPlayerState = true;
            sample.WalkYaw = s.BodyYaw;
            sample.RightHandItem = s.RightHand;
            sample.LeftHandItem = s.LeftHand;
        }
        return sample;
    }
}
