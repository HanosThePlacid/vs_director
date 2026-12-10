using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using VSDirector.Data;

namespace VSDirector.ServerRecording;

/// <summary>
/// RP Voice Chat relays every player's voice through the server
/// (GameServer.SendAudioToAllClientsInRange), so the server can keep it: the
/// Opus packets are stored as they are and decoded only when a slice is cut.
/// Aegis Voice and other voice mods that bypass the server cannot be recorded here.
/// </summary>
internal sealed partial class DirectorServerRecordingService
{
    private static Harmony? patchHarmony;
    private static bool rpPatched;
    private static PropertyInfo? rpPlayerId, rpAudioData, rpLength, rpVoiceLevel, rpFrequency, rpFormat, rpCodec;
    private static ConstructorInfo? rpOpusConstructor;
    private static MethodInfo? rpOpusDecode;
    private static readonly ConcurrentQueue<(string Uid, string Codec, int Frequency, int Channels, int Range, byte[] Data)> voices = new();
    private const int MaxQueuedVoicePackets = 4000;

    internal string RpVoiceStatus { get; private set; } = "not installed";

    /// <summary>The configured notice, plus a voice line whenever voice is being kept.</summary>
    private string NoticeText()
        => RpVoiceStatus.StartsWith("attached", StringComparison.Ordinal)
            ? config.ServerRecordingJoinNotice + " Proximity voice chat (RP Voice Chat) is recorded as well."
            : config.ServerRecordingJoinNotice;

    private void AttachRpVoiceChat()
    {
        if (!sapi.ModLoader.IsModEnabled("rpvoicechat")) return;
        try
        {
            Assembly? assembly = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetType("RPVoiceChat.Server.GameServer", false) is not null);
            Type? server = assembly?.GetType("RPVoiceChat.Server.GameServer");
            Type? packet = assembly?.GetType("RPVoiceChat.Networking.AudioPacket");
            Type? opus = assembly?.GetType("RPVoiceChat.Audio.OpusCodec");
            MethodInfo? relay = server is null ? null : AccessTools.Method(server, "SendAudioToAllClientsInRange");
            if (packet is not null)
            {
                rpPlayerId = AccessTools.Property(packet, "PlayerId");
                rpAudioData = AccessTools.Property(packet, "AudioData");
                rpLength = AccessTools.Property(packet, "Length");
                rpVoiceLevel = AccessTools.Property(packet, "VoiceLevel");
                rpFrequency = AccessTools.Property(packet, "Frequency");
                rpFormat = AccessTools.Property(packet, "Format");
                rpCodec = AccessTools.Property(packet, "Codec");
            }
            rpOpusConstructor = opus is null ? null : AccessTools.Constructor(opus, [typeof(int), typeof(int)]);
            rpOpusDecode = opus is null ? null : AccessTools.Method(opus, "Decode", [typeof(byte[])]);
            if (relay is null || rpPlayerId is null || rpAudioData is null || rpFrequency is null || rpCodec is null || patchHarmony is null)
            {
                RpVoiceStatus = "unsupported RP Voice Chat version";
                sapi.Logger.Warning("VS Director: server recording cannot attach to this RP Voice Chat version.");
                return;
            }
            if (!rpPatched)
            {
                patchHarmony.Patch(relay, prefix: new HarmonyMethod(typeof(DirectorServerRecordingService), nameof(OnRpVoicePacket)));
                rpPatched = true;
            }
            RpVoiceStatus = rpOpusConstructor is not null && rpOpusDecode is not null ? "attached" : "attached (no Opus decoder: voice kept, not playable)";
            sapi.Logger.Notification("VS Director: server recording RP Voice Chat {0}.", RpVoiceStatus);
        }
        catch (Exception exception)
        {
            RpVoiceStatus = "attach failed: " + exception.Message;
            sapi.Logger.Warning("VS Director: server recording could not attach to RP Voice Chat: {0}", exception);
        }
    }

    // Runs on RP Voice Chat's network thread: copy the packet, nothing else.
    private static void OnRpVoicePacket(object __0)
    {
        if (active?.recorder is null || __0 is null || voices.Count > MaxQueuedVoicePackets) return;
        try
        {
            if (rpPlayerId!.GetValue(__0) is not string uid || uid.Length == 0) return;
            if (rpAudioData!.GetValue(__0) is not byte[] data || data.Length == 0) return;
            int length = rpLength?.GetValue(__0) is int l && l > 0 && l <= data.Length ? l : data.Length;
            int frequency = rpFrequency!.GetValue(__0) is int f ? f : 48000;
            string codec = rpCodec!.GetValue(__0) as string ?? "Opus";
            int range = rpVoiceLevel?.GetValue(__0) is { } level ? Convert.ToInt32(level) : 15;
            int channels = rpFormat?.GetValue(__0)?.ToString()?.Contains("Stereo", StringComparison.OrdinalIgnoreCase) == true ? 2 : 1;
            voices.Enqueue((uid, codec, frequency, channels, range is > 0 and < 1000 ? range : 15, data.AsSpan(0, length).ToArray()));
        }
        catch
        {
            // Never disturb voice relay.
        }
    }

    private void DrainVoices(double now)
    {
        if (recorder is null) { while (voices.TryDequeue(out _)) { } return; }
        while (voices.TryDequeue(out var voice))
        {
            IPlayer? player = sapi.World.PlayerByUid(voice.Uid);
            var entity = player?.Entity;
            if (entity is null) continue;
            var pos = entity.Pos;
            recorder.AddVoice(new DirectorServerCaptureVoice
            {
                TimeSeconds = now,
                PlayerUid = voice.Uid,
                PlayerName = player!.PlayerName,
                Codec = voice.Codec,
                Frequency = voice.Frequency,
                Channels = voice.Channels,
                Range = voice.Range,
                X = pos.X, Y = pos.Y + entity.LocalEyePos.Y, Z = pos.Z,
                Dimension = pos.Dimension,
                Data = voice.Data
            });
        }
    }

    /// <summary>One RP Voice Chat Opus decoder per speaker, made through the mod's own codec.</summary>
    private static System.Func<byte[], byte[]?>? CreateVoiceDecoder(string codec, int sampleRate, int channels)
    {
        if (!string.Equals(codec, "Opus", StringComparison.OrdinalIgnoreCase) || rpOpusConstructor is null || rpOpusDecode is null) return null;
        try
        {
            object decoder = rpOpusConstructor.Invoke([sampleRate, channels]);
            return data => rpOpusDecode.Invoke(decoder, [data]) as byte[];
        }
        catch
        {
            return null;
        }
    }
}
