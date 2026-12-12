using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WhereWindsMeetMidiPlayer.Helpers;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.Services;

namespace WhereWindsMeetMidiPlayer.ViewModels;

public sealed partial class MainViewModel
{
    public ObservableCollection<OverviewArtistCard> OverviewArtistAlbums { get; } = [];
    public ObservableCollection<OverviewTrackCard> OverviewSearchSongResults { get; } = [];
    public ObservableCollection<OverviewRankedTrackCard> OverviewTopRankedTracks { get; } = [];
    public ObservableCollection<OverviewTrackCard> OverviewQuickPicks { get; } = [];
    public ObservableCollection<OverviewMixCard> OverviewDailyMixes { get; } = [];
    public ObservableCollection<OverviewTrackCard> OverviewRecommendedTracks { get; } = [];
    public ObservableCollection<OverviewTrackCard> OverviewMoreTracks { get; } = [];

    [ObservableProperty] private bool _isAllArtistsExpanded;
    [ObservableProperty] private string _overviewSearchText = string.Empty;
    [ObservableProperty] private int _totalArtistsCount;

    public bool HasOverviewSearchQuery => !string.IsNullOrWhiteSpace(OverviewSearchText);
    public bool ShowOverviewFeedShelves => !HasOverviewSearchQuery && !IsAllArtistsExpanded;
    public bool ShowArtistExpandBar => !HasOverviewSearchQuery && TotalArtistsCount > 6;
    public string OverviewArtistSectionHeader => HasOverviewSearchQuery
        ? $"Artists matching \"{OverviewSearchText.Trim()}\""
        : (IsAllArtistsExpanded ? $"All Artists ({TotalArtistsCount})" : OverviewGreetingText);
    public string ArtistExpandToggleText => IsAllArtistsExpanded
        ? "Show less  ▴"
        : $"Show all {TotalArtistsCount} artists  ▾";

    private bool _chartFetchStarted;
    private IReadOnlyList<OnlineChartRankingService.OnlineChartEntry> _latestOnlineCharts = [];

    public string OverviewGreetingText
    {
        get
        {
            var hour = DateTime.Now.Hour;
            if (hour < 12) return "Good morning";
            if (hour < 18) return "Good afternoon";
            return "Good evening";
        }
    }

    public string OverviewMadeForHeading => $"Made For {ProfileNickname}";

    public string OverviewRankingSubtitle =>
        _latestOnlineCharts.Count > 0
            ? "Matched with Apple Music Top 100 Charts"
            : "Most Popular in Debra & Community";

    public void RefreshOverviewShelves()
    {
        RefreshArtistIndexCache();

        var usedTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        RefreshOverviewArtistShowcaseOnly();
        RefreshOverviewSearchResults();
        BuildTop10RankedShelf();
        BuildQuickPicks(usedTitles);
        BuildDailyMixes();
        BuildRecommendedShelf(usedTitles);
        BuildMoreMusicShelf(usedTitles);

        // Pre-warm covers for visible top rows (Artist showcase + Top 10 + Daily Mixes).
        for (var i = Math.Min(OverviewDailyMixes.Count - 1, 4); i >= 0; i--)
        {
            var mix = OverviewDailyMixes[i];
            if (!string.IsNullOrWhiteSpace(mix.LeadTrackTitle))
                TrackArtworkResolver.PrefetchHighPriority(mix.LeadTrackTitle, mix.StyleTag);
        }

        for (var i = Math.Min(OverviewTopRankedTracks.Count - 1, 5); i >= 0; i--)
        {
            var ranked = OverviewTopRankedTracks[i];
            TrackArtworkResolver.PrefetchHighPriority(ranked.FullTitle, ranked.Subtitle);
        }

        for (var i = Math.Min(OverviewArtistAlbums.Count - 1, 5); i >= 0; i--)
        {
            var artist = OverviewArtistAlbums[i];
            if (!string.IsNullOrWhiteSpace(artist.LeadTrackTitle))
                TrackArtworkResolver.PrefetchHighPriority(artist.LeadTrackTitle, artist.PrimaryStyle);
        }

        TriggerOnlineChartRefreshIfNeeded();

        OnPropertyChanged(nameof(OverviewGreetingText));
        OnPropertyChanged(nameof(OverviewMadeForHeading));
        OnPropertyChanged(nameof(OverviewRankingSubtitle));
        OnPropertyChanged(nameof(OverviewArtistSectionHeader));
    }

    private void TriggerOnlineChartRefreshIfNeeded()
    {
        var diskCharts = OnlineChartRankingService.Instance.GetCachedEntriesSnapshot();
        if (diskCharts.Count > 0 && _latestOnlineCharts.Count == 0)
        {
            _latestOnlineCharts = diskCharts;
            BuildTop10RankedShelf();
            OnPropertyChanged(nameof(OverviewRankingSubtitle));
        }

        if (_chartFetchStarted || CatalogueTracks.Count == 0)
            return;

        _chartFetchStarted = true;
        _ = LoadOnlineChartsAndRefreshRankingsAsync();
    }

    private async Task LoadOnlineChartsAndRefreshRankingsAsync()
    {
        try
        {
            var charts = await OnlineChartRankingService.Instance.EnsureChartsLoadedAsync().ConfigureAwait(false);
            if (charts.Count == 0)
                return;

            await UiDispatcher.RunAsync(() =>
            {
                _latestOnlineCharts = charts;
                BuildTop10RankedShelf();
                OnPropertyChanged(nameof(OverviewRankingSubtitle));
                for (var i = Math.Min(OverviewTopRankedTracks.Count - 1, 6); i >= 0; i--)
                    TrackArtworkResolver.PrefetchHighPriority(OverviewTopRankedTracks[i].FullTitle, OverviewTopRankedTracks[i].Subtitle);
            }).ConfigureAwait(false);
        }
        catch
        {
            // Keep existing local/community ranking smoothly on failure.
        }
    }

    partial void OnIsAllArtistsExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowOverviewFeedShelves));
        OnPropertyChanged(nameof(OverviewArtistSectionHeader));
        OnPropertyChanged(nameof(ArtistExpandToggleText));
        RefreshOverviewArtistShowcaseOnly();
    }

    partial void OnOverviewSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasOverviewSearchQuery));
        OnPropertyChanged(nameof(ShowOverviewFeedShelves));
        OnPropertyChanged(nameof(ShowArtistExpandBar));
        OnPropertyChanged(nameof(OverviewArtistSectionHeader));
        RefreshOverviewArtistShowcaseOnly();
        RefreshOverviewSearchResults();
    }

    [RelayCommand]
    private void ToggleAllArtists() => IsAllArtistsExpanded = !IsAllArtistsExpanded;

    private void RefreshOverviewArtistShowcaseOnly() => BuildArtistAlbumsShowcase();

    private void RefreshOverviewSearchResults()
    {
        OverviewSearchSongResults.Clear();
        var query = OverviewSearchText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(query))
            return;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var ct in CatalogueTracks)
        {
            if (OverviewSearchSongResults.Count >= 30)
                break;
            if ((ct.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                 || ct.StyleName.Contains(query, StringComparison.OrdinalIgnoreCase))
                && seen.Add(ct.DisplayTitle))
            {
                OverviewSearchSongResults.Add(CreateCardFromCatalogue(ct));
            }
        }

        foreach (var cs in CommunitySongs)
        {
            if (OverviewSearchSongResults.Count >= 30)
                break;
            var card = CreateCardFromCommunity(cs);
            if ((card.FullTitle.Contains(query, StringComparison.OrdinalIgnoreCase)
                 || cs.Genre.Contains(query, StringComparison.OrdinalIgnoreCase))
                && seen.Add(card.FullTitle))
            {
                OverviewSearchSongResults.Add(card);
            }
        }

        foreach (var song in LibrarySongs)
        {
            if (OverviewSearchSongResults.Count >= 30)
                break;
            if (song.DisplayTitle.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add(song.DisplayTitle))
                OverviewSearchSongResults.Add(CreateCardFromSong(song, "Library"));
        }
    }

    private void BuildArtistAlbumsShowcase()
    {
        var allGroups = GetAllArtistsCached();
        var eligible = allGroups.Where(g =>
            g.Tracks.Count >= 2 ||
            g.IsFavorite ||
            g.Tracks.Any(t => !string.IsNullOrWhiteSpace(t.LibrarySong?.CustomArtist))).ToList();
        if (eligible.Count < 6)
            eligible = allGroups.ToList();

        TotalArtistsCount = eligible.Count;
        OnPropertyChanged(nameof(ShowArtistExpandBar));
        OnPropertyChanged(nameof(ArtistExpandToggleText));
        OnPropertyChanged(nameof(OverviewArtistSectionHeader));

        var query = OverviewSearchText?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(query))
        {
            var matched = allGroups
                .Where(g => g.ArtistName.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(g => g.ArtistName.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(g => g.IsFavorite ? 1 : 0)
                .ThenByDescending(g => g.TrackCount)
                .Take(18)
                .ToList();

            OverviewArtistAlbums.Clear();
            foreach (var card in matched)
                OverviewArtistAlbums.Add(card);
            return;
        }

        if (IsAllArtistsExpanded)
        {
            var expanded = eligible
                .OrderByDescending(g => g.IsFavorite ? 1 : 0)
                .ThenByDescending(g => OnlineArtworkService.Instance.TryGetCachedImage(g.LeadTrackTitle, out _) ? 1 : 0)
                .ThenByDescending(g => g.TrackCount)
                .ThenBy(g => g.ArtistName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            OverviewArtistAlbums.Clear();
            foreach (var card in expanded)
                OverviewArtistAlbums.Add(card);
            return;
        }

        var artists = eligible
            .OrderByDescending(g => g.IsFavorite ? 1 : 0)
            .ThenByDescending(g => OnlineArtworkService.Instance.TryGetCachedImage(g.LeadTrackTitle, out _) ? 1 : 0)
            .ThenByDescending(g => g.TrackCount)
            .Take(24)
            .ToList();

        // Pick 6 varied top artists (favorited first, avoiding duplicate styles back-to-back).
        var selected = new List<OverviewArtistCard>(6);
        var styleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var favs = artists.Where(a => a.IsFavorite).ToList();
        var nonFavs = artists.Where(a => !a.IsFavorite).ToList();
        var pool = nonFavs.Count > 6
            ? favs.Concat(nonFavs.Take(3)).Concat(ShuffleCopy(nonFavs.Skip(3))).ToList()
            : artists;

        foreach (var candidate in pool)
        {
            if (selected.Count >= 6)
                break;
            var styleKey = candidate.PrimaryStyle ?? "Artist";
            styleCounts.TryGetValue(styleKey, out var count);
            if (!candidate.IsFavorite && count >= 2 && pool.Count > 6)
                continue;
            selected.Add(candidate);
            styleCounts[styleKey] = count + 1;
        }

        foreach (var candidate in pool)
        {
            if (selected.Count >= 6)
                break;
            if (!selected.Contains(candidate))
                selected.Add(candidate);
        }

        OverviewArtistAlbums.Clear();
        foreach (var card in selected)
            OverviewArtistAlbums.Add(card);
    }

    private void BuildTop10RankedShelf()
    {
        var ranked = new List<OverviewRankedTrackCard>(10);
        var usedTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var availablePool = new List<(OverviewTrackCard Card, string SearchText)>();
        foreach (var ct in CatalogueTracks)
        {
            var card = CreateCardFromCatalogue(ct);
            availablePool.Add((card, OnlineChartRankingService.NormalizeText($"{ct.DisplayTitle} {ct.StyleName}")));
        }
        foreach (var cs in CommunitySongs)
        {
            var card = CreateCardFromCommunity(cs);
            availablePool.Add((card, OnlineChartRankingService.NormalizeText($"{card.FullTitle} {cs.Artist} {cs.SourceWork}")));
        }

        // 1. Live online Apple Music / iTunes chart matches first!
        var charts = _latestOnlineCharts.Count > 0
            ? _latestOnlineCharts
            : OnlineChartRankingService.Instance.GetCachedEntriesSnapshot();

        if (charts.Count > 0 && availablePool.Count > 0)
        {
            var chartHits = OnlineChartRankingService.MatchChartsAgainstAvailable(charts, availablePool, maxResults: 10);
            foreach (var hit in chartHits)
            {
                if (ranked.Count >= 10 || !usedTitles.Add(hit.Card.FullTitle))
                    continue;
                ranked.Add(new OverviewRankedTrackCard
                {
                    Rank = ranked.Count + 1,
                    RankBadge = $"{hit.Entry.Region} #{hit.Entry.Position}",
                    Track = hit.Card
                });
            }
        }

        // 2. Fill remaining slots up to #10 with most downloaded Community & curated top hits.
        foreach (var cs in CommunitySongs.OrderByDescending(c => c.Downloads))
        {
            if (ranked.Count >= 10)
                break;
            var card = CreateCardFromCommunity(cs);
            if (!usedTitles.Add(card.FullTitle))
                continue;
            ranked.Add(new OverviewRankedTrackCard
            {
                Rank = ranked.Count + 1,
                RankBadge = cs.Downloads > 0 ? $"{cs.Downloads} plays" : "Popular",
                Track = card
            });
        }

        foreach (var ct in CatalogueTracks)
        {
            if (ranked.Count >= 10)
                break;
            var card = CreateCardFromCatalogue(ct);
            if (!usedTitles.Add(card.FullTitle))
                continue;
            ranked.Add(new OverviewRankedTrackCard
            {
                Rank = ranked.Count + 1,
                RankBadge = string.IsNullOrWhiteSpace(card.BadgeText) ? "Top Pick" : card.BadgeText,
                Track = card
            });
        }

        if (ranked.Count < 10)
        {
            foreach (var song in LibrarySongs)
            {
                if (ranked.Count >= 10)
                    break;
                var card = CreateCardFromSong(song, "Library");
                if (!usedTitles.Add(card.FullTitle))
                    continue;
                ranked.Add(new OverviewRankedTrackCard
                {
                    Rank = ranked.Count + 1,
                    RankBadge = "Library",
                    Track = card
                });
            }
        }

        OverviewTopRankedTracks.Clear();
        foreach (var r in ranked)
            OverviewTopRankedTracks.Add(r);
    }

    private void BuildQuickPicks(HashSet<string> usedTitles)
    {
        var picks = new List<OverviewTrackCard>(6);

        foreach (var h in HistoryItems.Take(6))
        {
            if (picks.Count >= 2 || string.IsNullOrWhiteSpace(h.SongTitle))
                break;

            var local = LibrarySongs.FirstOrDefault(s => s.FilePath.Equals(h.FilePath, StringComparison.OrdinalIgnoreCase));
            var cat = local is null
                ? CatalogueTracks.FirstOrDefault(c => c.DisplayTitle.Equals(h.SongTitle, StringComparison.OrdinalIgnoreCase))
                : null;
            if (local is null && cat is null && !File.Exists(h.FilePath))
                continue;

            var card = cat is not null
                ? CreateCardFromCatalogue(cat, "Recent")
                : CreateCardFromSong(local ?? new Song { FilePath = h.FilePath, Title = h.SongTitle }, "Recent");
            if (usedTitles.Add(card.FullTitle))
                picks.Add(card);
        }

        foreach (var fav in FavoriteSongs)
        {
            if (picks.Count >= 4)
                break;
            var card = CreateCardFromSong(fav, "Favorite");
            if (usedTitles.Add(card.FullTitle))
                picks.Add(card);
        }

        var shuffledCat = ShuffleCopy(CatalogueTracks);
        foreach (var ct in shuffledCat)
        {
            if (picks.Count >= 6)
                break;
            var card = CreateCardFromCatalogue(ct);
            if (usedTitles.Add(card.FullTitle))
                picks.Add(card);
        }

        if (picks.Count < 6)
        {
            foreach (var song in ShuffleCopy(LibrarySongs))
            {
                if (picks.Count >= 6)
                    break;
                var card = CreateCardFromSong(song, "Library");
                if (usedTitles.Add(card.FullTitle))
                    picks.Add(card);
            }
        }

        OverviewQuickPicks.Clear();
        foreach (var p in picks)
            OverviewQuickPicks.Add(p);
    }

    private void BuildDailyMixes()
    {
        var blueprints = new (string Label, string Hex, string StyleTag, string[] Keywords)[]
        {
            ("Daily Mix 1", "#F5A524", "wuxia", ["wuxia", "wwm", "where winds", "guqin", "erhu", "cpop", "jay chou", "chinese"]),
            ("Daily Mix 2", "#F48FB1", "anime", ["anime", "ghibli", "naruto", "yoasobi", "kenshin", "attack", "demon slayer", "jpop"]),
            ("Daily Mix 3", "#80CBC4", "game", ["ffxiv", "ff14", "final fantasy", "nier", "zelda", "genshin", "elden", "game"]),
            ("Daily Mix 4", "#90CAF9", "pop", ["pop", "mainstream", "rock", "kpop", "bruno", "lana", "wave to earth", "bts"]),
            ("Daily Mix 5", "#CE93D8", "classic", ["classic", "chopin", "debussy", "beethoven", "mozart", "piano", "waltz"]),
            ("Daily Mix 6", "#FFAB91", "ambiance", ["ambiance", "chill", "lofi", "jazz", "blues", "night", "rain", "acoustic"])
        };

        var shuffledCatalogue = ShuffleCopy(CatalogueTracks);
        var usedLeadTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mixes = new List<OverviewMixCard>(6);

        foreach (var bp in blueprints)
        {
            var matched = new List<OverviewTrackCard>();
            foreach (var ct in shuffledCatalogue)
            {
                if (matched.Count >= 10)
                    break;
                var hay = $"{ct.DisplayTitle} {ct.StyleName}".ToLowerInvariant();
                if (bp.Keywords.Any(k => hay.Contains(k, StringComparison.Ordinal)) && !usedLeadTitles.Contains(ct.DisplayTitle))
                    matched.Add(CreateCardFromCatalogue(ct));
            }

            foreach (var ct in shuffledCatalogue)
            {
                if (matched.Count >= 8)
                    break;
                if (matched.All(m => !m.FullTitle.Equals(ct.DisplayTitle, StringComparison.OrdinalIgnoreCase)))
                    matched.Add(CreateCardFromCatalogue(ct));
            }

            if (matched.Count == 0)
            {
                foreach (var song in ShuffleCopy(LibrarySongs).Take(6))
                    matched.Add(CreateCardFromSong(song, "Library"));
            }

            var lead = matched.FirstOrDefault()?.FullTitle ?? bp.Label;
            usedLeadTitles.Add(lead);

            mixes.Add(new OverviewMixCard
            {
                MixNumberLabel = bp.Label,
                Title = bp.Label,
                Subtitle = BuildMixSubtitle(matched, bp.StyleTag),
                AccentColorHex = bp.Hex,
                AccentTextHex = "#111318",
                LeadTrackTitle = lead,
                StyleTag = bp.StyleTag,
                Tracks = matched
            });
        }

        OverviewDailyMixes.Clear();
        foreach (var mix in mixes)
            OverviewDailyMixes.Add(mix);
    }

    private void BuildRecommendedShelf(HashSet<string> usedTitles)
    {
        var cards = new List<OverviewTrackCard>(8);

        foreach (var rec in RecommendedTracks)
        {
            if (cards.Count >= 8)
                break;
            var card = new OverviewTrackCard
            {
                Title = rec.SongName,
                Subtitle = rec.HasArtist ? rec.Artist : rec.StyleLabel,
                FullTitle = rec.FullTitle,
                BadgeText = FormatRecommendationStyle(rec.CatalogueTrack?.StyleName),
                CatalogueTrack = rec.CatalogueTrack,
                LibrarySong = rec.LibrarySong
            };
            if (usedTitles.Add(card.FullTitle))
                cards.Add(card);
        }

        foreach (var ct in ShuffleCopy(CatalogueTracks))
        {
            if (cards.Count >= 8)
                break;
            var card = CreateCardFromCatalogue(ct);
            if (usedTitles.Add(card.FullTitle))
                cards.Add(card);
        }

        OverviewRecommendedTracks.Clear();
        foreach (var c in cards)
            OverviewRecommendedTracks.Add(c);
    }

    private void BuildMoreMusicShelf(HashSet<string> usedTitles)
    {
        var cards = new List<OverviewTrackCard>(8);

        foreach (var cs in ShuffleCopy(CommunitySongs))
        {
            if (cards.Count >= 4)
                break;
            var card = CreateCardFromCommunity(cs);
            if (usedTitles.Add(card.FullTitle))
                cards.Add(card);
        }

        foreach (var ct in ShuffleCopy(CatalogueTracks))
        {
            if (cards.Count >= 8)
                break;
            var card = CreateCardFromCatalogue(ct);
            if (usedTitles.Add(card.FullTitle))
                cards.Add(card);
        }

        OverviewMoreTracks.Clear();
        foreach (var c in cards)
            OverviewMoreTracks.Add(c);
    }

    private static OverviewTrackCard CreateCardFromCatalogue(CatalogueTrack ct, string? overrideBadge = null)
    {
        var style = FormatRecommendationStyle(ct.StyleName);
        var (songName, artist) = SplitTitleAndArtist(ct.DisplayTitle);
        var cleanArtist = CleanDisplayArtist(artist);
        var sub = !string.IsNullOrWhiteSpace(cleanArtist)
            ? cleanArtist
            : (string.IsNullOrWhiteSpace(style) ? "Catalogue" : style);

        return new OverviewTrackCard
        {
            Title = songName,
            Subtitle = sub,
            FullTitle = ct.DisplayTitle,
            BadgeText = overrideBadge ?? style,
            CatalogueTrack = ct
        };
    }

    private static OverviewTrackCard CreateCardFromCommunity(CommunitySong cs)
    {
        var full = cs.DisplayTitle;
        if (!string.IsNullOrWhiteSpace(cs.DisplayArtist) && !full.Contains(" - ", StringComparison.Ordinal))
            full = $"{cs.DisplayArtist} - {cs.DisplayTitle}";
        else if (string.IsNullOrWhiteSpace(cs.DisplayArtist) && !string.IsNullOrWhiteSpace(cs.SourceWork) && cs.SourceWork != "?" && !full.Contains(" - ", StringComparison.Ordinal))
            full = $"{cs.SourceWork} - {cs.DisplayTitle}";

        var (songName, parsedArtist) = SplitTitleAndArtist(cs.DisplayTitle);
        var subtitle = !string.IsNullOrWhiteSpace(cs.DisplayArtist)
            ? cs.DisplayArtist
            : (!string.IsNullOrWhiteSpace(parsedArtist)
                ? parsedArtist
                : (!string.IsNullOrWhiteSpace(cs.SourceWork) && cs.SourceWork != "?" ? cs.SourceWork : cs.Genre));

        return new OverviewTrackCard
        {
            Title = string.IsNullOrWhiteSpace(songName) ? cs.DisplayTitle : songName,
            Subtitle = string.IsNullOrWhiteSpace(subtitle) ? "Community" : subtitle,
            FullTitle = full,
            BadgeText = !string.IsNullOrWhiteSpace(cs.Genre) ? cs.Genre : "Community",
            CommunitySong = cs
        };
    }

    private static OverviewTrackCard CreateCardFromSong(Song song, string badge)
    {
        var (songName, artist) = SplitTitleAndArtist(song.DisplayTitle);
        var effectiveArtist = !string.IsNullOrWhiteSpace(song.CustomArtist) ? song.CustomArtist : artist;
        return new OverviewTrackCard
        {
            Title = songName,
            Subtitle = string.IsNullOrWhiteSpace(effectiveArtist) ? badge : effectiveArtist,
            FullTitle = !string.IsNullOrWhiteSpace(song.CustomArtist) && !song.DisplayTitle.Contains(" - ", StringComparison.Ordinal)
                ? $"{song.CustomArtist} - {song.DisplayTitle}"
                : song.DisplayTitle,
            BadgeText = badge,
            LibrarySong = song
        };
    }

    private static string BuildMixSubtitle(List<OverviewTrackCard> tracks, string fallbackStyle)
    {
        var names = new List<string>(3);
        foreach (var t in tracks)
        {
            var candidate = !string.IsNullOrWhiteSpace(t.Subtitle) &&
                            !t.Subtitle.Equals(t.BadgeText, StringComparison.OrdinalIgnoreCase)
                ? t.Subtitle
                : t.Title;

            if (string.IsNullOrWhiteSpace(candidate))
                continue;
            if (!names.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                names.Add(candidate);
            if (names.Count == 3)
                break;
        }

        return names.Count > 0
            ? $"{string.Join(", ", names)} and more"
            : $"Curated {FormatRecommendationStyle(fallbackStyle)} MIDI picks";
    }

    private static List<T> ShuffleCopy<T>(IEnumerable<T> source)
    {
        var list = source.ToList();
        for (var i = list.Count - 1; i > 0; i--)
        {
            var j = Random.Shared.Next(i + 1);
            (list[i], list[j]) = (list[j], list[i]);
        }
        return list;
    }

    [RelayCommand]
    private void RefreshOverview()
    {
        _chartFetchStarted = false;
        RefreshOverviewShelves();
    }

    [RelayCommand]
    private async Task PlayOverviewTrackAsync(OverviewTrackCard? card)
    {
        if (card is null)
            return;

        if (card.CatalogueTrack is not null)
        {
            await PlayCatalogueTrackCoreAsync(card.CatalogueTrack, startPlayback: true);
            return;
        }

        if (card.CommunitySong is not null)
        {
            await PlayCommunitySongCoreAsync(card.CommunitySong, startPlayback: true);
            return;
        }

        if (card.LibrarySong is not null)
            await PlaySongFromListAsync(card.LibrarySong, ActivePlaybackList.Library, startPlayback: true);
    }

    [RelayCommand]
    private Task PlayRankedTrackAsync(OverviewRankedTrackCard? ranked) =>
        ranked is null ? Task.CompletedTask : PlayOverviewTrackAsync(ranked.Track);

    [RelayCommand]
    private async Task PlayOverviewArtistQuickAsync(OverviewArtistCard? artist)
    {
        if (artist is null || artist.Tracks.Count == 0)
            return;
        await PlayOverviewTrackAsync(artist.Tracks[0]);
    }

    [RelayCommand]
    private async Task PlayOverviewMixAsync(OverviewMixCard? mix)
    {
        if (mix is null || mix.Tracks.Count == 0)
            return;

        await PlayOverviewTrackAsync(mix.Tracks[0]);

        foreach (var followUp in mix.Tracks.Skip(1).Take(4))
        {
            try
            {
                if (followUp.CatalogueTrack is not null)
                {
                    var song = await ResolveCatalogueTrackAsSongAsync(followUp.CatalogueTrack);
                    if (song is not null)
                        AddToQueueAt(song);
                }
                else if (followUp.LibrarySong is not null)
                {
                    AddToQueueAt(followUp.LibrarySong);
                }
            }
            catch
            {
                // Skip individual transient download errors during mix queueing.
            }
        }
    }

    [RelayCommand]
    private async Task QueueRecommendedTrackAsync(RecommendedTrackItem? item)
    {
        item ??= ActiveRecommendation;
        if (item is null)
            return;

        if (item.CatalogueTrack is not null)
        {
            var song = await ResolveCatalogueTrackAsSongAsync(item.CatalogueTrack);
            if (song is not null)
                AddToQueueAt(song);
            return;
        }

        if (item.LibrarySong is not null)
            AddToQueueAt(item.LibrarySong);
    }

    [RelayCommand]
    private void OverviewShowAllRecommended() => Navigate(NavigationSection.Catalogue);

    [RelayCommand]
    private void OverviewShowAllMore() =>
        Navigate(CommunitySongs.Count > 0 ? NavigationSection.Community : NavigationSection.Catalogue);
}
