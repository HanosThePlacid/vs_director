using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Server;
using VSDirector.Compatibility;
using VSDirector.Data;
using VSDirector.Networking;
using VSDirector.Replay;

namespace VSDirector.ServerRecording;

/// <summary>
/// Server-wide recording: when an admin switches it on, every online player,
/// the creatures and items around them, the terrain they come near and every
/// block change there are written to ModData/VSDirector/ServerRecordings.
/// Staff (admins, or players given the "vsdirector.server-replays"
/// privilege) list recordings in game and receive slices around one player as
/// ordinary replays.
/// </summary>
internal sealed partial class DirectorServerRecordingService : IDisposable
{
    private const string ConfigFile = "VSDirectorServer.json";
    private const int ChunksPerTick = 12;
    private const double StateRefreshSeconds = 30d;
    private const int MaxConcurrentSlices = 2;
    private const double ClockSeconds = 2d;

    private static DirectorServerRecordingService? active;
    private static readonly ConcurrentQueue<BlockPos> changedBlocks = new();
    private static readonly ConcurrentQueue<DirectorServerCaptureSound> sounds = new();
    private static readonly ConcurrentQueue<DirectorServerCaptureParticle> particles = new();
    /// <summary>Where players were at the last sample: sounds and particles far from all of them are skipped.</summary>
    private static volatile (double X, double Y, double Z)[] listeners = [];
    private static float listenRadius = 48f;
    private const int MaxParticlesPerTick = 400;
    private const double StrideBlocks = 1.6d;

    private readonly ICoreServerAPI sapi;
    private readonly DirectorServerConfig config;
    private readonly DirectorPermissionServer permissions;
    private readonly IServerNetworkChannel channel;
    private readonly string root;
    private readonly long tickListener;
    private readonly Stopwatch clock = new();
    private readonly Dictionary<long, Tracked> tracked = new();
    private readonly HashSet<(int Dim, int X, int Y, int Z)> trackedChunks = new();
    private readonly Queue<(int Dim, int X, int Y, int Z)> chunkQueue = new();
    private readonly ConcurrentQueue<Action> mainThread = new();
    private readonly Queue<(IServerPlayer Player, ServerReplaySlicePiece Piece)> outgoing = new();
    private DirectorServerCaptureRecorder? recorder;
    private double nextSample;
    private double nextClock;
    private DirectorServerWeatherReader? weather;
    private bool weatherFailed;
    private double nextPrune;
    private int slicesRunning;
    private bool disposed;

    private sealed class Tracked
    {
        public required DirectorServerCaptureEntity Info;
        public double LastSeen;
        public double NextStateRefresh;
        public byte[] StateHash = [];
        public ItemStack? Right, Left;
        public byte[] RightBytes = [], LeftBytes = [];
        public List<byte[]> Gear = [];
        public double NextGear;
        public int HurtCounter = -1;
        public double LastX, LastZ, Walked;
        public bool HasPosition;
    }

    public DirectorServerRecordingService(ICoreServerAPI sapi, DirectorServerConfig config, DirectorPermissionServer permissions)
    {
        this.sapi = sapi;
        this.config = config;
        this.permissions = permissions;
        root = Path.Combine(GamePaths.DataPath, "ModData", "VSDirector", "ServerRecordings");
        channel = sapi.Network.GetChannel(DirectorServerReplayNetwork.ChannelName)
            .SetMessageHandler<ServerReplayListRequest>(OnListRequest)
            .SetMessageHandler<ServerReplaySliceRequest>(OnSliceRequest)
            .SetMessageHandler<ServerReplaySettings>(OnSettings);
        RegisterCommand();
        sapi.Event.PlayerNowPlaying += OnPlayerNowPlaying;
        sapi.Event.ServerRunPhase(EnumServerRunPhase.Shutdown, () => StopRecording("server shutdown"));
        tickListener = sapi.Event.RegisterGameTickListener(OnTick, 20);
        active = this;
        sapi.Event.ServerRunPhase(EnumServerRunPhase.RunGame, AttachRpVoiceChat);
        sapi.Event.ServerRunPhase(EnumServerRunPhase.RunGame, StartDiscoveries);
        if (config.ServerRecordingEnabled)
            sapi.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () => StartRecording(announce: false));
    }

    internal bool IsRecording => recorder is not null;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        StopRecording("unload");
        StopDiscoveries();
        sapi.Event.UnregisterGameTickListener(tickListener);
        sapi.Event.PlayerNowPlaying -= OnPlayerNowPlaying;
        if (ReferenceEquals(active, this)) active = null;
    }

    // ----- Block changes (Harmony) ------------------------------------------------

    internal static void Patch(Harmony harmony, ILogger logger)
    {
        patchHarmony = harmony;
        PatchAnimations(harmony, logger);
        try
        {
            var many = AccessTools.Method(typeof(ServerMain), "SendSetBlocksPacket", [typeof(List<BlockPos>), typeof(int)]);
            if (many is not null) harmony.Patch(many, prefix: new HarmonyMethod(typeof(DirectorServerRecordingService), nameof(OnSetBlocks)));
            var one = AccessTools.Method(typeof(ServerMain), "SendSetBlock",
                [typeof(int), typeof(int), typeof(int), typeof(int), typeof(int), typeof(bool)]);
            if (one is not null) harmony.Patch(one, prefix: new HarmonyMethod(typeof(DirectorServerRecordingService), nameof(OnSetBlock)));
            if (many is null || one is null) logger.Warning("VS Director: server recording could not hook every block update path.");
            var sound = AccessTools.Method(typeof(ServerMain), "PlaySoundAtExceptPlayer");
            if (sound is not null) harmony.Patch(sound, prefix: new HarmonyMethod(typeof(DirectorServerRecordingService), nameof(OnSound)));
            else logger.Warning("VS Director: server recording could not hook sounds.");
            var particle = AccessTools.Method(typeof(ServerMain), "SpawnParticles", [typeof(IParticlePropertiesProvider), typeof(IPlayer)]);
            if (particle is not null) harmony.Patch(particle, prefix: new HarmonyMethod(typeof(DirectorServerRecordingService), nameof(OnParticles)));
            else logger.Warning("VS Director: server recording could not hook particles.");
        }
        catch (Exception exception)
        {
            logger.Warning("VS Director: server recording block hook failed: {0}", exception.Message);
        }
    }

    private static bool Heard(double x, double y, double z)
    {
        float r = listenRadius;
        foreach (var (lx, ly, lz) in listeners)
        {
            double dx = lx - x, dy = ly - y, dz = lz - z;
            if (dx * dx + dy * dy + dz * dz <= r * r) return true;
        }
        return false;
    }

    // Keys are shape animation names. AI tasks start animations that are not in the
    // entity's animation list (bear "Attack"), so the meta code and speed travel along
    // as "animation|code|speed" whenever a plain name would not replay the same way.
    private static string[] AnimationCodes(Entity entity)
    {
        var active = entity.AnimManager?.ActiveAnimationsByAnimCode;
        if (active is null || active.Count == 0) return [];
        var codes = new string[active.Count];
        int i = 0;
        foreach (var pair in active)
        {
            AnimationMetaData? meta = pair.Value;
            string code = meta?.Code ?? pair.Key;
            float speed = meta?.AnimationSpeed ?? 1f;
            int starts = AnimationStartCount(entity.EntityId, pair.Key);
            codes[i++] = string.Equals(code, pair.Key, StringComparison.OrdinalIgnoreCase) && speed == 1f && starts <= 1
                ? pair.Key
                : DirectorServerCaptureAnimation.Encode(pair.Key, code, speed, starts <= 1 ? 0 : starts);
        }
        Array.Sort(codes, StringComparer.Ordinal);
        return codes;
    }

    private static void OnSound(AssetLocation location, double posx, double posy, double posz, float pitch, float range, float volume, EnumSoundType soundType)
    {
        try
        {
            DirectorServerRecordingService? service = active;
            if (service?.recorder is null || location is null) return;
            // Player-relative sounds (0,0,0) are UI sounds meant for one player.
            if (posx == 0d && posy == 0d && posz == 0d) return;
            if (!Heard(posx, posy, posz)) return;
            sounds.Enqueue(new DirectorServerCaptureSound
            {
                TimeSeconds = service.clock.Elapsed.TotalSeconds,
                Location = location.ToString(),
                X = posx, Y = posy, Z = posz,
                Pitch = pitch, Range = range, Volume = volume, SoundType = (int)soundType
            });
        }
        catch (Exception) { }
    }

    private static void OnParticles(IParticlePropertiesProvider provider)
    {
        try
        {
            DirectorServerRecordingService? service = active;
            if (service?.recorder is null || provider is null || particles.Count > MaxParticlesPerTick * 4) return;
            Vec3d pos = provider.Pos;
            if (pos is null || !Heard(pos.X, pos.Y, pos.Z)) return;
            particles.Enqueue(new DirectorServerCaptureParticle
            {
                TimeSeconds = service.clock.Elapsed.TotalSeconds,
                ProviderType = provider.GetType().AssemblyQualifiedName ?? provider.GetType().FullName ?? "",
                Data = DirectorReplaySerialization.SerializeParticle(provider),
                X = pos.X, Y = pos.Y, Z = pos.Z
            });
        }
        catch (Exception) { }
    }

    private void DrainEffects()
    {
        while (sounds.TryDequeue(out var sound)) recorder!.AddSound(sound);
        for (int i = 0; i < MaxParticlesPerTick && particles.TryDequeue(out var particle); i++) recorder!.AddParticle(particle);
    }

    private static void OnSetBlocks(List<BlockPos> positions)
    {
        if (active?.recorder is null || positions is null) return;
        foreach (BlockPos position in positions) changedBlocks.Enqueue(position.Copy());
    }

    private static void OnSetBlock(int posX, int posY, int posZ)
    {
        if (active?.recorder is null) return;
        changedBlocks.Enqueue(new BlockPos(posX, posY % BlockPos.DimensionBoundary, posZ, posY / BlockPos.DimensionBoundary));
    }

    // ----- Commands -----------------------------------------------------------------

    private void RegisterCommand()
    {
        var parsers = sapi.ChatCommands.Parsers;
        sapi.ChatCommands.Create("directoraccess")
            .WithDescription("What ordinary players may do with VS Director: off (nothing) or safe [max camera distance]; no argument shows the current mode")
            .RequiresPrivilege(Privilege.controlserver)
            .WithArgs(parsers.OptionalWord("mode"), parsers.OptionalInt("distance", -1))
            .HandleWith(args =>
            {
                string mode = (args[0] as string ?? string.Empty).Trim().ToLowerInvariant();
                int distance = args[1] is int value ? value : -1;
                switch (mode)
                {
                    case "":
                    case "status":
                        break;
                    case "off":
                        config.PlayerAccess = "Off";
                        SaveConfig();
                        break;
                    case "safe":
                        config.PlayerAccess = "Safe";
                        if (distance >= 0) config.SafeCameraMaxDistance = distance;
                        SaveConfig();
                        break;
                    default:
                        return TextCommandResult.Error("Use /directoraccess off, /directoraccess safe [distance] or /directoraccess status.");
                }
                bool safe = string.Equals(config.PlayerAccess?.Trim(), "Safe", StringComparison.OrdinalIgnoreCase);
                return TextCommandResult.Success(safe
                    ? $"VS Director player access: Safe. Ordinary players can record and use cameras; cameras stay out of blocks and underground"
                        + (config.SafeCameraMaxDistance > 0 ? $" and within {config.SafeCameraMaxDistance} blocks of the player." : ".")
                    : "VS Director player access: Off. Ordinary players cannot use VS Director; staff need vsdirector.* privileges.");
            });
        sapi.ChatCommands.Create("serverreplay")
            .WithDescription("VS Director server-wide recording: on, off, status, list, prune, keep <days|forever>, cap <GB|none>, notice <text>")
            .RequiresPrivilege(Privilege.controlserver)
            .WithArgs(parsers.OptionalWord("action"), parsers.OptionalAll("value"))
            .HandleWith(args =>
            {
                string action = (args[0] as string ?? "status").Trim().ToLowerInvariant();
                switch (action)
                {
                    case "on":
                        if (recorder is not null) return TextCommandResult.Success("Server recording is already on.");
                        config.ServerRecordingEnabled = true;
                        SaveConfig();
                        StartRecording(announce: true);
                        return recorder is null
                            ? TextCommandResult.Error("Server recording could not start; see the server log.")
                            : TextCommandResult.Success("Server recording on. Every player is recorded until /serverreplay off.");
                    case "off":
                        config.ServerRecordingEnabled = false;
                        SaveConfig();
                        StopRecording("turned off by " + (args.Caller.Player?.PlayerName ?? "console"), announceStops: true);
                        return TextCommandResult.Success("Server recording off.");
                    case "list":
                        var list = DirectorServerCaptureLibrary.List(root);
                        if (list.Count == 0) return TextCommandResult.Success("No server recordings.");
                        return TextCommandResult.Success(string.Join("\n", list.Take(20).Select((item, i) =>
                            $"{i + 1}. {item.Manifest.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm} {Duration(item.Manifest.DurationSeconds)}, "
                            + $"{item.Manifest.Players.Count} players, {item.Manifest.Bytes / (1024 * 1024)} MB, {item.Manifest.Status}")));
                    case "butterflies":
                    {
                        string value = (args[1] as string ?? string.Empty).Trim().ToLowerInvariant();
                        if (value is "on" or "off") { config.ReplayCaptureButterflies = value == "on"; SaveConfig(); }
                        return TextCommandResult.Success("Butterflies are " + (config.ReplayCaptureButterflies ? "recorded." : "not recorded."));
                    }
                    case "prune":
                        int deleted = Prune();
                        return TextCommandResult.Success($"Deleted {deleted} old recording(s).");
                    case "keep":
                    {
                        string value = (args[1] as string ?? string.Empty).Trim().ToLowerInvariant();
                        if (value is "forever" or "0") config.ServerRecordingRetentionDays = 0;
                        else if (int.TryParse(value.TrimEnd('d'), out int days) && days > 0) config.ServerRecordingRetentionDays = Math.Min(days, 3650);
                        else return TextCommandResult.Error("Use /serverreplay keep <days> or /serverreplay keep forever.");
                        SaveConfig();
                        return TextCommandResult.Success(config.ServerRecordingRetentionDays == 0
                            ? "Recordings are kept forever (size cap still applies)."
                            : $"Recordings older than {config.ServerRecordingRetentionDays} days are deleted.");
                    }
                    case "cap":
                    {
                        string value = (args[1] as string ?? string.Empty).Trim().ToLowerInvariant();
                        if (value is "none" or "0" or "off") config.ServerRecordingMaxTotalGb = 0;
                        else if (int.TryParse(value.TrimEnd('b', 'g'), out int gb) && gb > 0) config.ServerRecordingMaxTotalGb = gb;
                        else return TextCommandResult.Error("Use /serverreplay cap <GB> or /serverreplay cap none.");
                        SaveConfig();
                        return TextCommandResult.Success(config.ServerRecordingMaxTotalGb == 0
                            ? "No size cap."
                            : $"Oldest recordings are deleted beyond {config.ServerRecordingMaxTotalGb} GB in total.");
                    }
                    case "notice":
                    {
                        string value = (args[1] as string ?? string.Empty).Trim();
                        if (value.Length == 0) return TextCommandResult.Success("Notice: " + config.ServerRecordingJoinNotice);
                        config.ServerRecordingJoinNotice = value.Length > 300 ? value[..300] : value;
                        SaveConfig();
                        return TextCommandResult.Success("Players will see: " + config.ServerRecordingJoinNotice);
                    }
                    default:
                        return TextCommandResult.Success(Status());
                }
            });
    }

    private string Status()
    {
        var list = DirectorServerCaptureLibrary.List(root);
        long totalMb = list.Sum(item => item.Manifest.Bytes) / (1024 * 1024);
        string state = recorder is null
            ? "off"
            : $"on for {Duration(clock.Elapsed.TotalSeconds)}, {tracked.Count} actors, {trackedChunks.Count} chunks, {recorder.Manifest.Bytes / (1024 * 1024)} MB written";
        return $"Server recording {state}. RP Voice Chat: {RpVoiceStatus}. {list.Count} recording(s), {totalMb} MB total; keep {config.ServerRecordingRetentionDays} days (0 = forever), cap {config.ServerRecordingMaxTotalGb} GB (0 = none).";
    }

    private static string Duration(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}h{span.Minutes:00}m" : $"{span.Minutes}m{span.Seconds:00}s";
    }

    private void SaveConfig()
    {
        try { sapi.StoreModConfig(config, ConfigFile); }
        catch (Exception exception) { sapi.Logger.Warning("VS Director: could not save server config: {0}", exception.Message); }
    }

    // ----- Start / stop ---------------------------------------------------------------

    private void StartRecording(bool announce)
    {
        if (recorder is not null || disposed) return;
        try
        {
            Prune();
            var manifest = new DirectorServerCaptureManifest
            {
                SessionId = Guid.NewGuid(),
                WorldId = sapi.World.SavegameIdentifier,
                WorldName = sapi.WorldManager.SaveGame?.WorldName ?? "world",
                GameVersion = GameVersion.OverallVersion,
                StartedUtc = DateTimeOffset.UtcNow,
                SampleRate = Math.Clamp(config.ServerRecordingSampleRate, 2, 30),
                MapSizeY = sapi.World.BlockAccessor.MapSizeY,
                Mods = sapi.ModLoader.Mods.Select(mod => mod.Info.ModID + "@" + mod.Info.Version).ToList()
            };
            string folder = Path.Combine(root, $"{manifest.StartedUtc:yyyyMMdd-HHmmss}-{manifest.SessionId.ToString("N")[..8]}");
            recorder = new DirectorServerCaptureRecorder(folder, manifest);
            recorder.SaveIds(BuildIds());
            tracked.Clear();
            trackedChunks.Clear();
            chunkQueue.Clear();
            while (changedBlocks.TryDequeue(out _)) { }
            clock.Restart();
            nextSample = 0;
            nextClock = 0;
            sapi.Logger.Notification("VS Director: server recording started in {0}", folder);
            if (announce)
                foreach (IServerPlayer player in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
                    player.SendMessage(GlobalConstants.GeneralChatGroup, NoticeText(), EnumChatType.Notification);
        }
        catch (Exception exception)
        {
            sapi.Logger.Error("VS Director: server recording could not start: {0}", exception);
            recorder = null;
        }
    }

    private void StopRecording(string reason, bool announceStops = false)
    {
        if (recorder is null) return;
        DirectorServerCaptureRecorder closing = recorder;
        recorder = null;
        double now = clock.Elapsed.TotalSeconds;
        foreach (var item in tracked.Values) closing.AddGone(new DirectorServerCaptureGone { EntityId = item.Info.EntityId, TimeSeconds = now });
        closing.Stop(now);
        tracked.Clear();
        trackedChunks.Clear();
        chunkQueue.Clear();
        if (announceStops && !disposed)
            foreach (IServerPlayer online in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
                online.SendMessage(GlobalConstants.GeneralChatGroup, "Server recording has stopped.", EnumChatType.Notification);
        sapi.Logger.Notification("VS Director: server recording stopped ({0}), {1} MB in {2}",
            reason, closing.Manifest.Bytes / (1024 * 1024), closing.Folder);
        if (closing.LastWriteError is { } error) sapi.Logger.Warning("VS Director: server recording write error: {0}", error.Message);
    }

    private int Prune()
    {
        long cap = (long)Math.Max(0, config.ServerRecordingMaxTotalGb) * 1024 * 1024 * 1024;
        var deleted = DirectorServerCaptureLibrary.Prune(root, Math.Max(0, config.ServerRecordingRetentionDays), cap, DateTimeOffset.UtcNow, recorder?.Folder);
        foreach (string folder in deleted) sapi.Logger.Notification("VS Director: deleted old server recording {0}", folder);
        return deleted.Count;
    }

    private DirectorReplayIdTable BuildIds()
    {
        var ids = new DirectorReplayIdTable();
        foreach (Block block in sapi.World.Blocks)
            if (block?.Code is not null) ids.Blocks[block.BlockId] = block.Code.ToString();
        foreach (Item item in sapi.World.Items)
            if (item?.Code is not null) ids.Items[item.ItemId] = item.Code.ToString();
        return ids;
    }

    private void OnPlayerNowPlaying(IServerPlayer player)
    {
        if (recorder is not null && !string.IsNullOrWhiteSpace(config.ServerRecordingJoinNotice))
            player.SendMessage(GlobalConstants.GeneralChatGroup, NoticeText(), EnumChatType.Notification);
    }

    // ----- Tick -------------------------------------------------------------------------

    private void OnTick(float dt)
    {
        while (mainThread.TryDequeue(out Action? work))
        {
            try { work(); }
            catch (Exception exception) { sapi.Logger.Warning("VS Director: server replay task failed: {0}", exception.Message); }
        }
        SendPieces();
        if (recorder is null) return;
        try
        {
            double now = clock.Elapsed.TotalSeconds;
            DrainBlockChanges(now);
            DrainEffects();
            DrainVoices(now);
            CaptureChunks(now);
            if (now >= nextSample)
            {
                nextSample = Math.Max(nextSample + 1d / recorder.Manifest.SampleRate, now);
                Sample(now);
            }
            if (now >= nextClock)
            {
                nextClock = now + ClockSeconds;
                CaptureClocks(now);
            }
            recorder.Advance(now);
            if (now >= config.ServerRecordingMaxHours * 3600d && config.ServerRecordingMaxHours > 0)
            {
                StopRecording("reached " + config.ServerRecordingMaxHours + " hours");
                StartRecording(announce: false);
            }
            else if (now >= nextPrune)
            {
                nextPrune = now + 3600d;
                Prune();
            }
        }
        catch (Exception exception)
        {
            sapi.Logger.Error("VS Director: server recording failed and stopped: {0}", exception);
            StopRecording("error");
        }
    }

    private void Sample(double now)
    {
        var seen = new HashSet<long>();
        float radius = Math.Clamp(config.ServerRecordingEntityRadius, 8, 256);
        listenRadius = radius;
        listeners = sapi.World.AllOnlinePlayers
            .Where(p => p.Entity is not null && p is IServerPlayer { ConnectionState: EnumClientState.Playing })
            .Select(p => (p.Entity.ServerPos.X, p.Entity.ServerPos.InternalY, p.Entity.ServerPos.Z)).ToArray();
        int chunkRadius = Math.Clamp(config.ServerRecordingChunkRadius, 1, 8);
        foreach (IServerPlayer player in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
        {
            if (player.ConnectionState != EnumClientState.Playing || player.Entity is not EntityPlayer entity) continue;
            RecordEntity(entity, now, seen, player);
            QueueChunksAround(entity);
            if (seen.Count >= config.ServerRecordingMaxEntities) continue;
            foreach (Entity near in sapi.World.GetEntitiesAround(entity.ServerPos.XYZ, radius, radius, e => e is not EntityPlayer && (config.ReplayCaptureButterflies || !DirectorReplayMath.IsButterfly(e.Code?.Path))))
            {
                if (seen.Count >= config.ServerRecordingMaxEntities) break;
                if (!seen.Contains(near.EntityId)) RecordEntity(near, now, seen, null);
            }
            _ = chunkRadius;
        }
        foreach (var (id, item) in tracked.Where(pair => !seen.Contains(pair.Key) && now - pair.Value.LastSeen > 2d).ToList())
        {
            recorder!.AddGone(new DirectorServerCaptureGone { EntityId = id, TimeSeconds = now });
            tracked.Remove(id);
            foreach (var key in animationStartCounts.Keys.Where(key => key.Entity == id).ToList()) animationStartCounts.TryRemove(key, out _);
        }
    }

    /// <summary>World time, season and weather at every player, so a slice shows the sky they had.</summary>
    private void CaptureClocks(double now)
    {
        IGameCalendar calendar = sapi.World.Calendar;
        foreach (IServerPlayer player in sapi.World.AllOnlinePlayers.OfType<IServerPlayer>())
        {
            if (player.ConnectionState != EnumClientState.Playing || player.Entity is not EntityPlayer entity) continue;
            bool hasWeather = TryReadWeather(entity.Pos, out int type, out float intensity, out float lightning);
            recorder!.AddClock(new DirectorServerCaptureClock
            {
                PlayerUid = player.PlayerUID,
                HasWeather = hasWeather,
                Sample = new DirectorReplayClockSample
                {
                    TimeSeconds = now,
                    TotalHours = calendar.TotalHours,
                    CalendarSpeedMul = calendar.CalendarSpeedMul,
                    HoursPerDay = calendar.HoursPerDay,
                    DaysPerMonth = calendar.DaysPerMonth,
                    SeasonOverride = calendar.SeasonOverride,
                    SeasonRel = calendar.GetSeasonRel(entity.Pos.AsBlockPos),
                    PrecipitationType = type,
                    PrecipitationIntensity = intensity,
                    LightningRate = lightning
                }
            });
        }
    }

    private bool TryReadWeather(EntityPos pos, out int type, out float intensity, out float lightning)
    {
        type = 0; intensity = 0f; lightning = 0f;
        if (weatherFailed) return false;
        try
        {
            weather ??= new DirectorServerWeatherReader(sapi);
            return weather.TryRead(pos, out type, out intensity, out lightning);
        }
        catch (Exception exception)
        {
            // Recording goes on without weather.
            weatherFailed = true;
            sapi.Logger.Warning("VS Director: server recording cannot read the weather: {0}", exception.Message);
            return false;
        }
    }

    private void RecordEntity(Entity entity, double now, HashSet<long> seen, IServerPlayer? player)
    {
        // Dead creatures stay: their bodies lie there playing the death pose until they despawn.
        if (!seen.Add(entity.EntityId)) return;
        if (!tracked.TryGetValue(entity.EntityId, out Tracked? item))
        {
            item = new Tracked
            {
                Info = new DirectorServerCaptureEntity
                {
                    EntityId = entity.EntityId,
                    Code = entity.Code?.ToString() ?? "",
                    PlayerUid = player?.PlayerUID ?? "",
                    PlayerName = player?.PlayerName ?? ""
                },
                NextStateRefresh = now + StateRefreshSeconds
            };
            tracked[entity.EntityId] = item;
            if (!recorder!.HasEntityState(entity.EntityId))
            {
                byte[] state = Serialize(entity);
                item.StateHash = Hash(state);
                recorder.SaveEntityState(entity.EntityId, state);
            }
        }
        item.LastSeen = now;
        if (player is not null && now >= item.NextStateRefresh)
        {
            // Armor, clothes and held tools change the look; keep a copy when they do.
            item.NextStateRefresh = now + StateRefreshSeconds;
            byte[] state = Serialize(entity);
            byte[] hash = Hash(state);
            if (!hash.AsSpan().SequenceEqual(item.StateHash))
            {
                item.StateHash = hash;
                recorder!.AddState(item.Info, new DirectorServerCaptureState { EntityId = entity.EntityId, TimeSeconds = now, Data = state });
            }
        }

        // Player look arrives from the client into entity.Pos (ServerUdpNetwork.HandlePlayerPosition);
        // ServerPos keeps a stale pitch, which left recorded heads looking straight up.
        EntityPos pos = entity is EntityPlayer ? entity.Pos : entity.ServerPos;
        int hurtCounter = entity.WatchedAttributes.GetInt("onHurtCounter");
        bool hurt = item.HurtCounter >= 0 && hurtCounter != item.HurtCounter;
        item.HurtCounter = hurtCounter;
        Footsteps(entity, item, pos, now);
        var sample = new DirectorServerCaptureSample
        {
            TimeSeconds = now,
            EntityId = entity.EntityId,
            X = pos.X, Y = pos.Y, Z = pos.Z, Dimension = pos.Dimension,
            Yaw = pos.Yaw, Pitch = pos.Pitch, HeadYaw = pos.HeadYaw, HeadPitch = pos.HeadPitch,
            // Players' body yaw on the server lives in BodyYawServer (sent by their client).
            BodyYaw = entity is EntityPlayer playerYaw ? playerYaw.BodyYawServer
                : entity is EntityAgent agentYaw ? agentYaw.BodyYaw : pos.Yaw,
            Controls = entity is EntityAgent agent ? agent.Controls.ToInt() : 0,
            Flags = (entity.OnGround ? DirectorServerCaptureSampleFlags.OnGround : 0)
                | (entity.FeetInLiquid ? DirectorServerCaptureSampleFlags.FeetInLiquid : 0)
                | (entity.Swimming ? DirectorServerCaptureSampleFlags.Swimming : 0)
                | (!entity.Alive ? DirectorServerCaptureSampleFlags.Dead : 0)
                | (hurt ? DirectorServerCaptureSampleFlags.Hurt : 0),
            Animations = AnimationCodes(entity)
        };
        if (player is not null && entity is EntityAgent hands)
        {
            sample.RightHand = ItemBytes(hands.RightHandItemSlot?.Itemstack, ref item.Right, ref item.RightBytes);
            sample.LeftHand = ItemBytes(hands.LeftHandItemSlot?.Itemstack, ref item.Left, ref item.LeftBytes);
            if (now >= item.NextGear)
            {
                item.NextGear = now + 1d;
                item.Gear = Gear(player.InventoryManager?.GetOwnInventory(GlobalConstants.characterInvClassName));
            }
            sample.Equipment = item.Gear;
        }
        recorder!.AddSample(item.Info, sample);
    }

    private static List<byte[]> Gear(IInventory? inventory)
    {
        if (inventory is null) return [];
        var result = new List<byte[]>(inventory.Count);
        for (int i = 0; i < inventory.Count; i++)
        {
            ItemStack? stack = inventory[i]?.Itemstack;
            if (stack is null) { result.Add([]); continue; }
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream)) stack.ToBytes(writer);
            result.Add(stream.ToArray());
        }
        return result;
    }

    /// <summary>
    /// Footsteps are played by each client on its own and never pass the server,
    /// so one is written every stride a walking creature or player takes.
    /// </summary>
    private void Footsteps(Entity entity, Tracked item, EntityPos pos, double now)
    {
        if (entity is not EntityAgent || !entity.Alive)
        {
            item.HasPosition = false;
            return;
        }
        if (item.HasPosition && entity.OnGround && !entity.Swimming)
        {
            double dx = pos.X - item.LastX, dz = pos.Z - item.LastZ;
            double step = Math.Sqrt(dx * dx + dz * dz);
            if (step < 4d) item.Walked += step;
            if (item.Walked >= StrideBlocks)
            {
                item.Walked = 0d;
                Block below = sapi.World.BlockAccessor.GetBlock(new BlockPos((int)Math.Floor(pos.X), (int)Math.Floor(pos.Y - 0.05d), (int)Math.Floor(pos.Z), pos.Dimension));
                AssetLocation? walk = below?.Sounds?.Walk;
                if (walk is not null)
                    recorder!.AddSound(new DirectorServerCaptureSound
                    {
                        TimeSeconds = now,
                        Location = walk.ToString(),
                        X = pos.X, Y = pos.InternalY, Z = pos.Z,
                        Volume = entity is EntityPlayer ? 0.6f : 0.4f,
                        Pitch = 0.9f + (float)Random.Shared.NextDouble() * 0.2f,
                        Range = 16f
                    });
            }
        }
        item.LastX = pos.X; item.LastZ = pos.Z;
        item.HasPosition = true;
    }

    private static byte[] ItemBytes(ItemStack? stack, ref ItemStack? cached, ref byte[] cachedBytes)
    {
        if (stack is null) { cached = null; cachedBytes = []; return []; }
        if (ReferenceEquals(stack, cached) && cachedBytes.Length > 0) return cachedBytes;
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream)) stack.ToBytes(writer);
        cached = stack;
        cachedBytes = stream.ToArray();
        return cachedBytes;
    }

    private byte[] Serialize(Entity entity)
    {
        try { return DirectorReplaySerialization.SerializeEntity(entity, entity.EntityId, useThirdPersonPlayerAnimations: true); }
        catch (Exception exception)
        {
            sapi.Logger.Debug("VS Director: server recording could not serialize entity {0}: {1}", entity.EntityId, exception.Message);
            return [];
        }
    }

    private static byte[] Hash(byte[] data) => data.Length == 0 ? [] : SHA256.HashData(data);

    // ----- Terrain ------------------------------------------------------------------------

    private void QueueChunksAround(EntityPlayer entity)
    {
        int radius = Math.Clamp(config.ServerRecordingChunkRadius, 1, 8);
        EntityPos pos = entity.ServerPos;
        int cx = (int)Math.Floor(pos.X / GlobalConstants.ChunkSize), cz = (int)Math.Floor(pos.Z / GlobalConstants.ChunkSize);
        int cy = (int)Math.Floor(pos.Y / GlobalConstants.ChunkSize);
        int maxY = Math.Max(0, sapi.World.BlockAccessor.MapSizeY / GlobalConstants.ChunkSize - 1);
        for (int x = cx - radius; x <= cx + radius; x++)
            for (int z = cz - radius; z <= cz + radius; z++)
                for (int y = Math.Max(0, cy - 2); y <= Math.Min(maxY, cy + 2); y++)
                    if (trackedChunks.Add((pos.Dimension, x, y, z))) chunkQueue.Enqueue((pos.Dimension, x, y, z));
    }

    private void CaptureChunks(double now)
    {
        for (int i = 0; i < ChunksPerTick && chunkQueue.TryDequeue(out var key); i++)
        {
            IWorldChunk? chunk = sapi.WorldManager.GetChunk(key.X, key.Y + key.Dim * GlobalConstants.DimensionSizeInChunks, key.Z);
            if (chunk is null || chunk.Disposed)
            {
                // Not loaded yet: forget it so it is queued again while a player stays near.
                trackedChunks.Remove(key);
                continue;
            }
            if (!chunk.Unpack_ReadOnly() && chunk.Data is null) { trackedChunks.Remove(key); continue; }
            IChunkBlocks? data = chunk.Data;
            if (data is null) { trackedChunks.Remove(key); continue; }
            int[] solid = new int[32768], fluid = new int[32768];
            data.TakeBulkReadLock();
            try
            {
                for (int index = 0; index < 32768; index++)
                {
                    solid[index] = data.GetBlockIdUnsafe(index);
                    fluid[index] = data.GetFluid(index);
                }
            }
            finally { data.ReleaseBulkReadLock(); }
            var snapshot = new DirectorServerCaptureChunk
            {
                TimeSeconds = now, Dimension = key.Dim, ChunkX = key.X, ChunkY = key.Y, ChunkZ = key.Z,
                SolidRuns = DirectorReplayChunkCodec.Encode(solid).ToList(),
                FluidRuns = DirectorReplayChunkCodec.Encode(fluid).ToList()
            };
            foreach (BlockEntity blockEntity in DirectorGameCompatibility.BlockEntities(chunk))
            {
                try
                {
                    BlockPos position = blockEntity.Pos.Copy();
                    position.dimension = key.Dim;
                    position.Y %= BlockPos.DimensionBoundary;
                    snapshot.BlockEntities.Add(DirectorReplaySerialization.CaptureBlockEntity(sapi, position, blockEntity));
                }
                catch (Exception exception)
                {
                    sapi.Logger.Debug("VS Director: server recording skipped block entity: {0}", exception.Message);
                }
            }
            recorder!.AddChunk(snapshot);
        }
    }

    private void DrainBlockChanges(double now)
    {
        IBlockAccessor access = sapi.World.BlockAccessor;
        int budget = 20000;
        while (budget-- > 0 && changedBlocks.TryDequeue(out BlockPos? position))
        {
            int cx = position.X >> 5, cy = position.Y >> 5, cz = position.Z >> 5;
            if (!trackedChunks.Contains((position.dimension, cx, cy, cz))) continue;
            var change = new DirectorServerCaptureBlock
            {
                TimeSeconds = now, X = position.X, Y = position.Y, Z = position.Z, Dimension = position.dimension,
                SolidBlockId = access.GetBlock(position, BlockLayersAccess.Solid)?.Id ?? 0,
                FluidBlockId = access.GetBlock(position, BlockLayersAccess.Fluid)?.Id ?? 0
            };
            if (access.GetBlockEntity(position) is BlockEntity blockEntity)
            {
                try
                {
                    var captured = DirectorReplaySerialization.CaptureBlockEntity(sapi, position, blockEntity);
                    change.BlockEntityClass = captured.ClassName;
                    change.BlockEntityData = captured.Data;
                }
                catch (Exception) { }
            }
            recorder!.AddBlock(change);
        }
    }

    // ----- Staff access -------------------------------------------------------------------

    private static bool MayManage(IServerPlayer player)
        => DirectorPermissionServer.IsAdmin(player) || player.HasPrivilege(Privilege.controlserver);

    private bool MayView(IServerPlayer player)
        => DirectorPermissionServer.IsAdmin(player) || permissions.Has(player, DirectorPermission.ServerReplays);

    private void OnListRequest(IServerPlayer player, ServerReplayListRequest request)
    {
        var reply = new ServerReplayList { Recording = recorder is not null };
        if (!MayView(player))
        {
            reply.Error = "no-permission";
            channel.SendPacket(reply, player);
            return;
        }
        reply.RetentionDays = config.ServerRecordingRetentionDays;
        reply.MaxTotalGb = config.ServerRecordingMaxTotalGb;
        reply.JoinNotice = config.ServerRecordingJoinNotice;
        reply.MayManage = MayManage(player);
        foreach (var (_, manifest) in DirectorServerCaptureLibrary.List(root).Take(50))
        {
            bool live = recorder is not null && recorder.Manifest.SessionId == manifest.SessionId;
            reply.TotalBytes += manifest.Bytes;
            reply.Recordings.Add(new ServerReplayRecordingDto
            {
                SessionId = manifest.SessionId.ToString("N"),
                Name = manifest.WorldName,
                StartedUnixSeconds = manifest.StartedUtc.ToUnixTimeSeconds(),
                // The manifest only grows per closed segment; a live recording reaches "now".
                DurationSeconds = live ? Math.Max(manifest.DurationSeconds, clock.Elapsed.TotalSeconds) : manifest.DurationSeconds,
                Status = manifest.Status,
                Bytes = manifest.Bytes,
                Players = manifest.Players.Select(p => new ServerReplayPlayerDto
                    { Uid = p.Uid, Name = p.Name, FirstSeconds = p.FirstSeconds, LastSeconds = p.LastSeconds }).ToList()
            });
        }
        channel.SendPacket(reply, player);
    }

    private void OnSettings(IServerPlayer player, ServerReplaySettings settings)
    {
        if (!MayManage(player)) return;
        config.ServerRecordingRetentionDays = Math.Clamp(settings.RetentionDays, 0, 3650);
        config.ServerRecordingMaxTotalGb = Math.Clamp(settings.MaxTotalGb, 0, 100_000);
        string notice = (settings.JoinNotice ?? string.Empty).Trim();
        if (notice.Length > 0) config.ServerRecordingJoinNotice = notice.Length > 300 ? notice[..300] : notice;
        if (settings.Recording != (recorder is not null))
        {
            config.ServerRecordingEnabled = settings.Recording;
            if (settings.Recording) StartRecording(announce: true);
            else StopRecording("turned off by " + player.PlayerName, announceStops: true);
        }
        SaveConfig();
        int deleted = settings.PruneNow ? Prune() : 0;
        sapi.Logger.Notification("VS Director: {0} set server recording {1}, keep {2} days, cap {3} GB{4}",
            player.PlayerName, recorder is null ? "off" : "on", config.ServerRecordingRetentionDays, config.ServerRecordingMaxTotalGb,
            settings.PruneNow ? $", pruned {deleted}" : "");
        OnListRequest(player, new ServerReplayListRequest());
    }

    private void OnSliceRequest(IServerPlayer player, ServerReplaySliceRequest request)
    {
        void Fail(string error) => channel.SendPacket(new ServerReplaySlicePiece { RequestId = request.RequestId, Error = error }, player);
        if (!MayView(player)) { Fail("no-permission"); return; }
        var found = DirectorServerCaptureLibrary.List(root)
            .FirstOrDefault(item => item.Manifest.SessionId.ToString("N") == request.SessionId);
        if (found.Manifest is null) { Fail("recording-not-found"); return; }
        bool liveSession = recorder is not null && recorder.Manifest.SessionId.ToString("N") == request.SessionId;
        if (liveSession)
        {
            // A range ending near the present means "up to now": the staff list is a few seconds old.
            double now = clock.Elapsed.TotalSeconds;
            if (request.ToSeconds >= now - 120d)
            {
                double length = request.ToSeconds - request.FromSeconds;
                request.ToSeconds = now;
                request.FromSeconds = Math.Max(0d, now - Math.Min(1800d, length));
            }
        }
        if (request.ToSeconds - request.FromSeconds > 1800d || request.ToSeconds <= request.FromSeconds) { Fail("bad-range"); return; }
        if (Interlocked.Increment(ref slicesRunning) > MaxConcurrentSlices)
        {
            Interlocked.Decrement(ref slicesRunning);
            Fail("busy");
            return;
        }
        channel.SendPacket(new ServerReplaySlicePiece { RequestId = request.RequestId, Status = "cutting" }, player);
        string folder = found.Folder;
        DirectorServerCaptureManifest manifest = found.Manifest;
        // Live recording: close the open segment so the slice reaches the present.
        Task flushed = Task.CompletedTask;
        if (recorder is not null && recorder.Manifest.SessionId == manifest.SessionId)
        {
            double now = clock.Elapsed.TotalSeconds;
            flushed = recorder.Flush(now);
            request.ToSeconds = Math.Min(request.ToSeconds, now);
        }
        sapi.Logger.Notification("VS Director: {0} opened server recording {1} ({2}, {3:0}-{4:0} s)",
            player.PlayerName, request.SessionId,
            request.Everyone ? "everyone" : request.PlayerUids is { Count: > 0 } many ? string.Join(",", many) : request.PlayerUid,
            request.FromSeconds, request.ToSeconds);
        Task.Run(() =>
        {
            string temp = Path.Combine(Path.GetTempPath(), "vsdirector-slice-" + Guid.NewGuid().ToString("N") + ".vsdreplay");
            try
            {
                flushed.Wait(TimeSpan.FromSeconds(30));
                manifest = DirectorServerCaptureLibrary.TryReadManifest(folder) ?? manifest;
                IReadOnlyCollection<string> focus = request.Everyone ? Array.Empty<string>()
                    : request.PlayerUids is { Count: > 0 } uids ? uids
                    : new[] { request.PlayerUid };
                DirectorReplayDocument slice = DirectorServerCaptureSlice.Build(folder, manifest, request.FromSeconds, request.ToSeconds,
                    focus, request.RadiusBlocks <= 0 ? DirectorServerCaptureSlice.DefaultRadiusBlocks : request.RadiusBlocks,
                    CreateVoiceDecoder);
                DirectorReplayIO.Save(temp, slice);
                byte[] bytes = File.ReadAllBytes(temp);
                string fileName = $"{slice.Name} {slice.Id.ToString("N")[..8]}.vsdreplay";
                fileName = DirectorSafeFileName.Clean(fileName);
                int total = Math.Max(1, (bytes.Length + DirectorServerReplayNetwork.PieceBytes - 1) / DirectorServerReplayNetwork.PieceBytes);
                mainThread.Enqueue(() =>
                {
                    for (int i = 0; i < total; i++)
                    {
                        int offset = i * DirectorServerReplayNetwork.PieceBytes;
                        int length = Math.Min(DirectorServerReplayNetwork.PieceBytes, bytes.Length - offset);
                        outgoing.Enqueue((player, new ServerReplaySlicePiece
                        {
                            RequestId = request.RequestId, Index = i, Total = total, Data = bytes.AsSpan(offset, length).ToArray(),
                            FileName = fileName, Open = request.Open
                        }));
                    }
                });
            }
            catch (Exception exception)
            {
                string message = exception is InvalidDataException ? exception.Message : "slice-failed";
                sapi.Logger.Warning("VS Director: server replay slice failed: {0}", exception);
                mainThread.Enqueue(() => Fail(message));
            }
            finally
            {
                Interlocked.Decrement(ref slicesRunning);
                try { File.Delete(temp); } catch (IOException) { }
            }
        });
    }

    private int pieceTick;

    /// <summary>One 256 KB piece every third tick (~4 MB/s) so a big slice does not stall the connection.</summary>
    private void SendPieces()
    {
        if (++pieceTick % 3 != 0) return;
        for (int i = 0; i < 1 && outgoing.TryDequeue(out var item); i++)
        {
            if (item.Player.ConnectionState == EnumClientState.Offline) continue;
            channel.SendPacket(item.Piece, item.Player);
        }
    }
}
