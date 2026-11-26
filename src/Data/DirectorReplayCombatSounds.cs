namespace VSDirector.Data;

/// <summary>
/// Damage and death sounds are played from the server's hurt event, which a client
/// recording never sees for other players, so takes of PvP (vanilla, Combat Overhaul,
/// Aegis Combat, Downed) have hit flashes but no "you hit them" sound. Every hit still
/// shows up as the recorded "hurt" animation, and every death as "die"/"deathprone",
/// so the sound can be put back from those, at the moment and place it happened.
/// Sounds that were recorded are kept and never doubled.
/// </summary>
public static class DirectorReplayCombatSounds
{
    private const double DimensionSizeInBlocks = 32768d;
    private const double DuplicateSeconds = 0.35d;
    private const double DuplicateBlocks = 4d;

    /// <param name="resolve">Sound locations for an actor's "hurt" or "death" sound, or null.</param>
    /// <returns>How many sounds were added.</returns>
    public static int Apply(
        DirectorReplayDocument document,
        Func<DirectorReplayActorTrack, string, IReadOnlyList<string>?> resolve,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(resolve);
        DirectorReplayList<DirectorReplaySoundEvent> sounds = document.SoundEvents ?? new();

        var recorded = new List<(double Time, double X, double Y, double Z, bool Death)>();
        foreach (DirectorReplaySoundEvent sound in sounds)
        {
            if (sound is null || sound.Action != DirectorReplaySoundAction.Play) continue;
            bool death = IsDeathSound(sound.Location);
            if (death || IsHurtSound(sound.Location))
            {
                recorded.Add((sound.TimeSeconds, sound.X, sound.Y, sound.Z, death));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();

        var added = new List<DirectorReplaySoundEvent>();
        foreach (DirectorReplayActorTrack actor in document.Actors ?? new())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (actor?.Samples is not { Count: > 1 } samples
                || actor.EntityCode.Contains("corpse", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            IReadOnlyList<string>? hurtSounds = null, deathSounds = null;
            bool hurtResolved = false, deathResolved = false;
            // An actor first seen already hurt or dead was not hit at that moment.
            bool wasHurt = IsHurt(samples[0]);
            bool wasDying = IsDying(samples[0]);
            for (int index = 1; index < samples.Count; index++)
            {
                DirectorReplayActorSample sample = samples[index];
                bool hurt = IsHurt(sample);
                bool dying = IsDying(sample);
                if (dying && !wasDying)
                {
                    if (!deathResolved) { deathSounds = resolve(actor, "death"); deathResolved = true; }
                    Add(sample, deathSounds, death: true, index);
                }
                else if (hurt && !wasHurt)
                {
                    if (!hurtResolved) { hurtSounds = resolve(actor, "hurt"); hurtResolved = true; }
                    Add(sample, hurtSounds, death: false, index);
                }
                wasHurt = hurt;
                wasDying = dying;
            }

            void Add(DirectorReplayActorSample at, IReadOnlyList<string>? choices, bool death, int index)
            {
                if (choices is not { Count: > 0 }) return;
                double x = at.X, y = at.Y + at.Dimension * DimensionSizeInBlocks + 1d, z = at.Z;
                foreach (var item in recorded)
                {
                    if (item.Death == death
                        && Math.Abs(item.Time - at.TimeSeconds) < DuplicateSeconds
                        && (item.X - x) * (item.X - x) + (item.Y - y) * (item.Y - y) + (item.Z - z) * (item.Z - z)
                            < DuplicateBlocks * DuplicateBlocks)
                    {
                        return;
                    }
                }
                uint hash = (uint)HashCode.Combine(actor.ActorKey, index);
                added.Add(new DirectorReplaySoundEvent
                {
                    TimeSeconds = at.TimeSeconds,
                    Location = choices[(int)(hash % (uint)choices.Count)],
                    InstanceId = 0L,
                    Action = DirectorReplaySoundAction.Play,
                    X = x,
                    Y = y,
                    Z = z,
                    RelativePosition = false,
                    ShouldLoop = false,
                    Volume = death ? 1f : 0.85f,
                    Pitch = 0.94f + (hash >> 8) % 13 / 100f,
                    Range = 24f,
                    ReferenceDistance = 3f,
                    SoundType = 0
                });
            }
        }

        if (added.Count == 0) return 0;
        added.Sort((left, right) => left.TimeSeconds.CompareTo(right.TimeSeconds));
        document.SoundEvents = sounds.MergeSorted(added, static sound => sound.TimeSeconds);
        return added.Count;
    }

    private static bool IsHurtSound(string location)
        => location.Contains("hurt", StringComparison.OrdinalIgnoreCase);

    private static bool IsDeathSound(string location)
        => location.Contains("/death", StringComparison.OrdinalIgnoreCase)
            || location.Contains("/die", StringComparison.OrdinalIgnoreCase);

    private static bool IsHurt(DirectorReplayActorSample sample)
        => sample.Animations?.Any(animation => animation.Equals("hurt", StringComparison.OrdinalIgnoreCase)) == true;

    private static bool IsDying(DirectorReplayActorSample sample)
        => sample.Animations?.Any(animation => animation.StartsWith("die", StringComparison.OrdinalIgnoreCase)
            || animation.Equals("dead", StringComparison.OrdinalIgnoreCase)
            || animation.Equals("deathprone", StringComparison.OrdinalIgnoreCase)) == true;
}
