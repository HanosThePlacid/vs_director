namespace VSDirector.Data;

public enum CameraFollowTargetType
{
    Player,
    Entity
}

public enum CameraFollowViewMode
{
    FirstPerson,
    ThirdPerson
}

public enum CameraFollowMotionMode
{
    Immediate,
    Smooth,
    Delayed
}

public enum CameraFollowAnchor
{
    Head,
    Body,
    /// <summary>Weapon shot: past the blade tip, off to the side, blade running across the frame to the face.</summary>
    WeaponTip,
    /// <summary>Weapon shot: on the blade's line, looking straight down it at the face.</summary>
    WeaponDownBlade,
    /// <summary>Weapon shot: below the blade, looking up along it at the face.</summary>
    WeaponLowHero,
    /// <summary>Weapon shot: low beside the weapon hand (no longer offered; kept so saved shots still load).</summary>
    WeaponHip,
    /// <summary>Weapon shot: camera bolted to the weapon; the weapon stays put on screen, the world moves.</summary>
    WeaponLocked,
    /// <summary>Weapon shot: bolted to the weapon, above it, looking down its top (gun sights).</summary>
    WeaponLockedTop
}

public static class CameraFollowAnchors
{
    public static bool IsWeapon(CameraFollowAnchor anchor) => anchor >= CameraFollowAnchor.WeaponTip;
}

/// <summary>
/// A named camera rig that derives its pose from a player or loaded entity.
/// Offsets are stored in target-local right/up/forward coordinates.
/// </summary>
public sealed class CameraFollowRig
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = new();

    public string Description { get; set; } = string.Empty;

    public CameraFollowTargetType TargetType { get; set; } = CameraFollowTargetType.Player;

    public string TargetPlayerUid { get; set; } = string.Empty;

    public long TargetEntityId { get; set; }

    public string TargetDisplayName { get; set; } = string.Empty;

    public CameraFollowViewMode ViewMode { get; set; } = CameraFollowViewMode.ThirdPerson;

    /// <summary>
    /// Requires the optional ClearView client mod when this rig is activated.
    /// </summary>
    public bool OpenClearView { get; set; }

    public CameraFollowMotionMode MotionMode { get; set; } = CameraFollowMotionMode.Smooth;

    public CameraFollowAnchor Anchor { get; set; } = CameraFollowAnchor.Head;

    public double OffsetX { get; set; }

    public double OffsetY { get; set; }

    public double OffsetZ { get; set; }

    public double Distance { get; set; } = CameraFollowMath.DefaultDistance;

    public double Height { get; set; } = CameraFollowMath.DefaultHeight;

    public double OrbitAngleDegrees { get; set; }

    public double OrbitSpeedDegreesPerSecond { get; set; }

    public double SmoothTimeSeconds { get; set; } = CameraFollowMath.DefaultSmoothTimeSeconds;

    public double DelaySeconds { get; set; } = CameraFollowMath.DefaultDelaySeconds;

    public float Fov { get; set; } = CameraFollowMath.DefaultFov;

    // WorldAligned and RollDegrees are only set at runtime from replay FollowEntity
    // keyframes. They are not saved, so camera library and preset package files keep
    // their current format.

    /// <summary>Orbit angle measured from world north instead of the target's facing.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WorldAligned { get; set; }

    /// <summary>Replay only: pull the camera in toward the target when terrain is in the way.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AvoidTerrain { get; set; }

    /// <summary>Replay only: blocks nearer than (target distance - margin) are not drawn. 0 = off.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double CutawayMargin { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool Trail { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool ShowBody { get; set; }

    /// <summary>Extra camera roll in degrees (Dutch angle).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public double RollDegrees { get; set; }

    /// <summary>
    /// Optional Alt+number quick-switch slot. Valid values are 1 through 10.
    /// </summary>
    public int? QuickSlot { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public DateTimeOffset ModifiedUtc { get; set; }

    public CameraFollowRig DeepClone()
    {
        return new CameraFollowRig
        {
            Id = Id,
            Name = Name,
            Tags = Tags is null ? new List<string>() : new List<string>(Tags),
            Description = Description,
            TargetType = TargetType,
            TargetPlayerUid = TargetPlayerUid,
            TargetEntityId = TargetEntityId,
            TargetDisplayName = TargetDisplayName,
            ViewMode = ViewMode,
            OpenClearView = OpenClearView,
            MotionMode = MotionMode,
            Anchor = Anchor,
            OffsetX = OffsetX,
            OffsetY = OffsetY,
            OffsetZ = OffsetZ,
            Distance = Distance,
            Height = Height,
            OrbitAngleDegrees = OrbitAngleDegrees,
            OrbitSpeedDegreesPerSecond = OrbitSpeedDegreesPerSecond,
            SmoothTimeSeconds = SmoothTimeSeconds,
            DelaySeconds = DelaySeconds,
            Fov = Fov,
            WorldAligned = WorldAligned,
            AvoidTerrain = AvoidTerrain,
            CutawayMargin = CutawayMargin,
            Trail = Trail,
            ShowBody = ShowBody,
            RollDegrees = RollDegrees,
            QuickSlot = QuickSlot,
            CreatedUtc = CreatedUtc,
            ModifiedUtc = ModifiedUtc
        };
    }
}
