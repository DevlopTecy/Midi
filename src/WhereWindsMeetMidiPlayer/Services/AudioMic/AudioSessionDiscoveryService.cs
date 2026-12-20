using System.Diagnostics;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using WhereWindsMeetMidiPlayer.Models;

namespace WhereWindsMeetMidiPlayer.Services.AudioMic;

/// <summary>
/// Discovers Windows playback/capture endpoints, Virtual Audio Cables, and live per-app audio sessions.
/// </summary>
public sealed class AudioSessionDiscoveryService
{
    private static readonly string[] VirtualOutputKeywords =
    [
        "CABLE Input",
        "VB-Audio",
        "Voicemeeter",
        "Virtual",
        "Sonar",
        "VAC",
        "Line 1"
    ];

    private static readonly string[] VirtualCaptureKeywords =
    [
        "CABLE Output",
        "Voicemeeter Out",
        "Stereo Mix",
        "What U Hear",
        "Wave Out Mix",
        "Loopback"
    ];

    private static readonly HashSet<string> KnownMusicOrBrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Spotify",
        "chrome",
        "msedge",
        "firefox",
        "brave",
        "opera",
        "vivaldi",
        "arc",
        "TIDAL",
        "AppleMusic",
        "MusicBee",
        "foobar2000",
        "vlc",
        "aimp"
    };

    private static readonly HashSet<string> ExcludedCommunicationProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Discord",
        "DiscordCanary",
        "DiscordPTB",
        "Teams",
        "ms-teams",
        "Zoom",
        "Skype",
        "Slack",
        "TeamSpeak",
        "ts3client_win64",
        "Webex"
    };

    public static bool IsExcludedVoiceApp(string? processName) =>
        !string.IsNullOrWhiteSpace(processName) && ExcludedCommunicationProcesses.Contains(processName);

    public (IReadOnlyList<AudioEndpointOption> VirtualRenderOutputs,
            IReadOnlyList<AudioEndpointOption> AllRenderOutputs,
            IReadOnlyList<AudioEndpointOption> PhysicalMicrophones) EnumerateEndpoints()
    {
        var virtualOutputs = new List<AudioEndpointOption>();
        var allOutputs = new List<AudioEndpointOption>();
        var mics = new List<AudioEndpointOption>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            string? defaultRenderId = TryGetDefaultDeviceId(enumerator, DataFlow.Render, Role.Multimedia);
            string? defaultCaptureId = TryGetDefaultDeviceId(enumerator, DataFlow.Capture, Role.Communications)
                                       ?? TryGetDefaultDeviceId(enumerator, DataFlow.Capture, Role.Multimedia);

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    var name = device.FriendlyName;
                    var isVirtual = IsVirtualRenderDevice(name);
                    var (rate, ch, bits) = TryGetMixFormat(device);
                    var option = new AudioEndpointOption(
                        device.ID,
                        name,
                        isVirtual,
                        string.Equals(device.ID, defaultRenderId, StringComparison.OrdinalIgnoreCase),
                        rate,
                        ch,
                        bits,
                        IsCaptureLoopback: false);
                    allOutputs.Add(option);
                    if (isVirtual)
                        virtualOutputs.Add(option);
                }
            }

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    var name = device.FriendlyName;
                    // Always exclude VB-Cable output from selectable mics to prevent instant self-feedback.
                    if (IsCableOutputDevice(name))
                        continue;

                    var (rate, ch, bits) = TryGetMixFormat(device);
                    var isLoopbackCap = IsVirtualCaptureLoopback(name);
                    mics.Add(new AudioEndpointOption(
                        device.ID,
                        name,
                        IsVirtualCable: false,
                        string.Equals(device.ID, defaultCaptureId, StringComparison.OrdinalIgnoreCase),
                        rate,
                        ch,
                        bits,
                        IsCaptureLoopback: isLoopbackCap));
                }
            }
        }
        catch
        {
            // Return whatever devices could be enumerated cleanly.
        }

        var orderedVirtual = virtualOutputs
            .OrderByDescending(d => d.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) && !d.FriendlyName.Contains("16ch", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(d => d.FriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(d => d.FriendlyName.Contains("Voicemeeter Input", StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var orderedAll = allOutputs
            .OrderByDescending(d => d.IsDefault)
            .ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var orderedMics = mics
            .OrderByDescending(d => d.IsDefault && !d.IsCaptureLoopback)
            .ThenBy(d => d.IsCaptureLoopback)
            .ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return (orderedVirtual, orderedAll, orderedMics);
    }

    public IReadOnlyList<AudioSessionItem> EnumerateActiveAudioSessions()
    {
        var sessionsByProcess = new Dictionary<string, AudioSessionItem>(StringComparer.OrdinalIgnoreCase);
        var currentPid = Environment.ProcessId;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    if (IsCableInputDevice(device.FriendlyName))
                        continue;

                    var manager = device.AudioSessionManager;
                    var sessions = manager.Sessions;
                    if (sessions is null)
                        continue;

                    for (var i = 0; i < sessions.Count; i++)
                    {
                        var session = sessions[i];
                        if (session.IsSystemSoundsSession)
                            continue;

                        var pid = (int)session.GetProcessID;
                        if (pid <= 0 || pid == currentPid)
                            continue;

                        if (session.State == AudioSessionState.AudioSessionStateExpired)
                            continue;

                        string procName;
                        string windowTitle = string.Empty;
                        try
                        {
                            using var proc = Process.GetProcessById(pid);
                            procName = proc.ProcessName;
                            windowTitle = proc.MainWindowTitle;
                        }
                        catch
                        {
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(procName) || IsExcludedVoiceApp(procName))
                            continue;

                        float peak = 0f;
                        try
                        {
                            peak = Math.Clamp(session.AudioMeterInformation.MasterPeakValue, 0f, 1f);
                        }
                        catch
                        {
                            peak = 0f;
                        }

                        var isKnown = KnownMusicOrBrowserProcesses.Contains(procName);
                        var isActive = session.State == AudioSessionState.AudioSessionStateActive || peak > 0.002f;
                        var friendlyTitle = FormatSessionTitle(procName, windowTitle, session.DisplayName);

                        if (sessionsByProcess.TryGetValue(procName, out var existing))
                        {
                            // Keep the process instance that actually has active audio or a better window title.
                            if ((isActive && !existing.IsActive) || peak > existing.PeakLevel)
                            {
                                sessionsByProcess[procName] = new AudioSessionItem(
                                    pid,
                                    procName,
                                    friendlyTitle,
                                    Math.Max(peak, existing.PeakLevel),
                                    isKnown,
                                    isActive || existing.IsActive);
                            }
                        }
                        else
                        {
                            sessionsByProcess[procName] = new AudioSessionItem(
                                pid,
                                procName,
                                friendlyTitle,
                                peak,
                                isKnown,
                                isActive);
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore transient CoreAudio session enumeration errors.
        }

        return sessionsByProcess.Values
            .OrderByDescending(s => s.IsKnownMusicOrBrowser)
            .ThenByDescending(s => s.IsActive)
            .ThenByDescending(s => s.PeakLevel)
            .ThenBy(s => s.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<AudioEndpointOption> EnumerateLoopbackSources(string? excludedVirtualOutputId = null)
    {
        var sources = new List<AudioEndpointOption>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var defaultRenderId = TryGetDefaultDeviceId(enumerator, DataFlow.Render, Role.Multimedia);
            var excludedPairedCaptureId = string.Empty;

            if (!string.IsNullOrWhiteSpace(excludedVirtualOutputId))
            {
                try
                {
                    using var vDev = enumerator.GetDevice(excludedVirtualOutputId);
                    excludedPairedCaptureId = ResolvePairedVirtualCaptureDevice(vDev.FriendlyName)?.DeviceId ?? string.Empty;
                }
                catch
                {
                    // Ignore missing device ID.
                }
            }

            // 1) All active playback devices (WASAPI Loopback captures their clean digital mix without speaker bleed).
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    if (string.Equals(device.ID, excludedVirtualOutputId, StringComparison.OrdinalIgnoreCase))
                        continue;

                    var name = device.FriendlyName;
                    if (name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("CABLE In 16ch", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var (rate, ch, bits) = TryGetMixFormat(device);
                    var isVirtual = IsVirtualRenderDevice(name);
                    sources.Add(new AudioEndpointOption(
                        device.ID,
                        name,
                        isVirtual,
                        string.Equals(device.ID, defaultRenderId, StringComparison.OrdinalIgnoreCase),
                        rate,
                        ch,
                        bits,
                        IsCaptureLoopback: false));
                }
            }

            // 2) Hardware / driver loopback capture interfaces (Stereo Mix, What U Hear, Voicemeeter Out, etc.).
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    var name = device.FriendlyName;
                    if (!IsVirtualCaptureLoopback(name))
                        continue;

                    if (string.Equals(device.ID, excludedPairedCaptureId, StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var (rate, ch, bits) = TryGetMixFormat(device);
                    sources.Add(new AudioEndpointOption(
                        device.ID,
                        name,
                        IsVirtualCable: false,
                        IsDefault: false,
                        rate,
                        ch,
                        bits,
                        IsCaptureLoopback: true));
                }
            }
        }
        catch
        {
            // Return discovered sources cleanly.
        }

        return sources
            .OrderByDescending(d => d.IsDefault && !d.IsVirtualCable && !d.IsCaptureLoopback)
            .ThenBy(d => d.IsVirtualCable || d.IsCaptureLoopback)
            .ThenBy(d => d.FriendlyName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public string? CheckEndpointQualityHealth(AudioEndpointOption? virtualOutput, AudioEndpointOption? loopbackSource)
    {
        if (virtualOutput is null)
            return null;

        if ((virtualOutput.FriendlyName.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase)
             || (loopbackSource?.FriendlyName.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase) ?? false))
            && !IsVoicemeeterRunning())
        {
            return "Voicemeeter is not running — Voicemeeter endpoints output silence until Voicemeeter is open. Switch Virtual Cable Output to CABLE Input or start Voicemeeter.";
        }

        var paired = ResolvePairedVirtualCaptureDevice(virtualOutput.FriendlyName);
        if (virtualOutput.SampleRate is > 0 and < 44100)
            return $"Low quality format on {virtualOutput.FriendlyName} ({virtualOutput.SampleRate} Hz). Set it to 24-bit, 48000 Hz in Windows Sound Settings.";

        if (paired is not null && paired.Channels > 2)
            return $"{paired.FriendlyName} is set to {paired.Channels}ch ({paired.FormatSummary}) — Discord & games often mute or muffle >2ch mics. Click Fix → Properties → Advanced → 2 channel, 24 bit, 48000 Hz.";

        if (paired is not null && paired.SampleRate is > 0 and < 44100)
            return $"Low sample rate on {paired.FriendlyName} ({paired.SampleRate} Hz). Open Recording Settings → Properties → Advanced → 2 channel, 24 bit, 48000 Hz (Studio Quality).";

        if (paired is not null && paired.BitsPerSample is > 0 and < 24)
            return $"{paired.FriendlyName} is on {paired.BitsPerSample}-bit ({paired.FormatSummary}). Raise it to 2 channel, 24 bit, 48000 or 96000 Hz (Studio Quality) in Recording Settings for maximum headroom & clarity.";

        if (paired is not null && virtualOutput.SampleRate > 0 && paired.SampleRate > 0 && virtualOutput.SampleRate != paired.SampleRate)
            return $"Sample-rate mismatch: {virtualOutput.FriendlyName} is {virtualOutput.SampleRate / 1000.0:0.#} kHz while {paired.FriendlyName} is {paired.SampleRate / 1000.0:0.#} kHz. Match both at 48000 Hz.";

        if (loopbackSource is not null && virtualOutput.SampleRate > 0 && loopbackSource.SampleRate is > 0 and < 44100)
            return $"Loopback source {loopbackSource.FriendlyName} is set to {loopbackSource.SampleRate} Hz. Raise it to 48000 Hz for clean music quality.";

        if (loopbackSource is not null && !loopbackSource.IsCaptureLoopback && HasActiveAudioEnhancements(loopbackSource.DeviceId))
            return $"{loopbackSource.FriendlyName} has Windows Audio Enhancements / EQ enabled — this alters Loopback audio (often sounding boxy or radio-like). Use 'Spotify / Browser' mode for clean digital capture, or disable Audio Enhancements in Windows Sound Settings.";

        return null;
    }

    public static bool HasActiveAudioEnhancements(string? renderDeviceId)
    {
        if (string.IsNullOrWhiteSpace(renderDeviceId))
            return false;

        try
        {
            var lastDot = renderDeviceId.LastIndexOf('.');
            var guid = lastDot >= 0 ? renderDeviceId[(lastDot + 1)..] : renderDeviceId;
            if (!guid.StartsWith('{') || !guid.EndsWith('}'))
                return false;

            var fxPath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{guid}\FxProperties";
            using var key = Registry.LocalMachine.OpenSubKey(fxPath);
            if (key is null)
                return false;

            // PKEY_AudioEndpoint_Disable_SysFx: {1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5 == 1 disables APO enhancements.
            var disableVal = key.GetValue("{1da5d803-d492-4edd-8c23-e0c0ffee7f0e},5");
            if (disableVal is int disabledInt && disabledInt == 1)
                return false;

            var valueNames = key.GetValueNames();
            return valueNames.Count(n => n.StartsWith('{')) > 2;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsVoicemeeterRunning()
    {
        try
        {
            foreach (var name in new[] { "voicemeeter", "voicemeeter8", "voicemeeter8x64", "voicemeeterpro", "voicemeeterpro_x64" })
            {
                var procs = Process.GetProcessesByName(name);
                var running = procs.Length > 0;
                foreach (var p in procs) p.Dispose();
                if (running)
                    return true;
            }
        }
        catch
        {
            // Assume running if process inspection is unavailable.
        }

        return false;
    }

    private static bool IsCableInputDevice(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && (friendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase)
            || friendlyName.Contains("CABLE In 16ch", StringComparison.OrdinalIgnoreCase));

    private static bool IsCableOutputDevice(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && friendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase);

    private static (int SampleRate, int Channels, int BitsPerSample) TryGetMixFormat(MMDevice device)
    {
        try
        {
            var fmt = device.AudioClient.MixFormat;
            if (fmt is not null && fmt.SampleRate > 0)
                return (fmt.SampleRate, Math.Max(1, fmt.Channels), Math.Max(16, fmt.BitsPerSample));
        }
        catch
        {
            // Some idle endpoints disallow AudioClient access until activated.
        }

        return (48000, 2, 32);
    }

    public static bool IsVirtualRenderDevice(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && VirtualOutputKeywords.Any(k => friendlyName.Contains(k, StringComparison.OrdinalIgnoreCase));

    public static bool IsVirtualCaptureLoopback(string? friendlyName) =>
        !string.IsNullOrWhiteSpace(friendlyName)
        && VirtualCaptureKeywords.Any(k => friendlyName.Contains(k, StringComparison.OrdinalIgnoreCase));

    public AudioEndpointOption? ResolvePairedVirtualCaptureDevice(string? virtualRenderFriendlyName)
    {
        if (string.IsNullOrWhiteSpace(virtualRenderFriendlyName))
            return null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var captures = enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                .Select(d =>
                {
                    using (d)
                    {
                        var (rate, ch, bits) = TryGetMixFormat(d);
                        return new AudioEndpointOption(d.ID, d.FriendlyName, IsVirtualCable: true, IsDefault: false, rate, ch, bits, IsCaptureLoopback: true);
                    }
                })
                .ToList();

            string? expectedToken = null;
            if (virtualRenderFriendlyName.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
                expectedToken = "CABLE Output";
            else if (virtualRenderFriendlyName.Contains("CABLE In 16ch", StringComparison.OrdinalIgnoreCase))
                expectedToken = "CABLE Output";
            else if (virtualRenderFriendlyName.Contains("Voicemeeter AUX", StringComparison.OrdinalIgnoreCase))
                expectedToken = "Voicemeeter Out B2";
            else if (virtualRenderFriendlyName.Contains("Voicemeeter VAIO3", StringComparison.OrdinalIgnoreCase))
                expectedToken = "Voicemeeter Out B3";
            else if (virtualRenderFriendlyName.Contains("Voicemeeter Input", StringComparison.OrdinalIgnoreCase))
                expectedToken = "Voicemeeter Out B1";

            if (expectedToken is not null)
            {
                var exact = captures.FirstOrDefault(c => c.FriendlyName.Contains(expectedToken, StringComparison.OrdinalIgnoreCase));
                if (exact is not null)
                    return exact;
            }

            var swapped = virtualRenderFriendlyName.Replace("Input", "Output", StringComparison.OrdinalIgnoreCase);
            return captures.FirstOrDefault(c => c.FriendlyName.Equals(swapped, StringComparison.OrdinalIgnoreCase))
                ?? captures.FirstOrDefault(c => c.FriendlyName.Contains("CABLE Output", StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return null;
        }
    }

    public bool CheckVirtualCableDependency(out string summary)
    {
        var (virtualOuts, _, _) = EnumerateEndpoints();
        foreach (var outOpt in virtualOuts)
        {
            var paired = ResolvePairedVirtualCaptureDevice(outOpt.FriendlyName);
            if (paired is not null)
            {
                summary = $"{outOpt.FriendlyName} → {paired.FriendlyName}";
                return true;
            }
        }

        summary = "VB-Audio Virtual Cable (CABLE Input / CABLE Output) was not found.";
        return false;
    }

    public static string? DetectBluetoothMicConflict(string? physicalMicFriendlyName, IEnumerable<AudioEndpointOption> allRenderOutputs)
    {
        if (string.IsNullOrWhiteSpace(physicalMicFriendlyName))
            return null;

        const string headsetPrefix = "Headset (";
        if (!physicalMicFriendlyName.StartsWith(headsetPrefix, StringComparison.OrdinalIgnoreCase))
            return null;

        var inner = physicalMicFriendlyName[headsetPrefix.Length..].TrimEnd(')');
        if (inner.EndsWith(" Hands-Free", StringComparison.OrdinalIgnoreCase))
            inner = inner[..^" Hands-Free".Length].Trim();

        if (string.IsNullOrWhiteSpace(inner))
            return null;

        var matchingHeadphones = allRenderOutputs.FirstOrDefault(r =>
            !r.IsVirtualCable
            && r.FriendlyName.Contains("Headphones", StringComparison.OrdinalIgnoreCase)
            && r.FriendlyName.Contains(inner, StringComparison.OrdinalIgnoreCase));

        if (matchingHeadphones is null)
            return null;

        return $"Bluetooth headset mic ({physicalMicFriendlyName}) conflicts with stereo playback ({matchingHeadphones.FriendlyName}) when active — this can mute music/voice in Mix mode. Use a wired/USB/laptop mic, or stick to Replace Voice.";
    }

    private static string? TryGetDefaultDeviceId(MMDeviceEnumerator enumerator, DataFlow flow, Role role)
    {
        try
        {
            using var dev = enumerator.GetDefaultAudioEndpoint(flow, role);
            return dev.ID;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatSessionTitle(string processName, string mainWindowTitle, string? displayName)
    {
        var baseLabel = processName.ToLowerInvariant() switch
        {
            "spotify" => "Spotify",
            "chrome" => "Google Chrome",
            "msedge" => "Microsoft Edge",
            "firefox" => "Mozilla Firefox",
            "brave" => "Brave Browser",
            "opera" => "Opera",
            "vivaldi" => "Vivaldi",
            _ => !string.IsNullOrWhiteSpace(displayName) && !displayName.StartsWith("@", StringComparison.Ordinal)
                ? displayName.Trim()
                : processName
        };

        if (string.IsNullOrWhiteSpace(mainWindowTitle))
            return baseLabel;

        var trimmed = mainWindowTitle.Trim();
        if (trimmed.Length > 44)
            trimmed = trimmed[..41] + "...";

        return trimmed.Equals(baseLabel, StringComparison.OrdinalIgnoreCase)
            ? baseLabel
            : $"{baseLabel} — {trimmed}";
    }
}
