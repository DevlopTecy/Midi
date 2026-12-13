namespace WhereWindsMeetMidiPlayer.Models;

public enum SmartPlaylistKind
{
    MostPlayed,
    RecentlyAdded,
    FastTempo,
    ChillTempo,
    CleanPlayable,
    KeywordMatch
}

public sealed class SmartPlaylistRule
{
    public SmartPlaylistKind Kind { get; set; } = SmartPlaylistKind.MostPlayed;
    public double MinBpm { get; set; } = 125;
    public double MaxBpm { get; set; } = 95;
    public string Keyword { get; set; } = string.Empty;
    public int MaxTracks { get; set; } = 40;

    public string Describe() => Kind switch
    {
        SmartPlaylistKind.MostPlayed => $"Top {Math.Clamp(MaxTracks, 5, 200)} most played songs",
        SmartPlaylistKind.RecentlyAdded => $"Latest {Math.Clamp(MaxTracks, 5, 200)} added tracks",
        SmartPlaylistKind.FastTempo => $"Upbeat tracks >= {MinBpm:0} BPM",
        SmartPlaylistKind.ChillTempo => $"Chill tracks <= {MaxBpm:0} BPM",
        SmartPlaylistKind.CleanPlayable => "Clean range (0 out-of-range notes)",
        SmartPlaylistKind.KeywordMatch => string.IsNullOrWhiteSpace(Keyword)
            ? "Matching library & favorites"
            : $"Matches \"{Keyword.Trim()}\"",
        _ => "Smart Playlist"
    };
}
