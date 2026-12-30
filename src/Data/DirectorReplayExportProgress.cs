namespace VSDirector.Data;

/// <summary>
/// The percentage shown for a replay export. The video frames end at 98 %, mixing
/// the sound goes on to 99 %, and only a finished file shows 100 %.
/// </summary>
public static class DirectorReplayExportProgress
{
    public const double VideoShare = 0.98d;

    public const double BeforeDone = 0.99d;

    public static double Working(long completedFrames, long totalFrames, double audioProgress)
    {
        if (totalFrames <= 0L) return 0d;
        if (completedFrames < totalFrames)
            return VideoShare * Math.Clamp(completedFrames / (double)totalFrames, 0d, 1d);
        double audio = double.IsFinite(audioProgress) ? Math.Clamp(audioProgress, 0d, 1d) : 0d;
        return VideoShare + (BeforeDone - VideoShare) * audio;
    }
}
