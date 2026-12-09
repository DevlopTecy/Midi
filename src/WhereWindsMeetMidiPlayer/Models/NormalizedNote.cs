namespace WhereWindsMeetMidiPlayer.Models;

public sealed class NormalizedNote
{
    public int NoteNumber { get; set; }
    public string NoteName { get; set; } = string.Empty;
    public long StartMs { get; set; }
    public long DurationMs { get; set; }
    public int Velocity { get; set; }
    public int TrackIndex { get; set; }
    public int Channel { get; set; }
    public bool Skipped { get; set; }
    public int OriginalNoteNumber { get; set; }
    /// <summary>Onset this note had before FFXIV chord alignment snapped it to a cluster
    /// anchor. 0 = never moved. Lets chord reduction tell an authored roll from a stack.</summary>
    public long PreAlignStartMs { get; set; }
    /// <summary>Piano finger (1–5) from MIDI LyricEvent or sidecar. 0 = none.</summary>
    public int FingerNumber { get; set; }
}
