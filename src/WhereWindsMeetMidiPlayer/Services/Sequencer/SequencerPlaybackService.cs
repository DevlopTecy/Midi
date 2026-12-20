using System.Diagnostics;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.Services.Audio;

namespace WhereWindsMeetMidiPlayer.Services.Sequencer;

/// <summary>
/// High-precision multi-instrument sequencer transport running on the shared GeneralUser GS SoundFont synth.
/// </summary>
public sealed class SequencerPlaybackService : IDisposable
{
    private const int PercussionChannel = 9;
    private static readonly int[] MelodicChannels = [0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14, 15];

    private readonly MidiSoundEngine _engine;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _playTask;
    private MidiSequenceDocument? _activeDoc;
    private readonly Dictionary<string, int> _channelAssignments = new(StringComparer.OrdinalIgnoreCase);
    private bool _loop;
    private bool _metronome;
    private long _currentTick;
    private bool _disposed;

    public SequencerPlaybackService(MidiSoundEngine engine)
    {
        _engine = engine;
    }

    public bool IsPlaying { get; private set; }
    public long CurrentTick => Interlocked.Read(ref _currentTick);

    public event Action<long>? PositionChanged;
    public event Action? PlaybackStopped;
    public event Action<int, bool>? ActiveNoteStateChanged;

    public void SetMasterVolume(float volume01) => _engine.SetMasterVolume(volume01);

    public void SetLoop(bool loop) => _loop = loop;

    public void SetMetronome(bool metronome) => _metronome = metronome;

    public void AuditionNote(SequencerInstrument instrument, SequencerInstrumentChannelState? channelState, int midiNote, long durationMs = 260)
    {
        if (!_engine.IsAvailable || midiNote is < 0 or > 127)
            return;

        _engine.SetActive(true);
        var ch = ResolveChannelForInstrument(instrument);
        ApplyInstrumentStateToChannel(ch, instrument, channelState);
        _engine.NoteOnChannel(ch, midiNote, 104, durationMs);
    }

    public void StartLiveNote(SequencerInstrument instrument, SequencerInstrumentChannelState? channelState, int midiNote, int velocity = 104)
    {
        if (!_engine.IsAvailable || midiNote is < 0 or > 127)
            return;

        _engine.SetActive(true);
        var ch = ResolveChannelForInstrument(instrument);
        ApplyInstrumentStateToChannel(ch, instrument, channelState);
        _engine.NoteOnChannel(ch, midiNote, velocity, 0);
        ActiveNoteStateChanged?.Invoke(midiNote, true);
    }

    public void StopLiveNote(SequencerInstrument instrument, int midiNote)
    {
        if (!_engine.IsAvailable || midiNote is < 0 or > 127)
            return;

        var ch = ResolveChannelForInstrument(instrument);
        _engine.NoteOffChannel(ch, midiNote);
        ActiveNoteStateChanged?.Invoke(midiNote, false);
    }

    public void RefreshMixerStates(MidiSequenceDocument doc)
    {
        lock (_gate)
        {
            foreach (var (instId, ch) in _channelAssignments)
            {
                var inst = SequencerInstrumentCatalog.FindById(instId);
                doc.ChannelStates.TryGetValue(instId, out var state);
                ApplyInstrumentStateToChannel(ch, inst, state);
            }
        }
    }

    public void Play(MidiSequenceDocument doc, long startTick, bool loop, bool metronome)
    {
        Stop(resetToZero: false);

        if (!_engine.IsAvailable)
            return;

        _engine.SetActive(true);
        _activeDoc = doc;
        _loop = loop;
        _metronome = metronome;
        Interlocked.Exchange(ref _currentTick, Math.Max(0, startTick));

        PrepareChannels(doc);

        var cts = new CancellationTokenSource();
        lock (_gate)
        {
            _cts = cts;
            IsPlaying = true;
            _playTask = Task.Run(() => RunLoopAsync(doc, startTick, cts.Token), cts.Token);
        }
    }

    public void Seek(long tick)
    {
        var clamped = Math.Max(0, tick);
        Interlocked.Exchange(ref _currentTick, clamped);
        PositionChanged?.Invoke(clamped);
    }

    public void Stop(bool resetToZero = false)
    {
        CancellationTokenSource? oldCts;
        Task? oldTask;
        lock (_gate)
        {
            oldCts = _cts;
            oldTask = _playTask;
            _cts = null;
            _playTask = null;
        }

        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch { /* ignored */ }
            try { oldTask?.Wait(150); } catch { /* ignored */ }
            oldCts.Dispose();
        }

        _engine.AllNotesOff();
        var wasPlaying = IsPlaying;
        IsPlaying = false;

        if (resetToZero)
        {
            Interlocked.Exchange(ref _currentTick, 0);
            PositionChanged?.Invoke(0);
        }

        if (wasPlaying)
            PlaybackStopped?.Invoke();
    }

    private void PrepareChannels(MidiSequenceDocument doc)
    {
        lock (_gate)
        {
            _channelAssignments.Clear();
            var melodicCursor = 0;

            foreach (var instId in doc.Notes.Select(n => n.InstrumentId).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var inst = SequencerInstrumentCatalog.FindById(instId);
                if (inst.IsPercussion)
                {
                    _channelAssignments[instId] = PercussionChannel;
                }
                else
                {
                    var ch = MelodicChannels[melodicCursor % MelodicChannels.Length];
                    melodicCursor++;
                    _channelAssignments[instId] = ch;
                }
            }

            foreach (var (instId, ch) in _channelAssignments)
            {
                var inst = SequencerInstrumentCatalog.FindById(instId);
                doc.ChannelStates.TryGetValue(instId, out var state);
                ApplyInstrumentStateToChannel(ch, inst, state);
            }
        }
    }

    private int ResolveChannelForInstrument(SequencerInstrument instrument)
    {
        if (instrument.IsPercussion)
            return PercussionChannel;

        lock (_gate)
        {
            if (_channelAssignments.TryGetValue(instrument.Id, out var existing))
                return existing;

            var idx = _channelAssignments.Count % MelodicChannels.Length;
            var ch = MelodicChannels[idx];
            _channelAssignments[instrument.Id] = ch;
            return ch;
        }
    }

    private void ApplyInstrumentStateToChannel(int channel, SequencerInstrument instrument, SequencerInstrumentChannelState? state)
    {
        if (!instrument.IsPercussion)
            _engine.SetChannelProgram(channel, instrument.GmProgram);

        var volPct = state?.Volume ?? 100;
        var volMidi = (int)Math.Round(Math.Clamp(volPct, 0, 100) * 1.27);
        _engine.SetChannelVolume(channel, volMidi);

        var rev = state is { IsReverbEnabled: true } ? (int)Math.Round(state.Reverb) : 0;
        _engine.SetChannelReverb(channel, rev);

        // Subtle chorus/detune feel (~+18 cents) when Detune toggle 'D' is enabled in Mixer.
        var pitchBend = state is { IsDetuneEnabled: true } ? 8420 : 8192;
        _engine.SetChannelPitchBend(channel, pitchBend);
    }

    private async Task RunLoopAsync(MidiSequenceDocument doc, long startTick, CancellationToken ct)
    {
        var prevTick = Math.Max(0, startTick);
        var lastTimestamp = Stopwatch.GetTimestamp();
        double fractionalTicks = prevTick;
        var lastMetronomeBeatIndex = long.MinValue;
        var uiNotifyTickCounter = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = Stopwatch.GetTimestamp();
                var dtSec = Math.Max(0, (now - lastTimestamp) / (double)Stopwatch.Frequency);
                lastTimestamp = now;

                var bpm = Math.Clamp(doc.Bpm, 30, 320);
                var ticksPerSec = bpm * MidiSequenceDocument.DefaultPpqn / 60.0;
                fractionalTicks += dtSec * ticksPerSec;
                var newTick = (long)Math.Floor(fractionalTicks);

                var endTick = ResolvePlaybackEndTick(doc);

                if (newTick >= prevTick)
                    TriggerNotesInRange(doc, prevTick, newTick, bpm);

                if (_metronome)
                {
                    var ticksPerBeat = doc.TicksPerBeat;
                    var beatIndex = newTick / ticksPerBeat;
                    if (beatIndex != lastMetronomeBeatIndex)
                    {
                        lastMetronomeBeatIndex = beatIndex;
                        var isDownbeat = beatIndex % Math.Max(1, doc.Numerator) == 0;
                        _engine.NoteOnChannel(PercussionChannel, isDownbeat ? 76 : 77, isDownbeat ? 115 : 85, 65);
                    }
                }

                if (newTick >= endTick)
                {
                    if (_loop)
                    {
                        fractionalTicks = 0;
                        prevTick = 0;
                        newTick = 0;
                        lastMetronomeBeatIndex = long.MinValue;
                    }
                    else
                    {
                        Interlocked.Exchange(ref _currentTick, 0);
                        PositionChanged?.Invoke(0);
                        break;
                    }
                }
                else
                {
                    prevTick = newTick + 1;
                    Interlocked.Exchange(ref _currentTick, newTick);
                    uiNotifyTickCounter++;
                    if (uiNotifyTickCounter % 2 == 0)
                        PositionChanged?.Invoke(newTick);
                }

                await Task.Delay(7, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop
        }
        finally
        {
            _engine.AllNotesOff();
            IsPlaying = false;
            PlaybackStopped?.Invoke();
        }
    }

    private void TriggerNotesInRange(MidiSequenceDocument doc, long fromTickInclusive, long toTickInclusive, double bpm)
    {
        List<SequencerNote> snapshot;
        lock (doc.Notes)
        {
            snapshot = doc.Notes.Where(n => n.StartTick >= fromTickInclusive && n.StartTick <= toTickInclusive).ToList();
        }

        if (snapshot.Count == 0)
            return;

        var anySolo = doc.ChannelStates.Values.Any(c => c.IsSolo);
        var msPerTick = 60000.0 / (Math.Clamp(bpm, 30, 320) * MidiSequenceDocument.DefaultPpqn);

        foreach (var note in snapshot)
        {
            doc.ChannelStates.TryGetValue(note.InstrumentId, out var chState);
            if (chState?.IsMuted == true)
                continue;
            if (anySolo && chState is not { IsSolo: true })
                continue;

            var inst = SequencerInstrumentCatalog.FindById(note.InstrumentId);
            var ch = ResolveChannelForInstrument(inst);
            ApplyInstrumentStateToChannel(ch, inst, chState);

            var durationMs = Math.Clamp((long)Math.Round(note.DurationTicks * msPerTick), 40, 12000);
            _engine.NoteOnChannel(ch, note.MidiNote, note.Velocity, durationMs);
        }
    }

    private static long ResolvePlaybackEndTick(MidiSequenceDocument doc)
    {
        long maxNoteEnd = 0;
        lock (doc.Notes)
        {
            if (doc.Notes.Count > 0)
                maxNoteEnd = doc.Notes.Max(n => n.EndTick);
        }

        var measuresNeeded = Math.Max(1, (int)Math.Ceiling(maxNoteEnd / (double)doc.TicksPerMeasure));
        var playMeasures = maxNoteEnd > 0 ? Math.Min(doc.MeasureCount, Math.Max(measuresNeeded, 1)) : doc.MeasureCount;
        return Math.Max(doc.TicksPerMeasure, playMeasures * doc.TicksPerMeasure);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Stop(resetToZero: false);
    }
}
