using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace VSDirector.Runtime;

internal static class DirectorSoundSpatialPolicy
{
    internal static bool KeepListenerRelative(EnumSoundType type)
        => type is EnumSoundType.Music
            or EnumSoundType.MusicGlitchunaffected
            or EnumSoundType.Ambient
            or EnumSoundType.AmbientGlitchunaffected
            or EnumSoundType.Weather;

    /// <summary>
    /// Vanilla music tracks (SystemMusicEngine) are loaded with RelativePosition false and
    /// Position (0,0,0): not a world position, they play at the listener. Treat them as
    /// listener-relative or they get muted/faded by distance to the world origin.
    /// </summary>
    internal static bool PlaysAtListener(bool relativePosition, Vintagestory.API.MathTools.Vec3f? position, EnumSoundType type)
        => KeepListenerRelative(type)
            && (relativePosition || position is null || (position.X == 0f && position.Y == 0f && position.Z == 0f));

    internal static bool AnchorRelativeSoundToWorld(bool relativePosition, EnumSoundType type)
        => relativePosition && !KeepListenerRelative(type);

    internal static bool SuppressObserverRelativeSound(
        bool relativePosition,
        EnumSoundType type,
        bool followingNonLocalTarget)
        => followingNonLocalTarget
            && relativePosition
            && !KeepListenerRelative(type);
}
