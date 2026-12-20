using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using WhereWindsMeetMidiPlayer.Models;

namespace WhereWindsMeetMidiPlayer.Services.AudioMic;

/// <summary>
/// Real-time 48 kHz WASAPI router that captures Spotify/browser/system audio or local files
/// and streams them into a Virtual Audio Cable render endpoint instead of (or mixed with) microphone voice.
/// </summary>
public sealed class AudioMicRouterService : IDisposable
{
    private readonly object _gate = new();
    private readonly LocalAudioDeckSampleProvider _localDeck = new();

    private IWaveIn? _musicCapture;
    private BufferedWaveProvider? _musicBuffer;
    private WasapiCapture? _micCapture;
    private BufferedWaveProvider? _micBuffer;

    private MusicDuckingSampleProvider? _musicDsp;
    private MicVoiceSampleProvider? _micDsp;
    private GameVoiceMasterSampleProvider? _voiceMasterDsp;
    private OutputMonitorTeeSampleProvider? _outputTee;

    private WasapiOut? _virtualOut;
    private WasapiOut? _monitorOut;
    private BufferedWaveProvider? _monitorBuffer;

    private string? _lastWarning;
    private bool _isLive;
    private bool _stoppingIntentionally;
    private bool _disposed;

    private AudioCaptureSourceMode _sourceMode = AudioCaptureSourceMode.AppProcess;
    private VoiceRouteMode _voiceRouteMode = VoiceRouteMode.MusicOnlyReplaceVoice;
    private AudioMicQualityProfile _qualityProfile = AudioMicQualityProfile.HiFiStereo;
    private bool _autoDucking = true;
    private float _musicGain = 0.85f;
    private float _voiceGain = 1.0f;

    public LocalAudioDeckSampleProvider LocalDeck => _localDeck;

    public bool IsLive
    {
        get { lock (_gate) return _isLive; }
    }

    public event EventHandler<string>? RoutingStoppedUnexpectedly;

    public void UpdateRoutingControls(
        VoiceRouteMode routeMode,
        int musicVolumePercent,
        int voiceVolumePercent,
        bool autoDucking,
        AudioMicQualityProfile? qualityProfile = null)
    {
        lock (_gate)
        {
            _voiceRouteMode = routeMode;
            _musicGain = Math.Clamp(musicVolumePercent, 0, 200) / 100f;
            _voiceGain = Math.Clamp(voiceVolumePercent, 0, 150) / 100f;
            _autoDucking = autoDucking;
            if (qualityProfile is { } qp)
                _qualityProfile = qp;

            if (_musicDsp is not null)
            {
                _musicDsp.Gain = _musicGain;
                _musicDsp.AutoDucking = autoDucking && routeMode == VoiceRouteMode.MixMusicAndVoice;
                _musicDsp.MuteMusicToOutput = routeMode == VoiceRouteMode.VoiceOnlyPassthrough;
            }

            if (_micDsp is not null)
            {
                _micDsp.Gain = _voiceGain;
                _micDsp.MuteMicToOutput = routeMode == VoiceRouteMode.MusicOnlyReplaceVoice;
            }

            if (_voiceMasterDsp is not null)
                _voiceMasterDsp.Bypass = _qualityProfile == AudioMicQualityProfile.HiFiStereo;
        }
    }

    public void Start(
        string virtualOutputDeviceId,
        AudioCaptureSourceMode sourceMode,
        int? targetProcessId,
        string? loopbackDeviceId,
        string? physicalMicDeviceId,
        bool monitorLocally,
        string? monitorDeviceId,
        VoiceRouteMode routeMode,
        int musicVolumePercent,
        int voiceVolumePercent,
        bool autoDucking,
        bool loopbackIsCaptureDevice = false,
        AudioMicQualityProfile qualityProfile = AudioMicQualityProfile.HiFiStereo)
    {
        if (string.IsNullOrWhiteSpace(virtualOutputDeviceId))
            throw new InvalidOperationException("No virtual microphone output device selected (install VB-Audio Virtual Cable first).");

        Stop();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _stoppingIntentionally = false;
            _lastWarning = null;
            _sourceMode = sourceMode;
            _voiceRouteMode = routeMode;
            _qualityProfile = qualityProfile;
            _musicGain = Math.Clamp(musicVolumePercent, 0, 200) / 100f;
            _voiceGain = Math.Clamp(voiceVolumePercent, 0, 150) / 100f;
            _autoDucking = autoDucking;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var virtualOutDevice = enumerator.GetDevice(virtualOutputDeviceId);
                var endpointRate = 48000;
                try { endpointRate = virtualOutDevice.AudioClient.MixFormat.SampleRate; } catch { }
                var targetFormat = AudioFormatNormalizer.CreateStereoFloatFormat(endpointRate);
                _localDeck.SetTargetSampleRate(targetFormat.SampleRate);

                var mixer = new MixingSampleProvider(targetFormat)
                {
                    ReadFully = true
                };

                // 1) Physical Microphone branch — ONLY open when voice actually needs to be mixed or passed through.
                //    Leaving Bluetooth HFP mics closed in Replace Voice mode prevents Bluetooth headsets from switching
                //    into low-bandwidth call mode or muting playback audio.
                if (routeMode != VoiceRouteMode.MusicOnlyReplaceVoice && !string.IsNullOrWhiteSpace(physicalMicDeviceId))
                {
                    try
                    {
                        var micDevice = enumerator.GetDevice(physicalMicDeviceId);
                        var micCap = new WasapiCapture(micDevice, useEventSync: true, audioBufferMillisecondsLength: 25);
                        var micBuf = new BufferedWaveProvider(micCap.WaveFormat)
                        {
                            BufferDuration = TimeSpan.FromMilliseconds(600),
                            DiscardOnBufferOverflow = true,
                            ReadFully = false
                        };
                        micCap.DataAvailable += (_, e) =>
                        {
                            if (e.BytesRecorded > 0)
                                micBuf.AddSamples(e.Buffer, 0, e.BytesRecorded);
                        };
                        micCap.RecordingStopped += (_, e) =>
                        {
                            if (e.Exception is not null)
                                _lastWarning = $"Microphone capture interrupted: {e.Exception.Message}";
                        };

                        var micNormalized = new JitterPrefillSampleProvider(
                            micBuf,
                            AudioFormatNormalizer.ToTargetStereo(micBuf.ToSampleProvider(), targetFormat.SampleRate),
                            prefillMs: 40);
                        var micProvider = new MicVoiceSampleProvider(micNormalized)
                        {
                            Gain = _voiceGain,
                            MuteMicToOutput = routeMode == VoiceRouteMode.MusicOnlyReplaceVoice
                        };

                        mixer.AddMixerInput(micProvider);
                        _micCapture = micCap;
                        _micBuffer = micBuf;
                        _micDsp = micProvider;
                    }
                    catch (Exception ex)
                    {
                        _lastWarning = $"Physical mic unavailable ({ex.Message}); streaming music only.";
                    }
                }

                // 2) Music Source branch
                ISampleProvider rawMusicSampleSource;
                if (sourceMode == AudioCaptureSourceMode.LocalFile)
                {
                    rawMusicSampleSource = _localDeck;
                    if (_localDeck.HasFile && !_localDeck.IsPlaying)
                        _localDeck.Play();
                }
                else
                {
                    IWaveIn capture;
                    if (sourceMode == AudioCaptureSourceMode.AppProcess
                        && targetProcessId is > 0
                        && ProcessLoopbackCapture.IsSupported)
                    {
                        capture = new ProcessLoopbackCapture(targetProcessId.Value)
                        {
                            WaveFormat = targetFormat
                        };
                    }
                    else if (loopbackIsCaptureDevice && !string.IsNullOrWhiteSpace(loopbackDeviceId))
                    {
                        var loopbackCapDev = enumerator.GetDevice(loopbackDeviceId);
                        capture = new WasapiCapture(loopbackCapDev, useEventSync: true, audioBufferMillisecondsLength: 20);
                    }
                    else
                    {
                        if (sourceMode == AudioCaptureSourceMode.AppProcess && !ProcessLoopbackCapture.IsSupported)
                            _lastWarning = "Per-app isolation needs Windows 10 21H2+ or Windows 11; using system audio fallback.";

                        var loopbackDevice = !string.IsNullOrWhiteSpace(loopbackDeviceId)
                            ? enumerator.GetDevice(loopbackDeviceId)
                            : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                        capture = new WasapiLoopbackCapture(loopbackDevice);
                    }

                    var musicBuf = new BufferedWaveProvider(capture.WaveFormat)
                    {
                        BufferDuration = TimeSpan.FromMilliseconds(500),
                        DiscardOnBufferOverflow = true,
                        ReadFully = false
                    };
                    capture.DataAvailable += (_, e) =>
                    {
                        if (e.BytesRecorded > 0)
                            musicBuf.AddSamples(e.Buffer, 0, e.BytesRecorded);
                    };
                    capture.RecordingStopped += (_, e) =>
                    {
                        if (e.Exception is not null)
                        {
                            _lastWarning = e.Exception.Message;
                            _ = Task.Run(() =>
                            {
                                Stop();
                                RoutingStoppedUnexpectedly?.Invoke(this, e.Exception.Message);
                            });
                        }
                    };

                    _musicCapture = capture;
                    _musicBuffer = musicBuf;
                    rawMusicSampleSource = new JitterPrefillSampleProvider(
                        musicBuf,
                        AudioFormatNormalizer.ToTargetStereo(musicBuf.ToSampleProvider(), targetFormat.SampleRate),
                        prefillMs: 55);
                }

                var musicDsp = new MusicDuckingSampleProvider(
                    rawMusicSampleSource,
                    () => _micDsp?.IsSpeaking ?? false)
                {
                    Gain = _musicGain,
                    AutoDucking = _autoDucking && routeMode == VoiceRouteMode.MixMusicAndVoice,
                    MuteMusicToOutput = routeMode == VoiceRouteMode.VoiceOnlyPassthrough
                };

                mixer.AddMixerInput(musicDsp);
                _musicDsp = musicDsp;

                // 3) Optional local headphone monitor (prevents double-pull by using monitor buffer tee)
                BufferedWaveProvider? monBuf = null;
                WasapiOut? monOut = null;
                if (monitorLocally && !string.IsNullOrWhiteSpace(monitorDeviceId))
                {
                    try
                    {
                        if (!string.Equals(monitorDeviceId, virtualOutputDeviceId, StringComparison.OrdinalIgnoreCase))
                        {
                            var monDev = enumerator.GetDevice(monitorDeviceId);
                            monBuf = new BufferedWaveProvider(targetFormat)
                            {
                                BufferDuration = TimeSpan.FromMilliseconds(240),
                                DiscardOnBufferOverflow = true,
                                ReadFully = true
                            };
                            monOut = new WasapiOut(monDev, AudioClientShareMode.Shared, useEventSync: true, latency: 55);
                            monOut.Init(monBuf);
                        }
                    }
                    catch (Exception ex)
                    {
                        _lastWarning = $"Local monitor unavailable ({ex.Message}).";
                        monOut?.Dispose();
                        monOut = null;
                        monBuf = null;
                    }
                }

                var voiceMaster = new GameVoiceMasterSampleProvider(
                    mixer,
                    bypass: _qualityProfile == AudioMicQualityProfile.HiFiStereo);
                var outputTee = new OutputMonitorTeeSampleProvider(voiceMaster, monBuf);
                var virtualOut = new WasapiOut(virtualOutDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 55);
                virtualOut.PlaybackStopped += (_, e) =>
                {
                    bool intentional;
                    lock (_gate) intentional = _stoppingIntentionally || !_isLive;
                    if (intentional)
                        return;

                    var reason = e.Exception?.Message ?? "Virtual cable stream was reset by Windows (e.g. format changed).";
                    _ = Task.Run(() =>
                    {
                        Stop();
                        RoutingStoppedUnexpectedly?.Invoke(this, reason);
                    });
                };
                virtualOut.Init(outputTee);

                _voiceMasterDsp = voiceMaster;
                _outputTee = outputTee;
                _virtualOut = virtualOut;
                _monitorBuffer = monBuf;
                _monitorOut = monOut;

                _musicCapture?.StartRecording();
                _micCapture?.StartRecording();
                _virtualOut.Play();
                _monitorOut?.Play();
                _isLive = true;
            }
            catch
            {
                if (sourceMode == AudioCaptureSourceMode.LocalFile)
                    _localDeck.Pause();
                var handles = DetachHandlesLocked();
                StopAndDisposeHandles(handles);
                throw;
            }
        }
    }

    public void Stop()
    {
        DetachedHandles handles;
        lock (_gate)
        {
            handles = DetachHandlesLocked();
        }
        StopAndDisposeHandles(handles);
    }

    public AudioMicTelemetry GetTelemetrySnapshot()
    {
        lock (_gate)
        {
            return new AudioMicTelemetry(
                MusicPeak: _musicDsp?.PeakLevel ?? 0f,
                MicPeak: _micDsp?.PeakLevel ?? 0f,
                OutputPeak: _outputTee?.PeakLevel ?? 0f,
                IsDucking: _musicDsp?.IsDuckingNow ?? false,
                IsLive: _isLive,
                WarningMessage: _lastWarning);
        }
    }

    public async Task PlayTestToneAsync(string virtualOutputDeviceId, int durationMs = 1400)
    {
        if (string.IsNullOrWhiteSpace(virtualOutputDeviceId))
            throw new InvalidOperationException("No virtual output device selected.");

        await Task.Run(() =>
        {
            using var enumerator = new MMDeviceEnumerator();
            using var device = enumerator.GetDevice(virtualOutputDeviceId);
            var endpointRate = 48000;
            try { endpointRate = device.AudioClient.MixFormat.SampleRate; } catch { }
            var format = AudioFormatNormalizer.CreateStereoFloatFormat(endpointRate);
            var tone = new SignalGenerator(format.SampleRate, format.Channels)
            {
                Gain = 0.45,
                Frequency = 440,
                Type = SignalGeneratorType.Sin
            };
            using var testOut = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 40);
            testOut.Init(tone);
            testOut.Play();
            Thread.Sleep(Math.Clamp(durationMs, 300, 4000));
            testOut.Stop();
        });
    }

    private readonly record struct DetachedHandles(
        IWaveIn? MusicCapture,
        WasapiCapture? MicCapture,
        WasapiOut? VirtualOut,
        WasapiOut? MonitorOut,
        BufferedWaveProvider? MusicBuffer,
        BufferedWaveProvider? MicBuffer,
        BufferedWaveProvider? MonitorBuffer);

    private DetachedHandles DetachHandlesLocked()
    {
        _stoppingIntentionally = true;
        _isLive = false;

        var handles = new DetachedHandles(
            _musicCapture,
            _micCapture,
            _virtualOut,
            _monitorOut,
            _musicBuffer,
            _micBuffer,
            _monitorBuffer);

        _musicCapture = null;
        _micCapture = null;
        _virtualOut = null;
        _monitorOut = null;
        _musicBuffer = null;
        _micBuffer = null;
        _monitorBuffer = null;

        _musicDsp = null;
        _micDsp = null;
        _voiceMasterDsp = null;
        _outputTee = null;

        return handles;
    }

    private static void StopAndDisposeHandles(DetachedHandles handles)
    {
        // Stop render outputs BEFORE capture sources so no playback callback is waiting on buffers.
        try { handles.VirtualOut?.Stop(); } catch { }
        try { handles.MonitorOut?.Stop(); } catch { }
        try { handles.MusicCapture?.StopRecording(); } catch { }
        try { handles.MicCapture?.StopRecording(); } catch { }

        try { handles.MusicBuffer?.ClearBuffer(); } catch { }
        try { handles.MicBuffer?.ClearBuffer(); } catch { }
        try { handles.MonitorBuffer?.ClearBuffer(); } catch { }

        try { handles.VirtualOut?.Dispose(); } catch { }
        try { handles.MonitorOut?.Dispose(); } catch { }
        try { handles.MusicCapture?.Dispose(); } catch { }
        try { handles.MicCapture?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        DetachedHandles handles;
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            handles = DetachHandlesLocked();
        }

        StopAndDisposeHandles(handles);
        _localDeck.Dispose();
    }
}
