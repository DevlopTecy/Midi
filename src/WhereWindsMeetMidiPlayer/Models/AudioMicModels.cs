namespace WhereWindsMeetMidiPlayer.Models;

public enum AudioCaptureSourceMode
{
    AppProcess,
    SystemLoopback,
    LocalFile
}

public enum VoiceRouteMode
{
    MusicOnlyReplaceVoice,
    MixMusicAndVoice,
    VoiceOnlyPassthrough
}

public enum AudioMicQualityProfile
{
    HiFiStereo,
    GameVoiceOptimized
}

public sealed record AudioEndpointOption(
    string DeviceId,
    string FriendlyName,
    bool IsVirtualCable,
    bool IsDefault,
    int SampleRate = 48000,
    int Channels = 2,
    int BitsPerSample = 32,
    bool IsCaptureLoopback = false)
{
    public string FormatSummary => SampleRate > 0
        ? $"{SampleRate / 1000.0:0.#} kHz · {Channels}ch"
        : string.Empty;

    public string DisplayLabel => string.IsNullOrWhiteSpace(DeviceId)
        ? FriendlyName
        : IsCaptureLoopback
            ? $"{FriendlyName} (Loopback · {FormatSummary})"
            : IsVirtualCable
                ? $"{FriendlyName} (Virtual · {FormatSummary})"
                : (IsDefault
                    ? $"{FriendlyName} (Default · {FormatSummary})"
                    : $"{FriendlyName} ({FormatSummary})");

    public override string ToString() => DisplayLabel;
}

public sealed record AudioSessionItem(
    int ProcessId,
    string ProcessName,
    string DisplayTitle,
    float PeakLevel,
    bool IsKnownMusicOrBrowser,
    bool IsActive)
{
    public string Subtitle => ProcessId > 0
        ? (IsActive ? $"Active audio · PID {ProcessId}" : $"Idle · PID {ProcessId}")
        : DisplayTitle;

    public override string ToString() => DisplayTitle;
}

public readonly record struct AudioMicTelemetry(
    float MusicPeak,
    float MicPeak,
    float OutputPeak,
    bool IsDucking,
    bool IsLive,
    string? WarningMessage);
