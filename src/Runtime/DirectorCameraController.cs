using VSDirector.Compatibility;
using System;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VSDirector.Data;
using VSDirector.Replay;
using DirectorKeyframe = VSDirector.Data.CameraKeyframe;

namespace VSDirector.Runtime;

internal sealed class DirectorCameraController : IDisposable
{
    private const double RadiansPerDegree = Math.PI / 180d;
    private const double DegreesPerRadian = 180d / Math.PI;
    private const double MinNativePitchDegrees = 90.86d;
    private const double MaxNativePitchDegrees = 269.14d;
    private const double FollowTargetLostTimeoutSeconds = 5d;
    private static readonly FieldInfo? TargetCameraDistanceField = AccessTools.Field(typeof(PlayerCamera), "targetCameraDistance");
    private static readonly PropertyInfo? MountedOnProperty = typeof(EntityAgent).GetProperty(
        nameof(EntityAgent.MountedOn),
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly MethodInfo? MountedOnSetter = MountedOnProperty?.GetSetMethod(nonPublic: true);

    private readonly ICoreClientAPI capi;
    private readonly ClientMain game;
    private readonly DirectorConfig config;
    private readonly Func<bool> canUseFreeCamera;

    private CameraPreset? activeCamera;
    private PathPlayback? activePath;
    private SequencePlayback? activeSequence;
    private FollowPlayback? activeFollow;
    private SavedCameraState? savedState;
    private Entity? hiddenFollowEntity;
    private bool hiddenFollowEntityWasRendered;
    private bool pathCompletionPending;
    private bool sequenceCompletionPending;
    private bool followTargetLostPending;
    private bool freeCameraActive;
    private bool guiPointerCameraInput;
    private ReplayFollowExportState? replayFollowExportState;
    private ReplayFollowExportState? replayFollowPreviewState;
    private bool guiOverride;
    private bool workspaceInputOverride;
    private bool? guiOverrideSavedOverlay;
    private bool externalInputLocked;
    private bool? externalSavedAllowCameraControl;
    private bool? externalSavedAllowCharacterControl;
    private CameraPreset? preparedCameraPose;
    internal System.Func<CameraPreset, CameraPreset>? LivePoseTransform { get; set; }
    private bool replayElementClearViewEnabled;
    private Entity? replayElementClearViewTarget;
    private bool disposed;

    public bool IsActive => activeCamera != null;

    public bool ShouldLockPlayerInput => externalInputLocked || (IsActive && (config.LockPlayerInput || DirectorCreationRuntime.Current?.Enabled == true));

    public string? ActiveCameraName => activeFollow?.Rig.Name ?? activePath?.Path.Name ?? activeCamera?.Name;

    public Guid? ActiveCameraId => activePath is null && activeFollow is null ? activeCamera?.Id : null;

    internal bool UpdateActiveCamera(CameraPreset camera)
    {
        if (disposed || freeCameraActive || activePath is not null || activeSequence is not null
            || activeFollow is not null || activeCamera?.Id != camera.Id
            || !double.IsFinite(camera.X) || !double.IsFinite(camera.Y) || !double.IsFinite(camera.Z)
            || !float.IsFinite(camera.Yaw) || !float.IsFinite(camera.Pitch) || !float.IsFinite(camera.Roll)
            || !float.IsFinite(camera.Fov) || camera.Fov < 10 || camera.Fov > 170) return false;
        // The next render frame consumes this pose without reactivating or resetting camera control.
        activeCamera = camera.DeepClone();
        return true;
    }

    public Guid? ActivePathId => activePath?.Path.Id;

    public Guid? ActiveSequenceId => activeSequence?.Sequence.Id;

    public Guid? ActiveFollowRigId => activeFollow?.Rig.Id;

    public bool IsPlayingPath => activePath != null;

    public bool IsFollowing => activeFollow != null;

    // Clear View only needs to be bridged for follow rigs that explicitly opt in.
    internal bool IsClearViewFollowEnabled
        => activeFollow?.Rig.OpenClearView == true || replayElementClearViewEnabled;

    internal bool IsFollowingNonLocalTarget
        => activeFollow is { } follow
            && capi.World.Player?.Entity is EntityPlayer localPlayer
            && follow.LastTargetEntityId != localPlayer.EntityId;

    public bool IsFreeCamera => freeCameraActive;

    internal bool ZoomFreeCamera(double delta, CreationVector? target)
    {
        if (disposed || !freeCameraActive || activeCamera is not { } camera || externalInputLocked
            || !double.IsFinite(delta) || delta == 0) return false;
        var forward = EntityPos.GetViewVector(DegreesToRadians(camera.Pitch), DegreesToRadians(camera.Yaw));
        double x = forward.X, y = forward.Y, z = forward.Z;
        double distance = Math.Max(.25, config.ReplayFreeCameraSpeed * .1) * delta;
        if (target is { } point && point.Finite())
        {
            x = point.X - camera.X; y = point.Y - camera.Y; z = point.Z - camera.Z;
            double length = Math.Sqrt(x*x + y*y + z*z);
            if (length < .000001) return false;
            double next = Math.Max(.25, length * Math.Exp(-Math.Clamp(delta, -10, 10) * .15));
            if (delta > 0 && length <= .25) return false;
            distance = length - next; x /= length; y /= length; z /= length;
        }
        // Move the editor camera only; keep its orientation, FOV and free-look
        // input state. Never reactivate a shooting camera or scale the actor.
        if (RestrictUnderground?.Invoke() == true
            && InsideSolid(camera.X + x * distance, camera.Y + y * distance, camera.Z + z * distance)) return false;
        activeCamera = camera.DeepClone();
        activeCamera.X += x * distance; activeCamera.Y += y * distance; activeCamera.Z += z * distance;
        preparedCameraPose = null;
        return true;
    }
    internal bool OrbitFreeCamera(CreationVector target, float dx, float dy)
    {
        if (disposed || !freeCameraActive || activeCamera is not { } camera || externalInputLocked
            || !target.Finite() || !float.IsFinite(dx) || !float.IsFinite(dy) || dx == 0 && dy == 0) return false;
        double x = target.X-camera.X, y = target.Y-camera.Y, z = target.Z-camera.Z;
        double radius = Math.Sqrt(x*x+y*y+z*z);
        if (radius < .001) return false;
        double yaw = Math.Atan2(x,z) * DegreesPerRadian - dx * .4;
        double pitch = Math.Clamp(180 - Math.Asin(Math.Clamp(y/radius,-1,1))*DegreesPerRadian + dy*.4, MinNativePitchDegrees, MaxNativePitchDegrees);
        var forward = EntityPos.GetViewVector(DegreesToRadians((float)pitch), DegreesToRadians((float)yaw));
        if (RestrictUnderground?.Invoke() == true
            && InsideSolid(target.X-forward.X*radius, target.Y-forward.Y*radius, target.Z-forward.Z*radius)) return false;
        activeCamera = camera.DeepClone(); activeCamera.Yaw = (float)CameraFollowMath.NormalizeDegrees(yaw);
        activeCamera.Pitch = (float)pitch; activeCamera.Roll = 0;
        activeCamera.X = target.X-forward.X*radius; activeCamera.Y = target.Y-forward.Y*radius; activeCamera.Z = target.Z-forward.Z*radius;
        preparedCameraPose = null; return true;
    }

    internal bool UsesDetachedThirdPersonRendering(long entityId)
    {
        EntityPlayer? local = capi.World.Player?.Entity as EntityPlayer;
        return IsActive
            && local is not null
            && local.EntityId == entityId
            && !IsFirstPersonFollowTarget(local)
            && DirectorReplayRuntime.Manager?.IsLiveEntitySuppressed(local) != true;
    }

    public double ActivePathTimeSeconds => activePath?.CurrentTimeSeconds ?? 0d;

    public int ActiveSequenceShotIndex => activeSequence?.CurrentShotIndex ?? -1;

    public string? ActiveSequenceName => activeSequence?.Sequence.Name;

    public string? ActiveFollowTargetName => activeFollow?.Rig.TargetDisplayName;

    public string? ActiveFollowTargetPlayerUid => activeFollow?.Rig.TargetType == CameraFollowTargetType.Player
        ? activeFollow.Rig.TargetPlayerUid
        : null;

    public long? ActiveFollowTargetEntityId => activeFollow is { } follow
        ? ResolveFollowTarget(follow)?.EntityId ?? follow.Rig.TargetEntityId
        : null;

    public double ActiveFollowDistance => activeFollow?.Rig.Distance ?? 0d;

    public double ActiveFollowOrbitAngleDegrees => activeFollow is { } follow
        ? CurrentFollowOrbitAngle(follow)
        : 0d;

    public double ActiveFollowElevationDegrees => activeFollow?.ManualElevationDegrees ?? 0d;

    public CameraPreset? CurrentPose => (preparedCameraPose ?? activeCamera)?.DeepClone();

    internal bool IsLocalPlayerEntity(Entity entity)
        => ReferenceEquals(game.EntityPlayer, entity);

    public event Action<string>? PathCompleted;

    public event Action<string>? SequenceCompleted;

    public event Action<string>? FollowTargetLost;

    public DirectorCameraController(ICoreClientAPI capi, DirectorConfig config, Func<bool> canUseFreeCamera)
    {
        this.capi = capi;
        this.config = config;
        this.canUseFreeCamera = canUseFreeCamera;
        game = capi.World as ClientMain
            ?? throw new InvalidOperationException("VS Director requires the Vintage Story desktop client.");
        capi.Input.InWorldAction += OnInWorldAction;
        capi.Event.MouseMove += OnMouseMove;
    }

    internal bool TrySuspendLocalMount(out EntityAgent? agent, out IMountableSeat? seat)
    {
        agent = capi.World.Player?.Entity as EntityAgent;
        seat = IsActive ? agent?.MountedOn : null;
        if (agent is null || seat is null || MountedOnSetter is null)
        {
            return false;
        }

        try
        {
            MountedOnSetter.Invoke(agent, new object?[] { null });
            return true;
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: mounted camera isolation could not detach the client mount: {0}",
                exception.Message);
            agent = null;
            seat = null;
            return false;
        }
    }

    internal void RestoreLocalMount(EntityAgent? agent, IMountableSeat? seat)
    {
        if (agent is null
            || seat is null
            || !ReferenceEquals(capi.World.Player?.Entity, agent)
            || agent.MountedOn is not null
            || MountedOnSetter is null)
        {
            return;
        }

        try
        {
            MountedOnSetter.Invoke(agent, new object?[] { seat });
        }
        catch (Exception exception)
        {
            capi.Logger.Debug("VS Director: mounted camera isolation could not restore the client mount: {0}",
                exception.Message);
        }
    }

    public bool TryCaptureCurrentView(string name, out CameraPreset preset)
    {
        preset = new CameraPreset();

        if (capi.World.Player?.Entity is not EntityPlayer entity)
        {
            return false;
        }

        Vec3d eye = game.MainCamera.CameraEyePos;
        if (!IsFinite(eye.X) || !IsFinite(eye.Y) || !IsFinite(eye.Z))
        {
            return false;
        }

        int dimension = preparedCameraPose?.Dimension
            ?? activeCamera?.Dimension
            ?? entity.Pos.Dimension;
        // Free look keeps the game's 180-centred pitch; store the same view direction in
        // the -90..90 form the keyframe, preset and blending maths expect.
        (float yaw, float pitch) = CameraViewAngles.Normalize(
            (float)(capi.World.Player.CameraYaw * DegreesPerRadian),
            (float)(capi.World.Player.CameraPitch * DegreesPerRadian));
        preset = new CameraPreset
        {
            Name = name,
            X = eye.X,
            Y = eye.Y - dimension * 32768d,
            Z = eye.Z,
            Dimension = dimension,
            Yaw = yaw,
            Pitch = pitch,
            Roll = (float)(capi.World.Player.CameraRoll * DegreesPerRadian),
            Fov = (float)(DirectorClientCompatibility.GetFov(game.MainCamera) * DegreesPerRadian),
            CreatedUtc = DateTimeOffset.UtcNow,
            ModifiedUtc = DateTimeOffset.UtcNow
        };

        return true;
    }

    public bool TryActivate(CameraPreset camera, out string error)
    {
        if (!TryActivatePose(camera, out error))
        {
            return false;
        }

        activePath = null;
        activeSequence = null;
        activeFollow = null;
        replayFollowExportState = null;
        SetReplayElementClearView(false);
        freeCameraActive = false;
        RestoreHiddenFollowEntity();
        pathCompletionPending = false;
        sequenceCompletionPending = false;
        followTargetLostPending = false;
        return true;
    }

    /// <summary>The player's field of view from the game settings, in degrees.</summary>
    private float GameFovDegrees()
    {
        int fov = capi.Settings.Int["fieldOfView"];
        return fov is >= 20 and <= 160 ? fov : 70f;
    }

    public bool TryStartFreeCamera(out string error)
    {
        if (!canUseFreeCamera())
        {
            error = Vintagestory.API.Config.Lang.Get("vsdirector:permission-feature-denied");
            return false;
        }
        CameraPreset? pose = CurrentPose;
        if (pose is null && !TryCaptureCurrentView("Replay Free Camera", out pose))
        {
            error = "The current view could not be captured.";
            return false;
        }

        pose.Id = Guid.Empty;
        pose.Name = "Replay Free Camera";
        // Free look is the player's own eye: drop any zoom a shot, FOV track or preset
        // left on the camera and use the FOV from the game settings.
        pose.Fov = GameFovDegrees();

        // Shooting cameras may cross the poles or roll upside down. Free look
        // uses the native upright pitch range, so keep the viewing direction
        // while choosing its upright yaw/pitch representation before activation.
        double pitch = 180d + CameraFollowMath.NormalizeDegrees(pose.Pitch - 180d);
        if (pitch < 90d || pitch > 270d)
        {
            pitch = 180d - pitch;
            pose.Yaw += 180f;
        }
        if (pitch < 0d) pitch += 360d;
        pose.Yaw = (float)CameraFollowMath.NormalizeDegrees(pose.Yaw);
        pose.Pitch = (float)Math.Clamp(pitch, MinNativePitchDegrees, MaxNativePitchDegrees);
        pose.Roll = 0f;

        if (!TryActivatePose(pose, out error))
        {
            return false;
        }

        activePath = null;
        activeSequence = null;
        activeFollow = null;
        replayFollowExportState = null;
        RestoreHiddenFollowEntity();
        pathCompletionPending = false;
        sequenceCompletionPending = false;
        followTargetLostPending = false;
        guiPointerCameraInput = false;
        freeCameraActive = true;
        SetReplayElementClearView(false);
        return true;
    }

    public bool TrySetReplayPose(CameraPreset pose, out string error)
    {
        if (!TryActivatePose(pose, out error))
        {
            return false;
        }

        activePath = null;
        activeSequence = null;
        activeFollow = null;
        RestoreHiddenFollowEntity();
        pathCompletionPending = false;
        sequenceCompletionPending = false;
        followTargetLostPending = false;
        freeCameraActive = false;
        replayFollowExportState = null;
        SetReplayElementClearView(false);
        return true;
    }

    internal bool TryRestoreReplayCamera(CameraPreset pose)
    {
        // This is the already captured observer view, including its original
        // roll/FOV. Do not upright it as when entering free look from a shot.
        if (!TrySetReplayPose(pose, out _)) return false;
        guiPointerCameraInput = false;
        freeCameraActive = canUseFreeCamera();
        return true;
    }

    internal void SetReplayElementClearView(bool enabled, Entity? target = null)
    {
        replayElementClearViewEnabled = enabled;
        replayElementClearViewTarget = enabled ? target : null;
    }

    internal bool TryGetClearViewTarget(out Vec3d target)
    {
        Entity? entity = activeFollow is { } follow
            ? ResolveFollowTarget(follow)
            : replayElementClearViewTarget ?? replayFollowExportState?.Target;
        if (entity is not null
            && DirectorEntityViewResolver.TryResolveHeadPosition(entity, out double x, out double y, out double z))
        {
            target = new Vec3d(x, DirectorChunkWindow.ToAbsoluteY(y, entity.Pos.Dimension), z);
            return true;
        }

        target = new Vec3d();
        return false;
    }

    internal bool TrySetReplayFollowElementPose(
        CameraFollowRig rig,
        Entity target,
        double timeSeconds,
        out CameraPreset pose,
        out string error,
        bool applyToMainCamera = true)
    {
        pose = new CameraPreset();
        if (!TrySetReplayFollowPose(rig, target, timeSeconds, out error, applyToMainCamera))
        {
            return false;
        }

        pose = applyToMainCamera ? activeCamera?.DeepClone() ?? new CameraPreset()
            : replayFollowPreviewState!.Presented.ToPreset(rig.Id, rig.Name);
        if (!applyToMainCamera) return true;
        replayElementClearViewEnabled = rig.OpenClearView;
        replayElementClearViewTarget = rig.OpenClearView ? target : null;
        return true;
    }

    internal bool TrySetReplayFollowElementAdjustedPose(CameraPreset pose, out string error)
    {
        if (!TryActivatePose(pose, out error))
        {
            return false;
        }

        activePath = null;
        activeSequence = null;
        activeFollow = null;
        freeCameraActive = false;
        RestoreHiddenFollowEntity();
        pathCompletionPending = false;
        sequenceCompletionPending = false;
        followTargetLostPending = false;
        return true;
    }

    internal void ResetReplayPreviewFollowState() => replayFollowPreviewState = null;
    internal System.Func<CameraPreset, bool>? CanPresentReplayFollowPose { get; set; }

    /// <summary>(actor key, seconds) to how far the subject moves and turns in the coming seconds, or null when unknown.</summary>
    internal System.Func<string, double, (double X, double Y, double Z, double TurnDegrees)?>? ReplayMoveAhead { get; set; }

    /// <summary>Actor key to: lying on the ground (downed or dead), and not there at all, at the current replay time.</summary>
    internal System.Func<string, (bool Lying, bool Absent)>? ReplaySubjectState { get; set; }

    /// <summary>(actor key, live entity, replay time, distance back) to a point on the subject's recorded path (feet), or null.</summary>
    internal System.Func<string, Entity, double, double, (double X, double Y, double Z)?>? ReplayTrailPoint { get; set; }

    /// <summary>Evaluates replay follow with history for smooth and delayed modes.</summary>
    public bool TrySetReplayFollowPose(CameraFollowRig rig, Entity target, double timeSeconds, out string error)
        => TrySetReplayFollowPose(rig, target, timeSeconds, out error, true);

    private bool TrySetReplayFollowPose(
        CameraFollowRig rig,
        Entity target,
        double timeSeconds,
        out string error,
        bool applyToMainCamera)
    {
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(target);
        error = string.Empty;
        if (!double.IsFinite(timeSeconds) || !TryCreateFollowTargetPose(rig, target, out CameraFollowTargetPose targetPose))
        {
            error = "The replay follow target has no valid camera pose.";
            return false;
        }

        bool lying = false;
        if (rig.AvoidTerrain && ReplaySubjectState?.Invoke(rig.TargetDisplayName) is { } state && (state.Lying || state.Absent))
        {
            lying = true;
            if (rig.ViewMode == CameraFollowViewMode.FirstPerson)
            {
                // The eyes of somebody on the ground (or gone) are in the ground: look at the place from outside.
                rig = rig.DeepClone();
                rig.ViewMode = CameraFollowViewMode.ThirdPerson;
                rig.ShowBody = false;
                rig.Distance = Math.Clamp(rig.Distance, 3d, 6d);
                rig.Height = Math.Max(rig.Height, 0.8d);
            }
            // The head can be below the surface; the body lies about half a block above the feet.
            if (rig.Anchor is CameraFollowAnchor.Head or CameraFollowAnchor.Body)
                targetPose = targetPose with { X = target.Pos.X, Y = target.Pos.Y + 0.5d, Z = target.Pos.Z };
        }
        double chest = lying ? 0d : Math.Clamp(targetPose.Y - target.Pos.Y - 0.5d, 0d, 0.7d);

        double orbitOffset = timeSeconds * rig.OrbitSpeedDegreesPerSecond;
        CameraFollowPose desired = CameraFollowMath.Evaluate(rig, targetPose, orbitOffset);
        bool onTrail = false;
        if (rig.ViewMode == CameraFollowViewMode.FirstPerson && rig.ShowBody)
        {
            // Eye a touch forward so the shoulders sit behind the lens.
            double yawR = desired.YawDegrees * Math.PI / 180d, pitchR = desired.PitchDegrees * Math.PI / 180d;
            desired = desired with
            {
                X = desired.X - Math.Sin(yawR) * Math.Cos(pitchR) * 0.12d,
                Y = desired.Y + Math.Sin(pitchR) * 0.12d,
                Z = desired.Z - Math.Cos(yawR) * Math.Cos(pitchR) * 0.12d
            };
        }
        else if (rig.Trail && rig.ViewMode != CameraFollowViewMode.FirstPerson
            && ReplayTrailPoint?.Invoke(rig.TargetDisplayName, target, timeSeconds, Math.Max(1.5d, rig.Distance)) is { } trail)
        {
            // The subject walked through this spot, so it is open space: try a little above eye height, then lower.
            double tx = trail.X, ty = trail.Y, tz = trail.Z;
            double cy = ty + 1.6d;
            foreach (double h in new[] { 1.6d + Math.Clamp(rig.Height, 0d, 2d) * 0.5d, 1.6d, 1.3d, 1.0d })
            {
                if (!BlocksView(tx, ty + h, tz, targetPose.Dimension) && !BlocksView(tx, ty + h + 0.25d, tz, targetPose.Dimension)) { cy = ty + h; break; }
            }
            var (yaw, pitch) = CameraFollowMath.LookAt(tx, cy, tz, targetPose.X, targetPose.Y, targetPose.Z);
            desired = desired with { X = tx, Y = cy, Z = tz, YawDegrees = yaw, PitchDegrees = pitch };
            onTrail = true;
        }
        CameraFollowPose output = desired;
        ReplayFollowExportState? previous = applyToMainCamera ? replayFollowExportState : replayFollowPreviewState;
        if (previous is not null
            && previous.RigId == rig.Id
            && timeSeconds >= previous.TimeSeconds - 0.000001d)
        {
            double delta = Math.Max(0d, timeSeconds - previous.TimeSeconds);
            output = rig.MotionMode switch
            {
                CameraFollowMotionMode.Smooth => CameraFollowMath.Smooth(
                    previous.Pose,
                    desired,
                    delta,
                    rig.SmoothTimeSeconds),
                CameraFollowMotionMode.Delayed => ResolveReplayDelayedPose(
                    previous,
                    rig,
                    timeSeconds,
                    desired),
                _ => desired
            };
        }

        // Smoothing history keeps the planned (not detoured) pose; otherwise each frame's
        // clear-view turn is applied on top of the last one and the camera spins around the player.
        CameraFollowPose smoothed = output;
        if (onTrail)
        {
            // Smoothing lags the trail; keep looking at the subject from wherever it put the camera.
            var (yaw, pitch) = CameraFollowMath.LookAt(output.X, output.Y, output.Z, targetPose.X, targetPose.Y, targetPose.Z);
            output = output with { YawDegrees = yaw, PitchDegrees = pitch };
        }
        if (rig.AvoidTerrain && rig.ViewMode != CameraFollowViewMode.FirstPerson && rig.CutawayMargin <= 0d)
        {
            int dimension = targetPose.Dimension;
            DirectorCameraShot shot = new(output.X, output.Y, output.Z, targetPose.X, targetPose.Y, targetPose.Z);
            bool Solid(double x, double y, double z) => CameraBallSolid(x, y, z, dimension) == true;
            // The recording knows where the subject goes: the same rig around its later positions.
            DirectorCameraShot? Ahead(double seconds)
            {
                if (ReplayMoveAhead?.Invoke(rig.TargetDisplayName, seconds) is not { } move) return null;
                double turn = (rig.WorldAligned ? 0d : move.TurnDegrees) + rig.OrbitSpeedDegreesPerSecond * seconds;
                var (px, py, pz) = shot.Place(-turn, 0d, 1d);
                return new(px + move.X, py + move.Y, pz + move.Z, shot.TargetX + move.X, shot.TargetY + move.Y, shot.TargetZ + move.Z);
            }
            // A trail camera already follows open space; it only needs the last resort.
            var (cx, cy, cz) = onTrail
                ? CameraPlanner(rig.Id).Guard(timeSeconds, shot, Solid)
                : CameraPlanner(rig.Id).Update(timeSeconds, shot, Ahead,
                    (s, later) => ViewClear(s, dimension, later, chest), s => OpenSpot(s, dimension), Solid);
            if (cx != output.X || cy != output.Y || cz != output.Z)
            {
                // Turn by as much as the direction changed: a smoothed view stays smooth.
                CameraPreset moved = MoveCamera(output.ToPreset(rig.Id, rig.Name), cx, cy, cz, targetPose.X, targetPose.Y, targetPose.Z);
                output = output with { X = cx, Y = cy, Z = cz, YawDegrees = moved.Yaw, PitchDegrees = moved.Pitch };
            }
        }
        if (applyToMainCamera)
        {
            double cutaway = 0d;
            if (rig.ViewMode == CameraFollowViewMode.FirstPerson && rig.ShowBody)
            {
                // Hands only: the rest of this player's body is not drawn (see ReplayHandsOnlyMesh).
                ReplayHandsOnlyMesh.EntityId = target.EntityId;
                ReplayHandsOnlyMesh.SetAtMs = capi.ElapsedMilliseconds;
            }
            if (rig.CutawayMargin > 0d && rig.ViewMode != CameraFollowViewMode.FirstPerson)
            {
                double dx = output.X - targetPose.X, dy = output.Y - targetPose.Y, dz = output.Z - targetPose.Z;
                cutaway = Math.Sqrt(dx * dx + dy * dy + dz * dz) - rig.CutawayMargin;
            }
            SetCutawayNear(cutaway);
        }

        if (applyToMainCamera && CanPresentReplayFollowPose?.Invoke(output.ToPreset(rig.Id, rig.Name)) == false)
            return false;
        if (applyToMainCamera && !TryActivatePose(output.ToPreset(rig.Id, rig.Name), out error))
        {
            return false;
        }

        ReplayFollowExportState next = previous is not null && previous.RigId == rig.Id
            && timeSeconds >= previous.TimeSeconds - 0.000001d
                ? previous
                : new ReplayFollowExportState(rig.Id, target, HiddenViewMode(rig), timeSeconds, output);
        next.Target = target;
        next.ViewMode = HiddenViewMode(rig);
        next.TimeSeconds = timeSeconds;
        next.Pose = smoothed;
        next.Presented = output;
        if (next.History.Count == 0)
        {
            next.History.Add(timeSeconds, desired, rig.DelaySeconds);
        }

        if (!applyToMainCamera)
        {
            replayFollowPreviewState = next;
            return true;
        }
        activePath = null;
        activeSequence = null;
        activeFollow = null;
        freeCameraActive = false;
        RestoreHiddenFollowEntity();
        pathCompletionPending = false;
        sequenceCompletionPending = false;
        followTargetLostPending = false;
        replayFollowExportState = next;
        return true;
    }

    public bool TryPlayPath(CameraPath path, bool reverse, out string error)
    {
        ArgumentNullException.ThrowIfNull(path);
        error = string.Empty;
        if (path.Keyframes.Count < 2 || path.DurationSeconds <= 0.000001d)
        {
            error = "A camera path needs at least two timed keyframes.";
            return false;
        }

        CameraPath normalizedPath = path.DeepClone();
        normalizedPath.PlaybackSpeed = CameraPathTiming.NormalizePlaybackSpeed(normalizedPath.PlaybackSpeed);
        DirectorPathElementTimeline.Normalize(normalizedPath);
        CameraPathTime initialTime = CameraPathSampler.ResolvePlaybackTime(
            normalizedPath.DurationSeconds,
            0d,
            normalizedPath.LoopMode,
            reverse);
        if (!TryEvaluatePathPose(normalizedPath, initialTime.TimeSeconds, out CameraPreset initialPose))
        {
            error = "The camera path could not be sampled.";
            return false;
        }

        if (!TryActivatePose(initialPose, out error))
        {
            return false;
        }

        activePath = new PathPlayback(normalizedPath, reverse)
        {
            CurrentTimeSeconds = initialTime.TimeSeconds
        };
        activeSequence = null;
        activeFollow = null;
        replayFollowExportState = null;
        freeCameraActive = false;
        RestoreHiddenFollowEntity();
        pathCompletionPending = false;
        sequenceCompletionPending = false;
        followTargetLostPending = false;
        return true;
    }

    public bool TryPlaySequence(
        CameraSequence sequence,
        IReadOnlyDictionary<Guid, CameraPreset> cameras,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        ArgumentNullException.ThrowIfNull(cameras);
        error = string.Empty;
        if (sequence.Shots is null
            || sequence.Shots.Count == 0
            || sequence.Shots.Any(shot => shot is null))
        {
            error = "A camera sequence needs at least one shot.";
            return false;
        }

        CameraSequence normalizedSequence = sequence.DeepClone();
        normalizedSequence.LoopMode = Enum.IsDefined(normalizedSequence.LoopMode)
            ? normalizedSequence.LoopMode
            : CameraSequenceLoopMode.Once;
        List<CameraPreset> resolvedCameras = new(normalizedSequence.Shots.Count);
        foreach (CameraSequenceShot shot in normalizedSequence.Shots)
        {
            if (!double.IsFinite(shot.DurationSeconds)
                || shot.DurationSeconds < CameraSequenceSampler.MinShotDurationSeconds
                || shot.DurationSeconds > CameraSequenceSampler.MaxShotDurationSeconds)
            {
                error = "Every sequence shot needs a valid duration.";
                return false;
            }

            if (!cameras.TryGetValue(shot.CameraId, out CameraPreset? camera))
            {
                error = "A camera referenced by the sequence no longer exists.";
                return false;
            }

            resolvedCameras.Add(camera.DeepClone());
        }

        if (!CameraSequenceSampler.TryResolve(normalizedSequence, 0d, out CameraSequenceTime initialTime))
        {
            error = "The camera sequence could not be timed.";
            return false;
        }

        CameraPreset initialCamera = resolvedCameras[initialTime.ShotIndex];
        if (!TryActivatePose(initialCamera, out error))
        {
            return false;
        }

        activePath = null;
        activeSequence = new SequencePlayback(normalizedSequence, resolvedCameras)
        {
            CurrentShotIndex = initialTime.ShotIndex
        };
        activeFollow = null;
        replayFollowExportState = null;
        freeCameraActive = false;
        RestoreHiddenFollowEntity();
        pathCompletionPending = false;
        sequenceCompletionPending = false;
        followTargetLostPending = false;
        return true;
    }

    public bool TryFollow(CameraFollowRig rig, Entity target, out string error)
    {
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(target);
        error = string.Empty;

        CameraFollowRig normalized = rig.DeepClone();
        if (!TryCreateFollowTargetPose(normalized, target, out CameraFollowTargetPose targetPose))
        {
            error = "The follow target has no valid camera pose in the current dimension.";
            return false;
        }

        CameraFollowPose initialPose = CameraFollowMath.Evaluate(normalized, targetPose);
        if (!TryActivatePose(initialPose.ToPreset(normalized.Id, normalized.Name), out error))
        {
            return false;
        }

        FollowPlayback playback = new(normalized, target.EntityId)
        {
            LastPose = initialPose,
            HasStableLocalPlayerView = IsLocalPlayerEntity(target),
            StableLocalPlayerViewAnchor = normalized.Anchor,
            LocalPlayerYawDegrees = targetPose.YawDegrees,
            LocalPlayerPitchDegrees = targetPose.PitchDegrees
        };
        playback.History.Add(0d, initialPose, normalized.DelaySeconds);
        activePath = null;
        activeSequence = null;
        activeFollow = playback;
        replayFollowExportState = null;
        SetReplayElementClearView(false);
        freeCameraActive = false;
        RestoreHiddenFollowEntity();
        pathCompletionPending = false;
        sequenceCompletionPending = false;
        followTargetLostPending = false;
        DirectorFollowSoundIsolation.UpdatePlayingObserverRelativeSounds();
        return true;
    }

    /// <summary>
    /// Applies an edited follow rig to the current playback without restarting
    /// its elapsed time, smoothing state, or delayed pose history.
    /// </summary>
    public bool TryUpdateFollow(CameraFollowRig rig, Entity target, out string error)
    {
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(target);
        error = string.Empty;

        FollowPlayback? playback = activeFollow;
        if (playback is null || playback.Rig.Id != rig.Id)
        {
            return false;
        }

        CameraFollowRig normalized = rig.DeepClone();
        if (playback.LastTargetEntityId != target.EntityId
            || playback.StableLocalPlayerViewAnchor != normalized.Anchor)
        {
            playback.HasStableLocalPlayerView = false;
        }

        if (!TryCreateFollowTargetPoseWithStableView(
                normalized,
                target,
                playback.HasStableLocalPlayerView ? playback.LocalPlayerYawDegrees : null,
                playback.HasStableLocalPlayerView ? playback.LocalPlayerPitchDegrees : null,
                out CameraFollowTargetPose targetPose))
        {
            error = "The follow target has no valid camera pose in the current dimension.";
            return false;
        }

        if (IsLocalPlayerEntity(target)
            && !playback.HasStableLocalPlayerView)
        {
            playback.LocalPlayerYawDegrees = targetPose.YawDegrees;
            playback.LocalPlayerPitchDegrees = targetPose.PitchDegrees;
            playback.StableLocalPlayerViewAnchor = normalized.Anchor;
            playback.HasStableLocalPlayerView = true;
        }

        playback.Rig = normalized;
        playback.LastTargetEntityId = target.EntityId;
        if (normalized.MotionMode == CameraFollowMotionMode.Delayed
            && playback.History.Count == 0)
        {
            CameraFollowPose seed = CameraFollowMath.Evaluate(
                normalized,
                targetPose,
                playback.ManualOrbitOffsetDegrees
                    + playback.ElapsedSeconds * normalized.OrbitSpeedDegreesPerSecond,
                playback.ManualElevationDegrees);
            playback.History.Add(playback.ElapsedSeconds, seed, normalized.DelaySeconds);
        }

        return true;
    }

    internal bool TryEvaluatePathPose(
        CameraPath path,
        double timeSeconds,
        out CameraPreset pose)
    {
        ArgumentNullException.ThrowIfNull(path);
        pose = new CameraPreset();
        if (!CameraPathSampler.TryEvaluate(path, timeSeconds, out DirectorKeyframe frame))
        {
            return false;
        }

        pose = frame.ToPreset(path.Id, path.Name);
        ApplyPathElements(path, timeSeconds, pose);
        return true;
    }

    public bool TrySetReplayFov(float fov, out string error)
    {
        error = string.Empty;
        if (!float.IsFinite(fov)
            || fov < DirectorReplayElementTimeline.MinFovDegrees
            || fov > DirectorReplayElementTimeline.MaxFovDegrees)
        {
            error = "The replay FOV must be between 1 and 150 degrees.";
            return false;
        }
        if (activeCamera is null)
        {
            if (!TryCaptureCurrentView("Replay FOV", out CameraPreset pose)
                || !TryActivatePose(pose, out error))
            {
                return false;
            }
        }
        activeCamera!.Fov = fov;
        return true;
    }

    internal bool TryEvaluateFollowPose(
        CameraFollowRig rig,
        Entity target,
        out CameraPreset pose)
    {
        ArgumentNullException.ThrowIfNull(rig);
        ArgumentNullException.ThrowIfNull(target);
        pose = new CameraPreset();
        CameraFollowRig normalized = rig.DeepClone();
        if (!TryCreateFollowTargetPose(normalized, target, out CameraFollowTargetPose targetPose))
        {
            return false;
        }

        pose = CameraFollowMath.Evaluate(normalized, targetPose)
            .ToPreset(normalized.Id, normalized.Name);
        return true;
    }

    public bool TrySetFollowOrbit(double angleDegrees, out double appliedAngle)
    {
        FollowPlayback? follow = activeFollow;
        if (follow is null || follow.Rig.ViewMode != CameraFollowViewMode.ThirdPerson)
        {
            appliedAngle = 0d;
            return false;
        }

        double automaticAngle = follow.Rig.OrbitAngleDegrees
            + follow.ElapsedSeconds * follow.Rig.OrbitSpeedDegreesPerSecond;
        follow.ManualOrbitOffsetDegrees = CameraFollowMath.NormalizeDegrees(angleDegrees - automaticAngle);
        appliedAngle = CurrentFollowOrbitAngle(follow);
        return true;
    }

    public bool TrySetFollowDistance(double distance, out double appliedDistance)
    {
        FollowPlayback? follow = activeFollow;
        if (follow is null || follow.Rig.ViewMode != CameraFollowViewMode.ThirdPerson)
        {
            appliedDistance = 0d;
            return false;
        }

        follow.Rig.Distance = CameraFollowMath.NormalizeDistance(distance);
        appliedDistance = follow.Rig.Distance;
        return true;
    }

    private bool TryActivatePose(CameraPreset camera, out string error)
    {
        error = string.Empty;

        if (disposed)
        {
            error = "Camera controller is disposed.";
            return false;
        }

        if (!IsActive && savedState != null)
        {
            error = "The previous camera state could not be restored; leave the world before activating another camera.";
            return false;
        }

        if (capi.World.Player?.Entity is not EntityPlayer || capi.World.Player is not ClientPlayer player)
        {
            error = "The local player is not ready.";
            return false;
        }

        if (activeFollow is not null)
        {
            DirectorFollowSoundIsolation.RestoreObserverRelativeSounds();
        }

        try
        {
            bool enteringDetachedCamera = !IsActive;
            if (!IsActive)
            {
                savedState = SavedCameraState.Capture(
                    game,
                    player,
                    externalInputLocked ? externalSavedAllowCameraControl : null,
                    externalInputLocked ? externalSavedAllowCharacterControl : null);
            }

            activeCamera = camera.DeepClone();
            if (enteringDetachedCamera)
            {
                player.Entity.TpAnimManager.UseFpAnmations = false;
                player.Entity.SelfFpAnimManager.UseFpAnmations = false;
                player.Entity.MarkShapeModified();
            }
            game.AllowCameraControl = false;
            if (config.HideHudOnCamera)
            {
                if (guiOverride)
                {
                    guiOverrideSavedOverlay = false;
                    game.ShouldRender2DOverlays = true;
                }
                else
                {
                    game.ShouldRender2DOverlays = false;
                }
            }

            PrepareCameraFrame(game.MainCamera);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Deactivate();
            return false;
        }
    }

    public void SetHideHud(bool hide)
    {
        if (!IsActive || savedState == null)
        {
            return;
        }

        bool desired = hide ? false : savedState.ShouldRender2DOverlays;
        if (guiOverride)
        {
            guiOverrideSavedOverlay = desired;
            game.ShouldRender2DOverlays = true;
            return;
        }

        game.ShouldRender2DOverlays = desired;
    }

    public void SetGuiOverride(bool enabled)
    {
        bool requested = enabled && IsActive;
        if (requested)
        {
            if (!guiOverride)
            {
                guiOverrideSavedOverlay = game.ShouldRender2DOverlays;
            }

            guiOverride = true;
            game.ShouldRender2DOverlays = true;
            return;
        }

        if (guiOverride)
        {
            guiOverride = false;
            game.ShouldRender2DOverlays = guiOverrideSavedOverlay
                ?? (config.HideHudOnCamera ? false : savedState?.ShouldRender2DOverlays ?? true);
            guiOverrideSavedOverlay = null;
        }
        else if (savedState is not null)
        {
            game.ShouldRender2DOverlays = config.HideHudOnCamera
                ? false
                : savedState.ShouldRender2DOverlays;
        }
    }

    // Keep the editor's mouse ownership independent of both HUD visibility and
    // camera activation. The workspace may open before the first replay camera.
    internal void SetWorkspaceInputOverride(bool enabled) => workspaceInputOverride = enabled;

    public void SetInputLock(bool locked)
    {
        if (!IsActive || savedState == null)
        {
            return;
        }

        game.AllowCharacterControl = locked || externalInputLocked
            ? false
            : savedState.AllowCharacterControl;
        if (locked || externalInputLocked)
        {
            capi.World.Player?.Entity?.Controls?.StopAllMovement();
        }
    }

    public void SetExternalInputLock(bool locked)
    {
        if (externalInputLocked == locked)
        {
            return;
        }

        if (locked)
        {
            externalSavedAllowCameraControl = savedState?.AllowCameraControl ?? game.AllowCameraControl;
            externalSavedAllowCharacterControl = savedState?.AllowCharacterControl ?? game.AllowCharacterControl;
            externalInputLocked = true;
            game.AllowCameraControl = false;
            game.AllowCharacterControl = false;
            game.InWorldMouseState.Clear();
            StopAllControlledMovement();
            return;
        }

        externalInputLocked = false;
        if (IsActive)
        {
            game.AllowCameraControl = false;
            game.AllowCharacterControl = config.LockPlayerInput
                ? false
                : savedState?.AllowCharacterControl ?? externalSavedAllowCharacterControl ?? true;
        }
        else
        {
            if (externalSavedAllowCameraControl is bool allowCameraControl)
            {
                game.AllowCameraControl = allowCameraControl;
            }

            if (externalSavedAllowCharacterControl is bool allowCharacterControl)
            {
                game.AllowCharacterControl = allowCharacterControl;
            }
        }

        externalSavedAllowCameraControl = null;
        externalSavedAllowCharacterControl = null;
    }

    public void OnGameTick(float deltaTime)
    {
        if (followTargetLostPending && activeFollow is not null)
        {
            string rigName = activeFollow.Rig.Name;
            Deactivate();
            FollowTargetLost?.Invoke(rigName);
            return;
        }

        if (sequenceCompletionPending && activeSequence is not null)
        {
            string sequenceName = activeSequence.Sequence.Name;
            Deactivate();
            SequenceCompleted?.Invoke(sequenceName);
            return;
        }

        if (pathCompletionPending && activePath is not null)
        {
            string pathName = activePath.Path.Name;
            Deactivate();
            PathCompleted?.Invoke(pathName);
            return;
        }

        if (!ShouldLockPlayerInput)
        {
            return;
        }

        game.AllowCameraControl = false;
        game.AllowCharacterControl = false;
        game.InWorldMouseState.Clear();
        StopAllControlledMovement();
    }

    public void PreparePlayerControlTick(
        int forwardKey,
        int backwardKey,
        int leftKey,
        int rightKey,
        int jumpKey,
        int sneakKey,
        int sprintKey,
        int sittingKey,
        int ctrlKey,
        int shiftKey)
    {
        if (!ShouldLockPlayerInput)
        {
            return;
        }

        ClearControlKey(forwardKey);
        ClearControlKey(backwardKey);
        ClearControlKey(leftKey);
        ClearControlKey(rightKey);
        ClearControlKey(jumpKey);
        ClearControlKey(sneakKey);
        ClearControlKey(sprintKey);
        ClearControlKey(sittingKey);
        ClearControlKey(ctrlKey);
        ClearControlKey(shiftKey);

        game.InWorldMouseState.Clear();
        StopAllControlledMovement();
    }

    public void PrepareCameraFrameSafe(PlayerCamera camera, float deltaTime)
    {
        try
        {
            if (freeCameraActive)
            {
                AdvanceFreeCamera(deltaTime);
            }
            AdvancePlayback(deltaTime);
            cameraFrameSeconds = deltaTime;
            PrepareCameraFrame(camera);
        }
        catch (Exception ex)
        {
            capi.Logger.Error("VS Director: camera frame failed, leaving director camera: {0}", ex);
            Deactivate();
        }
    }

    public void PrepareCameraFrame(PlayerCamera camera)
    {
        CameraPreset? target = activeCamera;
        if (target == null || capi.World.Player?.Entity is not EntityPlayer entity || capi.World.Player is not ClientPlayer player)
        {
            preparedCameraPose = null;
            return;
        }
        target = LivePoseTransform?.Invoke(target) ?? target;
        target = ResolveCollisionSafePose(target);
        target = ApplyAntiPeekGuard(target, entity);
        preparedCameraPose = target;

        player.OverrideCameraMode = null;
        ForceCameraMode(camera, player, EnumCameraMode.ThirdPerson);

        camera.TppCameraDistanceMin = 0;
        camera.TppCameraDistanceMax = 0;
        camera.Tppcameradistance = 0f;
        SetTargetCameraDistance(camera, 0f);
        camera.UpdateCameraPos = false;

        float yaw = DegreesToRadians(target.Yaw);
        float pitch = DegreesToRadians(target.Pitch);
        Vec3f forward = EntityPos.GetViewVector(pitch, yaw);
        double absoluteTargetY = DirectorChunkWindow.ToAbsoluteY(target.Y, target.Dimension);
        entity.CameraPos.Set(
            target.X - entity.LocalEyePos.X - forward.X * 0.2d,
            absoluteTargetY - entity.LocalEyePos.Y - entity.Pos.DimensionYAdjustment - forward.Y * 0.2d,
            target.Z - entity.LocalEyePos.Z - forward.Z * 0.2d);

        player.CameraYaw = yaw;
        player.CameraPitch = pitch;
        player.CameraRoll = DegreesToRadians(target.Roll);
        float targetFov = DegreesToRadians(Math.Clamp(target.Fov, 1f, 170f));
        float targetZNear = Math.Clamp(0.1f - Math.Clamp(target.Fov, 1f, 170f) / 90f / 25f, 0.025f, 0.1f);
        if (Math.Abs(DirectorClientCompatibility.GetFov(camera) - targetFov) > 0.00001f || Math.Abs(camera.ZNear - targetZNear) > 0.00001f)
        {
            DirectorClientCompatibility.SetFov(camera, targetFov);
            camera.ZNear = targetZNear;
            game.Reset3DProjection();
        }

        game.AllowCameraControl = false;
        entity.IsRendered = !IsFirstPersonFollowTarget(entity)
            && DirectorReplayRuntime.Manager?.IsLiveEntitySuppressed(entity) != true;
        game.AllowCharacterControl = ShouldLockPlayerInput
            ? false
            : savedState?.AllowCharacterControl ?? game.AllowCharacterControl;
        if (guiOverride)
        {
            game.ShouldRender2DOverlays = true;
        }
        else if (config.HideHudOnCamera)
        {
            game.ShouldRender2DOverlays = false;
        }

        if (ShouldLockPlayerInput)
        {
            StopAllControlledMovement();
        }
    }

    public void HideLocalPlayerForFrame()
    {
        RestoreHiddenFollowEntity();
        if (!IsActive || capi.World.Player?.Entity is not EntityPlayer localEntity)
        {
            return;
        }

        bool renderLocalTarget = !IsFirstPersonFollowTarget(localEntity)
            && DirectorReplayRuntime.Manager?.IsLiveEntitySuppressed(localEntity) != true;
        localEntity.IsRendered = renderLocalTarget;
        Entity? target = activeFollow is { } follow && HidesTarget(follow.Rig)
            ? ResolveFollowTarget(follow)
            : replayFollowExportState is { ViewMode: CameraFollowViewMode.FirstPerson } replayFollow
                ? replayFollow.Target
                : null;
        if (target is null)
        {
            return;
        }

        if (!ReferenceEquals(target, localEntity))
        {
            hiddenFollowEntity = target;
            hiddenFollowEntityWasRendered = target.IsRendered;
            target.IsRendered = false;
        }
    }

    public void RestoreFollowTargetForFrame()
    {
        RestoreHiddenFollowEntity();
    }

    public bool TryGetLockedAngles(out double yaw, out double pitch)
    {
        CameraPreset? target = activeCamera;
        if (target == null)
        {
            yaw = 0d;
            pitch = 0d;
            return false;
        }

        yaw = target.Yaw * RadiansPerDegree;
        pitch = target.Pitch * RadiansPerDegree;
        return true;
    }

    public void UpdateAudioListenerForFrame()
    {
        CameraPreset? target = preparedCameraPose ?? activeCamera;
        if (target == null)
        {
            return;
        }

        target = DirectorReplayAudioListener.Apply(target);
        float yaw = DegreesToRadians(target.Yaw);
        float pitch = DegreesToRadians(target.Pitch);
        Vec3f forward = EntityPos.GetViewVector(pitch, yaw);
        game.Platform.UpdateAudioListener(
            (float)target.X,
            (float)DirectorChunkWindow.ToAbsoluteY(target.Y, target.Dimension),
            (float)target.Z,
            forward.X,
            forward.Y,
            forward.Z);
    }

    public void Deactivate()
    {
        SavedCameraState? state = savedState;
        activeCamera = null;
        preparedCameraPose = null;
        activePath = null;
        activeSequence = null;
        activeFollow = null;
        freeCameraActive = false;
        guiPointerCameraInput = false;
        RestoreHiddenFollowEntity();
        pathCompletionPending = false;
        sequenceCompletionPending = false;
        followTargetLostPending = false;
        guiOverride = false;
        guiOverrideSavedOverlay = null;
        replayFollowExportState = null;
        replayFollowPreviewState = null;
        replayElementClearViewEnabled = false;
        replayElementClearViewTarget = null;
        DirectorFollowSoundIsolation.RestoreObserverRelativeSounds();

        if (state == null)
        {
            return;
        }

        try
        {
            state.Restore(game, capi.World.Player as ClientPlayer);
            savedState = null;
            if (externalInputLocked)
            {
                game.AllowCameraControl = false;
                game.AllowCharacterControl = false;
            }
        }
        catch (Exception ex)
        {
            capi.Logger.Warning("VS Director: failed to restore one or more camera state values: {0}", ex.Message);
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        disposed = true;
        capi.Input.InWorldAction -= OnInWorldAction;
        capi.Event.MouseMove -= OnMouseMove;
        Deactivate();
        SetExternalInputLock(false);
    }

    private static void ForceCameraMode(PlayerCamera camera, ClientPlayer player, EnumCameraMode target)
    {
        for (int i = 0; i < 4 && player.CameraMode != target; i++)
        {
            camera.CycleMode();
        }
    }

    private static float DegreesToRadians(float degrees)
    {
        return (float)(degrees * RadiansPerDegree);
    }

    private void AdvancePlayback(float deltaTime)
    {
        if (activeFollow is not null)
        {
            AdvanceFollow(deltaTime);
        }
        else if (activePath is not null)
        {
            AdvancePath(deltaTime);
        }
        else if (activeSequence is not null)
        {
            AdvanceSequence(deltaTime);
        }
    }

    private void AdvanceFollow(float deltaTime)
    {
        FollowPlayback? playback = activeFollow;
        if (playback is null || IsAutomatedPlaybackPaused || followTargetLostPending)
        {
            return;
        }

        double dt = float.IsFinite(deltaTime) && deltaTime > 0f
            ? Math.Min(deltaTime, 1f)
            : 0d;
        Entity? target = ResolveFollowTarget(playback);
        if (target is null)
        {
            playback.MissingSeconds += dt;
            followTargetLostPending = playback.MissingSeconds >= FollowTargetLostTimeoutSeconds;
            return;
        }

        if (playback.LastTargetEntityId != target.EntityId
            || playback.StableLocalPlayerViewAnchor != playback.Rig.Anchor)
        {
            playback.HasStableLocalPlayerView = false;
        }

        if (!TryCreateFollowTargetPoseWithStableView(
                playback.Rig,
                target,
                playback.HasStableLocalPlayerView ? playback.LocalPlayerYawDegrees : null,
                playback.HasStableLocalPlayerView ? playback.LocalPlayerPitchDegrees : null,
                out CameraFollowTargetPose targetPose))
        {
            playback.MissingSeconds += dt;
            followTargetLostPending = playback.MissingSeconds >= FollowTargetLostTimeoutSeconds;
            return;
        }

        if (IsLocalPlayerEntity(target)
            && !playback.HasStableLocalPlayerView)
        {
            playback.LocalPlayerYawDegrees = targetPose.YawDegrees;
            playback.LocalPlayerPitchDegrees = targetPose.PitchDegrees;
            playback.StableLocalPlayerViewAnchor = playback.Rig.Anchor;
            playback.HasStableLocalPlayerView = true;
        }

        playback.MissingSeconds = 0d;
        playback.LastTargetEntityId = target.EntityId;
        playback.ElapsedSeconds += dt;
        double orbitOffset = playback.ManualOrbitOffsetDegrees
            + playback.ElapsedSeconds * playback.Rig.OrbitSpeedDegreesPerSecond;
        CameraFollowPose desired = CameraFollowMath.Evaluate(
            playback.Rig,
            targetPose,
            orbitOffset,
            playback.ManualElevationDegrees);
        CameraFollowPose output = playback.Rig.MotionMode switch
        {
            CameraFollowMotionMode.Immediate => desired,
            CameraFollowMotionMode.Smooth => CameraFollowMath.Smooth(
                playback.LastPose,
                desired,
                dt,
                playback.Rig.SmoothTimeSeconds),
            CameraFollowMotionMode.Delayed => ResolveDelayedFollowPose(playback, desired),
            _ => desired
        };
        playback.LastPose = output;
        if (playback.Rig.ViewMode == CameraFollowViewMode.ThirdPerson && RestrictUnderground?.Invoke() == true)
        {
            // Anti-peeking: pull the orbit camera in toward the target until it is
            // out of solid ground (smoothing keeps the unclamped pose).
            output = PullOutOfSolid(output, targetPose.X, targetPose.Y, targetPose.Z);
        }
        activeCamera = output.ToPreset(playback.Rig.Id, playback.Rig.Name);
    }

    /// <summary>
    /// Walks from the target toward the camera and stops just before the first
    /// solid block, so a third-person camera cannot look out from inside terrain.
    /// </summary>
    private CameraFollowPose PullOutOfSolid(CameraFollowPose pose, double fromX, double fromY, double fromZ)
    {
        double dx = pose.X - fromX, dy = pose.Y - fromY, dz = pose.Z - fromZ;
        double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (length < 0.01 || !double.IsFinite(length)) return pose;
        const double Step = 0.1;
        double reach = 0;
        for (double t = Step; t <= length; t += Step)
        {
            if (InsideSolid(fromX + dx * t / length, fromY + dy * t / length, fromZ + dz * t / length)) break;
            reach = t;
        }
        if (reach >= length - Step) return pose;
        double scale = reach / length;
        return pose with { X = fromX + dx * scale, Y = fromY + dy * scale, Z = fromZ + dz * scale };
    }

    private static CameraFollowPose ResolveDelayedFollowPose(FollowPlayback playback, CameraFollowPose desired)
    {
        playback.History.Add(playback.ElapsedSeconds, desired, playback.Rig.DelaySeconds);
        return playback.History.TrySample(
            playback.ElapsedSeconds - playback.Rig.DelaySeconds,
            out CameraFollowPose delayed)
            ? delayed
            : desired;
    }

    private Entity? ResolveFollowTarget(FollowPlayback playback)
    {
        if (playback.Rig.TargetType == CameraFollowTargetType.Player)
        {
            if (string.IsNullOrWhiteSpace(playback.Rig.TargetPlayerUid))
            {
                return null;
            }

            Entity? replayActor = DirectorReplayRuntime.Manager?.ResolveReplayActor(
                playback.Rig.TargetPlayerUid,
                playback.LastTargetEntityId);
            return replayActor
                ?? capi.World.AllOnlinePlayers.FirstOrDefault(player => string.Equals(
                    player.PlayerUID,
                    playback.Rig.TargetPlayerUid,
                    StringComparison.Ordinal))?.Entity
                ?? capi.World.PlayerByUid(playback.Rig.TargetPlayerUid)?.Entity;
        }

        long entityId = playback.Rig.TargetEntityId > 0
            ? playback.Rig.TargetEntityId
            : playback.LastTargetEntityId;
        return DirectorReplayRuntime.Manager?.ResolveReplayActor(null, entityId)
            ?? (entityId > 0 ? capi.World.GetEntityById(entityId) : null);
    }

    private void AdvanceFreeCamera(float deltaTime)
    {
        // Match mouse ownership: GUI modifiers belong to the active editor,
        // unless the viewport is explicitly being used for free-camera navigation.
        if ((guiOverride || workspaceInputOverride) && (!freeCameraActive || !guiPointerCameraInput))
        {
            return;
        }
        CameraPreset? camera = activeCamera;
        if (camera is null || game.IsPaused)
        {
            return;
        }

        double dt = float.IsFinite(deltaTime) && deltaTime > 0f
            ? Math.Min(deltaTime, 0.25f)
            : 0d;
        if (dt <= 0d)
        {
            return;
        }

        bool[] keys = capi.Input.KeyboardKeyStateRaw;
        int forwardKey = ResolveHotkeyKey("walkforward", GlKeys.W);
        int backwardKey = ResolveHotkeyKey("walkbackward", GlKeys.S);
        int leftKey = ResolveHotkeyKey("walkleft", GlKeys.A);
        int rightKey = ResolveHotkeyKey("walkright", GlKeys.D);
        int jumpKey = ResolveHotkeyKey("jump", GlKeys.Space);
        int sneakKey = ResolveHotkeyKey("sneak", GlKeys.LShift);
        int sprintKey = ResolveHotkeyKey("sprint", GlKeys.LControl);
        double forwardInput = KeyDown(keys, forwardKey) ? 1d : 0d;
        forwardInput -= KeyDown(keys, backwardKey) ? 1d : 0d;
        double rightInput = KeyDown(keys, rightKey) ? 1d : 0d;
        rightInput -= KeyDown(keys, leftKey) ? 1d : 0d;
        double upInput = KeyDown(keys, jumpKey) ? 1d : 0d;
        upInput -= KeyDown(keys, sneakKey) ? 1d : 0d;
        if (Math.Abs(forwardInput) + Math.Abs(rightInput) + Math.Abs(upInput) <= 0d)
        {
            return;
        }

        float yaw = DegreesToRadians(camera.Yaw);
        float pitch = DegreesToRadians(camera.Pitch);
        Vec3f forward = EntityPos.GetViewVector(pitch, yaw);
        // EntityControls uses the opposite horizontal perpendicular from the
        // previous implementation: at yaw 0, the game's Right action is -X.
        double rightX = -forward.Z;
        double rightZ = forward.X;
        double rightLength = Math.Sqrt(rightX * rightX + rightZ * rightZ);
        if (rightLength > 0.000001d)
        {
            rightX /= rightLength;
            rightZ /= rightLength;
        }

        double moveX = forward.X * forwardInput + rightX * rightInput;
        double moveY = forward.Y * forwardInput + upInput;
        double moveZ = forward.Z * forwardInput + rightZ * rightInput;
        double length = Math.Sqrt(moveX * moveX + moveY * moveY + moveZ * moveZ);
        if (length <= 0.000001d)
        {
            return;
        }

        double speed = config.ReplayFreeCameraSpeed;
        if (KeyDown(keys, sprintKey))
        {
            speed *= 4d;
        }

        double distance = speed * dt / length;
        if (RestrictUnderground?.Invoke() == true)
        {
            // Anti-peeking: slide along solid ground instead of entering it, one axis at a time.
            if (!InsideSolid(camera.X + moveX * distance, camera.Y, camera.Z)) camera.X += moveX * distance;
            if (!InsideSolid(camera.X, camera.Y + moveY * distance, camera.Z)) camera.Y += moveY * distance;
            if (!InsideSolid(camera.X, camera.Y, camera.Z + moveZ * distance)) camera.Z += moveZ * distance;
            return;
        }
        camera.X += moveX * distance;
        camera.Y += moveY * distance;
        camera.Z += moveZ * distance;
    }

    /// <summary>Server safe mode: blocks the camera may be from the player (0 = no limit).</summary>
    internal Func<int>? CameraMaxDistance { get; set; }

    private Vec3d? lastSafeCameraPosition;

    /// <summary>
    /// Final check on every rendered camera pose, whatever produced it (free
    /// camera, saved camera, path, sequence, follow, live spectate): when the
    /// player may not see underground, a pose inside a block or farther than
    /// the server's limit keeps its rotation but stays at the last allowed spot.
    /// </summary>
    private CameraPreset ApplyAntiPeekGuard(CameraPreset pose, EntityPlayer player)
    {
        bool restrict = RestrictUnderground?.Invoke() == true;
        int maxDistance = CameraMaxDistance?.Invoke() ?? 0;
        if (!restrict && maxDistance <= 0)
        {
            lastSafeCameraPosition = null;
            return pose;
        }

        Vec3d eye = new(player.Pos.X + player.LocalEyePos.X, player.Pos.Y + player.LocalEyePos.Y, player.Pos.Z + player.LocalEyePos.Z);
        bool tooFar = maxDistance > 0
            && (pose.Dimension != player.Pos.Dimension
                || eye.SquareDistanceTo(pose.X, pose.Y, pose.Z) > (double)maxDistance * maxDistance);
        bool blocked = restrict && InsideSolid(pose.X, pose.Y, pose.Z);
        if (!tooFar && !blocked)
        {
            lastSafeCameraPosition = new Vec3d(pose.X, pose.Y, pose.Z);
            return pose;
        }

        Vec3d fallback = lastSafeCameraPosition is { } last
            && (maxDistance <= 0 || eye.SquareDistanceTo(last.X, last.Y, last.Z) <= (double)maxDistance * maxDistance)
                ? last
                : eye;
        CameraPreset safe = pose.DeepClone();
        safe.X = fallback.X;
        safe.Y = fallback.Y;
        safe.Z = fallback.Z;
        safe.Dimension = player.Pos.Dimension;
        lastSafeCameraPosition = fallback;
        if (freeCameraActive && activeCamera is { } free)
        {
            free.X = fallback.X; free.Y = fallback.Y; free.Z = fallback.Z;
        }
        return safe;
    }

    /// <summary>Tracking and orbit replay cameras: go around terrain that hides the target.</summary>
    internal CameraPreset KeepOutOfTerrain(Guid key, double timeSeconds, double targetX, double targetY, double targetZ, int dimension,
        CameraPreset pose, double chest, System.Func<double, DirectorCameraShot?>? ahead)
    {
        var (x, y, z) = CameraPlanner(key).Update(timeSeconds, new DirectorCameraShot(pose.X, pose.Y, pose.Z, targetX, targetY, targetZ),
            ahead, (shot, later) => ViewClear(shot, dimension, later, chest), shot => OpenSpot(shot, dimension), (bx, by, bz) => CameraBallSolid(bx, by, bz, dimension) == true);
        return MoveCamera(pose, x, y, z, targetX, targetY, targetZ);
    }

    /// <summary>Moves the camera and turns it by as much as the direction to the target changed.</summary>
    private static CameraPreset MoveCamera(CameraPreset pose, double x, double y, double z, double targetX, double targetY, double targetZ)
    {
        if (x == pose.X && y == pose.Y && z == pose.Z) return pose;
        CameraPreset result = pose.DeepClone();
        var (oldYaw, oldPitch) = CameraFollowMath.LookAt(pose.X, pose.Y, pose.Z, targetX, targetY, targetZ);
        var (yaw, pitch) = CameraFollowMath.LookAt(x, y, z, targetX, targetY, targetZ);
        result.X = x; result.Y = y; result.Z = z;
        result.Yaw = (float)CameraFollowMath.NormalizeDegrees(pose.Yaw + yaw - oldYaw);
        result.Pitch = (float)Math.Clamp(pose.Pitch + pitch - oldPitch, -89.9d, 89.9d);
        return result;
    }

    private readonly Dictionary<Guid, DirectorReplayCameraPlanner> cameraPlanners = new();
    private DirectorReplayCameraPlanner CameraPlanner(Guid key)
    {
        if (cameraPlanners.TryGetValue(key, out DirectorReplayCameraPlanner? planner)) return planner;
        if (cameraPlanners.Count >= 64) cameraPlanners.Clear();
        return cameraPlanners[key] = new DirectorReplayCameraPlanner();
    }

    private readonly Dictionary<Guid, DirectorCameraPull> cameraPulls = new();

    /// <summary>
    /// "Keep subject visible": stops the camera in front of the first solid block between it and
    /// its subject. In at once, back slowly.
    /// </summary>
    internal CameraPreset PullBeforeWalls(Guid key, double time, double targetX, double targetY, double targetZ, int dimension, CameraPreset pose)
    {
        double dx = pose.X - targetX, dy = pose.Y - targetY, dz = pose.Z - targetZ;
        double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        if (!double.IsFinite(length) || length < 0.6d || length > 256d || pose.Dimension != dimension) return pose;
        double needed = 0d;
        // Start a little away from the subject so its own block does not count.
        for (double s = 0.6d; s <= length; s += 0.1d)
        {
            double t = s / length;
            if (CameraBallSolid(targetX + dx * t, targetY + dy * t, targetZ + dz * t, dimension, 0.2d) != true) continue;
            needed = length - Math.Max(0.3d, s - 0.2d);
            break;
        }
        if (!cameraPulls.TryGetValue(key, out DirectorCameraPull? pull))
        {
            if (cameraPulls.Count >= 64) cameraPulls.Clear();
            cameraPulls[key] = pull = new DirectorCameraPull();
        }
        double k = Math.Min(pull.Update(time, needed,
            new DirectorCameraShot(pose.X, pose.Y, pose.Z, targetX, targetY, targetZ)), length - 0.3d) / length;
        if (k <= 0d) return pose;
        CameraPreset moved = pose.DeepClone();
        moved.X -= dx * k; moved.Y -= dy * k; moved.Z -= dz * k;
        return moved;
    }

    /// <summary>The camera ball touches a full block or a collision box. Null when the terrain is not loaded.</summary>
    internal bool? CameraBallSolid(double x, double y, double z, int dimension, double radius = DirectorCameraBall.Radius)
    {
        IBlockAccessor accessor = capi.World.BlockAccessor;
        var pos = new BlockPos(0, 0, 0, dimension);
        bool unknown = false;
        for (int ix = (int)Math.Floor(x - radius); ix <= (int)Math.Floor(x + radius); ix++)
            // One lower: boxes of fences and walls reach above their own block.
            for (int iy = (int)Math.Floor(y - radius) - 1; iy <= (int)Math.Floor(y + radius); iy++)
                for (int iz = (int)Math.Floor(z - radius); iz <= (int)Math.Floor(z + radius); iz++)
                {
                    pos.Set(ix, iy, iz);
                    if (accessor.GetChunkAtBlockPos(pos) is null) { unknown = true; continue; }
                    Block block = accessor.GetBlock(pos, BlockLayersAccess.Solid);
                    if (block.Id == 0) continue;
                    bool full = true;
                    for (int face = 0; face < 6 && full; face++) full = block.SideOpaque[face];
                    if (full)
                    {
                        if (DirectorCameraBall.Touches(x, y, z, radius, ix, iy, iz, ix + 1, iy + 1, iz + 1)) return true;
                        continue;
                    }
                    if (block.GetCollisionBoxes(accessor, pos) is not { } boxes) continue;
                    foreach (Cuboidf box in boxes)
                        if (DirectorCameraBall.Touches(x, y, z, radius, ix + box.X1, iy + box.Y1, iz + box.Z1, ix + box.X2, iy + box.Y2, iz + box.Z2))
                            return true;
                }
        return unknown ? null : false;
    }

    /// <summary>Nothing hides the target (and the point <paramref name="chest"/> below it) from this spot and nothing fills the lens.</summary>
    private bool ViewClear(DirectorCameraShot shot, int dimension, bool later, double chest)
    {
        var (x, y, z, tx, ty, tz) = shot;
        // Terrain the camera has not reached yet may still be loading: that is no reason for a detour.
        if (later && capi.World.BlockAccessor.GetChunkAtBlockPos(
                new BlockPos((int)Math.Floor(x), (int)Math.Floor(y), (int)Math.Floor(z), dimension)) is null) return true;
        return LensClear(x, y, z, dimension) && LineClear(x, y, z, tx, ty, tz, dimension)
            && (chest <= 0d || LineClear(x, y, z, tx, ty - chest, tz, dimension));
    }

    /// <summary>The camera is not buried and sees at least three blocks far toward its target.</summary>
    private bool OpenSpot(DirectorCameraShot shot, int dimension)
        => LensClear(shot.X, shot.Y, shot.Z, dimension)
            && LineClear(shot.X, shot.Y, shot.Z, shot.TargetX, shot.TargetY, shot.TargetZ, dimension, 3d);

    private bool LensClear(double x, double y, double z, int dimension)
    {
        const double R = 0.4d;
        for (int i = -1; i <= 1; i++)
            for (int j = -1; j <= 1; j++)
                for (int k = -1; k <= 1; k++)
                    if (BlocksView(x + i * R, y + j * R, z + k * R, dimension)) return false;
        return true;
    }

    private bool LineClear(double x, double y, double z, double tx, double ty, double tz, int dimension,
        double farthest = double.MaxValue)
    {
        double dx = tx - x, dy = ty - y, dz = tz - z;
        double length = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        for (double s = 0.2d; s < Math.Min(farthest, length - 0.45d); s += 0.2d)
        {
            double t = s / length;
            if (BlocksView(x + dx * t, y + dy * t, z + dz * t, dimension)) return false;
        }
        return true;
    }

    /// <summary>Opaque or partial blocks, trunks, leaves and tall plants (and unloaded terrain).</summary>
    private bool BlocksView(double x, double y, double z, int dimension)
    {
        IBlockAccessor accessor = capi.World.BlockAccessor;
        var pos = new BlockPos((int)Math.Floor(x), (int)Math.Floor(y), (int)Math.Floor(z), dimension);
        if (accessor.GetChunkAtBlockPos(pos) is null) return true;
        Block block = accessor.GetBlock(pos, BlockLayersAccess.Solid);
        if (block.Id == 0) return false;
        if (block.BlockMaterial is EnumBlockMaterial.Leaves or EnumBlockMaterial.Wood or EnumBlockMaterial.Plant) return true;
        bool full = true;
        for (int face = 0; face < 6 && full; face++) full = block.SideOpaque[face];
        return full || IsCameraPointBlocked(x, y, z, dimension);
    }

    private long cutawaySetAt = -1;
    private bool cutawayApplied;

    /// <summary>
    /// Pushes the main camera's near clipping plane out to <paramref name="near"/> blocks
    /// (cutaway: everything closer is not drawn). The game rebuilds its projection from
    /// MainCamera.ZNear every frame. A watchdog restores the default when follow stops.
    /// </summary>
    private void SetCutawayNear(double near)
    {
        if (near > 0.2d)
        {
            float value = (float)Math.Min(near, 256d);
            if (!cutawayApplied) capi.Logger.Notification("[VSDirector] replay cutaway on: near plane {0:0.00} blocks", value);
            ReplayCutawayProjectionPatch.NearOverride = value;
            game.MainCamera.ZNear = value;
            cutawayApplied = true;
            cutawaySetAt = capi.ElapsedMilliseconds;
            capi.Event.RegisterCallback(_ => RestoreCutawayIfStale(), 250);
        }
        else if (cutawayApplied)
        {
            RestoreDefaultNear();
        }
    }

    private void RestoreCutawayIfStale()
    {
        if (cutawayApplied && capi.ElapsedMilliseconds - cutawaySetAt >= 200) RestoreDefaultNear();
    }

    private void RestoreDefaultNear()
    {
        ReplayCutawayProjectionPatch.NearOverride = 0f;
        game.MainCamera.ZNear = GameMath.Clamp(0.1f - ClientSettings.FieldOfView / 90f / 25f, 0.025f, 0.1f);
        cutawayApplied = false;
    }

    /// <summary>True when this player may not see underground; the free camera then cannot enter solid ground.</summary>
    internal Func<bool>? RestrictUnderground { get; set; }

    /// <summary>
    /// A small box around the camera touches an opaque full block (or unloaded
    /// terrain, which could be anything).
    /// </summary>
    private bool InsideSolid(double x, double y, double z)
    {
        const double Margin = 0.15;
        IBlockAccessor accessor = capi.World.BlockAccessor;
        var pos = new BlockPos(0, 0, 0, capi.World.Player?.Entity?.Pos.Dimension ?? 0);
        for (int ix = (int)Math.Floor(x - Margin); ix <= (int)Math.Floor(x + Margin); ix++)
            for (int iy = (int)Math.Floor(y - Margin); iy <= (int)Math.Floor(y + Margin); iy++)
                for (int iz = (int)Math.Floor(z - Margin); iz <= (int)Math.Floor(z + Margin); iz++)
                {
                    pos.Set(ix, iy, iz);
                    if (accessor.GetChunkAtBlockPos(pos) is null) return true;
                    Block block = accessor.GetBlock(pos, BlockLayersAccess.Solid);
                    if (block.Id == 0) continue;
                    bool full = true;
                    for (int face = 0; face < 6 && full; face++) full = block.SideOpaque[face];
                    if (full) return true;
                    // Partial blocks (slabs, stairs, doors, chiseled walls): their collision boxes count too.
                    if (IsCameraPointBlocked(x, y, z, pos.dimension)) return true;
                }
        return false;
    }

    private void OnMouseMove(MouseEvent e)
    {
        if ((guiOverride || workspaceInputOverride) && (!freeCameraActive || !guiPointerCameraInput))
        {
            return;
        }

        double sensitivity = config.ReplayFreeCameraMouseSensitivity;
        CameraPreset? camera = activeCamera;
        if (freeCameraActive && camera is not null)
        {
            camera.Yaw = (float)CameraFollowMath.NormalizeDegrees(camera.Yaw - e.DeltaX * sensitivity);
            double pitchDelta = e.DeltaY * sensitivity * (ClientSettings.InvertMouseYAxis ? -1d : 1d);
            camera.Pitch = (float)Math.Clamp(
                camera.Pitch + pitchDelta,
                MinNativePitchDegrees,
                MaxNativePitchDegrees);
            e.Handled = true;
            return;
        }

        FollowPlayback? follow = activeFollow;
        if (follow is { Rig.ViewMode: CameraFollowViewMode.ThirdPerson })
        {
            if (IsLocalPlayerFollowTarget(follow))
            {
                e.Handled = true;
                return;
            }

            follow.ManualOrbitOffsetDegrees = CameraFollowMath.NormalizeDegrees(
                follow.ManualOrbitOffsetDegrees - e.DeltaX * sensitivity);
            double elevationDelta = e.DeltaY * sensitivity
                * (ClientSettings.InvertMouseYAxis ? -1d : 1d);
            follow.ManualElevationDegrees = Math.Clamp(
                follow.ManualElevationDegrees + elevationDelta,
                -CameraFollowMath.MaxElevationDegrees,
                CameraFollowMath.MaxElevationDegrees);
            e.Handled = true;
        }
    }

    private bool IsLocalPlayerFollowTarget(FollowPlayback follow)
    {
        IClientPlayer? localPlayer = capi.World.Player;
        if (localPlayer is null)
        {
            return false;
        }

        return follow.Rig.TargetType == CameraFollowTargetType.Player
                && string.Equals(
                    follow.Rig.TargetPlayerUid,
                    localPlayer.PlayerUID,
                    StringComparison.Ordinal)
            || ReferenceEquals(ResolveFollowTarget(follow), localPlayer.Entity);
    }

    private int ResolveHotkeyKey(string code, GlKeys fallback)
    {
        try
        {
            return capi.Input.GetHotKeyByCode(code)?.CurrentMapping?.KeyCode ?? (int)fallback;
        }
        catch
        {
            return (int)fallback;
        }
    }

    private static bool KeyDown(bool[] keys, int key)
    {
        return (uint)key < (uint)keys.Length && keys[key];
    }

    private bool TryCreateFollowTargetPose(
        CameraFollowRig rig,
        Entity target,
        out CameraFollowTargetPose pose)
        => TryCreateFollowTargetPoseWithStableView(rig, target, null, null, out pose);

    private bool TryCreateFollowTargetPoseWithStableView(
        CameraFollowRig rig,
        Entity target,
        double? stableYawDegrees,
        double? stablePitchDegrees,
        out CameraFollowTargetPose pose)
    {
        pose = default;
        if (!IsFinite(target.Pos.X)
            || !IsFinite(target.Pos.Y)
            || !IsFinite(target.Pos.Z))
        {
            return false;
        }

        double x;
        double y;
        double z;
        double yawRadians;
        double pitchRadians;
        double rollDegrees = 0d;
        if (CameraFollowAnchors.IsWeapon(rig.Anchor)
            && DirectorHeldItemTip.TryResolveShot(capi, target, rig.Anchor, out x, out y, out z, out double tipYaw, out double tipPitch, out double tipRoll, rig.Fov))
        {
            yawRadians = tipYaw * RadiansPerDegree;
            pitchRadians = tipPitch * RadiansPerDegree;
            rollDegrees = tipRoll;
        }
        else if (rig.Anchor == CameraFollowAnchor.Head || CameraFollowAnchors.IsWeapon(rig.Anchor))
        {
            if (!DirectorEntityViewResolver.TryResolveHeadPosition(target, out x, out y, out z))
            {
                return false;
            }
            yawRadians = stableYawDegrees is double stableYaw
                ? stableYaw * RadiansPerDegree
                : DirectorEntityViewResolver.ResolveCameraYaw(target);
            pitchRadians = stablePitchDegrees is double stablePitch
                ? stablePitch * RadiansPerDegree
                : DirectorEntityViewResolver.ResolveCameraPitch(target);
        }
        else
        {
            float centerX = target.SelectionBox is null ? 0f : (target.SelectionBox.X1 + target.SelectionBox.X2) / 2f;
            float centerY = target.SelectionBox is null ? 0.9f : (target.SelectionBox.Y1 + target.SelectionBox.Y2) / 2f;
            float centerZ = target.SelectionBox is null ? 0f : (target.SelectionBox.Z1 + target.SelectionBox.Z2) / 2f;
            x = target.Pos.X + centerX;
            y = target.Pos.Y + centerY;
            z = target.Pos.Z + centerZ;
            yawRadians = DirectorEntityViewResolver.ResolveBodyYaw(target);
            pitchRadians = 0d;
        }

        if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z)
            || !IsFinite(yawRadians) || !IsFinite(pitchRadians))
        {
            return false;
        }

        pose = new CameraFollowTargetPose(
            x,
            y,
            z,
            target.Pos.Dimension,
            yawRadians * DegreesPerRadian,
            pitchRadians * DegreesPerRadian,
            rollDegrees);
        return true;
    }

    private static CameraFollowPose ResolveReplayDelayedPose(
        ReplayFollowExportState previous,
        CameraFollowRig rig,
        double timeSeconds,
        CameraFollowPose desired)
    {
        previous.History.Add(timeSeconds, desired, rig.DelaySeconds);
        return previous.History.TrySample(
            timeSeconds - CameraFollowMath.NormalizeDelay(rig.DelaySeconds),
            out CameraFollowPose delayed)
                ? delayed
                : desired;
    }

    /// <summary>First-person follows hide the target's own model; weapon shots look at the player, so they never do.</summary>
    private static bool HidesTarget(CameraFollowRig rig)
        => rig.ViewMode == CameraFollowViewMode.FirstPerson && !rig.ShowBody && !CameraFollowAnchors.IsWeapon(rig.Anchor);

    private static CameraFollowViewMode HiddenViewMode(CameraFollowRig rig)
        => HidesTarget(rig) ? CameraFollowViewMode.FirstPerson : CameraFollowViewMode.ThirdPerson;

    private bool IsFirstPersonFollowTarget(Entity localEntity)
    {
        return (activeFollow is { } follow && HidesTarget(follow.Rig)
                && ReferenceEquals(ResolveFollowTarget(follow), localEntity))
            || (replayFollowExportState is { ViewMode: CameraFollowViewMode.FirstPerson } replayFollow
                && ReferenceEquals(replayFollow.Target, localEntity));
    }

    private void RestoreHiddenFollowEntity()
    {
        if (hiddenFollowEntity is not null)
        {
            hiddenFollowEntity.IsRendered = hiddenFollowEntityWasRendered;
            hiddenFollowEntity = null;
        }
    }

    private static double CurrentFollowOrbitAngle(FollowPlayback follow)
    {
        return CameraFollowMath.NormalizeDegrees(
            follow.Rig.OrbitAngleDegrees
            + follow.ManualOrbitOffsetDegrees
            + follow.ElapsedSeconds * follow.Rig.OrbitSpeedDegreesPerSecond);
    }

    private void AdvancePath(float deltaTime)
    {
        PathPlayback? playback = activePath;
        if (playback is null || IsAutomatedPlaybackPaused || pathCompletionPending)
        {
            return;
        }

        if (float.IsFinite(deltaTime) && deltaTime > 0f)
        {
            double elementRate = DirectorPathElementTimeline.SamplePlaybackRate(
                playback.Path,
                playback.CurrentTimeSeconds,
                playback.Path.PlaybackSpeed);
            playback.ElapsedSeconds += Math.Min(deltaTime, 1f)
                * elementRate;
        }

        CameraPathTime timeline = CameraPathSampler.ResolvePlaybackTime(
            playback.Path.DurationSeconds,
            playback.ElapsedSeconds,
            playback.Path.LoopMode,
            playback.Reverse);
        if (TryEvaluatePathPose(playback.Path, timeline.TimeSeconds, out CameraPreset pose))
        {
            activeCamera = pose;
            playback.CurrentTimeSeconds = timeline.TimeSeconds;
        }

        pathCompletionPending = timeline.Completed;
    }

    private readonly DirectorCameraNudge collisionNudge = new();
    private double cameraFrameSeconds;
    private double collisionExportTime = double.NaN;

    private CameraPreset ResolveCollisionSafePose(CameraPreset requested)
    {
        // The free camera is steered by hand and may go anywhere.
        if (freeCameraActive || DirectorReplayVisualRuntime.Current?.Camera.CameraCollision != true) return requested;

        double elapsed = cameraFrameSeconds;
        cameraFrameSeconds = 0d;
        if (DirectorReplayVisualRuntime.ExportActive && DirectorReplayRuntime.Manager is { } replay)
        {
            // An export does not run in real time.
            double time = replay.PreparedCameraTimeSeconds;
            elapsed = Math.Abs(time - collisionExportTime);
            collisionExportTime = time;
        }
        if (!double.IsFinite(elapsed)) elapsed = 0d;
        var (x, y, z) = collisionNudge.Update(elapsed, requested.X, requested.Y, requested.Z,
            (bx, by, bz) => CameraBallSolid(bx, by, bz, requested.Dimension) == true);
        if (x == requested.X && y == requested.Y && z == requested.Z) return requested;
        CameraPreset resolved = requested.DeepClone();
        resolved.X = x; resolved.Y = y; resolved.Z = z;
        return resolved;
    }

    private bool IsCameraPointBlocked(double x, double y, double z, int dimension)
    {
        int blockX = (int)Math.Floor(x);
        int blockY = (int)Math.Floor(y);
        int blockZ = (int)Math.Floor(z);
        BlockPos position = new(blockX, blockY, blockZ, dimension);
        Block block = capi.World.BlockAccessor.GetBlock(position, BlockLayersAccess.Solid);
        Cuboidf[] boxes = block.GetCollisionBoxes(capi.World.BlockAccessor, position)
            ?? Array.Empty<Cuboidf>();
        const double margin = 0.055d;
        double localX = x - blockX;
        double localY = y - blockY;
        double localZ = z - blockZ;
        return boxes.Any(box =>
            localX >= box.X1 - margin && localX <= box.X2 + margin
            && localY >= box.Y1 - margin && localY <= box.Y2 + margin
            && localZ >= box.Z1 - margin && localZ <= box.Z2 + margin);
    }

    private void ApplyPathElements(CameraPath path, double timeSeconds, CameraPreset pose)
    {
        if (DirectorPathElementTimeline.TrySample(
                path,
                DirectorPathElementTrackType.LookAt,
                timeSeconds,
                out DirectorPathElementKeyframe lookAt)
            && TryResolvePathLookAtTarget(lookAt, pose.Dimension,
                out double targetX, out double targetY, out double targetZ))
        {
            double dx = targetX - pose.X;
            double dy = targetY - pose.Y;
            double dz = targetZ - pose.Z;
            double horizontal = Math.Sqrt(dx * dx + dz * dz);
            if (horizontal > 0.0000001d || Math.Abs(dy) > 0.0000001d)
            {
                pose.Yaw = (float)(Math.Atan2(-dx, -dz) * DegreesPerRadian
                    + lookAt.YawOffset);
                pose.Pitch = (float)(Math.Atan2(dy, horizontal) * DegreesPerRadian
                    + lookAt.PitchOffset);
            }
        }

        if (DirectorPathElementTimeline.TrySample(
                path,
                DirectorPathElementTrackType.Roll,
                timeSeconds,
                out DirectorPathElementKeyframe roll))
        {
            pose.Roll = roll.Roll;
        }
        if (DirectorPathElementTimeline.TrySample(
                path,
                DirectorPathElementTrackType.Fov,
                timeSeconds,
                out DirectorPathElementKeyframe fov))
        {
            pose.Fov = Math.Clamp(
                fov.Fov,
                DirectorPathElementTimeline.MinFovDegrees,
                DirectorPathElementTimeline.MaxFovDegrees);
        }
        if (DirectorPathElementTimeline.TrySample(
                path,
                DirectorPathElementTrackType.CameraShake,
                timeSeconds,
                out DirectorPathElementKeyframe shake))
        {
            double phaseX = timeSeconds * Math.PI * 2d * shake.FrequencyX;
            double phaseY = timeSeconds * Math.PI * 2d * shake.FrequencyY;
            pose.Yaw += (float)(Math.Sin(phaseX) * shake.AmplitudeX);
            pose.Pitch += (float)(Math.Sin(phaseY + Math.PI / 2d) * shake.AmplitudeY);
        }
    }

    private bool TryResolvePathLookAtTarget(
        DirectorPathElementKeyframe lookAt,
        int cameraDimension,
        out double x,
        out double y,
        out double z)
    {
        x = lookAt.X;
        y = lookAt.Y;
        z = lookAt.Z;
        if (lookAt.TargetEntityId <= 0)
        {
            return lookAt.Dimension == cameraDimension;
        }

        Entity? target = capi.World.GetEntityById(lookAt.TargetEntityId);
        if (target is null || target.Pos.Dimension != cameraDimension)
        {
            return false;
        }
        x = target.Pos.X;
        y = target.Pos.Y;
        z = target.Pos.Z;
        if (lookAt.BodyPart == "head")
        {
            x += target.LocalEyePos.X;
            y += target.LocalEyePos.Y;
            z += target.LocalEyePos.Z;
        }
        else if (lookAt.BodyPart == "body" && target.SelectionBox is Cuboidf box)
        {
            x += (box.X1 + box.X2) * 0.5d;
            y += (box.Y1 + box.Y2) * 0.5d;
            z += (box.Z1 + box.Z2) * 0.5d;
        }
        x += lookAt.OffsetX;
        y += lookAt.OffsetY;
        z += lookAt.OffsetZ;
        return true;
    }

    private void AdvanceSequence(float deltaTime)
    {
        SequencePlayback? playback = activeSequence;
        if (playback is null || IsAutomatedPlaybackPaused || sequenceCompletionPending)
        {
            return;
        }

        if (float.IsFinite(deltaTime) && deltaTime > 0f)
        {
            playback.ElapsedSeconds += Math.Min(deltaTime, 1f);
        }

        if (CameraSequenceSampler.TryResolve(
            playback.Sequence,
            playback.ElapsedSeconds,
            out CameraSequenceTime timeline))
        {
            if (timeline.ShotIndex != playback.CurrentShotIndex)
            {
                playback.CurrentShotIndex = timeline.ShotIndex;
                activeCamera = playback.Cameras[timeline.ShotIndex].DeepClone();
            }

            sequenceCompletionPending = timeline.Completed;
        }
    }

    internal void SetGuiPointerCameraInput(bool enabled)
        => guiPointerCameraInput = enabled && freeCameraActive;

    private bool IsAutomatedPlaybackPaused
        => game.IsPaused || DirectorReplayRuntime.Manager?.IsPaused == true;

    private static bool IsFinite(double value)
    {
        return !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private void StopAllControlledMovement()
    {
        if (capi.World.Player?.Entity is not EntityPlayer entity)
        {
            return;
        }

        entity.Controls?.StopAllMovement();
        entity.MountedOn?.Controls?.StopAllMovement();
    }

    private void ClearControlKey(int key)
    {
        if ((uint)key < (uint)game.KeyboardState.Length)
        {
            game.KeyboardState[key] = false;
        }
    }

    private static float GetTargetCameraDistance(PlayerCamera camera)
    {
        return TargetCameraDistanceField?.GetValue(camera) is float value ? value : camera.Tppcameradistance;
    }

    private static void SetTargetCameraDistance(PlayerCamera camera, float value)
    {
        TargetCameraDistanceField?.SetValue(camera, value);
    }

    private void OnInWorldAction(EnumEntityAction action, bool on, ref EnumHandling handling)
    {
        if (ShouldLockPlayerInput)
        {
            handling = EnumHandling.PreventSubsequent;
        }
    }

    private sealed class PathPlayback
    {
        public PathPlayback(CameraPath path, bool reverse)
        {
            Path = path;
            Reverse = reverse;
        }

        public CameraPath Path { get; }

        public bool Reverse { get; }

        public double ElapsedSeconds { get; set; }

        public double CurrentTimeSeconds { get; set; }
    }

    private sealed class SequencePlayback
    {
        public SequencePlayback(CameraSequence sequence, IReadOnlyList<CameraPreset> cameras)
        {
            Sequence = sequence;
            Cameras = cameras;
        }

        public CameraSequence Sequence { get; }

        public IReadOnlyList<CameraPreset> Cameras { get; }

        public double ElapsedSeconds { get; set; }

        public int CurrentShotIndex { get; set; }
    }

    private sealed class FollowPlayback
    {
        public FollowPlayback(CameraFollowRig rig, long targetEntityId)
        {
            Rig = rig;
            LastTargetEntityId = targetEntityId;
        }

        public CameraFollowRig Rig { get; set; }

        public CameraFollowPoseHistory History { get; } = new();

        public CameraFollowPose LastPose { get; set; }

        public long LastTargetEntityId { get; set; }

        public double ElapsedSeconds { get; set; }

        public double MissingSeconds { get; set; }

        public double ManualOrbitOffsetDegrees { get; set; }

        public double ManualElevationDegrees { get; set; }

        public bool HasStableLocalPlayerView { get; set; }

        public CameraFollowAnchor StableLocalPlayerViewAnchor { get; set; }

        public double LocalPlayerYawDegrees { get; set; }

        public double LocalPlayerPitchDegrees { get; set; }
    }

    private sealed class ReplayFollowExportState
    {
        public ReplayFollowExportState(
            Guid rigId,
            Entity target,
            CameraFollowViewMode viewMode,
            double timeSeconds,
            CameraFollowPose pose)
        {
            RigId = rigId;
            Target = target;
            ViewMode = viewMode;
            TimeSeconds = timeSeconds;
            Pose = pose;
            Presented = pose;
        }

        /// <summary>The pose actually shown (after the clear-view detour); Pose is the smoothing history.</summary>
        public CameraFollowPose Presented { get; set; }

        public Guid RigId { get; }

        public Entity Target { get; set; }

        public CameraFollowViewMode ViewMode { get; set; }

        public double TimeSeconds { get; set; }

        public CameraFollowPose Pose { get; set; }

        public CameraFollowPoseHistory History { get; } = new();
    }

    private sealed class SavedCameraState
    {
        public required Vec3d CameraPos { get; init; }

        public required bool UpdateCameraPos { get; init; }

        public required bool AllowCameraControl { get; init; }

        public required bool AllowCharacterControl { get; init; }

        public required bool ShouldRender2DOverlays { get; init; }

        public required float Fov { get; init; }

        public required float ZNear { get; init; }

        public required float Yaw { get; init; }

        public required float Pitch { get; init; }

        public required float Roll { get; init; }

        public required EnumCameraMode CameraMode { get; init; }

        public required EnumCameraMode? OverrideCameraMode { get; init; }

        public required bool EntityIsRendered { get; init; }

        public required bool TpUseFpAnimations { get; init; }

        public required bool SelfUseFpAnimations { get; init; }

        public required int TppMin { get; init; }

        public required int TppMax { get; init; }

        public required float TppDistance { get; init; }

        public required float TargetTppDistance { get; init; }

        public static SavedCameraState Capture(
            ClientMain game,
            ClientPlayer player,
            bool? allowCameraControlOverride = null,
            bool? allowCharacterControlOverride = null)
        {
            EnumCameraMode? savedOverride = player.OverrideCameraMode;
            EnumCameraMode underlyingMode;
            try
            {
                player.OverrideCameraMode = null;
                underlyingMode = player.CameraMode;
            }
            finally
            {
                player.OverrideCameraMode = savedOverride;
            }

            return new SavedCameraState
            {
                CameraPos = game.EntityPlayer.CameraPos.Clone(),
                UpdateCameraPos = game.MainCamera.UpdateCameraPos,
                AllowCameraControl = allowCameraControlOverride ?? game.AllowCameraControl,
                AllowCharacterControl = allowCharacterControlOverride ?? game.AllowCharacterControl,
                ShouldRender2DOverlays = game.ShouldRender2DOverlays,
                Fov = DirectorClientCompatibility.GetFov(game.MainCamera),
                ZNear = game.MainCamera.ZNear,
                Yaw = player.CameraYaw,
                Pitch = player.CameraPitch,
                Roll = player.CameraRoll,
                CameraMode = underlyingMode,
                OverrideCameraMode = savedOverride,
                EntityIsRendered = game.EntityPlayer.IsRendered,
                TpUseFpAnimations = player.Entity.TpAnimManager.UseFpAnmations,
                SelfUseFpAnimations = player.Entity.SelfFpAnimManager.UseFpAnmations,
                TppMin = game.MainCamera.TppCameraDistanceMin,
                TppMax = game.MainCamera.TppCameraDistanceMax,
                TppDistance = game.MainCamera.Tppcameradistance,
                TargetTppDistance = GetTargetCameraDistance(game.MainCamera)
            };
        }

        public void Restore(ClientMain game, ClientPlayer? player)
        {
            game.MainCamera.UpdateCameraPos = UpdateCameraPos;
            game.MainCamera.TppCameraDistanceMin = TppMin;
            game.MainCamera.TppCameraDistanceMax = TppMax;
            game.MainCamera.Tppcameradistance = TppDistance;
            SetTargetCameraDistance(game.MainCamera, TargetTppDistance);
            DirectorClientCompatibility.SetFov(game.MainCamera, Fov);
            game.MainCamera.ZNear = ZNear;
            game.AllowCameraControl = AllowCameraControl;
            game.AllowCharacterControl = AllowCharacterControl;
            game.ShouldRender2DOverlays = ShouldRender2DOverlays;
            game.EntityPlayer.CameraPos.Set(CameraPos);

            if (player != null)
            {
                player.Entity.IsRendered = EntityIsRendered;
                player.Entity.TpAnimManager.UseFpAnmations = TpUseFpAnimations;
                player.Entity.SelfFpAnimManager.UseFpAnmations = SelfUseFpAnimations;
                player.OverrideCameraMode = null;
                ForceCameraMode(game.MainCamera, player, CameraMode);
                player.OverrideCameraMode = OverrideCameraMode;
                player.CameraYaw = Yaw;
                player.CameraPitch = Pitch;
                player.CameraRoll = Roll;
                player.Entity.MarkShapeModified();
                player.Entity?.Controls?.StopAllMovement();
            }

            game.Reset3DProjection();
        }
    }
}
