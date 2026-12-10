using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace WhereWindsMeetMidiPlayer.Models;

public enum SequencerTool
{
    Draw,
    Select,
    Erase
}

public enum SequencerGridSnap
{
    Whole,
    Half,
    Quarter,
    Eighth,
    Sixteenth,
    ThirtySecond,
    Triplet,
    Free
}

public enum SequencerKeyGuideMode
{
    None,
    WhereWindsMeet36,
    FinalFantasyXiv37,
    CMajor,
    AMinor,
    Pentatonic
}

public enum SequencerTimeSignature
{
    FourFour,
    ThreeFour,
    SixEight
}

public sealed record SequencerInstrument(
    string Id,
    string DisplayName,
    string Category,
    string ColorHex,
    int GmProgram,
    bool IsPercussion = false,
    int DefaultDetuneCents = 0);

public sealed class SequencerInstrumentChannelState : INotifyPropertyChanged
{
    private double _volume = 100;
    private double _reverb = 28;
    private bool _isMuted;
    private bool _isSolo;
    private bool _isDetuneEnabled;
    private bool _isReverbEnabled = true;

    public required string InstrumentId { get; init; }
    public required string DisplayName { get; init; }
    public required string Category { get; init; }
    public required string ColorHex { get; init; }

    public double Volume
    {
        get => _volume;
        set => SetField(ref _volume, Math.Clamp(value, 0, 100));
    }

    public double Reverb
    {
        get => _reverb;
        set => SetField(ref _reverb, Math.Clamp(value, 0, 127));
    }

    public bool IsMuted
    {
        get => _isMuted;
        set => SetField(ref _isMuted, value);
    }

    public bool IsSolo
    {
        get => _isSolo;
        set => SetField(ref _isSolo, value);
    }

    public bool IsDetuneEnabled
    {
        get => _isDetuneEnabled;
        set => SetField(ref _isDetuneEnabled, value);
    }

    public bool IsReverbEnabled
    {
        get => _isReverbEnabled;
        set => SetField(ref _isReverbEnabled, value);
    }

    public SequencerInstrumentChannelState Clone() => new()
    {
        InstrumentId = InstrumentId,
        DisplayName = DisplayName,
        Category = Category,
        ColorHex = ColorHex,
        Volume = Volume,
        Reverb = Reverb,
        IsMuted = IsMuted,
        IsSolo = IsSolo,
        IsDetuneEnabled = IsDetuneEnabled,
        IsReverbEnabled = IsReverbEnabled
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class SequencerNote
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public int MidiNote { get; set; }
    public long StartTick { get; set; }
    public long DurationTicks { get; set; } = 480;
    public int Velocity { get; set; } = 100;
    public string InstrumentId { get; set; } = "electric_piano";

    public long EndTick => StartTick + Math.Max(1, DurationTicks);

    public SequencerNote Clone(bool newId = false) => new()
    {
        Id = newId ? Guid.NewGuid() : Id,
        MidiNote = MidiNote,
        StartTick = StartTick,
        DurationTicks = DurationTicks,
        Velocity = Velocity,
        InstrumentId = InstrumentId
    };
}

public sealed class MidiSequenceDocument
{
    public const int DefaultPpqn = 480;

    public string Title { get; set; } = "Untitled";
    public double Bpm { get; set; } = 110;
    public int Numerator { get; set; } = 4;
    public int Denominator { get; set; } = 4;
    public int MeasureCount { get; set; } = 8;
    public List<SequencerNote> Notes { get; set; } = [];
    public Dictionary<string, SequencerInstrumentChannelState> ChannelStates { get; set; } = [];

    public long TicksPerBeat => Denominator == 8 ? DefaultPpqn / 2 : DefaultPpqn;
    public long TicksPerMeasure => Math.Max(DefaultPpqn, Numerator * TicksPerBeat);
    public long TotalGridTicks => Math.Max(TicksPerMeasure, MeasureCount * TicksPerMeasure);
}
