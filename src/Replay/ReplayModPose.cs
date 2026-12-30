using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using VSDirector.Data;

namespace VSDirector.Replay;

/// <summary>
/// A mod's animation manager can adjust the finished pose on every drawn frame (Ricochet lifts
/// each wheel by its suspension travel). Vanilla recalculates the pose first; a replay does not
/// on every frame, and never while paused, so those adjustments piled up and the wheels climbed
/// into the sky. This keeps the clean pose and puts it back before each drawn frame.
/// </summary>
internal sealed class ReplayModPose
{
    private AnimatorBase? animator;
    private float[]? clean;

    /// <summary>Call right after the replay calculated a pose. Also applies the mod's part to it.</summary>
    internal void Capture(IAnimationManager manager)
    {
        if (manager is not AnimationManager || manager.GetType().Assembly == typeof(AnimationManager).Assembly
            || manager.Animator is not AnimatorBase { TransformationMatrices: { } matrices } current)
        {
            animator = null;
            return;
        }
        animator = current;
        if (clean?.Length != matrices.Length) clean = new float[matrices.Length];
        Array.Copy(matrices, clean, matrices.Length);
        // The vanilla part is skipped for replay actors and the pose is reset first, so running
        // this again when the entity is drawn gives the same result.
        try
        {
            manager.OnClientFrame(0f);
        }
        catch
        {
            // The mod's own frame code failed: show the recorded pose without its adjustment.
            Array.Copy(clean, matrices, matrices.Length);
        }
    }

    internal void Reset(IAnimationManager? manager)
    {
        if (animator is null || clean is null || !ReferenceEquals(manager?.Animator, animator)
            || animator.TransformationMatrices is not { } matrices || matrices.Length != clean.Length) return;
        Array.Copy(clean, matrices, clean.Length);
    }
}

/// <summary>
/// Vehicles and guns keep their live state (barrel spin, aim, doors, lights, crane arm, cargo) in
/// synced entity attributes. The full recorded state is never re-applied to entities with seats,
/// so these are copied over as the replay plays.
/// </summary>
internal sealed class ReplayModEntityState
{
    private const string Prefix = "ricochet";
    /// <summary>These name another entity, which has another id in the replay.</summary>
    private static readonly HashSet<string> Links =
        ["ricochetChainedTo", "ricochetCraneHooked", "ricochetPalletHook", "ricochetRecoveryCrane", "ricochetChainCarried"];
    private const string SatchelSpot = "ricochetSatchelSpot";
    private DirectorReplayActorState? applied;
    private bool? supported;
    private bool failed;

    internal static bool IsReplayed(string key)
        => key.StartsWith(Prefix, StringComparison.Ordinal);

    internal static bool IsModEntity(Entity entity)
        => entity.GetType().FullName?.StartsWith("Ricochet.", StringComparison.Ordinal) == true;

    /// <summary>Of players only replay copies are touched, never a live player the replay borrows.</summary>
    internal void Apply(
        Entity entity,
        DirectorReplayActorTrack track,
        double time,
        ILogger logger,
        bool ghost = true,
        global::System.Func<long, long?>? replayId = null)
    {
        supported ??= IsModEntity(entity) || (ghost && entity is EntityPlayer);
        if (supported != true || failed) return;
        try
        {
            DirectorReplayActorState? state = DirectorReplayMath.FindActorState(track, time);
            if (state is null || ReferenceEquals(state, applied) || applied?.TimeSeconds == state.TimeSeconds) return;
            applied = state;
            // The entity id comes first, then the synced attributes.
            if (state.Data.Length <= sizeof(long)) return;
            Copy(TreeAttribute.CreateFromBytes(state.Data[sizeof(long)..]), entity.WatchedAttributes, replayId);
        }
        catch (Exception exception)
        {
            failed = true;
            logger.Warning("VS Director: recorded state of {0} could not be read: {1}", entity.Code, exception.Message);
        }
    }

    internal static void StopSpinning(Entity entity)
    {
        foreach (string key in entity.WatchedAttributes.Keys.Where(k => IsReplayed(k) && k.EndsWith("Spin", StringComparison.Ordinal)).ToArray())
            entity.WatchedAttributes.RemoveAttribute(key);
    }

    internal static void Copy(TreeAttribute recorded, SyncedTreeAttribute target, global::System.Func<long, long?>? replayId = null)
    {
        foreach (string key in target.Keys.Where(IsReplayed).ToArray())
            if (!recorded.HasAttribute(key)) Remove(target, key);
        Merge(recorded, target, replayId);
    }

    /// <summary>Applies recorded changes; what they don't mention stays.</summary>
    internal static void Merge(TreeAttribute recorded, SyncedTreeAttribute target, global::System.Func<long, long?>? replayId)
    {
        foreach (var (key, value) in recorded)
        {
            if (!IsReplayed(key) || value is null) continue;
            IAttribute next = Relink(key, value, replayId);
            if (target[key] is { } old && Same(old, next)) continue;
            target[key] = ReferenceEquals(next, value) ? value.Clone() : next;
            target.MarkPathDirty(key);
        }
    }

    internal static void Remove(SyncedTreeAttribute target, string key)
    {
        if (!IsReplayed(key) || !target.HasAttribute(key)) return;
        target.RemoveAttribute(key);
        target.MarkPathDirty(key);
    }

    internal static bool Same(IAttribute a, IAttribute b)
        => a.GetType() == b.GetType() && (a is BoolAttribute or IntAttribute or LongAttribute or FloatAttribute or DoubleAttribute or StringAttribute
            ? Equals(a.GetValue(), b.GetValue())
            : Bytes(a).AsSpan().SequenceEqual(Bytes(b)));

    private static byte[] Bytes(IAttribute value)
    {
        using MemoryStream stream = new();
        using (BinaryWriter writer = new(stream)) value.ToBytes(writer);
        return stream.ToArray();
    }

    private static IAttribute Relink(string key, IAttribute value, global::System.Func<long, long?>? replayId)
    {
        if (replayId is null) return value;
        if (Links.Contains(key) && value is LongAttribute { value: not 0L } link) return new LongAttribute(replayId(link.value) ?? 0L);
        if (key == SatchelSpot && value is TreeAttribute spot && spot.GetLong("host") is var host and not 0L && replayId(host) is long shown)
        {
            ITreeAttribute copy = spot.Clone();
            copy.SetLong("host", shown);
            return (IAttribute)copy;
        }
        return value;
    }
}
