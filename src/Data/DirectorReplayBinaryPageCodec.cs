using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace VSDirector.Data;

/// <summary>
/// Compact page format for every replay list (native payload 2). Layout: magic, the field names
/// this page uses with their kinds, item count, then per item the fields that changed since the
/// previous item as index gaps (0 ends the item) with their values. Unchanged fields carry over.
/// Doubles and floats are quantized deltas against the previously decoded value (no drift):
/// 1/4096 for doubles (positions, times), 0.0001 for floats (angles, volumes). Ints, bools,
/// strings and byte arrays are exact; anything else is stored as JSON.
/// </summary>
internal static class DirectorReplayBinaryPageCodec
{
    internal const int Magic = 0xB2;
    private const double DoubleScale = 4096d;
    private const double FloatScale = 10000d;
    private static readonly JsonSerializerOptions Options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
    private static readonly ConcurrentDictionary<Type, (JsonPropertyInfo[] Fields, Kind[] Kinds, Dictionary<string, int> ByName)> Layouts = new();

    private enum Kind : byte { Double, Float, Bool, Int, Long, String, Bytes, Json }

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
        return Kind.Json;
    }

    /// <param name="skipTime">Leave TimeSeconds out (actor samples keep it in the page index).</param>
    internal static long Write<T>(Stream output, T[] items, bool skipTime = false)
    {
        var (fields, kinds, _) = Layout(typeof(T));
        int n = fields.Length;
        // A field left out of the first item reads back as the class default, not zero.
        T blank = Activator.CreateInstance<T>();
        var defaults = new object?[n];
        var defaultBytes = new byte[n][];
        for (int j = 0; j < n; j++)
        {
            defaults[j] = fields[j].Get!(blank!);
            if (kinds[j] is not (Kind.Double or Kind.Float)) defaultBytes[j] = Exact(kinds[j], fields[j], defaults[j]);
        }
        // Values are compared on their encoded form, so equal JSON objects count as unchanged.
        var encoded = new byte[items.Length][][];
        var used = new bool[n];
        for (int i = 0; i < items.Length; i++)
        {
            encoded[i] = new byte[n][];
            for (int j = 0; j < n; j++)
            {
                if (skipTime && fields[j].Name == "TimeSeconds") continue;
                if (kinds[j] is Kind.Double or Kind.Float) continue;
                encoded[i][j] = Exact(kinds[j], fields[j], fields[j].Get!(items[i]!));
            }
        }
        var lastRaw = new object?[n];
        var changed = new bool[items.Length][];
        for (int i = 0; i < items.Length; i++)
        {
            changed[i] = new bool[n];
            for (int j = 0; j < n; j++)
            {
                if (skipTime && fields[j].Name == "TimeSeconds") continue;
                bool differs;
                if (kinds[j] is Kind.Double or Kind.Float)
                {
                    object? value = fields[j].Get!(items[i]!);
                    differs = i == 0 || !Equals(lastRaw[j], value);
                    lastRaw[j] = value;
                }
                else differs = i == 0 || !encoded[i][j].AsSpan().SequenceEqual(encoded[i - 1][j]);
                bool isDefault = kinds[j] is Kind.Double or Kind.Float
                    ? Equals(defaults[j], fields[j].Get!(items[i]!))
                    : encoded[i][j].AsSpan().SequenceEqual(defaultBytes[j]);
                if (differs && (i > 0 || !isDefault))
                {
                    changed[i][j] = true;
                    used[j] = true;
                }
            }
        }
        var table = Enumerable.Range(0, n).Where(j => used[j]).ToArray();
        long start = output.CanSeek ? output.Position : 0;
        using var writer = new BinaryWriter(output, Encoding.UTF8, leaveOpen: true);
        writer.Write((byte)Magic);
        WriteVar(writer, (ulong)table.Length);
        foreach (int j in table) { writer.Write(fields[j].Name); writer.Write((byte)kinds[j]); }
        WriteVar(writer, (ulong)items.Length);
        var decodedDouble = new double[n];
        var decodedFloat = new float[n];
        for (int i = 0; i < items.Length; i++)
        {
            int last = -1;
            for (int u = 0; u < table.Length; u++)
            {
                int j = table[u];
                if (!changed[i][j]) continue;
                WriteVar(writer, (ulong)(u - last));
                last = u;
                switch (kinds[j])
                {
                    case Kind.Double:
                    {
                        double v = (double)fields[j].Get!(items[i]!)!;
                        double q = Math.Round((v - decodedDouble[j]) * DoubleScale);
                        if (double.IsFinite(v) && Math.Abs(q) < 1e15) { WriteVar(writer, ZigZag((long)q) << 1); decodedDouble[j] += q / DoubleScale; }
                        else { WriteVar(writer, 1); writer.Write(v); decodedDouble[j] = v; }
                        break;
                    }
                    case Kind.Float:
                    {
                        float v = (float)fields[j].Get!(items[i]!)!;
                        double q = Math.Round(((double)v - decodedFloat[j]) * FloatScale);
                        if (float.IsFinite(v) && Math.Abs(q) < 1e15) { WriteVar(writer, ZigZag((long)q) << 1); decodedFloat[j] = (float)(decodedFloat[j] + q / FloatScale); }
                        else { WriteVar(writer, 1); writer.Write(v); decodedFloat[j] = v; }
                        break;
                    }
                    default:
                        writer.Write(encoded[i][j]);
                        break;
                }
            }
            WriteVar(writer, 0);
        }
        writer.Flush();
        return output.CanSeek ? output.Position - start : 0;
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
    internal static T[] Read<T>(Stream stream, double[]? times)
    {
        var (known, _, byName) = Layout(typeof(T));
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        int count = checked((int)ReadVar(reader));
        var fields = new JsonPropertyInfo?[count];
        var kinds = new Kind[count];
        for (int f = 0; f < count; f++)
        {
            string name = reader.ReadString();
            kinds[f] = (Kind)reader.ReadByte();
            // Fields from a newer build that this one does not know are read and dropped.
            fields[f] = byName.TryGetValue(name, out int index) && KindOf(known[index]) == kinds[f] ? known[index] : null;
        }
        int items = checked((int)ReadVar(reader));
        if (times is not null && (items != times.Length || items == 0)) throw new InvalidDataException("Replay segment length differs from its time index.");
        JsonPropertyInfo? time = times is null ? null : known.FirstOrDefault(p => p.Name == "TimeSeconds");
        var current = new object?[count];
        var json = new byte[count][];
        var has = new bool[count];
        var decodedDouble = new double[count];
        var decodedFloat = new float[count];
        var result = new T[items];
        for (int i = 0; i < items; i++)
        {
            int f = -1;
            while (true)
            {
                ulong gap = ReadVar(reader);
                if (gap == 0) break;
                f = checked(f + (int)gap);
                if ((uint)f >= (uint)count) throw new InvalidDataException("Replay page field out of range.");
                has[f] = true;
                switch (kinds[f])
                {
                    case Kind.Double:
                    {
                        ulong raw = ReadVar(reader);
                        if ((raw & 1) == 0) decodedDouble[f] += UnZigZag(raw >> 1) / DoubleScale; else decodedDouble[f] = reader.ReadDouble();
                        current[f] = decodedDouble[f];
                        break;
                    }
                    case Kind.Float:
                    {
                        ulong raw = ReadVar(reader);
                        if ((raw & 1) == 0) decodedFloat[f] = (float)(decodedFloat[f] + UnZigZag(raw >> 1) / FloatScale); else decodedFloat[f] = reader.ReadSingle();
                        current[f] = decodedFloat[f];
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
                    default: json[f] = reader.ReadBytes(checked((int)ReadVar(reader))); break;
                }
            }
            var item = Activator.CreateInstance<T>();
            for (int k = 0; k < count; k++)
            {
                if (!has[k] || fields[k] is not { } property) continue;
                // Every item gets its own arrays and objects: callers may edit one sample.
                object? value = kinds[k] switch
                {
                    Kind.Bytes => ((byte[])current[k]!).Clone(),
                    Kind.Json => JsonSerializer.Deserialize(json[k], property.PropertyType, Options),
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
