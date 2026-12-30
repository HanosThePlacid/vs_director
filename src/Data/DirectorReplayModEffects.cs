using System.Buffers.Binary;
using System.Text;

namespace VSDirector.Data;

public enum DirectorReplayModEffectKind
{
    /// <summary>One ball of smoke, fire or dust.</summary>
    Puff,
    /// <summary>Smoke screen of a smoke grenade.</summary>
    Smoke,
    Flare,
    /// <summary>Short light of a shot or explosion.</summary>
    Light,
    /// <summary>Ejected casing.</summary>
    Casing,
    BulletHole,
    /// <summary>Visible shell or grenade in the air.</summary>
    Flight,
    /// <summary>The server's corrected path of a flight that just started.</summary>
    Bend,
    /// <summary>Rebuilt for recordings made before effects were recorded: a big gun fires.</summary>
    RebuiltShot,
    /// <summary>Rebuilt: a grenade or small shell explodes.</summary>
    RebuiltExplosion,
    /// <summary>Rebuilt: an artillery shell hits the ground.</summary>
    RebuiltBurst,
    /// <summary>One network message about a collapsing building.</summary>
    Rubble,
    /// <summary>Light of burning ground or of a flamethrower (owner = shooter).</summary>
    Fire,
    /// <summary>Recoil of an emplaced gun.</summary>
    Kick,
    /// <summary>A pillbox machine gun turns to its target and fires.</summary>
    GunFire,
    Reload,
    /// <summary>Hands placing a satchel charge or pressing a detonator.</summary>
    Hands,
    /// <summary>Railway tracks, or a change to them.</summary>
    Tracks,
    /// <summary>Changed state of a vehicle: doors, lights, crane arm, cargo.</summary>
    Attributes,
    /// <summary>How a vehicle leans.</summary>
    Tilt,
    /// <summary>The recording has the engine and gun loops of all vehicles among its sounds.</summary>
    Loops
}

/// <summary>
/// An effect another mod (Ricochet) draws with its own renderer, so it never passes through
/// the game's particles. Stored as a particle event with a type of its own: no file format
/// change, and versions that don't know it skip it.
/// </summary>
public sealed class DirectorReplayModEffect
{
    private const string TypePrefix = "vsdirector:effect/";
    private const byte Version = 1;

    public DirectorReplayModEffectKind Kind { get; init; }
    /// <summary>When it began. Earlier than the recorded time if it was already there when recording started.</summary>
    public double StartSeconds { get; set; }
    /// <summary>How old it was when it was recorded.</summary>
    public float AgeSeconds { get; init; }
    public float LifeSeconds { get; set; }
    public double X { get; init; }
    public double Y { get; init; }
    public double Z { get; init; }
    public string Text { get; set; } = string.Empty;
    public string Owner { get; init; } = string.Empty;
    public float[] Values { get; set; } = [];
    public byte[] Data { get; init; } = [];

    public double EndSeconds => StartSeconds + LifeSeconds;

    public static bool IsEffect(DirectorReplayParticleEvent? particle)
        => particle?.ProviderType is { } type && type.StartsWith(TypePrefix, StringComparison.Ordinal);

    /// <summary>
    /// Later moments of the replay build on this one, so it has to stay even when its place is
    /// cut from the recording.
    /// </summary>
    public static bool IsState(DirectorReplayParticleEvent? particle)
        => IsEffect(particle) && particle!.ProviderType[TypePrefix.Length..] is nameof(DirectorReplayModEffectKind.Rubble)
            or nameof(DirectorReplayModEffectKind.Tracks) or nameof(DirectorReplayModEffectKind.Attributes)
            or nameof(DirectorReplayModEffectKind.Tilt) or nameof(DirectorReplayModEffectKind.Loops);

    public DirectorReplayParticleEvent ToEvent(double timeSeconds)
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Version);
            writer.Write(AgeSeconds);
            writer.Write(LifeSeconds);
            writer.Write(X);
            writer.Write(Y);
            writer.Write(Z);
            writer.Write(Text);
            writer.Write(Owner);
            writer.Write(Values.Length);
            foreach (float value in Values) writer.Write(value);
            // Added later: readers that don't know it stop before it.
            if (Data.Length > 0)
            {
                writer.Write(Data.Length);
                writer.Write(Data);
            }
        }
        return new DirectorReplayParticleEvent
        {
            TimeSeconds = timeSeconds,
            Kind = DirectorReplayParticleKind.Provider,
            ProviderType = TypePrefix + Kind,
            ProviderData = stream.ToArray(),
            // Lets the surface-only trim find and remove effects in hidden caves.
            MinX = X, MinY = Y, MinZ = Z, MaxX = X, MaxY = Y, MaxZ = Z
        };
    }

    public static DirectorReplayModEffect? FromEvent(DirectorReplayParticleEvent particle)
    {
        if (!IsEffect(particle) || particle.ProviderData is not { Length: > 0 } data
            || !Enum.TryParse(particle.ProviderType[TypePrefix.Length..], out DirectorReplayModEffectKind kind)
            || !Enum.IsDefined(kind)) return null;
        try
        {
            using BinaryReader reader = new(new MemoryStream(data, writable: false), Encoding.UTF8);
            if (reader.ReadByte() != Version) return null;
            float age = reader.ReadSingle(), life = reader.ReadSingle();
            double x = reader.ReadDouble(), y = reader.ReadDouble(), z = reader.ReadDouble();
            string text = reader.ReadString(), owner = reader.ReadString();
            int count = reader.ReadInt32();
            if (count < 0 || count > (data.Length - reader.BaseStream.Position) / sizeof(float)) return null;
            float[] values = new float[count];
            for (int i = 0; i < count; i++) values[i] = reader.ReadSingle();
            byte[] bytes = [];
            if (data.Length - reader.BaseStream.Position >= sizeof(int))
            {
                int size = reader.ReadInt32();
                if (size < 0 || size > data.Length - reader.BaseStream.Position) return null;
                bytes = reader.ReadBytes(size);
            }
            if (!float.IsFinite(age) || !float.IsFinite(life) || !double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) return null;
            return new DirectorReplayModEffect
            {
                Kind = kind, StartSeconds = particle.TimeSeconds - age, AgeSeconds = age, LifeSeconds = life,
                X = x, Y = y, Z = z, Text = text, Owner = owner, Values = values, Data = bytes
            };
        }
        catch (Exception exception) when (exception is IOException or FormatException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>All mod effects of a replay, in memory and searchable by time.</summary>
public sealed class DirectorReplayModEffectIndex
{
    private const double SpeedOfSound = 343d;
    /// <summary>First value of a <see cref="DirectorReplayModEffectKind.Rubble"/> effect.</summary>
    public const float RubbleStart = 0f, RubbleMove = 1f, RubbleSettle = 2f, RubbleEnd = 3f;
    private readonly (DirectorReplayModEffect[] Items, double LongestLife)[] kinds;

    private DirectorReplayModEffectIndex(List<DirectorReplayModEffect> effects, bool rebuilt)
    {
        Rebuilt = rebuilt;
        Count = effects.Count;
        kinds = Enum.GetValues<DirectorReplayModEffectKind>().Select(kind =>
        {
            DirectorReplayModEffect[] items = effects.Where(effect => effect.Kind == kind).OrderBy(effect => effect.StartSeconds).ToArray();
            return (items, items.Length == 0 ? 0d : items.Max(effect => (double)effect.LifeSeconds));
        }).ToArray();
    }

    /// <summary>The recording has no effects of its own; they were worked out from its sounds and sparks.</summary>
    public bool Rebuilt { get; }
    public int Count { get; }

    /// <summary>Adds the effects alive at <paramref name="time"/>.</summary>
    public void ActiveAt(DirectorReplayModEffectKind kind, double time, List<DirectorReplayModEffect> result)
    {
        (DirectorReplayModEffect[] items, double longest) = kinds[(int)kind];
        for (int i = FirstAfter(items, time - longest); i < items.Length && items[i].StartSeconds <= time; i++)
            if (time < items[i].EndSeconds) result.Add(items[i]);
    }

    /// <summary>Adds the effects that start after <paramref name="from"/>, up to and including <paramref name="to"/>.</summary>
    public void StartedBetween(DirectorReplayModEffectKind kind, double from, double to, List<DirectorReplayModEffect> result)
    {
        DirectorReplayModEffect[] items = kinds[(int)kind].Items;
        for (int i = FirstAfter(items, from); i < items.Length && items[i].StartSeconds <= to; i++) result.Add(items[i]);
    }

    public IReadOnlyList<DirectorReplayModEffect> All(DirectorReplayModEffectKind kind) => kinds[(int)kind].Items;

    /// <summary>Adds the newest <paramref name="maximum"/> effects that started by <paramref name="time"/>, oldest first.</summary>
    public void LastUntil(DirectorReplayModEffectKind kind, double time, int maximum, List<DirectorReplayModEffect> result)
    {
        DirectorReplayModEffect[] items = kinds[(int)kind].Items;
        int end = FirstAfter(items, time);
        for (int i = Math.Max(0, end - maximum); i < end; i++) result.Add(items[i]);
    }

    private static int FirstAfter(DirectorReplayModEffect[] items, double time)
    {
        int low = 0, high = items.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (items[middle].StartSeconds <= time) low = middle + 1; else high = middle;
        }
        return low;
    }

    public static DirectorReplayModEffectIndex Build(DirectorReplayDocument document, CancellationToken cancellationToken = default)
    {
        List<DirectorReplayModEffect> effects = new();
        List<DirectorReplayModEffect> impacts = new();
        List<(double Time, double X, double Y, double Z)> trail = new();
        foreach (DirectorReplayParticleEvent particle in document.ParticleEvents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (particle is null) continue;
            if (DirectorReplayModEffect.FromEvent(particle) is { } effect) effects.Add(effect);
            else if (effects.Count == 0) ReadOldParticle(particle, impacts, trail);
        }
        return effects.Count > 0
            ? new(Clean(effects), rebuilt: false)
            : new(Rebuild(document, impacts, trail, cancellationToken), rebuilt: true);
    }

    private static List<DirectorReplayModEffect> Clean(List<DirectorReplayModEffect> effects)
    {
        List<DirectorReplayModEffect> result = new(effects.Count);
        Dictionary<(DirectorReplayModEffectKind, double, double, double), List<DirectorReplayModEffect>> seen = new();
        Dictionary<string, DirectorReplayModEffect> flights = new();
        foreach (DirectorReplayModEffect effect in effects)
        {
            if (effect.Kind == DirectorReplayModEffectKind.Bend)
            {
                if (flights.TryGetValue(effect.Owner, out DirectorReplayModEffect? flight)
                    && Math.Abs(effect.StartSeconds - flight.StartSeconds) < 1d)
                {
                    // The path is stored relative to the flight's own position.
                    float dx = (float)(effect.X - flight.X), dy = (float)(effect.Y - flight.Y), dz = (float)(effect.Z - flight.Z);
                    float[] path = (float[])effect.Values.Clone();
                    for (int i = 0; i + 2 < path.Length; i += 3) { path[i] += dx; path[i + 1] += dy; path[i + 2] += dz; }
                    flight.Values = path;
                    flight.LifeSeconds = effect.LifeSeconds;
                }
                continue;
            }
            // A recording split in parts notes again what is still in the air at each part's start.
            var place = (effect.Kind, effect.X, effect.Y, effect.Z);
            if (!seen.TryGetValue(place, out List<DirectorReplayModEffect>? same)) seen[place] = same = new();
            // A merged recording has every message of a collapse once per recorder.
            bool message = effect.Kind == DirectorReplayModEffectKind.Rubble && effect.Values is not [RubbleMove, ..];
            if ((message || effect.AgeSeconds > 0.2f) && same.Any(other => Math.Abs(other.StartSeconds - effect.StartSeconds) < 0.5d
                && other.Values.AsSpan().SequenceEqual(effect.Values) && other.Data.AsSpan().SequenceEqual(effect.Data))) continue;
            same.Add(effect);
            if (effect.Kind == DirectorReplayModEffectKind.Flight && effect.Owner.Length > 0) flights[effect.Owner] = effect;
            result.Add(effect);
        }
        return result;
    }

    /// <summary>Finds shell impacts and the smoke trail of flying shells among recorded game particles.</summary>
    private static void ReadOldParticle(
        DirectorReplayParticleEvent particle,
        List<DirectorReplayModEffect> impacts,
        List<(double Time, double X, double Y, double Z)> trail)
    {
        if (particle.Kind != DirectorReplayParticleKind.Provider || particle.ProviderData is not { Length: >= 104 } data
            || !particle.ProviderType.StartsWith("Vintagestory.API.Common.SimpleParticleProperties", StringComparison.Ordinal)) return;
        float F(int offset) => BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(offset));
        double D(int offset) => BinaryPrimitives.ReadDoubleLittleEndian(data.AsSpan(offset));
        static bool Near(float a, float b) => Math.Abs(a - b) < 0.0005f;
        float life = F(80), gravity = F(84), minSize = F(88), maxSize = F(92);
        if (Near(life, 0.7f) && Near(gravity, 0.6f) && Near(minSize, 0.15f) && Near(maxSize, 0.35f)
            && BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(100)) == 200)
        {
            float radius = F(56) / -4f, scale = F(0) / 40f;
            if (radius is > 0.5f and < 40f && scale is > 0.05f and < 10f)
                impacts.Add(Make(DirectorReplayModEffectKind.RebuiltBurst, particle.TimeSeconds,
                    D(8) + 0.3, D(16) - 0.2, D(24) + 0.3, radius, scale));
        }
        else if (Near(life, 0.05f) && gravity == 0f && Near(minSize, 0.5f) && Near(maxSize, 0.5f) && F(0) == 1f)
        {
            trail.Add((particle.TimeSeconds, D(8), D(16), D(24)));
        }
    }

    private static DirectorReplayModEffect Make(DirectorReplayModEffectKind kind, double time, double x, double y, double z, params float[] values)
        => new() { Kind = kind, StartSeconds = time, LifeSeconds = 25f, X = x, Y = y, Z = z, Values = values };

    private static List<DirectorReplayModEffect> Rebuild(
        DirectorReplayDocument document,
        List<DirectorReplayModEffect> impacts,
        List<(double Time, double X, double Y, double Z)> trail,
        CancellationToken cancellationToken)
    {
        List<DirectorReplayModEffect> result = new(impacts);
        void Light(double time, double x, double y, double z, float brightness)
            => result.Add(new() { Kind = DirectorReplayModEffectKind.Light, StartSeconds = time, LifeSeconds = 0.12f, X = x, Y = y, Z = z, Values = [brightness] });
        foreach (DirectorReplayModEffect impact in impacts)
            Light(impact.StartSeconds, impact.X, impact.Y + 1d, impact.Z, Math.Min(32f, 32f * impact.Values[1]));
        foreach (DirectorReplaySoundEvent sound in document.SoundEvents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sound is null || sound.Action != DirectorReplaySoundAction.Play || sound.RelativePosition || sound.PlaybackPosition > 0.3f
                || !sound.Location.StartsWith("ricochet:sounds/", StringComparison.Ordinal)) continue;
            string name = sound.Location["ricochet:sounds/".Length..];
            if (name.StartsWith("weapon/smoke-hiss", StringComparison.Ordinal))
            {
                // Values as the mod's smoke grenades have them; the wind was not recorded.
                result.Add(new() { Kind = DirectorReplayModEffectKind.Smoke, StartSeconds = sound.TimeSeconds, LifeSeconds = 45f,
                    X = sound.X, Y = sound.Y, Z = sound.Z, Values = [6f, 45f, 0f, 0f] });
                continue;
            }
            (DirectorReplayModEffectKind Kind, float First, float Second)? found = name switch
            {
                _ when name.StartsWith("vehicle/tank-cannon", StringComparison.Ordinal) => (DirectorReplayModEffectKind.RebuiltShot, 0.7f, 0f),
                _ when name.StartsWith("artillery/fire-heavy", StringComparison.Ordinal) => (DirectorReplayModEffectKind.RebuiltShot, 2f, 2f),
                _ when name.StartsWith("artillery/fire-mortar", StringComparison.Ordinal) => (DirectorReplayModEffectKind.RebuiltShot, 0.35f, 0.15f),
                _ when name.StartsWith("artillery/fire-", StringComparison.Ordinal) => (DirectorReplayModEffectKind.RebuiltShot, 1f, 1f),
                _ when name.StartsWith("explosion/shell150", StringComparison.Ordinal) => (DirectorReplayModEffectKind.RebuiltBurst, 8f, 1.6f),
                _ when name.StartsWith("explosion/shell120", StringComparison.Ordinal) => (DirectorReplayModEffectKind.RebuiltBurst, 6.2f, 1f),
                _ when name.StartsWith("explosion/mine", StringComparison.Ordinal) => (DirectorReplayModEffectKind.RebuiltBurst, 5f, 0.8f),
                _ when name.StartsWith("mine/proximity-burst", StringComparison.Ordinal) => (DirectorReplayModEffectKind.RebuiltExplosion, 2.5f, 0f),
                _ when name.StartsWith("explosion/", StringComparison.Ordinal) => (DirectorReplayModEffectKind.RebuiltExplosion, 4.2f, 0f),
                _ => null
            };
            if (found is not { } effect) continue;
            // The mod starts the sound as late as it takes to reach the listener, and its volume tells how far that was.
            double distance = sound.Range * (1d - Math.Pow(Math.Clamp(sound.Volume, 0f, 1f), 4d));
            double time = Math.Max(0d, sound.TimeSeconds - Math.Clamp(distance, 0d, sound.Range) / SpeedOfSound);
            if (effect.Kind != DirectorReplayModEffectKind.RebuiltShot)
            {
                if (impacts.Any(impact => Math.Abs(impact.StartSeconds - time) < 1.5d
                    && Math.Abs(impact.X - sound.X) + Math.Abs(impact.Y - sound.Y) + Math.Abs(impact.Z - sound.Z) < 4d)) continue;
                result.Add(Make(effect.Kind, time, sound.X, sound.Y, sound.Z, effect.First, effect.Second));
                continue;
            }
            (float dx, float dy, float dz) = ShotDirection(trail, time, sound.X, sound.Y, sound.Z);
            result.Add(Make(effect.Kind, time, sound.X, sound.Y, sound.Z, effect.First, effect.Second, dx, dy, dz));
            Light(time, sound.X, sound.Y, sound.Z, Math.Min(32f, 28f * effect.First));
        }
        return result;
    }

    /// <summary>Direction to the first bit of the shell's trail, or up when no shell was seen.</summary>
    private static (float X, float Y, float Z) ShotDirection(
        List<(double Time, double X, double Y, double Z)> trail, double time, double x, double y, double z)
    {
        int low = 0, high = trail.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (trail[middle].Time < time - 0.1d) low = middle + 1; else high = middle;
        }
        (double Distance, double X, double Y, double Z) best = (60d, 0d, 1d, 0d);
        for (int i = low; i < trail.Count && trail[i].Time <= time + 0.5d; i++)
        {
            double dx = trail[i].X - x, dy = trail[i].Y - y, dz = trail[i].Z - z;
            double distance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            if (distance > 1d && distance < best.Distance) best = (distance, dx / distance, dy / distance, dz / distance);
        }
        return ((float)best.X, (float)best.Y, (float)best.Z);
    }
}
