using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;

namespace WhereWindsMeetMidiPlayer.Models;

/// <summary>One playable music card shown in Overview (Quick Picks, Top Recommended, More Music).</summary>
public sealed class OverviewTrackCard
{
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string FullTitle { get; init; } = string.Empty;
    public string BadgeText { get; init; } = string.Empty;
    public CatalogueTrack? CatalogueTrack { get; init; }
    public CommunitySong? CommunitySong { get; init; }
    public Song? LibrarySong { get; init; }

    public bool HasBadge => !string.IsNullOrWhiteSpace(BadgeText);
    public bool IsNew =>
        CatalogueTrack?.IsNew == true
        || CommunitySong?.IsNew == true
        || LibrarySong?.IsNew == true;
}

/// <summary>Artist album showcase card shown below the greeting in Overview and clickable to open the Artist page.</summary>
public sealed partial class OverviewArtistCard : ObservableObject
{
    public string ArtistName { get; init; } = string.Empty;
    public string TrackCountText { get; init; } = string.Empty;
    public int TrackCount { get; init; }
    public string PrimaryStyle { get; init; } = string.Empty;
    public string LeadTrackTitle { get; init; } = string.Empty;
    public List<OverviewTrackCard> Tracks { get; init; } = [];

    [ObservableProperty] private bool _isFavorite;
}

/// <summary>Ranked track card displayed in the Netflix-style Top 10 shelf on Overview.</summary>
public sealed class OverviewRankedTrackCard
{
    public int Rank { get; init; }
    public string RankText => Rank.ToString();
    public string RankBadge { get; init; } = string.Empty;
    public OverviewTrackCard Track { get; init; } = new();
    public string Title => Track.Title;
    public string Subtitle => Track.Subtitle;
    public string FullTitle => Track.FullTitle;
    public bool HasRankBadge => !string.IsNullOrWhiteSpace(RankBadge);
    public bool IsNew => Track.IsNew;
}

/// <summary>Numbered row inside the Spotify-style Artist Album view.</summary>
public sealed class ArtistTrackRow
{
    public int TrackNumber { get; init; }
    public string DurationText { get; init; } = string.Empty;
    public string SourceTag { get; init; } = string.Empty;
    public OverviewTrackCard Card { get; init; } = new();
    public string Title => Card.Title;
    public string Subtitle => Card.Subtitle;
    public string FullTitle => Card.FullTitle;
    public bool IsNew => Card.IsNew;
}

/// <summary>Curated mix card displayed in the "Made For {Profile}" row on Overview.</summary>
public sealed partial class OverviewMixCard : ObservableObject
{
    private Brush? _accentBrush;
    private Brush? _accentTextBrush;

    public string MixNumberLabel { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string AccentColorHex { get; init; } = "#F5A524";
    public string AccentTextHex { get; init; } = "#111318";
    public string LeadTrackTitle { get; init; } = string.Empty;
    public string StyleTag { get; init; } = string.Empty;
    public List<OverviewTrackCard> Tracks { get; init; } = [];

    public Brush AccentBrush => _accentBrush ??= CreateFrozenBrush(AccentColorHex, Colors.Goldenrod);
    public Brush AccentTextBrush => _accentTextBrush ??= CreateFrozenBrush(AccentTextHex, Colors.Black);

    [ObservableProperty] private bool _isQueued;

    private static Brush CreateFrozenBrush(string hex, Color fallback)
    {
        try
        {
            if (ColorConverter.ConvertFromString(hex) is Color c)
            {
                var brush = new SolidColorBrush(c);
                brush.Freeze();
                return brush;
            }
        }
        catch
        {
            // Fall through to default color.
        }

        var fb = new SolidColorBrush(fallback);
        fb.Freeze();
        return fb;
    }
}
