using System.Text;

namespace VSDirector.Data;

/// <summary>
/// The Dead mod puts a corpse entity where a player died and hides the player's own body until
/// respawn. Replays show both unless the recorded flag is followed. It is saved with the entity
/// state about twice a second and can be 0.7 s late, so the start is taken from the player's own
/// corpse, and the recorded death pose decides when the body comes back.
/// </summary>
public sealed class DirectorReplayHiddenBody
{
    // Tree attribute layout: type byte (9 = bool), length-prefixed name, value.
    private static readonly byte[] Marker = [9, 14, .. Encoding.ASCII.GetBytes("deadBodyHidden")];

    private static readonly byte[] OwnerMarker = [5, 8, .. Encoding.ASCII.GetBytes("ownerUID")];
    private const double LongestFlagDelay = 2d, CorpseLoadSeconds = 0.25d, GearLeadSeconds = 0.2d;
    private const int CorpseLoadFrames = 3;

    private List<(double Corpse, double Flag)>? deaths;
    private double framesFor = double.NaN;
    private int frames;
    private double currentTime = double.NaN, nextTime = double.NaN;
    private bool current, next;

    public static bool ReadFlag(byte[]? state)
    {
        if (state is null) return false;
        int at = state.AsSpan().IndexOf(Marker);
        return at >= 0 && at + Marker.Length < state.Length && state[at + Marker.Length] != 0;
    }

    public static bool IsCorpse(DirectorReplayActorTrack actor)
        => actor.EntityCode.Contains("playercorpse", StringComparison.OrdinalIgnoreCase);

    /// <summary>The player a corpse belongs to, or an empty string.</summary>
    public static string OwnerOf(DirectorReplayActorTrack corpse)
    {
        byte[] state = corpse.InitialState is { Length: > 0 } first ? first
            : corpse.States.Count > 0 ? corpse.States[0].Data : [];
        int at = state.AsSpan().IndexOf(OwnerMarker);
        if (at < 0 || (at += OwnerMarker.Length) >= state.Length) return "";
        int length = state[at++]; // player ids are far below 128 bytes
        return length < 128 && at + length <= state.Length ? Encoding.UTF8.GetString(state, at, length) : "";
    }

    /// <summary>
    /// Call once per frame. KeepGear: the gear has moved to the corpse, but the body still shows,
    /// so it stays dressed until it is hidden.
    /// </summary>
    public (bool Hidden, bool KeepGear) Update(DirectorReplayActorTrack actor,
        IReadOnlyList<DirectorReplayActorTrack> actors, double timeSeconds)
    {
        if (string.IsNullOrWhiteSpace(actor.PlayerUid)) return default;
        deaths ??= FindDeaths(actor, actors);
        foreach (var (corpse, flag) in deaths)
        {
            if (timeSeconds < corpse - GearLeadSeconds || timeSeconds >= Math.Max(flag, corpse + CorpseLoadSeconds)) continue;
            if (timeSeconds < corpse)
            {
                framesFor = double.NaN;
                return (false, true);
            }
            if (framesFor != corpse) (framesFor, frames) = (corpse, 0);
            // The corpse needs a few frames until its model is drawn.
            bool hidden = ++frames >= CorpseLoadFrames || timeSeconds >= corpse + CorpseLoadSeconds;
            return (hidden, !hidden);
        }
        framesFor = double.NaN;
        return (IsHidden(actor, timeSeconds), false);
    }

    private static List<(double, double)> FindDeaths(DirectorReplayActorTrack actor, IReadOnlyList<DirectorReplayActorTrack> actors)
    {
        List<(double, double)> found = [];
        foreach (DirectorReplayActorTrack corpse in actors)
        {
            if (!IsCorpse(corpse) || corpse.Lifetimes.Count == 0 || OwnerOf(corpse) != actor.PlayerUid) continue;
            double start = corpse.Lifetimes[0].StartSeconds;
            int index = DirectorReplayTimeSearch.LowerBound(actor.States, start - 0.6d, static s => s.TimeSeconds);
            for (; index < actor.States.Count && actor.States[index].TimeSeconds <= start + LongestFlagDelay; index++)
            {
                if (!ReadFlag(actor.States[index].Data)) continue;
                found.Add((start, actor.States[index].TimeSeconds));
                break;
            }
        }
        return found;
    }

    public bool IsHidden(DirectorReplayActorTrack actor, double timeSeconds)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (string.IsNullOrWhiteSpace(actor.PlayerUid) || actor.States.Count == 0) return false;
        int after = DirectorReplayTimeSearch.UpperBound(actor.States, timeSeconds + 0.000001d, static s => s.TimeSeconds);
        bool now = after > 0 && Flag(actor.States[after - 1], ref currentTime, ref current);
        bool then = after < actor.States.Count ? Flag(actor.States[after], ref nextTime, ref next) : now;
        return now == then ? now : InDeathPose(actor, timeSeconds);
    }

    private static bool Flag(DirectorReplayActorState state, ref double readAt, ref bool flag)
    {
        if (readAt != state.TimeSeconds)
        {
            flag = ReadFlag(state.Data);
            readAt = state.TimeSeconds;
        }
        return flag;
    }

    private static bool InDeathPose(DirectorReplayActorTrack actor, double timeSeconds)
    {
        int index = DirectorReplayTimeSearch.UpperBound(actor.Samples, timeSeconds + 0.000001d, static s => s.TimeSeconds) - 1;
        return index >= 0 && actor.Samples[index].Animations?.Any(code => code is "die" or "deathprone") == true;
    }
}
