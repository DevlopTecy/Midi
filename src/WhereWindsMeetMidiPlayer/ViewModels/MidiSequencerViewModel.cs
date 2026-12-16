using System.Collections.ObjectModel;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WhereWindsMeetMidiPlayer.Helpers;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.Services.Audio;
using WhereWindsMeetMidiPlayer.Services.Sequencer;

namespace WhereWindsMeetMidiPlayer.ViewModels;

public sealed record SequencerActiveInstrumentBadge(SequencerInstrument Instrument, int NoteCount)
{
    public string DisplayLabel => $"{Instrument.DisplayName} ({NoteCount})";
}

public sealed partial class MidiSequencerViewModel : ObservableObject, IDisposable
{
    private const int MaxUndoSteps = 100;

    private readonly SequencerPlaybackService _playback;
    private readonly Stack<List<SequencerNote>> _undoStack = new();
    private readonly Stack<List<SequencerNote>> _redoStack = new();
    private readonly HashSet<Guid> _selectedNoteIds = [];
    private readonly Dictionary<int, (long StartTick, string InstrumentId, long TimestampMs)> _liveRecordedKeys = [];
    private List<SequencerNote> _clipboard = [];
    private Action<string, bool>? _exportToLibraryCallback;
    private Func<(IReadOnlyList<Song> Library, IReadOnlyList<Song> Playlist, IReadOnlyList<Song> Favorites)>? _appSongsProvider;
    private Func<MidiSequenceDocument, long, Task<bool>>? _playInGameCallback;
    private Action? _stopInGameCallback;
    private Action<long>? _seekInGameCallback;
    private Func<long>? _gamePositionMsProvider;
    private DispatcherTimer? _gameTrackTimer;
    private double _gamePlaybackBpm = 110;
    private bool _isStartingGamePlay;
    private bool _suppressDraftSave;

    public MidiSequenceDocument Document { get; private set; } = new();

    public IReadOnlyList<SequencerInstrument> Instruments => SequencerInstrumentCatalog.All;

    public ObservableCollection<SequencerActiveInstrumentBadge> ActiveInstrumentsInSong { get; } = [];
    public ObservableCollection<Song> AppImportFilteredSongs { get; } = [];

    public IReadOnlyList<SequencerGridSnap> GridSnapOptions { get; } =
    [
        SequencerGridSnap.Whole,
        SequencerGridSnap.Half,
        SequencerGridSnap.Quarter,
        SequencerGridSnap.Eighth,
        SequencerGridSnap.Sixteenth,
        SequencerGridSnap.ThirtySecond,
        SequencerGridSnap.Triplet,
        SequencerGridSnap.Free
    ];

    public IReadOnlyList<SequencerTimeSignature> TimeSignatureOptions { get; } =
    [
        SequencerTimeSignature.FourFour,
        SequencerTimeSignature.ThreeFour,
        SequencerTimeSignature.SixEight
    ];

    public IReadOnlyList<SequencerKeyGuideMode> KeyGuideOptions { get; } =
    [
        SequencerKeyGuideMode.None,
        SequencerKeyGuideMode.WhereWindsMeet36,
        SequencerKeyGuideMode.FinalFantasyXiv37,
        SequencerKeyGuideMode.CMajor,
        SequencerKeyGuideMode.AMinor,
        SequencerKeyGuideMode.Pentatonic
    ];

    public ObservableCollection<SequencerInstrumentChannelState> MixerChannels { get; } = [];

    [ObservableProperty] private string _title = "Untitled";
    [ObservableProperty] private double _bpm = 110;
    [ObservableProperty] private SequencerTool _activeTool = SequencerTool.Draw;
    [ObservableProperty] private SequencerInstrument _selectedInstrument = SequencerInstrumentCatalog.Default;
    [ObservableProperty] private SequencerGridSnap _gridSnap = SequencerGridSnap.Quarter;
    [ObservableProperty] private SequencerTimeSignature _timeSignature = SequencerTimeSignature.FourFour;
    [ObservableProperty] private SequencerKeyGuideMode _keyGuide = SequencerKeyGuideMode.WhereWindsMeet36;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyPlaying))]
    private bool _isPlaying;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnyPlaying))]
    [NotifyPropertyChangedFor(nameof(PlayInGameButtonText))]
    private bool _isPlayingInGame;
    [ObservableProperty] private bool _isLoopEnabled = true;
    [ObservableProperty] private bool _isMetronomeEnabled;
    [ObservableProperty] private bool _isAutoScrollEnabled = true;
    [ObservableProperty] private bool _isRecordingArmed;
    [ObservableProperty] private bool _isFull88KeyRange;
    [ObservableProperty] private bool _isInspectOverviewActive;
    [ObservableProperty] private bool _isExpandedFullscreen;
    [ObservableProperty] private bool _isInstrumentDropdownOpen;
    [ObservableProperty] private bool _isMixerOpen;
    [ObservableProperty] private bool _isMoreToolsOpen;
    [ObservableProperty] private bool _isExportModalOpen;
    [ObservableProperty] private bool _isAppImportModalOpen;
    [ObservableProperty] private bool _isShortcutsModalOpen;
    [ObservableProperty] private string _appImportTab = "Library";
    [ObservableProperty] private string _appImportSearch = string.Empty;
    [ObservableProperty] private double _masterVolume = 100;
    [ObservableProperty] private double _pixelsPerBeat = 128;
    [ObservableProperty] private double _rowHeight = 20;
    [ObservableProperty] private long _playheadTick;
    [ObservableProperty] private int _keyboardOctaveOffset;
    [ObservableProperty] private bool _hasUnsavedChanges;
    [ObservableProperty] private string _statusText = "Ready — click grid to place notes, right-click to erase.";
    [ObservableProperty] private string _noteSummaryText = "0 notes";

    public event Action? CanvasRedrawRequested;
    public event Action? ScrollToCenterRequested;
    public event Action<bool>? InspectOverviewToggled;
    public event Action<bool>? FullscreenExpandChanged;

    public int MinMidiNote => IsFull88KeyRange ? 21 : 36;  // A0 vs C2
    public int MaxMidiNote => IsFull88KeyRange ? 108 : 95; // C8 vs B7

    public bool IsAnyPlaying => IsPlaying || IsPlayingInGame;
    public string PlayInGameButtonText => IsPlayingInGame ? "⏹ Stop Game" : "▶ Play in Game";
    public bool IsDrawTool => ActiveTool == SequencerTool.Draw;
    public bool IsSelectTool => ActiveTool == SequencerTool.Select;
    public bool IsEraseTool => ActiveTool == SequencerTool.Erase;
    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public bool HasSelection => _selectedNoteIds.Count > 0;
    public bool HasClipboard => _clipboard.Count > 0;
    public bool HasActiveSongInstruments => ActiveInstrumentsInSong.Count > 0;
    public bool IsAppImportLibraryTab => AppImportTab == "Library";
    public bool IsAppImportPlaylistTab => AppImportTab == "Playlist";
    public bool IsAppImportFavoritesTab => AppImportTab == "Favorites";
    public string RangeToggleLabel => IsFull88KeyRange ? "88 Keys (A0–C8)" : "72 Keys (C2–B7)";

    public MidiSequencerViewModel(MidiSoundEngine soundEngine, Action<string, bool>? exportToLibraryCallback = null)
    {
        _playback = new SequencerPlaybackService(soundEngine);
        _exportToLibraryCallback = exportToLibraryCallback;

        _playback.PositionChanged += tick =>
        {
            UiDispatcher.Run(() => PlayheadTick = tick);
        };
        _playback.PlaybackStopped += () =>
        {
            UiDispatcher.Run(() =>
            {
                IsPlaying = false;
                PlayheadTick = _playback.CurrentTick;
                CanvasRedrawRequested?.Invoke();
            });
        };

        BuildMixerChannels();
        LoadInitialDraft();
    }

    public void SetHostCallbacks(
        Action<string, bool> exportToLibraryCallback,
        Func<(IReadOnlyList<Song> Library, IReadOnlyList<Song> Playlist, IReadOnlyList<Song> Favorites)> appSongsProvider,
        Func<MidiSequenceDocument, long, Task<bool>>? playInGameCallback = null,
        Action? stopInGameCallback = null,
        Action<long>? seekInGameCallback = null)
    {
        _exportToLibraryCallback = exportToLibraryCallback;
        _appSongsProvider = appSongsProvider;
        _playInGameCallback = playInGameCallback;
        _stopInGameCallback = stopInGameCallback;
        _seekInGameCallback = seekInGameCallback;
    }

    public static double GetEffectiveBpm(double bpm)
    {
        var clamped = Math.Clamp(bpm, 30, 320);
        var usPerQuarter = (long)Math.Round(60_000_000.0 / clamped);
        return 60_000_000.0 / usPerQuarter;
    }

    public static long TickToMs(long tick, double bpm) =>
        (long)Math.Round(Math.Max(0, tick) * 60_000.0 / (GetEffectiveBpm(bpm) * MidiSequenceDocument.DefaultPpqn));

    public static long MsToTick(long ms, double bpm) =>
        (long)Math.Round(Math.Max(0, ms) * (GetEffectiveBpm(bpm) * MidiSequenceDocument.DefaultPpqn) / 60_000.0);

    public void NotifyGamePlaybackStarted(Func<long> positionMsProvider, double effectiveBpm)
    {
        StopGameTrackTimer();
        _gamePositionMsProvider = positionMsProvider;
        _gamePlaybackBpm = Math.Clamp(effectiveBpm, 30, 320);
        IsPlayingInGame = true;

        _gameTrackTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16)
        };
        _gameTrackTimer.Tick += OnGameTrackTimerTick;
        _gameTrackTimer.Start();
        OnGameTrackTimerTick(this, EventArgs.Empty);
        CanvasRedrawRequested?.Invoke();
    }

    public void NotifyGamePlaybackStopped()
    {
        StopGameTrackTimer();
        _gamePositionMsProvider = null;
        if (IsPlayingInGame)
        {
            IsPlayingInGame = false;
            CanvasRedrawRequested?.Invoke();
        }
    }

    public bool IsInstrumentAudible(string instrumentId)
    {
        var anySolo = Document.ChannelStates.Values.Any(c => c.IsSolo);
        Document.ChannelStates.TryGetValue(instrumentId, out var state);
        if (state?.IsMuted == true)
            return false;
        if (anySolo && state is not { IsSolo: true })
            return false;
        return true;
    }

    public HashSet<int> GetActivePlayingMidiNotes()
    {
        var active = new HashSet<int>();
        if (!IsAnyPlaying)
            return active;

        var tick = PlayheadTick;
        var anySolo = Document.ChannelStates.Values.Any(c => c.IsSolo);
        lock (Document.Notes)
        {
            foreach (var note in Document.Notes)
            {
                if (note.StartTick > tick || note.EndTick <= tick)
                    continue;
                Document.ChannelStates.TryGetValue(note.InstrumentId, out var state);
                if (state?.IsMuted == true || (anySolo && state is not { IsSolo: true }))
                    continue;
                active.Add(note.MidiNote);
            }
        }
        return active;
    }

    private void NotifyGameTrackTick() => OnGameTrackTimerTick(this, EventArgs.Empty);

    private void OnGameTrackTimerTick(object? sender, EventArgs e)
    {
        if (!IsPlayingInGame || _gamePositionMsProvider is null)
            return;

        var ms = Math.Max(0, _gamePositionMsProvider());
        var tick = MsToTick(ms, _gamePlaybackBpm);
        if (tick != PlayheadTick)
            PlayheadTick = tick;
    }

    private void StopGameTrackTimer()
    {
        if (_gameTrackTimer is null)
            return;
        _gameTrackTimer.Stop();
        _gameTrackTimer.Tick -= OnGameTrackTimerTick;
        _gameTrackTimer = null;
    }

    private void LoadInitialDraft()
    {
        var draft = MidiSequenceSerializer.LoadDraft();
        if (draft is not null)
        {
            ApplyDocument(draft, clearUndo: true);
            if (ActiveInstrumentsInSong.Count > 0)
                SelectedInstrument = ActiveInstrumentsInSong[0].Instrument;
            StatusText = $"Restored draft \"{Document.Title}\" ({Document.Notes.Count} notes).";
        }
        else
        {
            UpdateSummary();
        }
    }

    private void BuildMixerChannels()
    {
        MixerChannels.Clear();
        foreach (var inst in SequencerInstrumentCatalog.All)
        {
            var state = new SequencerInstrumentChannelState
            {
                InstrumentId = inst.Id,
                DisplayName = inst.DisplayName,
                Category = inst.Category,
                ColorHex = inst.ColorHex
            };
            state.PropertyChanged += (_, _) =>
            {
                Document.ChannelStates[state.InstrumentId] = state;
                _playback.RefreshMixerStates(Document);
                PersistDraft();
            };
            Document.ChannelStates[inst.Id] = state;
            MixerChannels.Add(state);
        }
    }

    private void SyncMixerFromDocument()
    {
        foreach (var ch in MixerChannels)
        {
            if (Document.ChannelStates.TryGetValue(ch.InstrumentId, out var saved))
            {
                ch.Volume = saved.Volume;
                ch.Reverb = saved.Reverb;
                ch.IsMuted = saved.IsMuted;
                ch.IsSolo = saved.IsSolo;
                ch.IsDetuneEnabled = saved.IsDetuneEnabled;
                ch.IsReverbEnabled = saved.IsReverbEnabled;
            }
            else
            {
                ch.Volume = 100;
                ch.Reverb = 28;
                ch.IsMuted = false;
                ch.IsSolo = false;
                ch.IsDetuneEnabled = false;
                ch.IsReverbEnabled = true;
            }
            Document.ChannelStates[ch.InstrumentId] = ch;
        }
    }

    partial void OnTitleChanged(string value)
    {
        Document.Title = string.IsNullOrWhiteSpace(value) ? "Untitled" : value.Trim();
        HasUnsavedChanges = true;
        PersistDraft();
    }

    partial void OnBpmChanged(double value)
    {
        var clamped = Math.Clamp(value, 30, 320);
        if (Math.Abs(clamped - value) > 0.01)
        {
            Bpm = clamped;
            return;
        }
        Document.Bpm = clamped;
        HasUnsavedChanges = true;
        UpdateSummary();
        PersistDraft();
    }

    partial void OnActiveToolChanged(SequencerTool value)
    {
        OnPropertyChanged(nameof(IsDrawTool));
        OnPropertyChanged(nameof(IsSelectTool));
        OnPropertyChanged(nameof(IsEraseTool));
    }

    partial void OnTimeSignatureChanged(SequencerTimeSignature value)
    {
        (Document.Numerator, Document.Denominator) = value switch
        {
            SequencerTimeSignature.ThreeFour => (3, 4),
            SequencerTimeSignature.SixEight => (6, 8),
            _ => (4, 4)
        };
        HasUnsavedChanges = true;
        CanvasRedrawRequested?.Invoke();
        UpdateSummary();
        PersistDraft();
    }

    partial void OnGridSnapChanged(SequencerGridSnap value) => CanvasRedrawRequested?.Invoke();

    partial void OnKeyGuideChanged(SequencerKeyGuideMode value) => CanvasRedrawRequested?.Invoke();

    partial void OnIsLoopEnabledChanged(bool value) => _playback.SetLoop(value);

    partial void OnIsMetronomeEnabledChanged(bool value) => _playback.SetMetronome(value);

    partial void OnIsExpandedFullscreenChanged(bool value) => FullscreenExpandChanged?.Invoke(value);

    partial void OnAppImportTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsAppImportLibraryTab));
        OnPropertyChanged(nameof(IsAppImportPlaylistTab));
        OnPropertyChanged(nameof(IsAppImportFavoritesTab));
        RefreshAppImportSongs();
    }

    partial void OnAppImportSearchChanged(string value) => RefreshAppImportSongs();

    partial void OnMasterVolumeChanged(double value)
    {
        var clamped = Math.Clamp(value, 0, 150);
        if (Math.Abs(clamped - value) > 0.01)
        {
            MasterVolume = clamped;
            return;
        }
        SyncMasterVolumeToEngine();
    }

    public void SyncMasterVolumeToEngine() =>
        _playback.SetMasterVolume((float)(Math.Clamp(MasterVolume, 0, 150) / 100.0));

    partial void OnIsFull88KeyRangeChanged(bool value)
    {
        OnPropertyChanged(nameof(MinMidiNote));
        OnPropertyChanged(nameof(MaxMidiNote));
        OnPropertyChanged(nameof(RangeToggleLabel));
        CanvasRedrawRequested?.Invoke();
        ScrollToCenterRequested?.Invoke();
    }

    partial void OnPixelsPerBeatChanged(double value)
    {
        var clamped = Math.Clamp(value, 1.5, 360);
        if (Math.Abs(clamped - value) > 0.01)
        {
            PixelsPerBeat = clamped;
            return;
        }
        CanvasRedrawRequested?.Invoke();
    }

    partial void OnRowHeightChanged(double value)
    {
        var clamped = Math.Clamp(value, 8, 34);
        if (Math.Abs(clamped - value) > 0.01)
        {
            RowHeight = clamped;
            return;
        }
        CanvasRedrawRequested?.Invoke();
    }

    public long SnapTicks => SequencerInstrumentCatalog.GetGridSnapTicks(GridSnap);

    public long QuantizeTick(long rawTick)
    {
        var snap = SnapTicks;
        if (snap <= 1)
            return Math.Max(0, rawTick);

        return Math.Max(0, (rawTick / snap) * snap);
    }

    public long QuantizeDuration(long rawDuration)
    {
        var snap = SnapTicks;
        if (snap <= 1)
            return Math.Max(60, rawDuration);

        return Math.Max(snap, (long)Math.Round(rawDuration / (double)snap) * snap);
    }

    public bool IsNoteSelected(Guid id) => _selectedNoteIds.Contains(id);

    public IReadOnlyCollection<Guid> SelectedNoteIds => _selectedNoteIds;

    public void SelectSingleNote(Guid id, bool additive)
    {
        if (!additive)
            _selectedNoteIds.Clear();

        if (additive && _selectedNoteIds.Contains(id))
            _selectedNoteIds.Remove(id);
        else
            _selectedNoteIds.Add(id);

        OnPropertyChanged(nameof(HasSelection));
        CanvasRedrawRequested?.Invoke();
    }

    public void SetSelection(IEnumerable<Guid> ids)
    {
        _selectedNoteIds.Clear();
        foreach (var id in ids)
            _selectedNoteIds.Add(id);
        OnPropertyChanged(nameof(HasSelection));
        CanvasRedrawRequested?.Invoke();
    }

    public void ClearSelection()
    {
        if (_selectedNoteIds.Count == 0)
            return;
        _selectedNoteIds.Clear();
        OnPropertyChanged(nameof(HasSelection));
        CanvasRedrawRequested?.Invoke();
    }

    public void PushUndoSnapshot()
    {
        lock (Document.Notes)
        {
            _undoStack.Push(Document.Notes.Select(n => n.Clone()).ToList());
        }
        if (_undoStack.Count > MaxUndoSteps)
        {
            var trimmed = _undoStack.Take(MaxUndoSteps).Reverse().ToList();
            _undoStack.Clear();
            foreach (var item in trimmed)
                _undoStack.Push(item);
        }
        _redoStack.Clear();
        NotifyUndoRedo();
    }

    public SequencerNote AddNote(int midiNote, long startTick, long durationTicks, bool selectNew = true, bool recordUndo = true)
    {
        if (recordUndo)
            PushUndoSnapshot();

        var clampedMidi = Math.Clamp(midiNote, 0, 127);
        var cleanStart = Math.Max(0, startTick);
        var cleanDuration = Math.Max(SnapTicks > 1 ? Math.Min(60, SnapTicks) : 60, durationTicks);
        var inst = SelectedInstrument ?? SequencerInstrumentCatalog.Default;

        var note = new SequencerNote
        {
            MidiNote = clampedMidi,
            StartTick = cleanStart,
            DurationTicks = cleanDuration,
            Velocity = 104,
            InstrumentId = inst.Id
        };

        lock (Document.Notes)
        {
            Document.Notes.RemoveAll(n =>
                n.MidiNote == note.MidiNote
                && n.StartTick == note.StartTick
                && string.Equals(n.InstrumentId, note.InstrumentId, StringComparison.OrdinalIgnoreCase));
            Document.Notes.Add(note);
        }

        EnsureMeasureCapacity(note.EndTick);

        if (selectNew)
        {
            _selectedNoteIds.Clear();
            _selectedNoteIds.Add(note.Id);
            OnPropertyChanged(nameof(HasSelection));
        }

        HasUnsavedChanges = true;
        AuditionPitch(clampedMidi, inst.Id);
        RefreshActiveInstrumentsInSong();
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
        return note;
    }

    public void UpdateNoteDuration(Guid noteId, long durationTicks)
    {
        lock (Document.Notes)
        {
            var n = Document.Notes.FirstOrDefault(x => x.Id == noteId);
            if (n is null)
                return;
            n.DurationTicks = Math.Max(30, durationTicks);
            EnsureMeasureCapacity(n.EndTick);
        }
        HasUnsavedChanges = true;
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
    }

    public void RemoveNote(Guid noteId, bool recordUndo = true)
    {
        bool removed;
        if (recordUndo)
            PushUndoSnapshot();

        lock (Document.Notes)
        {
            removed = Document.Notes.RemoveAll(n => n.Id == noteId) > 0;
        }

        if (!removed)
        {
            if (recordUndo && _undoStack.Count > 0)
            {
                _undoStack.Pop();
                NotifyUndoRedo();
            }
            return;
        }

        _selectedNoteIds.Remove(noteId);
        HasUnsavedChanges = true;
        OnPropertyChanged(nameof(HasSelection));
        RefreshActiveInstrumentsInSong();
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
    }

    public void MoveSelectedNotes(int deltaMidi, long deltaTick)
    {
        if (_selectedNoteIds.Count == 0 || (deltaMidi == 0 && deltaTick == 0))
            return;

        long maxEnd = 0;
        lock (Document.Notes)
        {
            var selected = Document.Notes.Where(n => _selectedNoteIds.Contains(n.Id)).ToList();
            if (selected.Count == 0)
                return;

            var clampedDeltaTick = deltaTick;
            var minStart = selected.Min(n => n.StartTick);
            if (minStart + clampedDeltaTick < 0)
                clampedDeltaTick = -minStart;

            var minPitch = selected.Min(n => n.MidiNote);
            var maxPitch = selected.Max(n => n.MidiNote);
            var clampedDeltaMidi = deltaMidi;
            if (minPitch + clampedDeltaMidi < MinMidiNote)
                clampedDeltaMidi = MinMidiNote - minPitch;
            if (maxPitch + clampedDeltaMidi > MaxMidiNote)
                clampedDeltaMidi = MaxMidiNote - maxPitch;

            foreach (var n in selected)
            {
                n.MidiNote += clampedDeltaMidi;
                n.StartTick += clampedDeltaTick;
                if (n.EndTick > maxEnd)
                    maxEnd = n.EndTick;
            }
        }

        HasUnsavedChanges = true;
        EnsureMeasureCapacity(maxEnd);
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
    }

    public void AuditionPitch(int midiNote, string? instrumentId = null)
    {
        SyncMasterVolumeToEngine();
        var inst = SequencerInstrumentCatalog.FindById(instrumentId ?? SelectedInstrument.Id);
        Document.ChannelStates.TryGetValue(inst.Id, out var chState);
        _playback.AuditionNote(inst, chState, midiNote);
    }

    public void SeekToTick(long tick)
    {
        var clean = Math.Max(0, tick);
        PlayheadTick = clean;
        _playback.Seek(clean);
        if (IsPlayingInGame && _seekInGameCallback is not null)
            _seekInGameCallback(TickToMs(clean, _gamePlaybackBpm));
        CanvasRedrawRequested?.Invoke();
    }

    public void EnsureMeasureCapacity(long endTick)
    {
        var needed = (int)Math.Ceiling(endTick / (double)Document.TicksPerMeasure) + 1;
        if (needed > Document.MeasureCount)
        {
            Document.MeasureCount = Math.Min(256, Math.Max(Document.MeasureCount, needed));
            UpdateSummary();
        }
    }

    public void NotifySequenceEdited()
    {
        HasUnsavedChanges = true;
        RefreshActiveInstrumentsInSong();
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
    }

    [RelayCommand]
    private void TogglePlayStop()
    {
        if (IsAnyPlaying)
        {
            StopPlayback();
            return;
        }

        SyncMasterVolumeToEngine();
        IsPlaying = true;
        _playback.Play(Document, PlayheadTick, IsLoopEnabled, IsMetronomeEnabled);
    }

    [RelayCommand]
    private async Task TogglePlayInGame()
    {
        if (IsPlayingInGame)
        {
            StopPlayback();
            return;
        }

        if (_isStartingGamePlay || _playInGameCallback is null)
            return;

        if (Document.Notes.Count == 0)
        {
            StatusText = "Add at least one note before playing in game.";
            return;
        }

        if (IsPlaying || _playback.IsPlaying)
        {
            _playback.Stop(resetToZero: false);
            IsPlaying = false;
        }

        _isStartingGamePlay = true;
        StatusText = "Preparing sequence for game playback...";
        try
        {
            var started = await _playInGameCallback(Document, PlayheadTick);
            if (!started && !IsPlayingInGame)
                StatusText = "Play in game cancelled or no playable notes found.";
        }
        finally
        {
            _isStartingGamePlay = false;
        }
    }

    public void StopPlayback()
    {
        var wasInGame = IsPlayingInGame;
        if (!IsPlaying && !_playback.IsPlaying && !wasInGame)
            return;

        _playback.Stop(resetToZero: false);
        IsPlaying = false;
        StopGameTrackTimer();
        _gamePositionMsProvider = null;
        if (wasInGame)
        {
            IsPlayingInGame = false;
            _stopInGameCallback?.Invoke();
        }
        CanvasRedrawRequested?.Invoke();
    }

    [RelayCommand]
    private void RewindToStart() => SeekToTick(0);

    [RelayCommand]
    private void SelectTool(SequencerTool tool) => ActiveTool = tool;

    [RelayCommand]
    private void ChooseInstrument(SequencerInstrument? instrument)
    {
        if (instrument is null)
            return;
        SelectedInstrument = instrument;
        IsInstrumentDropdownOpen = false;
        StatusText = $"Active brush instrument: {instrument.DisplayName} ({instrument.Category})";
    }

    [RelayCommand]
    private void SelectNotesByCurrentInstrument()
    {
        var targetId = SelectedInstrument.Id;
        var matches = new List<Guid>();
        lock (Document.Notes)
        {
            foreach (var n in Document.Notes)
            {
                if (string.Equals(n.InstrumentId, targetId, StringComparison.OrdinalIgnoreCase))
                    matches.Add(n.Id);
            }
        }
        SetSelection(matches);
        StatusText = matches.Count > 0
            ? $"Selected {matches.Count} {SelectedInstrument.DisplayName} note(s)."
            : $"No notes for {SelectedInstrument.DisplayName} in sequence.";
    }

    [RelayCommand]
    private void ConvertSelectedToCurrentInstrument()
    {
        IsMoreToolsOpen = false;
        if (_selectedNoteIds.Count == 0)
            return;

        PushUndoSnapshot();
        var targetId = SelectedInstrument.Id;
        lock (Document.Notes)
        {
            foreach (var n in Document.Notes)
            {
                if (_selectedNoteIds.Contains(n.Id))
                    n.InstrumentId = targetId;
            }
        }
        HasUnsavedChanges = true;
        RefreshActiveInstrumentsInSong();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
        StatusText = $"Assigned {_selectedNoteIds.Count} note(s) to {SelectedInstrument.DisplayName}.";
    }

    [RelayCommand]
    private void DuplicateSelected()
    {
        IsMoreToolsOpen = false;
        if (_selectedNoteIds.Count == 0)
            return;

        List<SequencerNote> selected;
        lock (Document.Notes)
        {
            selected = Document.Notes.Where(n => _selectedNoteIds.Contains(n.Id)).ToList();
        }

        if (selected.Count == 0)
            return;

        PushUndoSnapshot();
        var newlyAdded = new List<Guid>(selected.Count);
        long maxEnd = 0;
        var minStart = selected.Min(n => n.StartTick);
        var span = Math.Max(SnapTicks > 1 ? SnapTicks : 240, selected.Max(n => n.EndTick) - minStart);

        lock (Document.Notes)
        {
            foreach (var src in selected)
            {
                var dup = src.Clone(newId: true);
                dup.StartTick += span;
                Document.Notes.Add(dup);
                newlyAdded.Add(dup.Id);
                if (dup.EndTick > maxEnd)
                    maxEnd = dup.EndTick;
            }
        }

        EnsureMeasureCapacity(maxEnd);
        SetSelection(newlyAdded);
        HasUnsavedChanges = true;
        RefreshActiveInstrumentsInSong();
        UpdateSummary();
        PersistDraft();
        StatusText = $"Duplicated {newlyAdded.Count} note(s).";
    }

    [RelayCommand]
    private void TransposeNotes(string? semitonesText)
    {
        IsMoreToolsOpen = false;
        if (!int.TryParse(semitonesText, out var semitones) || semitones == 0)
            return;

        PushUndoSnapshot();
        var hasSel = _selectedNoteIds.Count > 0;
        var changed = 0;

        lock (Document.Notes)
        {
            foreach (var n in Document.Notes)
            {
                if (hasSel && !_selectedNoteIds.Contains(n.Id))
                    continue;
                var next = Math.Clamp(n.MidiNote + semitones, MinMidiNote, MaxMidiNote);
                if (next != n.MidiNote)
                {
                    n.MidiNote = next;
                    changed++;
                }
            }
        }

        if (changed > 0)
        {
            HasUnsavedChanges = true;
            PersistDraft();
            CanvasRedrawRequested?.Invoke();
        }
        StatusText = $"Transposed {(hasSel ? "selection" : "all notes")} by {semitones:+#;-#;0} semitone(s).";
    }

    [RelayCommand]
    private void QuantizeNotesToGrid()
    {
        IsMoreToolsOpen = false;
        var snap = SnapTicks;
        if (snap <= 1)
        {
            StatusText = "Choose a Grid snap (e.g. 1/8 or 1/16) before quantizing.";
            return;
        }

        PushUndoSnapshot();
        var hasSel = _selectedNoteIds.Count > 0;
        long maxEnd = 0;

        lock (Document.Notes)
        {
            foreach (var n in Document.Notes)
            {
                if (hasSel && !_selectedNoteIds.Contains(n.Id))
                    continue;
                n.StartTick = Math.Max(0, (long)Math.Round(n.StartTick / (double)snap) * snap);
                n.DurationTicks = Math.Max(snap, (long)Math.Round(n.DurationTicks / (double)snap) * snap);
                if (n.EndTick > maxEnd)
                    maxEnd = n.EndTick;
            }
        }

        HasUnsavedChanges = true;
        EnsureMeasureCapacity(maxEnd);
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
        StatusText = $"Quantized {(hasSel ? "selection" : "all notes")} to {SequencerInstrumentCatalog.GetGridSnapLabel(GridSnap)}.";
    }

    [RelayCommand]
    private void ClearAllNotes()
    {
        IsMoreToolsOpen = false;
        if (Document.Notes.Count == 0)
            return;

        PushUndoSnapshot();
        lock (Document.Notes)
        {
            Document.Notes.Clear();
        }
        _selectedNoteIds.Clear();
        HasUnsavedChanges = true;
        OnPropertyChanged(nameof(HasSelection));
        RefreshActiveInstrumentsInSong();
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
        StatusText = "Cleared all notes from sequence.";
    }

    [RelayCommand]
    private void ToggleMixer() => IsMixerOpen = !IsMixerOpen;

    [RelayCommand]
    private void ToggleMoreTools() => IsMoreToolsOpen = !IsMoreToolsOpen;

    [RelayCommand]
    private void ToggleShortcutsModal() => IsShortcutsModalOpen = !IsShortcutsModalOpen;

    [RelayCommand]
    private void ToggleFullscreen() => IsExpandedFullscreen = !IsExpandedFullscreen;

    [RelayCommand]
    private void OpenExportModal()
    {
        IsMoreToolsOpen = false;
        IsExportModalOpen = true;
    }

    [RelayCommand]
    private void CloseExportModal() => IsExportModalOpen = false;

    [RelayCommand]
    private void OpenAppImportModal()
    {
        IsMoreToolsOpen = false;
        RefreshAppImportSongs();
        IsAppImportModalOpen = true;
    }

    [RelayCommand]
    private void CloseAppImportModal() => IsAppImportModalOpen = false;

    [RelayCommand]
    private void SelectAppImportTab(string? tab)
    {
        if (!string.IsNullOrWhiteSpace(tab))
            AppImportTab = tab;
    }

    [RelayCommand]
    private void ImportSongFromApp(Song? song)
    {
        if (song is null || !File.Exists(song.FilePath))
            return;

        IsAppImportModalOpen = false;
        LoadMidiFileIntoEditor(song.FilePath);
    }

    private void RefreshAppImportSongs()
    {
        AppImportFilteredSongs.Clear();
        if (_appSongsProvider is null)
            return;

        var (library, playlist, favorites) = _appSongsProvider();
        var source = AppImportTab switch
        {
            "Playlist" => playlist,
            "Favorites" => favorites,
            _ => library
        };

        var q = AppImportSearch?.Trim() ?? string.Empty;
        foreach (var song in source)
        {
            if (string.IsNullOrEmpty(q)
                || song.DisplayTitle.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (!string.IsNullOrWhiteSpace(song.FilePath) && Path.GetFileName(song.FilePath).Contains(q, StringComparison.OrdinalIgnoreCase)))
            {
                AppImportFilteredSongs.Add(song);
            }
        }
    }

    [RelayCommand]
    private void ResetMixerChannels()
    {
        foreach (var ch in MixerChannels)
        {
            ch.Volume = 100;
            ch.Reverb = 28;
            ch.IsMuted = false;
            ch.IsSolo = false;
            ch.IsDetuneEnabled = false;
            ch.IsReverbEnabled = true;
        }
        _playback.RefreshMixerStates(Document);
        PersistDraft();
        StatusText = "Mixer channels reset to defaults.";
    }

    [RelayCommand]
    private void Undo()
    {
        if (_undoStack.Count == 0)
            return;

        lock (Document.Notes)
        {
            _redoStack.Push(Document.Notes.Select(n => n.Clone()).ToList());
            Document.Notes = _undoStack.Pop();
        }

        _selectedNoteIds.Clear();
        HasUnsavedChanges = true;
        NotifyUndoRedo();
        OnPropertyChanged(nameof(HasSelection));
        RefreshActiveInstrumentsInSong();
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
    }

    [RelayCommand]
    private void Redo()
    {
        if (_redoStack.Count == 0)
            return;

        lock (Document.Notes)
        {
            _undoStack.Push(Document.Notes.Select(n => n.Clone()).ToList());
            Document.Notes = _redoStack.Pop();
        }

        _selectedNoteIds.Clear();
        HasUnsavedChanges = true;
        NotifyUndoRedo();
        OnPropertyChanged(nameof(HasSelection));
        RefreshActiveInstrumentsInSong();
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
    }

    [RelayCommand]
    private void CopySelected()
    {
        if (_selectedNoteIds.Count == 0)
            return;

        lock (Document.Notes)
        {
            var selected = Document.Notes.Where(n => _selectedNoteIds.Contains(n.Id)).ToList();
            if (selected.Count == 0)
                return;

            var baseTick = selected.Min(n => n.StartTick);
            _clipboard = selected.Select(n =>
            {
                var c = n.Clone(newId: true);
                c.StartTick -= baseTick;
                return c;
            }).ToList();
        }

        OnPropertyChanged(nameof(HasClipboard));
        StatusText = $"Copied {_clipboard.Count} note(s).";
    }

    [RelayCommand]
    private void CutSelected()
    {
        CopySelected();
        DeleteSelected();
    }

    [RelayCommand]
    private void PasteAtPlayhead()
    {
        if (_clipboard.Count == 0)
            return;

        PushUndoSnapshot();
        var anchor = QuantizeTick(PlayheadTick);
        _selectedNoteIds.Clear();
        long maxEnd = 0;

        lock (Document.Notes)
        {
            foreach (var src in _clipboard)
            {
                var pasted = src.Clone(newId: true);
                pasted.StartTick += anchor;
                Document.Notes.Add(pasted);
                _selectedNoteIds.Add(pasted.Id);
                if (pasted.EndTick > maxEnd)
                    maxEnd = pasted.EndTick;
            }
        }

        EnsureMeasureCapacity(maxEnd);
        HasUnsavedChanges = true;
        OnPropertyChanged(nameof(HasSelection));
        RefreshActiveInstrumentsInSong();
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
        StatusText = $"Pasted {_clipboard.Count} note(s).";
    }

    [RelayCommand]
    private void SelectAllNotes()
    {
        _selectedNoteIds.Clear();
        lock (Document.Notes)
        {
            foreach (var n in Document.Notes)
                _selectedNoteIds.Add(n.Id);
        }
        OnPropertyChanged(nameof(HasSelection));
        CanvasRedrawRequested?.Invoke();
    }

    [RelayCommand]
    private void DeleteSelected()
    {
        if (_selectedNoteIds.Count == 0)
            return;

        PushUndoSnapshot();
        int removed;
        lock (Document.Notes)
        {
            removed = Document.Notes.RemoveAll(n => _selectedNoteIds.Contains(n.Id));
        }

        _selectedNoteIds.Clear();
        HasUnsavedChanges = true;
        OnPropertyChanged(nameof(HasSelection));
        RefreshActiveInstrumentsInSong();
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
        StatusText = $"Deleted {removed} note(s).";
    }

    [RelayCommand]
    private void ZoomIn()
    {
        IsInspectOverviewActive = false;
        PixelsPerBeat = Math.Min(360, PixelsPerBeat < 48 ? 64 : PixelsPerBeat + 24);
    }

    [RelayCommand]
    private void ZoomOut()
    {
        IsInspectOverviewActive = false;
        PixelsPerBeat = Math.Max(24, PixelsPerBeat - 24);
    }

    [RelayCommand]
    private void ToggleInspectOverview()
    {
        IsInspectOverviewActive = !IsInspectOverviewActive;
        InspectOverviewToggled?.Invoke(IsInspectOverviewActive);
    }

    [RelayCommand]
    private void Toggle88KeyRange() => IsFull88KeyRange = !IsFull88KeyRange;

    [RelayCommand]
    private void AddMeasures()
    {
        Document.MeasureCount = Math.Min(256, Document.MeasureCount + 4);
        HasUnsavedChanges = true;
        UpdateSummary();
        PersistDraft();
        CanvasRedrawRequested?.Invoke();
    }

    [RelayCommand]
    private void NewSequence()
    {
        StopPlayback();
        PushUndoSnapshot();

        var fresh = new MidiSequenceDocument
        {
            Title = "Untitled",
            Bpm = 110,
            Numerator = 4,
            Denominator = 4,
            MeasureCount = 8
        };
        ApplyDocument(fresh, clearUndo: false);
        HasUnsavedChanges = false;
        PlayheadTick = 0;
        StatusText = "Started a new sequence.";
    }

    [RelayCommand]
    private void ImportMidiFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import MIDI File into Sequencer",
            Filter = "MIDI Files (*.mid;*.midi)|*.mid;*.midi",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog() != true)
            return;

        LoadMidiFileIntoEditor(dialog.FileName);
    }

    public void LoadMidiFileIntoEditor(string filePath)
    {
        try
        {
            StopPlayback();
            var imported = MidiSequenceSerializer.ImportFromMidi(filePath);
            ApplyDocument(imported, clearUndo: true);
            HasUnsavedChanges = false;
            PlayheadTick = 0;

            if (ActiveInstrumentsInSong.Count > 0)
            {
                SelectedInstrument = ActiveInstrumentsInSong[0].Instrument;
                var names = string.Join(", ", ActiveInstrumentsInSong.Take(4).Select(b => b.Instrument.DisplayName));
                var extra = ActiveInstrumentsInSong.Count > 4 ? $" +{ActiveInstrumentsInSong.Count - 4}" : "";
                StatusText = $"Loaded \"{Document.Title}\" — {ActiveInstrumentsInSong.Count} instrument(s): {names}{extra}";
            }
            else
            {
                StatusText = $"Loaded \"{Document.Title}\" (0 notes).";
            }

            ScrollToCenterRequested?.Invoke();
        }
        catch (Exception ex)
        {
            AppPaths.WriteDiagnosticLog("sequencer-import", ex);
            StatusText = $"Import failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SaveToComputer()
    {
        IsExportModalOpen = false;
        var safeTitle = MakeSafeFileName(Title);
        var dialog = new SaveFileDialog
        {
            Title = "Save MIDI File to Computer",
            Filter = "MIDI File (*.mid)|*.mid",
            FileName = $"{safeTitle}.mid",
            DefaultExt = ".mid"
        };

        if (dialog.ShowDialog() != true)
            return;

        try
        {
            MidiSequenceSerializer.ExportToMidi(Document, dialog.FileName);
            HasUnsavedChanges = false;
            StatusText = $"Saved to computer: \"{Path.GetFileName(dialog.FileName)}\".";
        }
        catch (Exception ex)
        {
            AppPaths.WriteDiagnosticLog("sequencer-export", ex);
            StatusText = $"Export failed: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SaveToLibrary() => SaveAndSendToApp(startGamePlay: false);

    [RelayCommand]
    private void SaveAndPlayInGame() => SaveAndSendToApp(startGamePlay: true);

    private void SaveAndSendToApp(bool startGamePlay)
    {
        IsExportModalOpen = false;
        try
        {
            AppPaths.EnsureCreated();
            var safeTitle = MakeSafeFileName(Title);
            var outPath = Path.Combine(AppPaths.SequencerExportsFolder, $"{safeTitle}.mid");
            MidiSequenceSerializer.ExportToMidi(Document, outPath);
            HasUnsavedChanges = false;
            _exportToLibraryCallback?.Invoke(outPath, startGamePlay);
            StatusText = startGamePlay
                ? $"Saved \"{safeTitle}.mid\" to Library & launched in game player."
                : $"Saved \"{safeTitle}.mid\" to Debra Library.";
        }
        catch (Exception ex)
        {
            AppPaths.WriteDiagnosticLog("sequencer-save-library", ex);
            StatusText = $"Save failed: {ex.Message}";
        }
    }

    public bool TryHandleKeyDown(Key key, ModifierKeys modifiers, bool isRepeat)
    {
        if (key == Key.Escape)
        {
            if (IsExportModalOpen) { IsExportModalOpen = false; return true; }
            if (IsAppImportModalOpen) { IsAppImportModalOpen = false; return true; }
            if (IsShortcutsModalOpen) { IsShortcutsModalOpen = false; return true; }
            if (IsMixerOpen) { IsMixerOpen = false; return true; }
            if (IsInstrumentDropdownOpen) { IsInstrumentDropdownOpen = false; return true; }
            if (IsMoreToolsOpen) { IsMoreToolsOpen = false; return true; }
            if (HasSelection) { ClearSelection(); return true; }
            return false;
        }

        if (IsExportModalOpen || IsAppImportModalOpen || IsShortcutsModalOpen)
            return false;

        if (modifiers.HasFlag(ModifierKeys.Control))
        {
            switch (key)
            {
                case Key.Z:
                    if (modifiers.HasFlag(ModifierKeys.Shift)) Redo(); else Undo();
                    return true;
                case Key.Y:
                    Redo();
                    return true;
                case Key.C:
                    CopySelected();
                    return true;
                case Key.X:
                    CutSelected();
                    return true;
                case Key.V:
                    PasteAtPlayhead();
                    return true;
                case Key.D:
                    DuplicateSelected();
                    return true;
                case Key.A:
                    SelectAllNotes();
                    return true;
                case Key.S:
                    OpenExportModal();
                    return true;
                case Key.Up:
                    TransposeNotes("12");
                    return true;
                case Key.Down:
                    TransposeNotes("-12");
                    return true;
            }
            return false;
        }

        switch (key)
        {
            case Key.Space:
                if (!isRepeat) TogglePlayStop();
                return true;
            case Key.Home:
                RewindToStart();
                return true;
            case Key.Delete:
            case Key.Back:
                if (HasSelection)
                {
                    DeleteSelected();
                    return true;
                }
                break;
            case Key.Up:
                if (HasSelection)
                {
                    PushUndoSnapshot();
                    MoveSelectedNotes(modifiers.HasFlag(ModifierKeys.Shift) ? 12 : 1, 0);
                    return true;
                }
                break;
            case Key.Down:
                if (HasSelection)
                {
                    PushUndoSnapshot();
                    MoveSelectedNotes(modifiers.HasFlag(ModifierKeys.Shift) ? -12 : -1, 0);
                    return true;
                }
                break;
            case Key.Left:
                if (HasSelection)
                {
                    PushUndoSnapshot();
                    MoveSelectedNotes(0, -SnapTicks);
                    return true;
                }
                break;
            case Key.Right:
                if (HasSelection)
                {
                    PushUndoSnapshot();
                    MoveSelectedNotes(0, SnapTicks);
                    return true;
                }
                break;
            case Key.OemOpenBrackets:
                KeyboardOctaveOffset = Math.Max(-2, KeyboardOctaveOffset - 1);
                StatusText = $"Keyboard input octave shift: {KeyboardOctaveOffset:+#;-#;0}";
                return true;
            case Key.OemCloseBrackets:
                KeyboardOctaveOffset = Math.Min(2, KeyboardOctaveOffset + 1);
                StatusText = $"Keyboard input octave shift: {KeyboardOctaveOffset:+#;-#;0}";
                return true;
            case Key.OemQuestion:
                if (!isRepeat) ToggleShortcutsModal();
                return true;
        }

        // Single-key Online Sequencer shortcuts when Rec Keys piano typing is OFF.
        if (!IsRecordingArmed && !isRepeat)
        {
            switch (key)
            {
                case Key.D:
                case Key.D1:
                    ActiveTool = SequencerTool.Draw;
                    return true;
                case Key.S:
                case Key.D2:
                    ActiveTool = SequencerTool.Select;
                    return true;
                case Key.E:
                case Key.D3:
                    ActiveTool = SequencerTool.Erase;
                    return true;
                case Key.M:
                    IsMetronomeEnabled = !IsMetronomeEnabled;
                    return true;
                case Key.L:
                    IsLoopEnabled = !IsLoopEnabled;
                    return true;
                case Key.F:
                    IsAutoScrollEnabled = !IsAutoScrollEnabled;
                    return true;
                case Key.H:
                    ToggleShortcutsModal();
                    return true;
            }
        }

        if (!isRepeat && TryMapKeyboardToMidiNote(key, out var midiNote))
        {
            midiNote = Math.Clamp(midiNote + KeyboardOctaveOffset * 12, MinMidiNote, MaxMidiNote);
            var inst = SelectedInstrument ?? SequencerInstrumentCatalog.Default;
            Document.ChannelStates.TryGetValue(inst.Id, out var chState);
            _playback.StartLiveNote(inst, chState, midiNote);

            if (IsRecordingArmed && !_liveRecordedKeys.ContainsKey(midiNote))
            {
                var tick = QuantizeTick(PlayheadTick);
                _liveRecordedKeys[midiNote] = (tick, inst.Id, Environment.TickCount64);
                if (!IsPlaying)
                {
                    AddNote(midiNote, tick, SnapTicks, selectNew: false, recordUndo: true);
                    SeekToTick(tick + SnapTicks);
                }
            }
            return true;
        }

        return false;
    }

    public bool TryHandleKeyUp(Key key, ModifierKeys modifiers)
    {
        if (!TryMapKeyboardToMidiNote(key, out var midiNote))
            return false;

        midiNote = Math.Clamp(midiNote + KeyboardOctaveOffset * 12, MinMidiNote, MaxMidiNote);
        var inst = SelectedInstrument ?? SequencerInstrumentCatalog.Default;
        _playback.StopLiveNote(inst, midiNote);

        if (_liveRecordedKeys.Remove(midiNote, out var started) && IsPlaying)
        {
            var current = Math.Max(started.StartTick + SnapTicks, QuantizeTick(PlayheadTick));
            var dur = Math.Max(SnapTicks, current - started.StartTick);
            AddNote(midiNote, started.StartTick, dur, selectNew: false, recordUndo: true);
        }

        return true;
    }

    private static bool TryMapKeyboardToMidiNote(Key key, out int midiNote)
    {
        midiNote = key switch
        {
            Key.Z => 60,
            Key.S => 61,
            Key.X => 62,
            Key.D => 63,
            Key.C => 64,
            Key.V => 65,
            Key.G => 66,
            Key.B => 67,
            Key.H => 68,
            Key.N => 69,
            Key.J => 70,
            Key.M => 71,
            Key.OemComma => 72,
            Key.Q => 72,
            Key.D2 => 73,
            Key.W => 74,
            Key.D3 => 75,
            Key.E => 76,
            Key.R => 77,
            Key.D5 => 78,
            Key.T => 79,
            Key.D6 => 80,
            Key.Y => 81,
            Key.D7 => 82,
            Key.U => 83,
            Key.I => 84,
            Key.D9 => 85,
            Key.O => 86,
            Key.D0 => 87,
            Key.P => 88,
            _ => -1
        };
        return midiNote >= 0;
    }

    private void ApplyDocument(MidiSequenceDocument doc, bool clearUndo)
    {
        _suppressDraftSave = true;
        try
        {
            Document = doc;
            Title = doc.Title;
            Bpm = doc.Bpm;
            TimeSignature = (doc.Numerator, doc.Denominator) switch
            {
                (3, 4) => SequencerTimeSignature.ThreeFour,
                (6, 8) => SequencerTimeSignature.SixEight,
                _ => SequencerTimeSignature.FourFour
            };

            SyncMixerFromDocument();
            _selectedNoteIds.Clear();

            if (clearUndo)
            {
                _undoStack.Clear();
                _redoStack.Clear();
            }

            NotifyUndoRedo();
            OnPropertyChanged(nameof(HasSelection));
            RefreshActiveInstrumentsInSong();
            UpdateSummary();
            CanvasRedrawRequested?.Invoke();
        }
        finally
        {
            _suppressDraftSave = false;
        }
        PersistDraft();
    }

    private void RefreshActiveInstrumentsInSong()
    {
        List<(string InstrumentId, int Count)> groups;
        lock (Document.Notes)
        {
            groups = Document.Notes
                .GroupBy(n => n.InstrumentId, StringComparer.OrdinalIgnoreCase)
                .Select(g => (InstrumentId: g.Key, Count: g.Count()))
                .OrderByDescending(x => x.Count)
                .ToList();
        }

        ActiveInstrumentsInSong.Clear();
        foreach (var (instId, count) in groups)
        {
            ActiveInstrumentsInSong.Add(new SequencerActiveInstrumentBadge(
                SequencerInstrumentCatalog.FindById(instId),
                count));
        }
        OnPropertyChanged(nameof(HasActiveSongInstruments));
    }

    private void NotifyUndoRedo()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    private void UpdateSummary()
    {
        var count = Document.Notes.Count;
        var instCount = ActiveInstrumentsInSong.Count;
        var maxTick = count == 0 ? 0 : Document.Notes.Max(n => n.EndTick);
        var secs = maxTick / (double)MidiSequenceDocument.DefaultPpqn * (60.0 / Math.Clamp(Document.Bpm, 30, 320));
        var ts = TimeSpan.FromSeconds(Math.Max(0, secs));
        NoteSummaryText = instCount > 1
            ? $"{count} notes · {instCount} inst · {Document.MeasureCount} bars · {(int)ts.TotalMinutes}:{ts.Seconds:00}"
            : $"{count} notes · {Document.MeasureCount} bars · {(int)ts.TotalMinutes}:{ts.Seconds:00}";
    }

    private void PersistDraft()
    {
        if (!_suppressDraftSave)
            MidiSequenceSerializer.SaveDraft(Document);
    }

    private static string MakeSafeFileName(string? raw)
    {
        var clean = string.IsNullOrWhiteSpace(raw) ? "Untitled" : raw.Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
            clean = clean.Replace(c, '_');
        return string.IsNullOrWhiteSpace(clean) ? "Untitled" : clean;
    }

    public void Dispose()
    {
        StopGameTrackTimer();
        _playback.Dispose();
    }
}
