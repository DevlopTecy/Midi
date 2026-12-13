namespace WhereWindsMeetMidiPlayer.Models;

public sealed class SavedPlaylistEntry
{
    public required string Name { get; init; }
    public required string FilePath { get; init; }
    public string PlaylistId { get; init; } = string.Empty;
    public string? CoverImagePath { get; init; }
    public bool IsSmart { get; init; }
    public string? SmartSummary { get; init; }
    public List<string> CollageTitles { get; init; } = [];
    public string SubtitleLabel => IsSmart ? "Smart Playlist" : "MIDI Playlist";
}
