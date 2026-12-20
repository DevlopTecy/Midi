using System.Diagnostics;
using MeltySynth;
using NAudio.Wave;
using WhereWindsMeetMidiPlayer.Infrastructure;

namespace WhereWindsMeetMidiPlayer.Services.Audio;

/// <summary>
/// SoundFont-based software synth (MeltySynth + GeneralUser GS) for chart and monitor playback.
/// </summary>
public sealed class MidiSoundEngine : ISampleProvider, IDisposable
{
    private const int SampleRate = 44100;
    private const int MelodicChannel = 0;
    private const float SoundFontHeadroom = 1.45f;

    private readonly object _gate = new();
    private readonly string? _soundFontPath;
    private Synthesizer? _synth;
    private WaveOutEvent? _output;
    private Task? _loadTask;
    private bool _active;
    private bool _loadFailed;
    private float[] _left = [];
    private float[] _right = [];
    private readonly List<ScheduledNoteOff> _scheduledOffs = new();
    private float _masterVolume = 1.0f;
    private bool _disposed;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);

    /// <summary>True when the SoundFont is present; the synth itself loads on first activation.</summary>
    public bool IsAvailable => _soundFontPath is not null && !_loadFailed;

    public MidiSoundEngine()
    {
        _soundFontPath = ResolveSoundFontPath();
        if (_soundFontPath is null)
        {
            AppPaths.WriteDiagnosticLog(
                "midi-sound-engine-init",
                new FileNotFoundException("GeneralUser GS SoundFont not found under Assets\\Sounds."));
        }
    }

    /// <summary>
    /// Wakes or pauses the audio device and loads the SoundFont on first use. Calling it when
    /// Practice or Sequencer opens keeps game playback light (no background audio thread or 31 MB SF2 load).
    /// </summary>
    public void SetActive(bool active)
    {
        lock (_gate)
        {
            _active = active;
            if (_disposed || !IsAvailable)
                return;

            if (_output is null)
            {
                if (active)
                    _loadTask ??= Task.Run(Load);
                return;
            }

            try
            {
                if (active)
                {
                    _output.Play();
                }
                else
                {
                    _scheduledOffs.Clear();
                    _synth?.NoteOffAll(immediate: true);
                    _output.Pause();
                }
            }
            catch (Exception ex)
            {
                AppPaths.WriteDiagnosticLog("midi-sound-engine-activate", ex);
            }
        }
    }

    private void Load()
    {
        try
        {
            var settings = new SynthesizerSettings(SampleRate)
            {
                MaximumPolyphony = 64,
                EnableReverbAndChorus = true
            };

            var synth = new Synthesizer(_soundFontPath!, settings);
            InitializePrograms(synth);
            var output = new WaveOutEvent { DesiredLatency = 120 };

            lock (_gate)
            {
                if (_disposed)
                {
                    output.Dispose();
                    return;
                }

                _left = new float[synth.BlockSize];
                _right = new float[synth.BlockSize];
                _synth = synth;
                output.Init(this);
                _output = output;
                if (_active)
                    output.Play();
            }
        }
        catch (Exception ex)
        {
            AppPaths.WriteDiagnosticLog("midi-sound-engine-init", ex);
            _loadFailed = true;
        }
    }

    public void SetMasterVolume(float volume01) =>
        _masterVolume = Math.Clamp(volume01, 0f, 1.5f);

    public void NoteOn(int noteNumber, int velocity, long durationMs = 0) =>
        NoteOnChannel(MelodicChannel, noteNumber, velocity, durationMs);

    public void NoteOff(int noteNumber) =>
        NoteOffChannel(MelodicChannel, noteNumber);

    public void SetChannelProgram(int channel, int program)
    {
        if (!IsAvailable || _synth is null || channel is < 0 or > 15)
            return;

        lock (_gate)
        {
            _synth.ProcessMidiMessage(channel, 0xC0, Math.Clamp(program, 0, 127), 0);
        }
    }

    public void SetChannelVolume(int channel, int volume0To127)
    {
        if (!IsAvailable || _synth is null || channel is < 0 or > 15)
            return;

        lock (_gate)
        {
            _synth.ProcessMidiMessage(channel, 0xB0, 7, Math.Clamp(volume0To127, 0, 127));
        }
    }

    public void SetChannelReverb(int channel, int reverb0To127)
    {
        if (!IsAvailable || _synth is null || channel is < 0 or > 15)
            return;

        lock (_gate)
        {
            _synth.ProcessMidiMessage(channel, 0xB0, 91, Math.Clamp(reverb0To127, 0, 127));
        }
    }

    public void SetChannelPitchBend(int channel, int value0To16383)
    {
        if (!IsAvailable || _synth is null || channel is < 0 or > 15)
            return;

        var clamped = Math.Clamp(value0To16383, 0, 16383);
        var lsb = clamped & 0x7F;
        var msb = (clamped >> 7) & 0x7F;
        lock (_gate)
        {
            _synth.ProcessMidiMessage(channel, 0xE0, lsb, msb);
        }
    }

    public void ResetChannel0ForPractice()
    {
        if (!IsAvailable || _synth is null)
            return;

        lock (_gate)
        {
            _scheduledOffs.Clear();
            _synth.NoteOffAll(immediate: true);
            _synth.ProcessMidiMessage(MelodicChannel, 0xC0, 0, 0);
            _synth.ProcessMidiMessage(MelodicChannel, 0xB0, 7, 110);
            _synth.ProcessMidiMessage(MelodicChannel, 0xB0, 91, 20);
            _synth.ProcessMidiMessage(MelodicChannel, 0xE0, 0, 64);
        }
    }

    public void NoteOnChannel(int channel, int noteNumber, int velocity, long durationMs = 0)
    {
        if (!IsAvailable || _synth is null || channel is < 0 or > 15 || noteNumber is < 0 or > 127)
            return;

        velocity = Math.Clamp(velocity, 1, 127);
        var releaseAt = durationMs > 0
            ? Stopwatch.GetTimestamp() + (long)(durationMs * Stopwatch.Frequency / 1000.0)
            : 0L;

        lock (_gate)
        {
            _synth.NoteOn(channel, noteNumber, velocity);
            if (releaseAt > 0)
                _scheduledOffs.Add(new ScheduledNoteOff(channel, noteNumber, releaseAt));
        }
    }

    public void NoteOffChannel(int channel, int noteNumber)
    {
        if (!IsAvailable || _synth is null || channel is < 0 or > 15 || noteNumber is < 0 or > 127)
            return;

        lock (_gate)
        {
            _synth.NoteOff(channel, noteNumber);
            _scheduledOffs.RemoveAll(s => s.Channel == channel && s.NoteNumber == noteNumber);
        }
    }

    public void AllNotesOff()
    {
        lock (_gate)
        {
            if (_synth is null)
                return;

            _scheduledOffs.Clear();
            _synth.NoteOffAll(immediate: false);
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        if (!IsAvailable || _synth is null)
        {
            Array.Clear(buffer, offset, count);
            return count;
        }

        var frames = count / 2;
        var now = Stopwatch.GetTimestamp();
        var gain = _masterVolume * SoundFontHeadroom;

        lock (_gate)
        {
            ProcessScheduledNoteOffs(now);

            var written = 0;
            while (written < frames)
            {
                var blockFrames = Math.Min(_synth.BlockSize, frames - written);
                // Reused buffers: this runs several hundred times a second on the audio thread.
                var left = _left.AsSpan(0, blockFrames);
                var right = _right.AsSpan(0, blockFrames);
                _synth.Render(left, right);

                for (var i = 0; i < blockFrames; i++)
                {
                    var sampleIndex = offset + (written + i) * 2;
                    buffer[sampleIndex] = SoftLimitSample(left[i] * gain);
                    buffer[sampleIndex + 1] = SoftLimitSample(right[i] * gain);
                }

                written += blockFrames;
            }
        }

        return count;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        try
        {
            lock (_gate)
            {
                _scheduledOffs.Clear();
                if (_synth is not null)
                    _synth.NoteOffAll(immediate: true);
            }

            _output?.Stop();
            _output?.Dispose();
        }
        catch (Exception ex)
        {
            AppPaths.WriteDiagnosticLog("midi-sound-engine-dispose", ex);
        }
    }

    private static void InitializePrograms(Synthesizer synth)
    {
        synth.Reset();
        for (var channel = 0; channel < 16; channel++)
        {
            if (channel == synth.PercussionChannel)
                continue;

            // GM acoustic grand piano (program 0).
            synth.ProcessMidiMessage(channel, 0xC0, 0, 0);
            synth.ProcessMidiMessage(channel, 0xB0, 7, 110);
        }
    }

    private void ProcessScheduledNoteOffs(long now)
    {
        if (_synth is null)
            return;

        for (var i = _scheduledOffs.Count - 1; i >= 0; i--)
        {
            if (now < _scheduledOffs[i].ReleaseAtTimestamp)
                continue;

            _synth.NoteOff(_scheduledOffs[i].Channel, _scheduledOffs[i].NoteNumber);
            _scheduledOffs.RemoveAt(i);
        }
    }

    private static string? ResolveSoundFontPath()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "Assets", "Sounds", "GeneralUser-GS.sf2"),
            Path.Combine(baseDir, "Assets", "Sounds", "GeneralUser.sf2")
        };

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    private static float SoftLimitSample(float sample)
    {
        const float knee = 0.78f;
        var abs = MathF.Abs(sample);
        if (abs <= knee)
            return sample;
        return MathF.Sign(sample) * (knee + 0.20f * MathF.Tanh((abs - knee) / 0.20f));
    }

    private sealed record ScheduledNoteOff(int Channel, int NoteNumber, long ReleaseAtTimestamp);
}
