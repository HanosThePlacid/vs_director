using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace VSDirector.Data;

/// <summary>
/// Compact page format for replay lists. Layout: magic, the field names this page uses with
/// their kinds, item count, then per item the fields that changed as index gaps (0 ends the
/// item) with their values. Unchanged fields carry over.
/// <para>0xB2 (1.5.0): numbers are quantized deltas against the previous value.</para>
/// <para>0xB3: numbers may instead be residuals against a straight-line prediction in time,
/// so steady movement, ticking timers and running animations cost nothing until they change
/// course; animation lists get their own encoding with predicted frames. Quantization is
/// against the decoded value, so errors never build up: 1/4096 for doubles (positions),
/// 0.0001 for floats (angles, frames).</para>
/// </summary>
internal static class DirectorReplayBinaryPageCodec
{
    internal const int LegacyMagic = 0xB2;
    internal const int Magic = 0xB3;
    private const double DoubleScale = 4096d;
    private const double FloatScale = 10000d;
    private const byte Predicted = 0x80;
    private static readonly JsonSerializerOptions Options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly ConcurrentDictionary<Type, (JsonPropertyInfo[] Fields, Kind[] Kinds, Dictionary<string, int> ByName)> Layouts = new();

    private enum Kind : byte { Double, Float, Bool, Int, Long, String, Bytes, Json, Animations }

    internal static bool IsMagic(int value) => value is Magic or LegacyMagic;

    private static (JsonPropertyInfo[] Fields, Kind[] Kinds, Dictionary<string, int> ByName) Layout(Type type)
        => Layouts.GetOrAdd(type, t =>
        {
            JsonPropertyInfo[] fields = Options.GetTypeInfo(t).Properties.Where(p => p.Get is not null && p.Set is not null).ToArray();
            return (fields, fields.Select(KindOf).ToArray(), fields.Select((f, i) => (f.Name, i)).ToDictionary(x => x.Name, x => x.i));
        });

    private static Kind KindOf(JsonPropertyInfo field)
    {
        Type type = field.PropertyType;
        if (type == typeof(double)) return Kind.Double;
        if (type == typeof(float)) return Kind.Float;
        if (type == typeof(bool)) return Kind.Bool;
        if (type == typeof(int) || type.IsEnum && Enum.GetUnderlyingType(type) == typeof(int)) return Kind.Int;
        if (type == typeof(long)) return Kind.Long;
        if (type == typeof(string)) return Kind.String;
        if (type == typeof(byte[])) return Kind.Bytes;
        if (type == typeof(List<DirectorReplayAnimationSample>)) return Kind.Animations;
        return Kind.Json;
    }

    private static bool Numeric(Kind kind) => kind is Kind.Double or Kind.Float;

    /// <summary>Straight-line prediction from the two previous decoded values.</summary>
    private static double Predict(bool predicted, int history, double d, double d1, double[]? times, int i)
    {
        if (!predicted || history < 2) return d;
        double ratio = 1d;
        if (times is not null && i >= 2)
        {
            double span = times[i - 1] - times[i - 2];
            ratio = span > 1e-9 ? Math.Clamp((times[i] - times[i - 1]) / span, 0d, 4d) : 1d;
        }
        return d + (d - d1) * ratio;
    }

    /// <summary>Encodes one numeric column; null entries are unchanged items.</summary>
    private static byte[]?[] NumericColumn(double[] values, bool isFloat, bool predicted, double start, double[]? times)
    {
        double scale = isFloat ? FloatScale : DoubleScale;
        var result = new byte[]?[values.Length];
        double d = start, d1 = start;
        int history = 0;
        for (int i = 0; i < values.Length; i++)
        {
            double v = values[i];
            double pred = Predict(predicted, history, d, d1, times, i);
            double q = Math.Round((v - pred) * scale);
            double next;
            if (!double.IsFinite(v) || Math.Abs(q) >= 1e15)
            {
                using var memory = new MemoryStream();
                using (var w = new BinaryWriter(memory)) { WriteVar(w, 1); if (isFloat) w.Write((float)v); else w.Write(v); }
                result[i] = memory.ToArray();
                next = isFloat ? (float)v : v;
            }
            else
            {
                if (q != 0)
                {
                    using var memory = new MemoryStream();
                    using (var w = new BinaryWriter(memory)) WriteVar(w, ZigZag((long)q) << 1);
                    result[i] = memory.ToArray();
                }
                next = pred + q / scale;
            }
            d1 = d; d = next; history++;
        }
        return result;
    }

    private static long Cost(byte[]?[] column) => column.Sum(c => c is null ? 0 : c.Length + 1);

    /// <param name="skipTime">Leave TimeSeconds out (actor samples keep it in the page index).</param>
    internal static long Write<T>(Stream output, T[] items, bool skipTime = false)
    {
        var (fields, kinds, _) = Layout(typeof(T));
        int n = fields.Length;
        T blank = Activator.CreateInstance<T>();
        double[]? times = null;
        int timeField = Array.FindIndex(fields, f => f.Name == "TimeSeconds");
        if (skipTime && timeField >= 0) times = items.Select(item => (double)fields[timeField].Get!(item!)!).ToArray();
        var columns = new byte[]?[n][];
        var predictedField = new bool[n];
        for (int j = 0; j < n; j++)
        {
            if (skipTime && j == timeField) { columns[j] = new byte[]?[items.Length]; continue; }
            object? fallback = fields[j].Get!(blank!);
            if (Numeric(kinds[j]))
            {
                bool isFloat = kinds[j] == Kind.Float;
                double[] values = items.Select(item => isFloat ? (double)(float)fields[j].Get!(item!)! : (double)fields[j].Get!(item!)!).ToArray();
                double start = isFloat ? (float)fallback! : (double)fallback!;
                var plain = NumericColumn(values, isFloat, false, start, times);
                var line = NumericColumn(values, isFloat, true, start, times);
                predictedField[j] = Cost(line) < Cost(plain);
                columns[j] = predictedField[j] ? line : plain;
            }
            else if (kinds[j] == Kind.Animations)
            {
                columns[j] = AnimationColumn(items.Select(item => (List<DirectorReplayAnimationSample>?)fields[j].Get!(item!) ?? []).ToArray(), times);
            }
            else
            {
                byte[] previous = Exact(kinds[j], fields[j], fallback);
                var column = new byte[]?[items.Length];
                for (int i = 0; i < items.Length; i++)
                {
                    byte[] current = Exact(kinds[j], fields[j], fields[j].Get!(items[i]!));
                    if (!current.AsSpan().SequenceEqual(previous)) column[i] = current;
                    previous = current;
                }
                columns[j] = column;
            }
        }
        int[] table = Enumerable.Range(0, n).Where(j => columns[j].Any(c => c is not null)).ToArray();
        long start0 = output.CanSeek ? output.Position : 0;
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write((byte)Magic);
        WriteVar(writer, (ulong)table.Length);
        foreach (int j in table) { writer.Write(fields[j].Name); writer.Write((byte)((byte)kinds[j] | (predictedField[j] ? Predicted : 0))); }
        WriteVar(writer, (ulong)items.Length);
        for (int i = 0; i < items.Length; i++)
        {
            int last = -1;
            for (int u = 0; u < table.Length; u++)
            {
                byte[]? value = columns[table[u]][i];
                if (value is null) continue;
                WriteVar(writer, (ulong)(u - last));
                last = u;
                writer.Write(value);
            }
            WriteVar(writer, 0);
        }
        writer.Flush();
        return output.CanSeek ? output.Position - start0 : 0;
    }

    // ----- Animation lists ---------------------------------------------------------------
    // Per item: count, then per animation its code, a flag byte (1 = settings JSON follows,
    // 2 = no recorded frame) and residuals for the five values that move every frame.

    private const int AnimationValues = 5;

    private sealed class AnimationTrack
    {
        public readonly double[] D = new double[AnimationValues], D1 = new double[AnimationValues];
        public int History;
        public byte[] Settings = [];
        public bool NoFrame;
    }

    private static double[] AnimationNumbers(DirectorReplayAnimationSample a)
        => [a.Progress, a.RecordedFrame ?? 0f, a.EasingFactor, a.BlendedWeight, a.Weight];

    private static byte[] AnimationSettings(DirectorReplayAnimationSample a)
    {
        var copy = new DirectorReplayAnimationSample
        {
            Code = a.Code, StateCode = a.StateCode, AnimationSpeed = a.AnimationSpeed, Iterations = a.Iterations,
            IsActive = a.IsActive, IsRunning = a.IsRunning, NowPlaying = a.NowPlaying, ShouldRewind = a.ShouldRewind,
            ShouldPlayTillEnd = a.ShouldPlayTillEnd, EaseInSpeed = a.EaseInSpeed, EaseOutSpeed = a.EaseOutSpeed,
            BlendMode = a.BlendMode, ElementWeights = a.ElementWeights, ElementBlendModes = a.ElementBlendModes,
            Progress = 0, RecordedFrame = null, EasingFactor = 0, BlendedWeight = 0, Weight = 0
        };
        return JsonSerializer.SerializeToUtf8Bytes(copy, Options);
    }

    private static string AnimationKey(DirectorReplayAnimationSample a) => a.Code + "\u0001" + a.StateCode;

    private static byte[]?[] AnimationColumn(List<DirectorReplayAnimationSample>[] lists, double[]? times)
    {
        var result = new byte[]?[lists.Length];
        var tracks = new Dictionary<string, AnimationTrack>();
        string[] previousKeys = [];
        for (int i = 0; i < lists.Length; i++)
        {
            var list = lists[i].Where(a => a is not null).ToList();
            string[] keys = list.Select(AnimationKey).ToArray();
            bool changed = !keys.SequenceEqual(previousKeys);
            using var memory = new MemoryStream();
            using var w = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true);
            WriteVar(w, (ulong)list.Count);
            var next = new Dictionary<string, AnimationTrack>();
            for (int k = 0; k < list.Count; k++)
            {
                var a = list[k];
                bool fresh = !tracks.TryGetValue(keys[k], out var track) || next.ContainsKey(keys[k]);
                if (fresh) track = new AnimationTrack();
                byte[] settings = AnimationSettings(a);
                bool settingsChanged = fresh || !settings.AsSpan().SequenceEqual(track!.Settings);
                bool noFrame = a.RecordedFrame is null;
                byte flags = (byte)((settingsChanged ? 1 : 0) | (noFrame ? 2 : 0));
                if (settingsChanged || noFrame != track!.NoFrame) changed = true;
                w.Write(a.Code); w.Write(a.StateCode); w.Write(flags);
                if (settingsChanged) { WriteVar(w, (ulong)settings.Length); w.Write(settings); }
                double[] values = AnimationNumbers(a);
                for (int v = 0; v < AnimationValues; v++)
                {
                    double pred = Predict(true, track!.History, track.D[v], track.D1[v], times, i);
                    double q = Math.Round((values[v] - pred) * FloatScale);
                    if (!double.IsFinite(values[v]) || Math.Abs(q) >= 1e15) q = 0;
                    if (q != 0) changed = true;
                    WriteVar(w, ZigZag((long)q));
                    track.D1[v] = track.D[v];
                    track.D[v] = pred + q / FloatScale;
                }
                track!.History++;
                track.Settings = settings;
                track.NoFrame = noFrame;
                next[keys[k]] = track;
            }
            w.Flush();
            tracks = next;
            previousKeys = keys;
            if (changed) result[i] = memory.ToArray();
        }
        return result;
    }

    /// <summary>Reads one item's animations (written) or advances the predictions (not written).</summary>
    private sealed class AnimationReader
    {
        private Dictionary<string, AnimationTrack> tracks = new();
        private List<(string Code, string State, string Key)> order = [];
        private readonly Dictionary<string, DirectorReplayAnimationSample> templates = new();

        public List<DirectorReplayAnimationSample> Next(BinaryReader? reader, double[]? times, int i)
        {
            var next = new Dictionary<string, AnimationTrack>();
            var result = new List<DirectorReplayAnimationSample>();
            if (reader is not null)
            {
                int count = checked((int)ReadVar(reader));
                var newOrder = new List<(string, string, string)>(count);
                for (int k = 0; k < count; k++)
                {
                    string code = reader.ReadString(), state = reader.ReadString();
                    string key = code + "\u0001" + state;
                    byte flags = reader.ReadByte();
                    bool fresh = !tracks.TryGetValue(key, out var track) || next.ContainsKey(key);
                    if (fresh) track = new AnimationTrack();
                    if ((flags & 1) != 0)
                    {
                        track!.Settings = reader.ReadBytes(checked((int)ReadVar(reader)));
                        templates[key] = JsonSerializer.Deserialize<DirectorReplayAnimationSample>(track.Settings, Options)!;
                    }
                    track!.NoFrame = (flags & 2) != 0;
                    var residuals = new long[AnimationValues];
                    for (int v = 0; v < AnimationValues; v++) residuals[v] = UnZigZag(ReadVar(reader));
                    Advance(track, residuals, times, i);
                    next[key] = track;
                    newOrder.Add((code, state, key));
                    result.Add(Build(key, track));
                }
                order = newOrder;
            }
            else
            {
                foreach (var (_, _, key) in order)
                {
                    var track = tracks[key];
                    Advance(track, null, times, i);
                    next[key] = track;
                    result.Add(Build(key, track));
                }
            }
            tracks = next;
            return result;
        }

        private static void Advance(AnimationTrack track, long[]? residuals, double[]? times, int i)
        {
            for (int v = 0; v < AnimationValues; v++)
            {
                double pred = Predict(true, track.History, track.D[v], track.D1[v], times, i);
                track.D1[v] = track.D[v];
                track.D[v] = pred + (residuals?[v] ?? 0) / FloatScale;
            }
            track.History++;
        }

        private DirectorReplayAnimationSample Build(string key, AnimationTrack track)
        {
            var t = templates[key];
            return new DirectorReplayAnimationSample
            {
                Code = t.Code, StateCode = t.StateCode, AnimationSpeed = t.AnimationSpeed, Iterations = t.Iterations,
                IsActive = t.IsActive, IsRunning = t.IsRunning, NowPlaying = t.NowPlaying, ShouldRewind = t.ShouldRewind,
                ShouldPlayTillEnd = t.ShouldPlayTillEnd, EaseInSpeed = t.EaseInSpeed, EaseOutSpeed = t.EaseOutSpeed, BlendMode = t.BlendMode,
                ElementWeights = new(t.ElementWeights, StringComparer.OrdinalIgnoreCase),
                ElementBlendModes = new(t.ElementBlendModes, StringComparer.OrdinalIgnoreCase),
                Progress = (float)track.D[0], RecordedFrame = track.NoFrame ? null : (float)track.D[1],
                EasingFactor = (float)track.D[2], BlendedWeight = (float)track.D[3], Weight = (float)track.D[4]
            };
        }
    }

    /// <summary>Exact kinds, already in their stored byte form.</summary>
    private static byte[] Exact(Kind kind, JsonPropertyInfo field, object? value)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory, Encoding.UTF8, leaveOpen: true))
        {
            switch (kind)
            {
                case Kind.Bool: writer.Write((bool)value! ? (byte)1 : (byte)0); break;
                case Kind.Int: WriteVar(writer, ZigZag(Convert.ToInt64(value))); break;
                case Kind.Long: WriteVar(writer, ZigZag((long)value!)); break;
                case Kind.String:
                {
                    byte[] text = Encoding.UTF8.GetBytes((string?)value ?? string.Empty);
                    WriteVar(writer, (ulong)text.Length); writer.Write(text);
                    break;
                }
                case Kind.Bytes:
                {
                    byte[] bytes = (byte[]?)value ?? [];
                    WriteVar(writer, (ulong)bytes.Length); writer.Write(bytes);
                    break;
                }
                default:
                {
                    byte[] json = value is null ? "null"u8.ToArray() : JsonSerializer.SerializeToUtf8Bytes(value, field.PropertyType, Options);
                    WriteVar(writer, (ulong)json.Length); writer.Write(json);
                    break;
                }
            }
        }
        return memory.ToArray();
    }

    /// <summary>Reads a page after its magic byte. <paramref name="times"/> fills TimeSeconds when the page left it out.</summary>
    internal static T[] Read<T>(Stream stream, double[]? times, int magic = Magic)
    {
        bool legacy = magic == LegacyMagic;
        var (known, _, byName) = Layout(typeof(T));
        T blank = Activator.CreateInstance<T>();
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int count = checked((int)ReadVar(reader));
        var fields = new JsonPropertyInfo?[count];
        var kinds = new Kind[count];
        var predicted = new bool[count];
        for (int f = 0; f < count; f++)
        {
            string name = reader.ReadString();
            byte kind = reader.ReadByte();
            predicted[f] = (kind & Predicted) != 0;
            kinds[f] = (Kind)(kind & ~Predicted);
            // Fields from a newer build that this one does not know are read and dropped.
            fields[f] = byName.TryGetValue(name, out int index) && KindOf(known[index]) == kinds[f] ? known[index] : null;
        }
        int items = checked((int)ReadVar(reader));
        if (times is not null && (items != times.Length || items == 0)) throw new InvalidDataException("Replay segment length differs from its time index.");
        JsonPropertyInfo? time = times is null ? null : known.FirstOrDefault(p => p.Name == "TimeSeconds");
        var current = new object?[count];
        var json = new byte[count][];
        var has = new bool[count];
        var d = new double[count];
        var d1 = new double[count];
        var history = new int[count];
        var animations = new AnimationReader?[count];
        for (int f = 0; f < count; f++)
        {
            if (kinds[f] == Kind.Animations) animations[f] = new AnimationReader();
            if (!legacy && Numeric(kinds[f]) && fields[f] is { } p)
                d[f] = d1[f] = kinds[f] == Kind.Float ? (float)p.Get!(blank!)! : (double)p.Get!(blank!)!;
        }
        var written = new bool[count];
        var result = new T[items];
        for (int i = 0; i < items; i++)
        {
            Array.Clear(written);
            var animationValues = new List<DirectorReplayAnimationSample>?[count];
            int f = -1;
            while (true)
            {
                ulong gap = ReadVar(reader);
                if (gap == 0) break;
                f = checked(f + (int)gap);
                if ((uint)f >= (uint)count) throw new InvalidDataException("Replay page field out of range.");
                has[f] = true;
                written[f] = true;
                switch (kinds[f])
                {
                    case Kind.Double:
                    case Kind.Float:
                    {
                        bool isFloat = kinds[f] == Kind.Float;
                        double scale = isFloat ? FloatScale : DoubleScale;
                        ulong raw = ReadVar(reader);
                        double next;
                        if ((raw & 1) == 0)
                        {
                            double pred = legacy ? d[f] : Predict(predicted[f], history[f], d[f], d1[f], times, i);
                            next = pred + UnZigZag(raw >> 1) / scale;
                            if (legacy && isFloat) next = (float)next;
                        }
                        else next = isFloat ? reader.ReadSingle() : reader.ReadDouble();
                        d1[f] = d[f]; d[f] = next; history[f]++;
                        break;
                    }
                    case Kind.Bool: current[f] = reader.ReadByte() != 0; break;
                    case Kind.Int:
                    {
                        long number = UnZigZag(ReadVar(reader));
                        current[f] = fields[f] is { PropertyType.IsEnum: true } e ? Enum.ToObject(e.PropertyType, (int)number) : (int)number;
                        break;
                    }
                    case Kind.Long: current[f] = UnZigZag(ReadVar(reader)); break;
                    case Kind.String: current[f] = Encoding.UTF8.GetString(reader.ReadBytes(checked((int)ReadVar(reader)))); break;
                    case Kind.Bytes: current[f] = reader.ReadBytes(checked((int)ReadVar(reader))); break;
                    case Kind.Animations: animationValues[f] = animations[f]!.Next(reader, times, i); break;
                    default: json[f] = reader.ReadBytes(checked((int)ReadVar(reader))); break;
                }
            }
            for (int k = 0; k < count; k++)
            {
                if (written[k] || legacy) continue;
                if (Numeric(kinds[k]))
                {
                    double next = Predict(predicted[k], history[k], d[k], d1[k], times, i);
                    d1[k] = d[k]; d[k] = next; history[k]++;
                }
                else if (kinds[k] == Kind.Animations && has[k]) animationValues[k] = animations[k]!.Next(null, times, i);
            }
            var item = Activator.CreateInstance<T>();
            for (int k = 0; k < count; k++)
            {
                if (fields[k] is not { } property) continue;
                if (Numeric(kinds[k]))
                {
                    if (!has[k] && legacy) continue;
                    property.Set!(item!, kinds[k] == Kind.Float ? (object)(float)d[k] : d[k]);
                    continue;
                }
                if (!has[k]) continue;
                // Every item gets its own arrays and objects: callers may edit one sample.
                object? value = kinds[k] switch
                {
                    Kind.Bytes => ((byte[])current[k]!).Clone(),
                    Kind.Json => JsonSerializer.Deserialize(json[k], property.PropertyType, Options),
                    Kind.Animations => animationValues[k] ?? [],
                    _ => current[k]
                };
                property.Set!(item!, value);
            }
            if (time is not null) time.Set!(item!, times![i]);
            result[i] = item;
        }
        return result;
    }

    private static ulong ZigZag(long value) => (ulong)((value << 1) ^ (value >> 63));
    private static long UnZigZag(ulong value) => (long)(value >> 1) ^ -(long)(value & 1);

    private static void WriteVar(BinaryWriter writer, ulong value)
    {
        while (value >= 0x80) { writer.Write((byte)(value | 0x80)); value >>= 7; }
        writer.Write((byte)value);
    }

    private static ulong ReadVar(BinaryReader reader)
    {
        ulong result = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            byte b = reader.ReadByte();
            result |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return result;
        }
        throw new InvalidDataException("Bad varint in replay page.");
    }
}
