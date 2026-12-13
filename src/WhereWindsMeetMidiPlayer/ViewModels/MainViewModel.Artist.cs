using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WhereWindsMeetMidiPlayer.Helpers;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.Services;

namespace WhereWindsMeetMidiPlayer.ViewModels;

public sealed partial class MainViewModel
{
    [ObservableProperty] private string _selectedArtistName = string.Empty;
    [ObservableProperty] private string _selectedArtistLeadTrack = string.Empty;
    [ObservableProperty] private string _selectedArtistStatsText = string.Empty;
    [ObservableProperty] private string _selectedArtistStyleText = string.Empty;
    [ObservableProperty] private bool _isSelectedArtistFavorite;
    [ObservableProperty] private string _artistSearchText = string.Empty;

    public ObservableCollection<ArtistTrackRow> SelectedArtistTracks { get; } = [];
    public ObservableCollection<OverviewArtistCard> FavoriteArtistAlbums { get; } = [];
    public ObservableCollection<OverviewArtistCard> CatalogueMatchingArtists { get; } = [];

    public bool HasFavoriteArtists => FavoriteArtistAlbums.Count > 0;
    public bool HasCatalogueMatchingArtists => CatalogueMatchingArtists.Count > 0;

    private readonly List<ArtistTrackRow> _allSelectedArtistTracks = [];
    private readonly List<OverviewArtistCard> _cachedAllArtists = [];
    private readonly HashSet<string> _favoriteArtistKeys = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> ExcludedArtistNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "unknown", "various", "various artists", "va", "?", "none", "solo", "duo", "cover", "midi", "debra", "chris", "debrayume"
    };

    private void LoadFavoriteArtistsFromSettings()
    {
        _favoriteArtistKeys.Clear();
        if (_settings.Settings.FavoriteArtistNames is { Count: > 0 } saved)
        {
            foreach (var name in saved)
            {
                var key = NormalizeArtistKey(name);
                if (!string.IsNullOrWhiteSpace(key))
                    _favoriteArtistKeys.Add(key);
            }
        }
    }

    private bool IsArtistKeyFavorite(string artistName) =>
        _favoriteArtistKeys.Contains(NormalizeArtistKey(artistName));

    private void RefreshArtistIndexCache()
    {
        var rebuilt = BuildAllArtistGroups();
        _cachedAllArtists.Clear();
        _cachedAllArtists.AddRange(rebuilt);
        RefreshFavoriteArtistsView();
        RefreshCatalogueMatchingArtists();
    }

    private IReadOnlyList<OverviewArtistCard> GetAllArtistsCached()
    {
        if (_cachedAllArtists.Count == 0 && (CatalogueTracks.Count > 0 || CommunitySongs.Count > 0 || LibrarySongs.Count > 0))
            _cachedAllArtists.AddRange(BuildAllArtistGroups());
        return _cachedAllArtists;
    }

    public void RefreshFavoriteArtistsView()
    {
        var artists = GetAllArtistsCached();
        var query = FavoritesSearchText?.Trim() ?? string.Empty;

        var matched = artists
            .Where(a => IsArtistKeyFavorite(a.ArtistName))
            .Where(a => string.IsNullOrEmpty(query) || a.ArtistName.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.TrackCount)
            .ThenBy(a => a.ArtistName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        FavoriteArtistAlbums.Clear();
        foreach (var a in matched)
        {
            a.IsFavorite = true;
            FavoriteArtistAlbums.Add(a);
        }

        OnPropertyChanged(nameof(HasFavoriteArtists));
    }

    public void RefreshCatalogueMatchingArtists()
    {
        var query = CatalogueSearchText?.Trim() ?? string.Empty;
        CatalogueMatchingArtists.Clear();

        if (query.Length >= 2)
        {
            var matched = GetAllArtistsCached()
                .Where(a => a.ArtistName.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.ArtistName.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(a => a.IsFavorite ? 1 : 0)
                .ThenByDescending(a => a.TrackCount)
                .Take(6)
                .ToList();

            foreach (var a in matched)
                CatalogueMatchingArtists.Add(a);
        }

        OnPropertyChanged(nameof(HasCatalogueMatchingArtists));
    }

    [RelayCommand]
    private void ToggleFavoriteArtist(OverviewArtistCard? artistCard)
    {
        if (artistCard is null || string.IsNullOrWhiteSpace(artistCard.ArtistName))
            return;

        ToggleFavoriteArtistByName(artistCard.ArtistName);
    }

    [RelayCommand]
    private void ToggleCurrentArtistFavorite()
    {
        if (string.IsNullOrWhiteSpace(SelectedArtistName))
            return;

        ToggleFavoriteArtistByName(SelectedArtistName);
    }

    private void ToggleFavoriteArtistByName(string artistName)
    {
        var key = NormalizeArtistKey(artistName);
        if (string.IsNullOrWhiteSpace(key))
            return;

        var nowFav = !_favoriteArtistKeys.Remove(key);
        if (nowFav)
            _favoriteArtistKeys.Add(key);

        _settings.Settings.FavoriteArtistNames = _favoriteArtistKeys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
        _settings.Save();

        foreach (var card in _cachedAllArtists)
        {
            if (NormalizeArtistKey(card.ArtistName).Equals(key, StringComparison.OrdinalIgnoreCase))
                card.IsFavorite = nowFav;
        }

        foreach (var card in OverviewArtistAlbums)
        {
            if (NormalizeArtistKey(card.ArtistName).Equals(key, StringComparison.OrdinalIgnoreCase))
                card.IsFavorite = nowFav;
        }

        if (!string.IsNullOrWhiteSpace(SelectedArtistName) &&
            NormalizeArtistKey(SelectedArtistName).Equals(key, StringComparison.OrdinalIgnoreCase))
        {
            IsSelectedArtistFavorite = nowFav;
        }

        RefreshFavoriteArtistsView();
        RefreshOverviewArtistShowcaseOnly();
    }

    partial void OnArtistSearchTextChanged(string value) => ApplySelectedArtistTrackFilter();

    private void ApplySelectedArtistTrackFilter()
    {
        var query = ArtistSearchText?.Trim() ?? string.Empty;
        SelectedArtistTracks.Clear();

        var filtered = string.IsNullOrEmpty(query)
            ? _allSelectedArtistTracks
            : _allSelectedArtistTracks
                .Where(r => r.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                         || r.SourceTag.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

        foreach (var row in filtered)
            SelectedArtistTracks.Add(row);
    }

    private List<OverviewArtistCard> BuildAllArtistGroups()
    {
        var buckets = new Dictionary<string, ArtistAccumulator>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? rawArtist, OverviewTrackCard card, string? style)
        {
            var cleaned = CleanArtistName(rawArtist);
            if (string.IsNullOrWhiteSpace(cleaned) || cleaned.Length < 2 || ExcludedArtistNames.Contains(cleaned))
                return;

            var key = NormalizeArtistKey(cleaned);
            if (string.IsNullOrWhiteSpace(key) || key.Length < 2)
                return;

            if (!buckets.TryGetValue(key, out var acc))
            {
                acc = new ArtistAccumulator(cleaned);
                buckets[key] = acc;
            }
            else if (cleaned.Length < acc.DisplayName.Length && !ContainsCjkOnly(cleaned))
            {
                acc.DisplayName = cleaned;
            }

            var dedupeSongKey = OnlineChartRankingService.NormalizeText(card.Title);
            if (string.IsNullOrWhiteSpace(dedupeSongKey))
                dedupeSongKey = card.FullTitle.ToLowerInvariant();

            if (acc.SeenSongs.Add(dedupeSongKey))
            {
                acc.Tracks.Add(card);
                if (!string.IsNullOrWhiteSpace(style))
                    acc.Styles.Add(style);
            }
        }

        foreach (var ct in CatalogueTracks)
        {
            var (_, artist) = SplitTitleAndArtist(ct.DisplayTitle);
            if (string.IsNullOrWhiteSpace(artist))
                continue;
            var card = CreateCardFromCatalogue(ct);
            AddCandidate(artist, card, card.BadgeText);
        }

        foreach (var cs in CommunitySongs)
        {
            var artist = cs.DisplayArtist;
            if (string.IsNullOrWhiteSpace(artist))
                (_, artist) = SplitTitleAndArtist(cs.DisplayTitle);
            if (string.IsNullOrWhiteSpace(artist))
                continue;

            var card = CreateCardFromCommunity(cs);
            AddCandidate(artist, card, card.BadgeText);
        }

        foreach (var song in LibrarySongs)
        {
            var artist = !string.IsNullOrWhiteSpace(song.CustomArtist)
                ? song.CustomArtist
                : SplitTitleAndArtist(song.DisplayTitle).Artist;
            if (string.IsNullOrWhiteSpace(artist))
                continue;
            var card = CreateCardFromSong(song, "Library");
            AddCandidate(artist, card, "Library");
        }

        var result = new List<OverviewArtistCard>(buckets.Count);
        foreach (var acc in buckets.Values)
        {
            if (acc.Tracks.Count == 0)
                continue;

            var pickedLead = acc.Tracks
                .FirstOrDefault(t => OnlineArtworkService.Instance.TryGetCachedImage(t.FullTitle, out _))
                ?? acc.Tracks.OrderBy(t => t.Title.Length).First();

            var style = acc.Styles.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? "Artist";
            result.Add(new OverviewArtistCard
            {
                ArtistName = acc.DisplayName,
                TrackCount = acc.Tracks.Count,
                TrackCountText = acc.Tracks.Count == 1 ? "1 song" : $"{acc.Tracks.Count} songs",
                PrimaryStyle = style,
                LeadTrackTitle = pickedLead.FullTitle,
                Tracks = acc.Tracks,
                IsFavorite = IsArtistKeyFavorite(acc.DisplayName)
            });
        }

        return result;
    }

    [RelayCommand]
    private void OpenArtistAlbum(OverviewArtistCard? artistCard)
    {
        if (artistCard is null)
            return;

        SelectedArtistName = artistCard.ArtistName;
        SelectedArtistLeadTrack = artistCard.LeadTrackTitle;
        SelectedArtistStyleText = string.IsNullOrWhiteSpace(artistCard.PrimaryStyle) ? "Artist Album" : artistCard.PrimaryStyle;
        SelectedArtistStatsText = $"{artistCard.Tracks.Count} {(artistCard.Tracks.Count == 1 ? "track" : "tracks")} available in Debra";
        IsSelectedArtistFavorite = IsArtistKeyFavorite(artistCard.ArtistName);
        ArtistSearchText = string.Empty;

        _allSelectedArtistTracks.Clear();
        for (var i = 0; i < artistCard.Tracks.Count; i++)
        {
            var t = artistCard.Tracks[i];
            var durationMs = t.CatalogueTrack?.DurationMs ?? t.CommunitySong?.DurationMs ?? t.LibrarySong?.DurationMs ?? 0;
            var durationText = durationMs > 0 ? TimeFormat.FromMillisecondsLong(durationMs) : "MIDI";
            var sourceTag = t.CatalogueTrack is not null
                ? (string.IsNullOrWhiteSpace(t.BadgeText) ? "Catalogue" : t.BadgeText)
                : (t.CommunitySong is not null ? "Community" : "Library");

            _allSelectedArtistTracks.Add(new ArtistTrackRow
            {
                TrackNumber = i + 1,
                DurationText = durationText,
                SourceTag = sourceTag,
                Card = t
            });
        }

        ApplySelectedArtistTrackFilter();
        TrackArtworkResolver.PrefetchHighPriority(SelectedArtistLeadTrack, SelectedArtistStyleText, jumpToFront: true);
        Navigate(NavigationSection.Artist);
    }

    [RelayCommand]
    private void OpenArtistByName(string? rawArtistName)
    {
        var cleaned = CleanArtistName(rawArtistName);
        if (string.IsNullOrWhiteSpace(cleaned))
            return;

        var key = NormalizeArtistKey(cleaned);
        var artists = GetAllArtistsCached();
        var match = artists.FirstOrDefault(a => NormalizeArtistKey(a.ArtistName).Equals(key, StringComparison.OrdinalIgnoreCase))
            ?? artists.FirstOrDefault(a => a.ArtistName.Contains(cleaned, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
            OpenArtistAlbum(match);
    }

    [RelayCommand]
    private Task PlayArtistTrackAsync(ArtistTrackRow? row) =>
        row is null ? Task.CompletedTask : PlayOverviewTrackAsync(row.Card);

    [RelayCommand]
    private async Task PlayArtistAllAsync()
    {
        if (SelectedArtistTracks.Count == 0)
            return;

        await PlayOverviewTrackAsync(SelectedArtistTracks[0].Card);
        await QueueFollowUpCardsAsync(SelectedArtistTracks.Skip(1).Take(12).Select(r => r.Card));
    }

    [RelayCommand]
    private async Task ShuffleArtistAllAsync()
    {
        if (SelectedArtistTracks.Count == 0)
            return;

        var shuffled = ShuffleCopy(SelectedArtistTracks.Select(r => r.Card));
        await PlayOverviewTrackAsync(shuffled[0]);
        await QueueFollowUpCardsAsync(shuffled.Skip(1).Take(12));
    }

    [RelayCommand]
    private async Task QueueArtistAllAsync()
    {
        if (SelectedArtistTracks.Count == 0)
            return;
        await QueueFollowUpCardsAsync(SelectedArtistTracks.Take(15).Select(r => r.Card));
    }

    [RelayCommand]
    private void CloseArtistView()
    {
        if (CanNavigateBack)
            NavigateBackCommand.Execute(null);
        else
            Navigate(NavigationSection.Overview);
    }

    private async Task QueueFollowUpCardsAsync(IEnumerable<OverviewTrackCard> cards)
    {
        foreach (var card in cards)
        {
            try
            {
                if (card.CatalogueTrack is not null)
                {
                    var song = await ResolveCatalogueTrackAsSongAsync(card.CatalogueTrack);
                    if (song is not null)
                        AddToQueueAt(song);
                }
                else if (card.CommunitySong is not null)
                {
                    var path = card.CommunitySong.Origin == CommunityOrigin.Debra && card.CommunitySong.DebraTrack is not null
                        ? await _discordCatalogue.ResolvePlayablePathAsync(card.CommunitySong.DebraTrack, _discordCredentials?.BotToken)
                        : await _communityCatalogue.DownloadToCacheAsync(card.CommunitySong);
                    var song = await Task.Run(() =>
                        _library.AddFile(path, SmartTranspose, StrictNoteRange, card.CommunitySong.DisplayTitle));
                    AddToQueueAt(song);
                }
                else if (card.LibrarySong is not null)
                {
                    AddToQueueAt(card.LibrarySong);
                }
            }
            catch
            {
                // Ignore individual transient download errors during batch queueing.
            }
        }
    }

    private static readonly HashSet<string> GenericImportFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "midi", "midis", "music", "songs", "downloads", "desktop", "documents", "library",
        "practice", "files", "new folder", "catalogue-cache", "community-cache",
        "sequencer-exports", "playlists", "debra", "audio"
    };

    private static void AssignArtistFromParentFolderIfMissing(Song song)
    {
        if (!string.IsNullOrWhiteSpace(song.CustomArtist))
            return;

        var (_, parsedArtist) = SplitTitleAndArtist(song.DisplayTitle);
        if (!string.IsNullOrWhiteSpace(parsedArtist))
            return;

        var dir = Path.GetDirectoryName(song.FilePath);
        var folderName = string.IsNullOrWhiteSpace(dir) ? null : Path.GetFileName(dir);
        if (string.IsNullOrWhiteSpace(folderName) || GenericImportFolderNames.Contains(folderName))
            return;

        var cleaned = CleanArtistName(folderName);
        if (!string.IsNullOrWhiteSpace(cleaned) && !ExcludedArtistNames.Contains(cleaned))
            song.CustomArtist = cleaned;
    }

    [RelayCommand]
    private void AssignArtistToSong(Song? song)
    {
        song ??= SelectedLibrarySong;
        if (song is null)
            return;

        var (_, parsedArtist) = SplitTitleAndArtist(song.DisplayTitle);
        var initial = !string.IsNullOrWhiteSpace(song.CustomArtist)
            ? song.CustomArtist
            : (!string.IsNullOrWhiteSpace(parsedArtist) ? parsedArtist : string.Empty);

        var entered = DebraDialogs.PromptText(
            "Assign Artist Album",
            $"Enter the Artist Album name for \"{song.DisplayTitle}\" (leave empty to reset):",
            initialValue: initial);
        if (entered is null)
            return;

        AssignArtistDirect(song, entered);
    }

    public void AssignArtistDirect(Song song, string? artistName)
    {
        var cleaned = CleanArtistName(artistName);
        song.CustomArtist = string.IsNullOrWhiteSpace(cleaned) ? null : cleaned;
        PersistSongTagOverride(song, saveSettings: true);
        SyncSongTagsAcrossCollections(song);
        RefreshLibraryStats();
        RefreshOverviewShelves();
    }

    public static string CleanDisplayArtist(string? raw) => CleanArtistName(raw);

    private static string CleanArtistName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var s = raw.Trim();
        s = ArtistPrefixRegex().Replace(s, string.Empty);
        s = ArtistNoiseTagRegex().Replace(s, " ");
        s = ArtistSymbolsRegex().Replace(s, " ");
        s = ArtistSpacesRegex().Replace(s, " ").Trim();
        return s;
    }

    private static string NormalizeArtistKey(string name) =>
        OnlineChartRankingService.NormalizeText(name);

    private static bool ContainsCjkOnly(string text)
    {
        foreach (var ch in text)
        {
            if (ch < 0x4E00 || ch > 0x9FFF)
                return false;
        }
        return text.Length > 0;
    }

    private sealed class ArtistAccumulator(string displayName)
    {
        public string DisplayName { get; set; } = displayName;
        public List<OverviewTrackCard> Tracks { get; } = [];
        public HashSet<string> SeenSongs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Styles { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^(name|song|artist|by|chris|debrayume)\s*:?\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ArtistPrefixRegex();

    [GeneratedRegex(@"[\(\[\{]\s*(solo|duo|trio|cover|midi)\s*[\)\]\}]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ArtistNoiseTagRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}\s\-\&\.'’]", RegexOptions.Compiled)]
    private static partial Regex ArtistSymbolsRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex ArtistSpacesRegex();
}
