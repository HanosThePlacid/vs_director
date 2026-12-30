using VSDirector.Data;

/// <summary>Smoke, lights and other effects that a mod draws by itself.</summary>
internal static class ReplayModEffectChecks
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    private static DirectorReplayModEffect Effect(DirectorReplayModEffectKind kind, float life, float age = 0f, double x = 1, string owner = "", params float[] values)
        => new() { Kind = kind, LifeSeconds = life, AgeSeconds = age, X = x, Y = 100, Z = -3, Text = "ricochet:thing", Owner = owner, Values = values };

    private static List<DirectorReplayModEffect> At(DirectorReplayModEffectIndex index, DirectorReplayModEffectKind kind, double time)
    {
        List<DirectorReplayModEffect> found = new();
        index.ActiveAt(kind, time, found);
        return found;
    }

    public static void Run()
    {
        DirectorReplayDocument document = new() { DurationSeconds = 60 };
        document.ParticleEvents.Add(new() { TimeSeconds = 0, ProviderType = "Vintagestory.API.Common.Other", ProviderData = [1, 2] });
        document.ParticleEvents.Add(Effect(DirectorReplayModEffectKind.Smoke, 45, age: 10, values: [6, 45, 0.5f, 0]).ToEvent(0));
        document.ParticleEvents.Add(Effect(DirectorReplayModEffectKind.Puff, 2, values: [1, 2, 3]).ToEvent(5));
        document.ParticleEvents.Add(Effect(DirectorReplayModEffectKind.Flight, 3, x: 10, owner: "7", values: [0, 0, 0, 1, 0, 0]).ToEvent(8));
        document.ParticleEvents.Add(Effect(DirectorReplayModEffectKind.Bend, 1, x: 12, owner: "7", values: [0, 0, 0, 5, 0, 0]).ToEvent(8.1));
        // The next part of a split recording notes the same smoke again.
        document.ParticleEvents.Add(Effect(DirectorReplayModEffectKind.Smoke, 45, age: 30, values: [6, 45, 0.5f, 0]).ToEvent(20.1));
        document.ParticleEvents.Add(new() { TimeSeconds = 21, ProviderType = "vsdirector:effect/FromTheFuture", ProviderData = [9] });
        document.ParticleEvents.Add(new() { TimeSeconds = 21, ProviderType = "vsdirector:effect/Puff", ProviderData = [1, 0, 0] });

        DirectorReplayModEffectIndex index = DirectorReplayModEffectIndex.Build(DirectorReplayMath.Normalize(document));
        Check(!index.Rebuilt && index.Count == 3, $"expected 3 recorded effects, got {index.Count}");
        DirectorReplayModEffect smoke = At(index, DirectorReplayModEffectKind.Smoke, 30).Single();
        Check(smoke.StartSeconds == -10 && smoke.Text == "ricochet:thing" && smoke.Values[2] == 0.5f && smoke.Y == 100, "smoke lost its data");
        Check(At(index, DirectorReplayModEffectKind.Smoke, 36).Count == 0, "smoke outlived itself");
        Check(At(index, DirectorReplayModEffectKind.Puff, 4.9).Count == 0 && At(index, DirectorReplayModEffectKind.Puff, 5).Count == 1
            && At(index, DirectorReplayModEffectKind.Puff, 7).Count == 0, "puff shown at the wrong time");
        DirectorReplayModEffect flight = At(index, DirectorReplayModEffectKind.Flight, 8.5).Single();
        Check(flight.Values[0] == 2 && flight.Values[3] == 7 && flight.LifeSeconds == 1, "corrected flight path not used");
        List<DirectorReplayModEffect> started = new();
        index.StartedBetween(DirectorReplayModEffectKind.Puff, 4, 5, started);
        index.StartedBetween(DirectorReplayModEffectKind.Puff, 5, 6, started);
        Check(started.Count == 1, "an effect starts once");
    }

    public static void RunState()
    {
        DirectorReplayModEffect Rubble(float type, byte[] data) => new()
        {
            Kind = DirectorReplayModEffectKind.Rubble, LifeSeconds = 1, Owner = "4", Text = "7=game:rock-granite", Values = [type], Data = data
        };
        DirectorReplayDocument document = new() { DurationSeconds = 60 };
        document.ParticleEvents.Add(Rubble(DirectorReplayModEffectIndex.RubbleStart, [1, 2, 3]).ToEvent(5));
        document.ParticleEvents.Add(Rubble(DirectorReplayModEffectIndex.RubbleMove, [4]).ToEvent(5.05));
        // The same message from a second recorder of a merged recording.
        document.ParticleEvents.Add(Rubble(DirectorReplayModEffectIndex.RubbleStart, [1, 2, 3]).ToEvent(5.1));
        document.ParticleEvents.Add(Rubble(DirectorReplayModEffectIndex.RubbleEnd, [5, 6]).ToEvent(7));
        document.ParticleEvents.Add(Effect(DirectorReplayModEffectKind.Kick, 3).ToEvent(8));

        DirectorReplayModEffectIndex index = DirectorReplayModEffectIndex.Build(DirectorReplayMath.Normalize(document));
        IReadOnlyList<DirectorReplayModEffect> rubble = index.All(DirectorReplayModEffectKind.Rubble);
        Check(rubble.Count == 3, $"expected 3 rubble messages, got {rubble.Count}");
        Check(rubble[0].Data.SequenceEqual(new byte[] { 1, 2, 3 }) && rubble[2].Data.SequenceEqual(new byte[] { 5, 6 }) && rubble[0].Text == "7=game:rock-granite",
            "a message lost its data");
        Check(document.ParticleEvents.Count(DirectorReplayModEffect.IsState) == 4, "only what later moments build on is kept from trimming");
        DirectorReplayParticleEvent cut = Rubble(DirectorReplayModEffectIndex.RubbleStart, [1, 2, 3]).ToEvent(5);
        cut.ProviderData = cut.ProviderData![..^1];
        Check(DirectorReplayModEffect.FromEvent(cut) is null, "a cut message must not be used");
    }

    private static byte[] Particle(float quantity, double x, double y, double z, float velocityX, float life, float gravity, float minSize, float maxSize, int flags)
    {
        using MemoryStream stream = new();
        using BinaryWriter writer = new(stream);
        writer.Write(quantity); writer.Write(0f);
        writer.Write(x); writer.Write(y); writer.Write(z);
        for (int i = 0; i < 3; i++) writer.Write(0d);
        writer.Write(velocityX);
        for (int i = 0; i < 5; i++) writer.Write(0f);
        writer.Write(life); writer.Write(gravity); writer.Write(minSize); writer.Write(maxSize); writer.Write(0); writer.Write(flags);
        writer.Write(0L);
        return stream.ToArray();
    }

    public static void RunRebuild()
    {
        const string type = "Vintagestory.API.Common.SimpleParticleProperties, VintagestoryAPI";
        DirectorReplayDocument document = new() { DurationSeconds = 60 };
        document.ParticleEvents.Add(new() { TimeSeconds = 5.04, ProviderType = type, ProviderData = Particle(1, 110, 50, 0, 0, 0.05f, 0, 0.5f, 0.5f, 0) });
        document.ParticleEvents.Add(new() { TimeSeconds = 9, ProviderType = type, ProviderData = Particle(40, 299.7, 60.2, -0.3, -24, 0.7f, 0.6f, 0.15f, 0.35f, 200) });
        void Sound(double time, string name, double x, double y, float volume, float range)
            => document.SoundEvents.Add(new() { TimeSeconds = time, Location = "ricochet:sounds/" + name, X = x, Y = y, Volume = volume, Range = range });
        Sound(5, "vehicle/tank-cannon-1.ogg", 100, 50, 1, 400);
        Sound(9.9, "explosion/shell120-1.ogg", 300, 60, 1, 400);
        // 343 blocks away, so heard one second late.
        Sound(20, "explosion/launcher-2.ogg", 500, 60, (float)Math.Pow(1 - 343d / 400, 0.25), 400);
        Sound(30, "weapon/smoke-hiss.ogg", 5, 60, 1, 32);
        Sound(31, "weapon/lmg-sovereign-1.ogg", 5, 60, 1, 400);

        DirectorReplayModEffectIndex index = DirectorReplayModEffectIndex.Build(document);
        Check(index.Rebuilt, "an old recording is rebuilt");
        DirectorReplayModEffect shot = At(index, DirectorReplayModEffectKind.RebuiltShot, 5).Single();
        Check(shot.Values[2] > 0.99f && Math.Abs(shot.Values[3]) < 0.01f, "shot does not point along the shell's path");
        DirectorReplayModEffect burst = At(index, DirectorReplayModEffectKind.RebuiltBurst, 10).Single();
        Check(Math.Abs(burst.X - 300) < 0.01 && Math.Abs(burst.Y - 60) < 0.01 && burst.Values[0] == 6 && burst.Values[1] == 1, "impact differs from its sparks");
        DirectorReplayModEffect explosion = At(index, DirectorReplayModEffectKind.RebuiltExplosion, 19.5).Single();
        Check(Math.Abs(explosion.StartSeconds - 19) < 0.01, "explosion waits for its sound");
        Check(At(index, DirectorReplayModEffectKind.Smoke, 60).Count == 1, "smoke screen missing");
        Check(DirectorReplayModEffectIndex.Build(new DirectorReplayDocument()).Count == 0, "nothing to rebuild");
    }
}
