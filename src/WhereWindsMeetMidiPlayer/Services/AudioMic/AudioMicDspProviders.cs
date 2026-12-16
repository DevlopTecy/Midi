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

    public static WaveFormat CreateStereoFloatFormat(int sampleRate)
    {
        var clamped = sampleRate switch
        {
            44100 or 48000 or 88200 or 96000 => sampleRate,
            >= 44100 and <= 96000 => sampleRate,
            _ => 48000
        };
        return WaveFormat.CreateIeeeFloatWaveFormat(clamped, 2);
    }

    public static ISampleProvider To48kStereo(ISampleProvider source) =>
        ToTargetStereo(source, TargetFormat.SampleRate);

    public static ISampleProvider ToTargetStereo(ISampleProvider source, int targetSampleRate)
    {
        ISampleProvider current = source;

        if (current.WaveFormat.Channels == 1)
            current = new MonoToStereoSampleProvider(current);
        else if (current.WaveFormat.Channels > 2)
            current = new MultichannelToStereoSampleProvider(current);

        if (current.WaveFormat.SampleRate != targetSampleRate)
            current = new WdlResamplingSampleProvider(current, targetSampleRate);

        return current;
    }

    /// <summary>
    /// C1-continuous soft-knee limiter above -1.1 dBFS (0.88). Eliminates abrupt step
    /// discontinuities while preventing digital harsh-clipping above full scale.
    /// </summary>
    public static float SoftLimitSample(float x)
    {
        const float threshold = 0.88f;
        const float headroom = 1f - threshold;
        var abs = Math.Abs(x);
        if (abs <= threshold)
            return x;

        var shaped = threshold + (headroom * MathF.Tanh((abs - threshold) / headroom));
        return MathF.CopySign(Math.Min(shaped, 0.995f), x);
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
/// Accumulates a brief jitter cushion before reading from a real-time capture buffer,
/// smoothly crossfades micro-underruns to avoid audible clicks/pops, and trims excessive
/// capture clock drift to keep latency tight.
/// </summary>
public sealed class JitterPrefillSampleProvider : ISampleProvider
{
    private const int FadeFrames = 64; // ~1.3 ms at 48 kHz

    private readonly BufferedWaveProvider _rawBuffer;
    private readonly ISampleProvider _normalizedSource;
    private readonly double _prefillMs;
    private readonly double _reprimeMs;
    private readonly double _maxBufferMs;
    private bool _primed;
    private bool _hasPrimedOnce;
    private bool _fadeInNextRead;
    private int _fadeInFrameProgress;
    private float _lastLeft;
    private float _lastRight;
    private byte[] _trimScratch = [];

    public JitterPrefillSampleProvider(
        BufferedWaveProvider rawBuffer,
        ISampleProvider normalizedSource,
        double prefillMs = 55)
    {
        _rawBuffer = rawBuffer;
        _normalizedSource = normalizedSource;
        _prefillMs = Math.Clamp(prefillMs, 15.0, 150.0);
        _reprimeMs = Math.Min(_prefillMs, 24.0);
        _maxBufferMs = Math.Max(_prefillMs + 95.0, 155.0);
        WaveFormat = normalizedSource.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        if (_rawBuffer.BufferedBytes == 0)
        {
            _primed = false;
            WriteFadeOutToSilence(buffer, offset, count);
            return count;
        }

        if (!_primed)
        {
            var threshold = _hasPrimedOnce ? _reprimeMs : _prefillMs;
            if (_rawBuffer.BufferedDuration.TotalMilliseconds < threshold)
            {
                WriteFadeOutToSilence(buffer, offset, count);
                return count;
            }
            _primed = true;
            _hasPrimedOnce = true;
            _fadeInNextRead = true;
            _fadeInFrameProgress = 0;
        }

        TrimExcessClockDrift();

        var read = _normalizedSource.Read(buffer, offset, count);
        if (read < count)
        {
            Array.Clear(buffer, offset + read, count - read);
            _primed = false;
        }

        if (_fadeInNextRead && read >= 2)
        {
            var channels = Math.Max(1, WaveFormat.Channels);
            var frames = read / channels;
            for (var frame = 0; frame < frames && _fadeInFrameProgress < FadeFrames; frame++, _fadeInFrameProgress++)
            {
                var gain = (_fadeInFrameProgress + 1) / (float)FadeFrames;
                var idx = offset + (frame * channels);
                for (var ch = 0; ch < channels; ch++)
                    buffer[idx + ch] *= gain;
            }

            if (_fadeInFrameProgress >= FadeFrames)
                _fadeInNextRead = false;
        }

        if (read >= 2)
        {
            _lastLeft = buffer[offset + read - 2];
            _lastRight = buffer[offset + read - 1];
        }

        return count;
    }

    private void WriteFadeOutToSilence(float[] buffer, int offset, int count)
    {
        Array.Clear(buffer, offset, count);
        if (Math.Abs(_lastLeft) < 0.0001f && Math.Abs(_lastRight) < 0.0001f)
        {
            _lastLeft = 0f;
            _lastRight = 0f;
            return;
        }

        var channels = Math.Max(1, WaveFormat.Channels);
        var frames = Math.Min(FadeFrames, count / channels);
        for (var frame = 0; frame < frames; frame++)
        {
            var gain = 1f - ((frame + 1) / (float)frames);
            var idx = offset + (frame * channels);
            buffer[idx] = _lastLeft * gain;
            if (channels >= 2)
                buffer[idx + 1] = _lastRight * gain;
        }

        _lastLeft = 0f;
        _lastRight = 0f;
    }

    private void TrimExcessClockDrift()
    {
        var bufferedMs = _rawBuffer.BufferedDuration.TotalMilliseconds;
        if (bufferedMs <= _maxBufferMs)
            return;

        var bytesPerMs = _rawBuffer.WaveFormat.AverageBytesPerSecond / 1000.0;
        var targetMs = _prefillMs + 25.0;
        var excessBytes = (int)((bufferedMs - targetMs) * bytesPerMs);
        var align = Math.Max(1, _rawBuffer.WaveFormat.BlockAlign);
        excessBytes -= excessBytes % align;
        if (excessBytes <= 0)
            return;

        if (_trimScratch.Length < excessBytes)
            _trimScratch = new byte[excessBytes];

        _rawBuffer.Read(_trimScratch, 0, excessBytes);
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
    private long _lastReadTickMs;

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

    public float PeakLevel => Environment.TickCount64 - Volatile.Read(ref _lastReadTickMs) > 250
        ? 0f
        : Volatile.Read(ref _smoothedPeak);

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
        Volatile.Write(ref _lastReadTickMs, Environment.TickCount64);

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
    private long _lastReadTickMs;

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

    public float PeakLevel => Environment.TickCount64 - Volatile.Read(ref _lastReadTickMs) > 250
        ? 0f
        : Volatile.Read(ref _smoothedPeak);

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
            scaled = AudioFormatNormalizer.SoftLimitSample(scaled);

            buffer[offset + i] = scaled;

            var abs = Math.Abs(scaled);
            if (abs > rawPeak)
                rawPeak = abs;
        }

        var prev = Volatile.Read(ref _smoothedPeak);
        var next = Math.Max(rawPeak, prev * 0.85f);
        Volatile.Write(ref _smoothedPeak, Math.Clamp(next, 0f, 1f));
        Volatile.Write(ref _lastReadTickMs, Environment.TickCount64);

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
    private long _lastReadTickMs;

    public OutputMonitorTeeSampleProvider(ISampleProvider source, BufferedWaveProvider? monitorBuffer)
    {
        _source = source;
        _monitorBuffer = monitorBuffer;
        WaveFormat = source.WaveFormat;
    }

    public WaveFormat WaveFormat { get; }

    public float PeakLevel => Environment.TickCount64 - Volatile.Read(ref _lastReadTickMs) > 250
        ? 0f
        : Volatile.Read(ref _smoothedPeak);

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        var peak = 0f;

        for (var i = 0; i < read; i++)
        {
            var s = AudioFormatNormalizer.SoftLimitSample(buffer[offset + i]);
            buffer[offset + i] = s;
            var abs = Math.Abs(s);
            if (abs > peak)
                peak = abs;
        }

        var prev = Volatile.Read(ref _smoothedPeak);
        Volatile.Write(ref _smoothedPeak, Math.Clamp(Math.Max(peak, prev * 0.85f), 0f, 1f));
        Volatile.Write(ref _lastReadTickMs, Environment.TickCount64);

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
/// Optional mastering stage tuned for game voice codecs: removes sub-45 Hz DC/rumble that
/// triggers in-game AGC pumping and applies phase-safe mono folding when GameVoiceOptimized is active.
/// In HiFiStereo mode this passes audio through bit-cleanly.
/// </summary>
public sealed class GameVoiceMasterSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly float _hpAlpha;
    private volatile bool _bypass;
    private float _prevInL;
    private float _prevOutL;
    private float _prevInR;
    private float _prevOutR;

    public GameVoiceMasterSampleProvider(ISampleProvider source, bool bypass = true)
    {
        _source = source;
        WaveFormat = source.WaveFormat;
        _bypass = bypass;

        // 1st-order RC high-pass at ~45 Hz for clean game voice codec stability.
        var dt = 1.0f / Math.Max(8000, WaveFormat.SampleRate);
        var rc = 1.0f / (2.0f * MathF.PI * 45.0f);
        _hpAlpha = rc / (rc + dt);
    }

    public WaveFormat WaveFormat { get; }

    public bool Bypass
    {
        get => _bypass;
        set => _bypass = value;
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (_bypass || read <= 0)
            return read;

        var channels = WaveFormat.Channels;
        if (channels >= 2)
        {
            for (var i = 0; i + 1 < read; i += channels)
            {
                var inL = buffer[offset + i];
                var inR = buffer[offset + i + 1];

                var hpL = _hpAlpha * (_prevOutL + inL - _prevInL);
                _prevInL = inL;
                _prevOutL = hpL;

                var hpR = _hpAlpha * (_prevOutR + inR - _prevInR);
                _prevInR = inR;
                _prevOutR = hpR;

                // Dual-mono phase-safe fold (prevents L-R side cancellation & single-channel drops).
                var mono = AudioFormatNormalizer.SoftLimitSample((hpL + hpR) * 0.54f);
                buffer[offset + i] = mono;
                buffer[offset + i + 1] = mono;
            }
        }
        else
        {
            for (var i = 0; i < read; i++)
            {
                var inL = buffer[offset + i];
                var hpL = _hpAlpha * (_prevOutL + inL - _prevInL);
                _prevInL = inL;
                _prevOutL = hpL;
                buffer[offset + i] = AudioFormatNormalizer.SoftLimitSample(hpL);
            }
        }

        return read;
    }
}

/// <summary>
/// Continuous IEEE Float Stereo sample source backing the built-in Local Audio File Deck.
/// Emits silence when paused/stopped so the mixed virtual mic stream stays uninterrupted.
/// </summary>
public sealed class LocalAudioDeckSampleProvider : ISampleProvider, IDisposable
{
    private readonly object _gate = new();
    private MediaFoundationReader? _reader;
    private ISampleProvider? _normalized;
    private int _targetSampleRate = AudioFormatNormalizer.TargetFormat.SampleRate;
    private bool _isPlaying;
    private string? _loadedPath;
    private TimeSpan _totalDuration;

    public WaveFormat WaveFormat => AudioFormatNormalizer.CreateStereoFloatFormat(_targetSampleRate);

    public void SetTargetSampleRate(int sampleRate)
    {
        var validRate = AudioFormatNormalizer.CreateStereoFloatFormat(sampleRate).SampleRate;
        lock (_gate)
        {
            if (_targetSampleRate == validRate)
                return;

            _targetSampleRate = validRate;
            if (_reader is not null)
                _normalized = AudioFormatNormalizer.ToTargetStereo(_reader.ToSampleProvider(), _targetSampleRate);
        }
    }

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
            _normalized = AudioFormatNormalizer.ToTargetStereo(_reader.ToSampleProvider(), _targetSampleRate);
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
