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
    private OutputMonitorTeeSampleProvider? _outputTee;

    private WasapiOut? _virtualOut;
    private WasapiOut? _monitorOut;
    private BufferedWaveProvider? _monitorBuffer;

    private string? _lastWarning;
    private bool _isLive;
    private bool _disposed;

    private AudioCaptureSourceMode _sourceMode = AudioCaptureSourceMode.AppProcess;
    private VoiceRouteMode _voiceRouteMode = VoiceRouteMode.MusicOnlyReplaceVoice;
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
        bool autoDucking)
    {
        lock (_gate)
        {
            _voiceRouteMode = routeMode;
            _musicGain = Math.Clamp(musicVolumePercent, 0, 200) / 100f;
            _voiceGain = Math.Clamp(voiceVolumePercent, 0, 150) / 100f;
            _autoDucking = autoDucking;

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
        bool autoDucking)
    {
        if (string.IsNullOrWhiteSpace(virtualOutputDeviceId))
            throw new InvalidOperationException("No virtual microphone output device selected (install VB-Audio Virtual Cable first).");

        Stop();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _lastWarning = null;
            _sourceMode = sourceMode;
            _voiceRouteMode = routeMode;
            _musicGain = Math.Clamp(musicVolumePercent, 0, 200) / 100f;
            _voiceGain = Math.Clamp(voiceVolumePercent, 0, 150) / 100f;
            _autoDucking = autoDucking;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                var virtualOutDevice = enumerator.GetDevice(virtualOutputDeviceId);

                var mixer = new MixingSampleProvider(AudioFormatNormalizer.TargetFormat)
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
                            ReadFully = true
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
                            AudioFormatNormalizer.To48kStereo(micBuf.ToSampleProvider()),
                            prefillMs: 45);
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
                        capture = new ProcessLoopbackCapture(targetProcessId.Value);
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
                        BufferDuration = TimeSpan.FromMilliseconds(600),
                        DiscardOnBufferOverflow = true,
                        ReadFully = true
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
                        AudioFormatNormalizer.To48kStereo(musicBuf.ToSampleProvider()),
                        prefillMs: 75);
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
                            monBuf = new BufferedWaveProvider(AudioFormatNormalizer.TargetFormat)
                            {
                                BufferDuration = TimeSpan.FromMilliseconds(240),
                                DiscardOnBufferOverflow = true,
                                ReadFully = true
                            };
                            monOut = new WasapiOut(monDev, AudioClientShareMode.Shared, useEventSync: true, latency: 50);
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

                var outputTee = new OutputMonitorTeeSampleProvider(mixer, monBuf);
                var virtualOut = new WasapiOut(virtualOutDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 50);
                virtualOut.Init(outputTee);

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
                CleanupLocked();
                throw;
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            CleanupLocked();
        }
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
            var tone = new SignalGenerator(48000, 2)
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

    private void CleanupLocked()
    {
        _isLive = false;

        try { _musicCapture?.StopRecording(); } catch { }
        try { _micCapture?.StopRecording(); } catch { }
        try { _virtualOut?.Stop(); } catch { }
        try { _monitorOut?.Stop(); } catch { }

        try { _musicCapture?.Dispose(); } catch { }
        try { _micCapture?.Dispose(); } catch { }
        try { _virtualOut?.Dispose(); } catch { }
        try { _monitorOut?.Dispose(); } catch { }

        _musicCapture = null;
        _micCapture = null;
        _virtualOut = null;
        _monitorOut = null;

        _musicBuffer?.ClearBuffer();
        _micBuffer?.ClearBuffer();
        _monitorBuffer?.ClearBuffer();
        _musicBuffer = null;
        _micBuffer = null;
        _monitorBuffer = null;

        _musicDsp = null;
        _micDsp = null;
        _outputTee = null;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            CleanupLocked();
        }

        _localDeck.Dispose();
    }
}
