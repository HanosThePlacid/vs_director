using System.IO.Compression;
using System.Text;

namespace VSDirector.Data;

// Server-wide recording ("vsdserver-v3").
//
// One recording is a folder:
//   manifest.json                 session, players, segment list, block id table
//   seg-00000.actors.gz           entity definitions, samples, state refreshes, despawns
//   seg-00000.world.gz            chunk baselines and block changes
//   entities/<id>.bin             entity appearance (Entity.ToBytes for clients) at first sight
//
// A segment covers a fixed span of time (default 60 s). Each segment file is
// self-contained: delta state, the string table and entity references reset
// at its start, so a slice only decodes the segments it touches. World and
// actor records are split so that rebuilding terrain at a slice start reads
// only the small world files of earlier segments.

public sealed class DirectorServerCaptureManifest
{
    public const int CurrentVersion = 3;
    public const string FileName = "manifest.json";

    public int Version { get; set; } = CurrentVersion;
    public Guid SessionId { get; set; }
    public string WorldId { get; set; } = string.Empty;
    public string WorldName { get; set; } = string.Empty;
    public string GameVersion { get; set; } = string.Empty;
    public DateTimeOffset StartedUtc { get; set; }
    public DateTimeOffset? StoppedUtc { get; set; }
    public double DurationSeconds { get; set; }
    public string Status { get; set; } = "recording";
    public int SampleRate { get; set; } = 10;
    public int SegmentSeconds { get; set; } = 60;
    public int MapSizeY { get; set; } = 256;
    public long Bytes { get; set; }
    public List<DirectorServerCaptureSegment> Segments { get; set; } = [];
    public List<DirectorServerCapturePlayer> Players { get; set; } = [];
    public List<string> Mods { get; set; } = [];
    public Dictionary<int, string> BlockCodes { get; set; } = new();
    public Dictionary<int, string> ItemCodes { get; set; } = new();
}

public sealed class DirectorServerCaptureSegment
{
    public int Index { get; set; }
    public double FromSeconds { get; set; }
    public double ToSeconds { get; set; }
    public string ActorsFile { get; set; } = string.Empty;
    public string WorldFile { get; set; } = string.Empty;
    public long Bytes { get; set; }
    public int Samples { get; set; }
    public int BlockChanges { get; set; }
    public int Chunks { get; set; }
}

public sealed class DirectorServerCapturePlayer
{
    public string Uid { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public long EntityId { get; set; }
    public double FirstSeconds { get; set; }
    public double LastSeconds { get; set; }
}

public sealed class DirectorServerCaptureEntity
{
    public long EntityId { get; set; }
    public string Code { get; set; } = string.Empty;
    public string PlayerUid { get; set; } = string.Empty;
    public string PlayerName { get; set; } = string.Empty;
    public bool IsPlayer => PlayerUid.Length > 0;
}

[Flags]
public enum DirectorServerCaptureSampleFlags : byte
{
    None = 0,
    OnGround = 1,
    FeetInLiquid = 2,
    Swimming = 4
}

public sealed class DirectorServerCaptureSample
{
    public double TimeSeconds { get; set; }
    public long EntityId { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double Z { get; set; }
    public int Dimension { get; set; }
    public float Yaw { get; set; }
    public float Pitch { get; set; }
    public float HeadYaw { get; set; }
    public float HeadPitch { get; set; }
    public float BodyYaw { get; set; }
    public int Controls { get; set; }
    public DirectorServerCaptureSampleFlags Flags { get; set; }
    public string[] Animations { get; set; } = [];
    public byte[] RightHand { get; set; } = [];
    public byte[] LeftHand { get; set; } = [];
}

public sealed class DirectorServerCaptureBlock
{
    public double TimeSeconds { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Z { get; set; }
    public int Dimension { get; set; }
    public int SolidBlockId { get; set; }
    public int FluidBlockId { get; set; }
    public string BlockEntityClass { get; set; } = string.Empty;
    public byte[] BlockEntityData { get; set; } = [];
}

public sealed class DirectorServerCaptureChunk
{
    public double TimeSeconds { get; set; }
    public int Dimension { get; set; }
    public int ChunkX { get; set; }
    public int ChunkY { get; set; }
    public int ChunkZ { get; set; }
    public List<DirectorReplayBlockRun> SolidRuns { get; set; } = [];
    public List<DirectorReplayBlockRun> FluidRuns { get; set; } = [];
    public List<DirectorReplayBlockEntitySnapshot> BlockEntities { get; set; } = [];
}

public sealed class DirectorServerCaptureState
{
    public double TimeSeconds { get; set; }
    public long EntityId { get; set; }
    public byte[] Data { get; set; } = [];
}

public sealed class DirectorServerCaptureGone
{
    public double TimeSeconds { get; set; }
    public long EntityId { get; set; }
}

/// <summary>One decoded segment.</summary>
public sealed class DirectorServerCaptureSegmentData
{
    public Dictionary<long, DirectorServerCaptureEntity> Entities { get; } = new();
    public List<DirectorServerCaptureSample> Samples { get; } = [];
    public List<DirectorServerCaptureState> States { get; } = [];
    public List<DirectorServerCaptureGone> Gone { get; } = [];
    public List<DirectorServerCaptureBlock> Blocks { get; } = [];
    public List<DirectorServerCaptureChunk> Chunks { get; } = [];
}

internal enum DirectorServerCaptureTag : byte
{
    Entity = 1,
    Sample = 2,
    Block = 3,
    Chunk = 4,
    State = 5,
    Gone = 6
}

/// <summary>Encodes one segment stream (actors or world) in memory.</summary>
public sealed class DirectorServerCaptureStreamWriter
{
    private const uint Magic = 0x33445356; // "VSD3"
    internal const double PositionScale = 1024d;
    private readonly MemoryStream buffer = new();
    private readonly BinaryWriter writer;
    private readonly Dictionary<string, int> strings = new(StringComparer.Ordinal);
    private readonly Dictionary<long, EntityRef> refs = new();
    private long lastMs;

    private sealed class EntityRef
    {
        public int Index;
        public long Qx, Qy, Qz;
        public int Dimension;
        public int Controls;
        public string[] Animations = [];
        public byte[] Right = [], Left = [];
        public bool HasSample;
    }

    public DirectorServerCaptureStreamWriter(double segmentStartSeconds)
    {
        writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write((byte)1);
        lastMs = ToMs(segmentStartSeconds);
        DirectorServerCaptureVarInt.WriteSigned(writer, lastMs);
    }

    public long Length => buffer.Length;
    public int Records { get; private set; }

    public bool Knows(long entityId) => refs.ContainsKey(entityId);

    public void WriteEntity(DirectorServerCaptureEntity entity)
    {
        if (refs.ContainsKey(entity.EntityId)) return;
        writer.Write((byte)DirectorServerCaptureTag.Entity);
        DirectorServerCaptureVarInt.WriteSigned(writer, entity.EntityId);
        WriteString(entity.Code);
        WriteString(entity.PlayerUid);
        WriteString(entity.PlayerName);
        refs[entity.EntityId] = new EntityRef { Index = refs.Count };
        Records++;
    }

    public void WriteSample(DirectorServerCaptureSample sample)
    {
        EntityRef entity = refs[sample.EntityId];
        writer.Write((byte)DirectorServerCaptureTag.Sample);
        DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)entity.Index);
        WriteTime(sample.TimeSeconds);
        long qx = Quantize(sample.X), qy = Quantize(sample.Y), qz = Quantize(sample.Z);
        bool dimension = !entity.HasSample || entity.Dimension != sample.Dimension;
        bool controls = !entity.HasSample || entity.Controls != sample.Controls;
        bool animations = !entity.HasSample || !entity.Animations.AsSpan().SequenceEqual(sample.Animations ?? []);
        bool hands = !entity.HasSample || !entity.Right.AsSpan().SequenceEqual(sample.RightHand ?? [])
            || !entity.Left.AsSpan().SequenceEqual(sample.LeftHand ?? []);
        byte changes = (byte)((dimension ? 1 : 0) | (controls ? 2 : 0) | (animations ? 4 : 0) | (hands ? 8 : 0));
        writer.Write(changes);
        writer.Write((byte)sample.Flags);
        DirectorServerCaptureVarInt.WriteSigned(writer, qx - entity.Qx);
        DirectorServerCaptureVarInt.WriteSigned(writer, qy - entity.Qy);
        DirectorServerCaptureVarInt.WriteSigned(writer, qz - entity.Qz);
        writer.Write(Angle(sample.Yaw));
        writer.Write(Angle(sample.Pitch));
        writer.Write(Angle(sample.HeadYaw));
        writer.Write(Angle(sample.HeadPitch));
        writer.Write(Angle(sample.BodyYaw));
        if (dimension) DirectorServerCaptureVarInt.WriteSigned(writer, sample.Dimension);
        if (controls) DirectorServerCaptureVarInt.WriteSigned(writer, sample.Controls);
        if (animations)
        {
            string[] codes = sample.Animations ?? [];
            DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)codes.Length);
            foreach (string code in codes) WriteString(code);
        }
        if (hands)
        {
            WriteBytes(sample.RightHand);
            WriteBytes(sample.LeftHand);
        }
        entity.Qx = qx; entity.Qy = qy; entity.Qz = qz;
        entity.Dimension = sample.Dimension;
        entity.Controls = sample.Controls;
        entity.Animations = sample.Animations ?? [];
        entity.Right = sample.RightHand ?? [];
        entity.Left = sample.LeftHand ?? [];
        entity.HasSample = true;
        Records++;
    }

    public void WriteState(DirectorServerCaptureState state)
    {
        writer.Write((byte)DirectorServerCaptureTag.State);
        DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)refs[state.EntityId].Index);
        WriteTime(state.TimeSeconds);
        WriteBytes(state.Data);
        Records++;
    }

    public void WriteGone(DirectorServerCaptureGone gone)
    {
        if (!refs.TryGetValue(gone.EntityId, out EntityRef? entity)) return;
        writer.Write((byte)DirectorServerCaptureTag.Gone);
        DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)entity.Index);
        WriteTime(gone.TimeSeconds);
        Records++;
    }

    public void WriteBlock(DirectorServerCaptureBlock block)
    {
        writer.Write((byte)DirectorServerCaptureTag.Block);
        WriteTime(block.TimeSeconds);
        DirectorServerCaptureVarInt.WriteSigned(writer, block.X);
        DirectorServerCaptureVarInt.WriteSigned(writer, block.Y);
        DirectorServerCaptureVarInt.WriteSigned(writer, block.Z);
        DirectorServerCaptureVarInt.WriteSigned(writer, block.Dimension);
        DirectorServerCaptureVarInt.WriteSigned(writer, block.SolidBlockId);
        DirectorServerCaptureVarInt.WriteSigned(writer, block.FluidBlockId);
        WriteString(block.BlockEntityClass);
        WriteBytes(block.BlockEntityData);
        Records++;
    }

    public void WriteChunk(DirectorServerCaptureChunk chunk)
    {
        writer.Write((byte)DirectorServerCaptureTag.Chunk);
        WriteTime(chunk.TimeSeconds);
        DirectorServerCaptureVarInt.WriteSigned(writer, chunk.Dimension);
        DirectorServerCaptureVarInt.WriteSigned(writer, chunk.ChunkX);
        DirectorServerCaptureVarInt.WriteSigned(writer, chunk.ChunkY);
        DirectorServerCaptureVarInt.WriteSigned(writer, chunk.ChunkZ);
        WriteRuns(chunk.SolidRuns);
        WriteRuns(chunk.FluidRuns);
        DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)(chunk.BlockEntities?.Count ?? 0));
        foreach (DirectorReplayBlockEntitySnapshot entity in chunk.BlockEntities ?? [])
        {
            DirectorServerCaptureVarInt.WriteSigned(writer, entity.X);
            DirectorServerCaptureVarInt.WriteSigned(writer, entity.Y);
            DirectorServerCaptureVarInt.WriteSigned(writer, entity.Z);
            DirectorServerCaptureVarInt.WriteSigned(writer, entity.Dimension);
            WriteString(entity.ClassName);
            WriteBytes(entity.Data);
        }
        Records++;
    }

    /// <summary>The compressed segment file contents.</summary>
    public byte[] ToCompressed()
    {
        writer.Flush();
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            buffer.Position = 0;
            buffer.CopyTo(gzip);
        }
        return output.ToArray();
    }

    internal static long Quantize(double value) => (long)Math.Round(value * PositionScale);
    private static long ToMs(double seconds) => (long)Math.Round(Math.Max(0d, seconds) * 1000d);
    internal static ushort Angle(float radians)
    {
        double turns = radians / (Math.PI * 2d);
        turns -= Math.Floor(turns);
        return (ushort)((int)Math.Round(turns * 65536d) & 0xFFFF);
    }

    private void WriteTime(double seconds)
    {
        long ms = Math.Max(lastMs, ToMs(seconds));
        DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)(ms - lastMs));
        lastMs = ms;
    }

    private void WriteString(string? value)
    {
        value ??= string.Empty;
        if (strings.TryGetValue(value, out int id))
        {
            DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)id + 1);
            return;
        }
        DirectorServerCaptureVarInt.WriteUnsigned(writer, 0);
        writer.Write(value);
        strings[value] = strings.Count;
    }

    private void WriteBytes(byte[]? data)
    {
        data ??= [];
        DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)data.Length);
        writer.Write(data);
    }

    private void WriteRuns(List<DirectorReplayBlockRun>? runs)
    {
        DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)(runs?.Count ?? 0));
        foreach (DirectorReplayBlockRun run in runs ?? [])
        {
            DirectorServerCaptureVarInt.WriteSigned(writer, run.BlockId);
            DirectorServerCaptureVarInt.WriteUnsigned(writer, (ulong)run.Length);
        }
    }
}

public static class DirectorServerCaptureStreamReader
{
    private const uint Magic = 0x33445356;
    private const int MaxBytes = 64 * 1024 * 1024;

    /// <param name="keepSample">Optional filter; samples it rejects are decoded (deltas need them) but not kept.</param>
    public static void ReadFile(string path, DirectorServerCaptureSegmentData into,
        Func<DirectorServerCaptureEntity, DirectorServerCaptureSample, bool>? keepSample = null)
    {
        using FileStream file = File.OpenRead(path);
        Read(file, into, keepSample);
    }

    public static void Read(Stream compressed, DirectorServerCaptureSegmentData into,
        Func<DirectorServerCaptureEntity, DirectorServerCaptureSample, bool>? keepSample = null)
    {
        using GZipStream gzip = new(compressed, CompressionMode.Decompress, leaveOpen: true);
        using BufferedStream buffered = new(gzip, 1 << 16);
        using BinaryReader reader = new(buffered, Encoding.UTF8);
        if (reader.ReadUInt32() != Magic) throw new InvalidDataException("Not a VS Director server segment.");
        if (reader.ReadByte() != 1) throw new InvalidDataException("Unsupported server segment version.");
        long ms = DirectorServerCaptureVarInt.ReadSigned(reader);
        List<string> strings = [];
        List<long> refs = [];
        Dictionary<long, DirectorServerCaptureSample> previous = new();

        string ReadString()
        {
            ulong id = DirectorServerCaptureVarInt.ReadUnsigned(reader);
            if (id == 0)
            {
                string value = reader.ReadString();
                strings.Add(value);
                return value;
            }
            int index = checked((int)id - 1);
            return index < strings.Count ? strings[index] : throw new InvalidDataException("Unknown string id.");
        }
        byte[] ReadBytes()
        {
            ulong length = DirectorServerCaptureVarInt.ReadUnsigned(reader);
            if (length > MaxBytes) throw new InvalidDataException("Record too large.");
            byte[] bytes = reader.ReadBytes((int)length);
            return bytes.Length == (int)length ? bytes : throw new EndOfStreamException();
        }
        double ReadTime()
        {
            ms += (long)DirectorServerCaptureVarInt.ReadUnsigned(reader);
            return ms / 1000d;
        }
        long ReadRef()
        {
            ulong index = DirectorServerCaptureVarInt.ReadUnsigned(reader);
            return index < (ulong)refs.Count ? refs[(int)index] : throw new InvalidDataException("Unknown entity reference.");
        }
        List<DirectorReplayBlockRun> ReadRuns()
        {
            ulong count = DirectorServerCaptureVarInt.ReadUnsigned(reader);
            if (count > 32768) throw new InvalidDataException("Too many runs.");
            List<DirectorReplayBlockRun> runs = new((int)count);
            for (ulong i = 0; i < count; i++)
                runs.Add(new DirectorReplayBlockRun
                {
                    BlockId = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                    Length = (int)DirectorServerCaptureVarInt.ReadUnsigned(reader)
                });
            return runs;
        }

        while (true)
        {
            int tag = buffered.ReadByte();
            if (tag < 0) break;
            switch ((DirectorServerCaptureTag)tag)
            {
                case DirectorServerCaptureTag.Entity:
                {
                    DirectorServerCaptureEntity entity = new()
                    {
                        EntityId = DirectorServerCaptureVarInt.ReadSigned(reader),
                        Code = ReadString(),
                        PlayerUid = ReadString(),
                        PlayerName = ReadString()
                    };
                    refs.Add(entity.EntityId);
                    into.Entities[entity.EntityId] = entity;
                    break;
                }
                case DirectorServerCaptureTag.Sample:
                {
                    long id = ReadRef();
                    double time = ReadTime();
                    byte changes = reader.ReadByte();
                    var flags = (DirectorServerCaptureSampleFlags)reader.ReadByte();
                    previous.TryGetValue(id, out DirectorServerCaptureSample? last);
                    long baseX = last is null ? 0 : DirectorServerCaptureStreamWriter.Quantize(last.X);
                    long baseY = last is null ? 0 : DirectorServerCaptureStreamWriter.Quantize(last.Y);
                    long baseZ = last is null ? 0 : DirectorServerCaptureStreamWriter.Quantize(last.Z);
                    DirectorServerCaptureSample sample = new()
                    {
                        TimeSeconds = time,
                        EntityId = id,
                        Flags = flags,
                        X = (baseX + DirectorServerCaptureVarInt.ReadSigned(reader)) / DirectorServerCaptureStreamWriter.PositionScale,
                        Y = (baseY + DirectorServerCaptureVarInt.ReadSigned(reader)) / DirectorServerCaptureStreamWriter.PositionScale,
                        Z = (baseZ + DirectorServerCaptureVarInt.ReadSigned(reader)) / DirectorServerCaptureStreamWriter.PositionScale,
                        Yaw = FromAngle(reader.ReadUInt16()),
                        Pitch = FromAngle(reader.ReadUInt16()),
                        HeadYaw = FromAngle(reader.ReadUInt16()),
                        HeadPitch = FromAngle(reader.ReadUInt16()),
                        BodyYaw = FromAngle(reader.ReadUInt16()),
                        Dimension = last?.Dimension ?? 0,
                        Controls = last?.Controls ?? 0,
                        Animations = last?.Animations ?? [],
                        RightHand = last?.RightHand ?? [],
                        LeftHand = last?.LeftHand ?? []
                    };
                    if ((changes & 1) != 0) sample.Dimension = (int)DirectorServerCaptureVarInt.ReadSigned(reader);
                    if ((changes & 2) != 0) sample.Controls = (int)DirectorServerCaptureVarInt.ReadSigned(reader);
                    if ((changes & 4) != 0)
                    {
                        ulong count = DirectorServerCaptureVarInt.ReadUnsigned(reader);
                        if (count > 1024) throw new InvalidDataException("Too many animations.");
                        string[] codes = new string[count];
                        for (int i = 0; i < codes.Length; i++) codes[i] = ReadString();
                        sample.Animations = codes;
                    }
                    if ((changes & 8) != 0)
                    {
                        sample.RightHand = ReadBytes();
                        sample.LeftHand = ReadBytes();
                    }
                    previous[id] = sample;
                    if (keepSample is null || keepSample(into.Entities[id], sample)) into.Samples.Add(sample);
                    break;
                }
                case DirectorServerCaptureTag.State:
                    into.States.Add(new DirectorServerCaptureState { EntityId = ReadRef(), TimeSeconds = ReadTime(), Data = ReadBytes() });
                    break;
                case DirectorServerCaptureTag.Gone:
                    into.Gone.Add(new DirectorServerCaptureGone { EntityId = ReadRef(), TimeSeconds = ReadTime() });
                    break;
                case DirectorServerCaptureTag.Block:
                    into.Blocks.Add(new DirectorServerCaptureBlock
                    {
                        TimeSeconds = ReadTime(),
                        X = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        Y = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        Z = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        Dimension = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        SolidBlockId = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        FluidBlockId = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        BlockEntityClass = ReadString(),
                        BlockEntityData = ReadBytes()
                    });
                    break;
                case DirectorServerCaptureTag.Chunk:
                {
                    DirectorServerCaptureChunk chunk = new()
                    {
                        TimeSeconds = ReadTime(),
                        Dimension = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        ChunkX = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        ChunkY = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        ChunkZ = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                        SolidRuns = ReadRuns(),
                        FluidRuns = ReadRuns()
                    };
                    ulong count = DirectorServerCaptureVarInt.ReadUnsigned(reader);
                    if (count > 32768) throw new InvalidDataException("Too many block entities.");
                    for (ulong i = 0; i < count; i++)
                        chunk.BlockEntities.Add(new DirectorReplayBlockEntitySnapshot
                        {
                            X = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                            Y = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                            Z = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                            Dimension = (int)DirectorServerCaptureVarInt.ReadSigned(reader),
                            ClassName = ReadString(),
                            Data = ReadBytes()
                        });
                    into.Chunks.Add(chunk);
                    break;
                }
                default:
                    throw new InvalidDataException("Unknown server record tag " + tag + ".");
            }
        }
    }

    private static float FromAngle(ushort value)
    {
        double radians = value / 65536d * Math.PI * 2d;
        if (radians > Math.PI) radians -= Math.PI * 2d;
        return (float)radians;
    }
}

internal static class DirectorServerCaptureVarInt
{
    public static void WriteUnsigned(BinaryWriter writer, ulong value)
    {
        while (value >= 0x80)
        {
            writer.Write((byte)(value | 0x80));
            value >>= 7;
        }
        writer.Write((byte)value);
    }

    public static void WriteSigned(BinaryWriter writer, long value)
        => WriteUnsigned(writer, (ulong)((value << 1) ^ (value >> 63)));

    public static ulong ReadUnsigned(BinaryReader reader)
    {
        ulong result = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            byte b = reader.ReadByte();
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return result;
        }
        throw new InvalidDataException("Invalid varint.");
    }

    public static long ReadSigned(BinaryReader reader)
    {
        ulong value = ReadUnsigned(reader);
        return (long)(value >> 1) ^ -((long)value & 1);
    }
}
