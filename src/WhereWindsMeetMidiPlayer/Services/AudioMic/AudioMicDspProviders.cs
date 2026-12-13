using System.Runtime.InteropServices;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace WhereWindsMeetMidiPlayer.Services.AudioMic;

/// <summary>
/// Downmixes >2 channel WASAPI loopback/capture streams safely to stereo (front L/R + center fold)
/// or upmixes mono to stereo at 48 kHz IEEE Float.
/// </summary>
public static class AudioFormatNormalizer
{
    public static readonly WaveFormat TargetFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public static ISampleProvider To48kStereo(ISampleProvider source)
    {
        ISampleProvider current = source;

        if (current.WaveFormat.Channels == 1)
            current = new MonoToStereoSampleProvider(current);
        else if (current.WaveFormat.Channels > 2)
            current = new MultichannelToStereoSampleProvider(current);

        if (current.WaveFormat.SampleRate != TargetFormat.SampleRate)
            current = new WdlResamplingSampleProvider(current, TargetFormat.SampleRate);

        return current;
    }
}

public sealed class MultichannelToStereoSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _sourceChannels;
    private float[] _sourceBuffer = [];

    public MultichannelToStereoSampleProvider(ISampleProvider source)
    {
        if (source.WaveFormat.Channels <= 2)
            throw new ArgumentException("Source already has <= 2 channels.", nameof(source));

        _source = source;
        _sourceChannels = source.WaveFormat.Channels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 2);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        var framesRequested = count / 2;
        var sourceSamplesNeeded = framesRequested * _sourceChannels;
        if (_sourceBuffer.Length < sourceSamplesNeeded)
            _sourceBuffer = new float[sourceSamplesNeeded];

        var sourceSamplesRead = _source.Read(_sourceBuffer, 0, sourceSamplesNeeded);
        var framesRead = sourceSamplesRead / _sourceChannels;

        for (var frame = 0; frame < framesRead; frame++)
        {
            var srcBase = frame * _sourceChannels;
            var left = _sourceBuffer[srcBase];
            var right = _sourceBuffer[srcBase + 1];
            if (_sourceChannels >= 3)
            {
                // Fold center channel gently into both sides.
                var center = _sourceBuffer[srcBase + 2] * 0.5f;
                left = Math.Clamp(left + center, -1f, 1f);
                right = Math.Clamp(right + center, -1f, 1f);
            }

            buffer[offset + (frame * 2)] = left;
            buffer[offset + (frame * 2) + 1] = right;
        }

        return framesRead * 2;
    }
}

/// <summary>
/// Accumulates a brief jitter cushion before reading from a real-time capture buffer so
/// output callbacks never repeatedly drain an almost-empty ring buffer down to zero-sample cutouts.
/// </summary>
public sealed class JitterPrefillSampleProvider : ISampleProvider
{
    private readonly BufferedWaveProvider _rawBuffer;
    private readonly ISampleProvider _normalizedSource;
    private readonly double _prefillMs;
    private readonly double _reprimeMs;
    private bool _primed;
    private bool _hasPrimedOnce;

    public JitterPrefillSampleProvider(
        BufferedWaveProvider rawBuffer,
        ISampleProvider normalizedSource,
        double prefillMs = 75)
    {
        _rawBuffer = rawBuffer;
        _normalizedSource = normalizedSource;
        _prefillMs = prefillMs;
        _reprimeMs = Math.Min(prefillMs, 24.0);
        WaveFormat = normalizedSource.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        if (_rawBuffer.BufferedBytes == 0)
        {
            _primed = false;
            Array.Clear(buffer, offset, count);
            return count;
        }

        if (!_primed)
        {
            var threshold = _hasPrimedOnce ? _reprimeMs : _prefillMs;
            if (_rawBuffer.BufferedDuration.TotalMilliseconds < threshold)
            {
                Array.Clear(buffer, offset, count);
                return count;
            }
            _primed = true;
            _hasPrimedOnce = true;
        }

        return _normalizedSource.Read(buffer, offset, count);
    }
}

/// <summary>
/// Tracks microphone RMS envelope, exposes peak meters, and enforces mute when Replace Voice is active.
/// </summary>
public sealed class MicVoiceSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private volatile bool _muteMicToOutput;
    private volatile float _gain = 1f;
    private float _currentGain = 1f;
    private float _smoothedPeak;
    private float _speakingEnvelope;

    public MicVoiceSampleProvider(ISampleProvider source)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public bool MuteMicToOutput
    {
        get => _muteMicToOutput;
        set => _muteMicToOutput = value;
    }

    public float Gain
    {
        get => _gain;
        set => _gain = Math.Clamp(value, 0f, 1.5f);
    }

    public float PeakLevel => Volatile.Read(ref _smoothedPeak);

    public bool IsSpeaking => Volatile.Read(ref _speakingEnvelope) > 0.028f;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        var rawPeak = 0f;
        var targetGain = _muteMicToOutput ? 0f : _gain;

        for (var i = 0; i < read; i++)
        {
            var rawSample = buffer[offset + i];
            var abs = Math.Abs(rawSample);
            if (abs > rawPeak)
                rawPeak = abs;

            _currentGain += (targetGain - _currentGain) * 0.015f;
            buffer[offset + i] = Math.Clamp(rawSample * _currentGain, -1f, 1f);
        }

        var prevSpeak = Volatile.Read(ref _speakingEnvelope);
        var nextSpeak = rawPeak > prevSpeak
            ? prevSpeak + ((rawPeak - prevSpeak) * 0.35f)
            : prevSpeak * 0.88f;
        Volatile.Write(ref _speakingEnvelope, nextSpeak);

        var prevPeak = Volatile.Read(ref _smoothedPeak);
        var nextPeak = Math.Max(rawPeak, prevPeak * 0.85f);
        Volatile.Write(ref _smoothedPeak, Math.Clamp(nextPeak, 0f, 1f));

        return read;
    }
}

/// <summary>
/// Applies smooth music gain, optional voice-triggered Auto-Ducking, and exposes peak telemetry.
/// </summary>
public sealed class MusicDuckingSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly Func<bool> _isVoiceSpeaking;
    private volatile bool _muteMusicToOutput;
    private volatile bool _autoDucking = true;
    private volatile float _gain = 0.85f;
    private float _currentGain = 0.85f;
    private float _duckGain = 1.0f;
    private float _smoothedPeak;
    private bool _isDuckingNow;

    public MusicDuckingSampleProvider(ISampleProvider source, Func<bool> isVoiceSpeaking)
    {
        _source = source;
        _isVoiceSpeaking = isVoiceSpeaking;
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public bool MuteMusicToOutput
    {
        get => _muteMusicToOutput;
        set => _muteMusicToOutput = value;
    }

    public bool AutoDucking
    {
        get => _autoDucking;
        set => _autoDucking = value;
    }

    public float Gain
    {
        get => _gain;
        set => _gain = Math.Clamp(value, 0f, 2.0f);
    }

    public float PeakLevel => Volatile.Read(ref _smoothedPeak);

    public bool IsDuckingNow => _isDuckingNow;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        var speaking = _autoDucking && _isVoiceSpeaking();
        _isDuckingNow = speaking;
        var targetDuck = speaking ? 0.45f : 1.0f;
        var targetGain = _muteMusicToOutput ? 0f : _gain;
        var rawPeak = 0f;

        for (var i = 0; i < read; i++)
        {
            _currentGain += (targetGain - _currentGain) * 0.012f;
            var duckRate = targetDuck < _duckGain ? 0.005f : 0.00045f;
            _duckGain += (targetDuck - _duckGain) * duckRate;

            var scaled = buffer[offset + i] * _currentGain * _duckGain;
            // Soft-limit high boost gains gently so >100% boost never harsh-clips.
            if (Math.Abs(scaled) > 0.92f)
                scaled = MathF.Tanh(scaled);

            buffer[offset + i] = scaled;

            var abs = Math.Abs(scaled);
            if (abs > rawPeak)
                rawPeak = abs;
        }

        var prev = Volatile.Read(ref _smoothedPeak);
        var next = Math.Max(rawPeak, prev * 0.85f);
        Volatile.Write(ref _smoothedPeak, Math.Clamp(next, 0f, 1f));

        return read;
    }
}

/// <summary>
/// Measures final mixed output peak and copies audio bytes cleanly into an optional secondary
/// BufferedWaveProvider (local headphone monitor) without stealing samples from the primary clock.
/// </summary>
public sealed class OutputMonitorTeeSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly BufferedWaveProvider? _monitorBuffer;
    private float _smoothedPeak;
    private byte[] _byteScratch = [];

    public OutputMonitorTeeSampleProvider(ISampleProvider source, BufferedWaveProvider? monitorBuffer)
    {
        _source = source;
        _monitorBuffer = monitorBuffer;
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public float PeakLevel => Volatile.Read(ref _smoothedPeak);

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        var peak = 0f;

        for (var i = 0; i < read; i++)
        {
            var s = buffer[offset + i];
            if (Math.Abs(s) > 0.90f)
                s = MathF.Tanh(s);
            buffer[offset + i] = s;
            var abs = Math.Abs(s);
            if (abs > peak)
                peak = abs;
        }

        var prev = Volatile.Read(ref _smoothedPeak);
        Volatile.Write(ref _smoothedPeak, Math.Clamp(Math.Max(peak, prev * 0.85f), 0f, 1f));

        if (_monitorBuffer is not null && read > 0)
        {
            var byteCount = read * sizeof(float);
            if (_byteScratch.Length < byteCount)
                _byteScratch = new byte[byteCount];

            MemoryMarshal.AsBytes(buffer.AsSpan(offset, read)).CopyTo(_byteScratch);
            try
            {
                _monitorBuffer.AddSamples(_byteScratch, 0, byteCount);
            }
            catch
            {
                // Ignore transient overflow on slow monitor output.
            }
        }

        return read;
    }
}

/// <summary>
/// Continuous 48 kHz IEEE Float Stereo sample source backing the built-in Local Audio File Deck.
/// Emits silence when paused/stopped so the mixed virtual mic stream stays uninterrupted.
/// </summary>
public sealed class LocalAudioDeckSampleProvider : ISampleProvider, IDisposable
{
    private readonly object _gate = new();
    private MediaFoundationReader? _reader;
    private ISampleProvider? _normalized;
    private bool _isPlaying;
    private string? _loadedPath;
    private TimeSpan _totalDuration;

    public WaveFormat WaveFormat { get; } = AudioFormatNormalizer.TargetFormat;

    public bool IsPlaying
    {
        get { lock (_gate) return _isPlaying && _reader is not null; }
    }

    public bool HasFile
    {
        get { lock (_gate) return _reader is not null; }
    }

    public string? LoadedFilePath
    {
        get { lock (_gate) return _loadedPath; }
    }

    public TimeSpan TotalDuration
    {
        get { lock (_gate) return _totalDuration; }
    }

    public TimeSpan Position
    {
        get
        {
            lock (_gate)
            {
                return _reader?.CurrentTime ?? TimeSpan.Zero;
            }
        }
    }

    public event EventHandler? PlaybackReachedEnd;

    public void LoadFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Audio file not found.", filePath);

        lock (_gate)
        {
            UnloadLocked();
            _reader = new MediaFoundationReader(filePath);
            _normalized = AudioFormatNormalizer.To48kStereo(_reader.ToSampleProvider());
            _loadedPath = filePath;
            _totalDuration = _reader.TotalTime;
            _isPlaying = false;
        }
    }

    public void Play()
    {
        lock (_gate)
        {
            if (_reader is null)
                return;

            if (_reader.CurrentTime >= _totalDuration - TimeSpan.FromMilliseconds(50) && _totalDuration > TimeSpan.Zero)
                _reader.CurrentTime = TimeSpan.Zero;

            _isPlaying = true;
        }
    }

    public void Pause()
    {
        lock (_gate) _isPlaying = false;
    }

    public void Stop()
    {
        lock (_gate)
        {
            _isPlaying = false;
            if (_reader is not null)
                _reader.CurrentTime = TimeSpan.Zero;
        }
    }

    public void Seek(TimeSpan position)
    {
        lock (_gate)
        {
            if (_reader is null)
                return;

            var clamped = TimeSpan.FromTicks(Math.Clamp(position.Ticks, 0, Math.Max(0, _totalDuration.Ticks)));
            _reader.CurrentTime = clamped;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var ended = false;
        lock (_gate)
        {
            if (!_isPlaying || _normalized is null || _reader is null)
            {
                Array.Clear(buffer, offset, count);
                return count;
            }

            var read = _normalized.Read(buffer, offset, count);
            if (read < count)
            {
                Array.Clear(buffer, offset + read, count - read);
                _isPlaying = false;
                _reader.CurrentTime = TimeSpan.Zero;
                ended = true;
            }
        }

        if (ended)
            PlaybackReachedEnd?.Invoke(this, EventArgs.Empty);

        return count;
    }

    private void UnloadLocked()
    {
        _isPlaying = false;
        _normalized = null;
        _reader?.Dispose();
        _reader = null;
        _loadedPath = null;
        _totalDuration = TimeSpan.Zero;
    }

    public void Dispose()
    {
        lock (_gate) UnloadLocked();
    }
}
