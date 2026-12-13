using System.Text;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Common;
using VSDirector.Rendering;
using VSDirector.Runtime;

namespace VSDirector;

public sealed partial class VSDirectorModSystem
{
    /// <summary>
    /// Listener pose for OffscreenAudioAtPlayer: the offscreen recording hears
    /// what the local player hears (eye position and head facing).
    /// </summary>
    private DirectorOffscreenCameraPose? LocalPlayerListenerPose()
    {
        if (capi?.World?.Player?.Entity is not EntityPlayer entity)
        {
            return null;
        }

        const double degreesPerRadian = 180d / Math.PI;
        double yaw = DirectorEntityViewResolver.ResolveCameraYaw(entity);
        double pitch = DirectorEntityViewResolver.ResolveCameraPitch(entity);
        return new DirectorOffscreenCameraPose(
            entity.Pos.X + entity.LocalEyePos.X,
            entity.Pos.Y + entity.LocalEyePos.Y,
            entity.Pos.Z + entity.LocalEyePos.Z,
            entity.Pos.Dimension,
            (float)(yaw * degreesPerRadian),
            (float)(pitch * degreesPerRadian),
            0f,
            70f);
    }

    /// <summary>.director offscreen audio: what the offscreen camera can hear and why.</summary>
    internal string OffscreenAudioStatusText()
    {
        StringBuilder text = new();
        text.AppendLine("Offscreen audio listener: "
            + (config.OffscreenAudioAtPlayer ? "player position" : "offscreen camera position"));
        text.AppendLine("Game audio capture: " + (config.OffscreenCaptureDirectorAudio ? "on" : "off")
            + ", backend: " + config.LiveOffscreenBackend);

        bool serverRelay = anchorClient?.AccessKnown == true && anchorClient.AccessAllowed;
        text.AppendLine("Server sound forwarding: "
            + (anchorClient?.AccessKnown != true
                ? "unknown (server has not answered; VS Director may not be installed there)"
                : serverRelay
                    ? "available (sounds near the offscreen camera are sent to you)"
                    : "not allowed (needs VS Director on the server + remote chunk permission)"));

        DirectorLiveOffscreenSession? session = liveOffscreenSession;
        if (session is null)
        {
            text.Append("No live offscreen session running. Start one, then run this again.");
            return text.ToString();
        }

        if (!session.AudioEnabled)
        {
            text.Append("Session has no audio mixer (game and voice capture both off, or file backend).");
            return text.ToString();
        }

        var diagnostics = session.AudioDiagnostics;
        text.AppendLine($"Listener at {diagnostics.ListenerX:0.0}, {diagnostics.ListenerY:0.0}, {diagnostics.ListenerZ:0.0}");
        if (capi?.World?.Player?.Entity is Entity player)
        {
            double dx = diagnostics.ListenerX - player.Pos.X;
            double dy = diagnostics.ListenerY - player.Pos.InternalY;
            double dz = diagnostics.ListenerZ - player.Pos.Z;
            text.AppendLine($"Distance from you: {Math.Sqrt(dx * dx + dy * dy + dz * dz):0.0} blocks");
        }
        text.AppendLine($"Mirrored game sounds: {diagnostics.MirroredSources} ({diagnostics.PlayingPositionalSources} positional playing)");
        text.AppendLine($"Camera-only sounds heard (outside your range): {session.CameraOnlySoundCount}");
        text.Append($"Levels L/R: {diagnostics.LeftPeak:0.00} / {diagnostics.RightPeak:0.00}");
        if (!string.IsNullOrEmpty(session.AudioFailure))
        {
            text.Append("\nAudio failure: " + session.AudioFailure);
        }
        return text.ToString();
    }
}
