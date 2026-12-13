using NAudio.CoreAudioApi;
using NAudio.Wave;
using WhereWindsMeetMidiPlayer.Infrastructure;

namespace WhereWindsMeetMidiPlayer.Services.AudioMic;

/// <summary>
/// Records real audio from the paired Virtual Microphone capture endpoint (e.g. CABLE Output)
/// into a 48 kHz 16-bit Stereo PCM WAV file and plays it back on speakers/headphones
/// so the user hears exactly what Discord / game voice chat hears.
/// </summary>
public sealed class VirtualMicRecorderService : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;

    private readonly object _gate = new();

    private WasapiCapture? _capture;
    private WaveFileWriter? _writer;
    private string? _recordingFilePath;
    private DateTime _recordStartUtc;

    private WasapiOut? _player;
    private WaveFileReader? _reader;

    private bool _isRecording;
    private bool _isPlayingBack;
    private bool _disposed;

    public static string DefaultPreviewWavPath => Path.Combine(AppPaths.AppDataRoot, "mic-check.wav");

    public bool IsRecording
    {
        get { lock (_gate) return _isRecording; }
    }

    public bool IsPlayingBack
    {
        get { lock (_gate) return _isPlayingBack; }
    }

    public TimeSpan RecordedDuration
    {
        get
        {
            lock (_gate)
            {
                if (_isRecording)
                    return DateTime.UtcNow - _recordStartUtc;
                if (!string.IsNullOrWhiteSpace(_recordingFilePath) && File.Exists(_recordingFilePath))
                {
                    try
                    {
                        using var r = new WaveFileReader(_recordingFilePath);
                        return r.TotalTime;
                    }
                    catch
                    {
                    }
                }
                return TimeSpan.Zero;
            }
        }
    }

    public string? LastRecordedFilePath
    {
        get { lock (_gate) return _recordingFilePath; }
    }

    public event EventHandler<string?>? RecordingStopped;
    public event EventHandler? PlaybackStopped;

    public void StartRecording(string captureDeviceId, string? outputWavPath = null)
    {
        if (string.IsNullOrWhiteSpace(captureDeviceId))
            throw new InvalidOperationException("No paired virtual mic capture device found (e.g. CABLE Output).");

        StopPlayback();
        StopRecording();

        var wavPath = outputWavPath ?? DefaultPreviewWavPath;
        Directory.CreateDirectory(Path.GetDirectoryName(wavPath)!);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            MMDevice? device = null;
            WasapiCapture? capture = null;
            WaveFileWriter? writer = null;
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                device = enumerator.GetDevice(captureDeviceId);

                capture = new WasapiCapture(device);
                var buffer = new BufferedWaveProvider(capture.WaveFormat)
                {
                    BufferDuration = TimeSpan.FromSeconds(2),
                    DiscardOnBufferOverflow = true,
                    ReadFully = false
                };

                var stereoFloat = AudioFormatNormalizer.To48kStereo(buffer.ToSampleProvider());
                writer = new WaveFileWriter(wavPath, new WaveFormat(SampleRate, 16, Channels));
                var floatScratch = new float[SampleRate * Channels / 5]; // 200 ms chunk
                var shortScratch = new short[floatScratch.Length];

                capture.DataAvailable += (_, e) =>
                {
                    if (e.BytesRecorded <= 0)
                        return;

                    lock (_gate)
                    {
                        if (!_isRecording || _writer is null)
                            return;

                        buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
                        while (buffer.BufferedBytes > 0)
                        {
                            var read = stereoFloat.Read(floatScratch, 0, floatScratch.Length);
                            if (read <= 0)
                                break;

                            for (var i = 0; i < read; i++)
                            {
                                var s = Math.Clamp(floatScratch[i], -1f, 1f);
                                shortScratch[i] = (short)Math.Round(s * 32767f);
                            }

                            _writer.WriteSamples(shortScratch, 0, read);
                        }
                    }
                };

                capture.RecordingStopped += (_, e) =>
                {
                    _ = Task.Run(() =>
                    {
                        StopRecording();
                        RecordingStopped?.Invoke(this, e.Exception?.Message);
                    });
                };

                _capture = capture;
                _writer = writer;
                _recordingFilePath = wavPath;
                _recordStartUtc = DateTime.UtcNow;
                _isRecording = true;

                capture.StartRecording();
            }
            catch
            {
                _isRecording = false;
                _capture = null;
                _writer = null;
                _recordingFilePath = null;
                try { writer?.Dispose(); } catch { }
                try { capture?.Dispose(); } catch { }
                throw;
            }
            finally
            {
                device?.Dispose();
            }
        }
    }

    public void StopRecording()
    {
        WasapiCapture? cap;
        lock (_gate)
        {
            if (!_isRecording && _capture is null && _writer is null)
                return;

            _isRecording = false;
            cap = _capture;
            _capture = null;

            try { _writer?.Flush(); } catch { }
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }

        if (cap is not null)
        {
            try { cap.StopRecording(); } catch { }
            try { cap.Dispose(); } catch { }
        }
    }

    public void StartPlayback(string? monitorDeviceId, string? wavPath = null)
    {
        var path = wavPath ?? _recordingFilePath ?? DefaultPreviewWavPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("No recorded mic preview clip found.", path);

        StopRecording();
        StopPlayback();

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using var enumerator = new MMDeviceEnumerator();
            var device = !string.IsNullOrWhiteSpace(monitorDeviceId)
                ? enumerator.GetDevice(monitorDeviceId)
                : enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);

            var reader = new WaveFileReader(path);
            var player = new WasapiOut(device, AudioClientShareMode.Shared, useEventSync: true, latency: 50);
            player.PlaybackStopped += (_, _) =>
            {
                _ = Task.Run(() =>
                {
                    StopPlayback();
                    PlaybackStopped?.Invoke(this, EventArgs.Empty);
                });
            };

            player.Init(reader);
            _reader = reader;
            _player = player;
            _isPlayingBack = true;
            player.Play();
        }
    }

    public void StopPlayback()
    {
        WasapiOut? player;
        WaveFileReader? reader;
        lock (_gate)
        {
            _isPlayingBack = false;
            player = _player;
            reader = _reader;
            _player = null;
            _reader = null;
        }

        if (player is not null)
        {
            try { player.Stop(); } catch { }
            try { player.Dispose(); } catch { }
        }

        reader?.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        StopRecording();
        StopPlayback();
    }
}
