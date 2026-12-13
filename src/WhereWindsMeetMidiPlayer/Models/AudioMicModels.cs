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

public sealed record AudioEndpointOption(
    string DeviceId,
    string FriendlyName,
    bool IsVirtualCable,
    bool IsDefault)
{
    public string DisplayLabel => IsVirtualCable
        ? $"{FriendlyName} (Virtual)"
        : (IsDefault ? $"{FriendlyName} (Default)" : FriendlyName);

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
