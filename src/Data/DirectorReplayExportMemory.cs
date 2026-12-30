namespace VSDirector.Data;

/// <summary>The choices in the replay export window that apply to every replay. The range and file name belong to one replay.</summary>
public sealed record DirectorReplayExportSettings
{
    public double TimeScale { get; init; } = 1d;
    public int FramesPerSecond { get; init; } = 30;
    public int Width { get; init; } = 1920;
    public int Height { get; init; } = 1080;
    public DirectorOffscreenEncoder Encoder { get; init; } = DirectorOffscreenEncoder.Auto;
    public int VideoQuality { get; init; } = 18;
    public int VideoBitrateKbps { get; init; }
    public string SoftwarePreset { get; init; } = "medium";
    public bool IncludeAudio { get; init; } = true;
    public int AudioBitrateKbps { get; init; } = 192;
    public int SettleFrames { get; init; } = 1;
    public bool UncapFrameRate { get; init; } = true;
    public bool IncludePlayerNames { get; init; } = true;
    public string OutputDirectory { get; init; } = string.Empty;
    public string FfmpegPath { get; init; } = "ffmpeg";

    public bool IsValid()
        => double.IsFinite(TimeScale) && TimeScale is >= 0.05d and <= 20d
            && FramesPerSecond is >= 1 and <= 240
            && Width is >= 16 and <= 8192 && (Width & 1) == 0
            && Height is >= 16 and <= 8192 && (Height & 1) == 0
            && Enum.IsDefined(Encoder)
            && VideoQuality is >= 0 and <= 51
            && VideoBitrateKbps is >= 0 and <= 1000000
            && AudioBitrateKbps is >= 64 and <= 512
            && SettleFrames is >= 0 and <= 8
            && !string.IsNullOrWhiteSpace(SoftwarePreset)
            && OutputDirectory is not null
            && !string.IsNullOrWhiteSpace(FfmpegPath);
}

/// <summary>
/// The last used export settings, saved in their own file. The defaults from the
/// Settings window are saved with them, so a default changed there later still
/// takes effect instead of being hidden by the remembered value.
/// </summary>
public sealed class DirectorReplayExportMemory
{
    public const string FileName = "vsdirector-export.json";

    public DirectorReplayExportSettings? Last { get; set; }

    public DirectorReplayExportSettings? Defaults { get; set; }

    public DirectorReplayExportSettings Resolve(DirectorReplayExportSettings current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (Last is not { } last || !last.IsValid()) return current;
        if (Defaults is not { } old) return last;
        return new DirectorReplayExportSettings
        {
            TimeScale = Pick(last.TimeScale, old.TimeScale, current.TimeScale),
            FramesPerSecond = Pick(last.FramesPerSecond, old.FramesPerSecond, current.FramesPerSecond),
            Width = Pick(last.Width, old.Width, current.Width),
            Height = Pick(last.Height, old.Height, current.Height),
            Encoder = Pick(last.Encoder, old.Encoder, current.Encoder),
            VideoQuality = Pick(last.VideoQuality, old.VideoQuality, current.VideoQuality),
            VideoBitrateKbps = Pick(last.VideoBitrateKbps, old.VideoBitrateKbps, current.VideoBitrateKbps),
            SoftwarePreset = Pick(last.SoftwarePreset, old.SoftwarePreset, current.SoftwarePreset),
            IncludeAudio = Pick(last.IncludeAudio, old.IncludeAudio, current.IncludeAudio),
            AudioBitrateKbps = Pick(last.AudioBitrateKbps, old.AudioBitrateKbps, current.AudioBitrateKbps),
            SettleFrames = Pick(last.SettleFrames, old.SettleFrames, current.SettleFrames),
            UncapFrameRate = Pick(last.UncapFrameRate, old.UncapFrameRate, current.UncapFrameRate),
            IncludePlayerNames = Pick(last.IncludePlayerNames, old.IncludePlayerNames, current.IncludePlayerNames),
            OutputDirectory = Pick(last.OutputDirectory, old.OutputDirectory, current.OutputDirectory),
            FfmpegPath = Pick(last.FfmpegPath, old.FfmpegPath, current.FfmpegPath)
        };
    }

    /// <summary>Returns true when there is something new to save.</summary>
    public bool Remember(DirectorReplayExportSettings used, DirectorReplayExportSettings defaults)
    {
        ArgumentNullException.ThrowIfNull(used);
        ArgumentNullException.ThrowIfNull(defaults);
        if (!used.IsValid() || used == Last && defaults == Defaults) return false;
        Last = used;
        Defaults = defaults;
        return true;
    }

    private static T Pick<T>(T last, T oldDefault, T currentDefault)
        => EqualityComparer<T>.Default.Equals(oldDefault, currentDefault) ? last : currentDefault;
}
