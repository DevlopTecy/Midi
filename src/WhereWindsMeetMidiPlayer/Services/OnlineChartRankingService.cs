using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;

namespace WhereWindsMeetMidiPlayer.Services;

/// <summary>
/// Fetches multiple free, no-API-key live music charts in parallel (Apple Music, iTunes Anime/OST/Pop,
/// Deezer, Billboard Hot 100, ListenBrainz), caches them locally, and cross-matches them against
/// Debra's Catalogue &amp; Community MIDI tracks with alias normalization, seasonal filtering, and variety rotation.
/// </summary>
public sealed partial class OnlineChartRankingService
{
    public static OnlineChartRankingService Instance { get; } = new();

    private const int CacheSchemaVersion = 2;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(2);
    private static readonly TimeSpan PerSourceTimeout = TimeSpan.FromSeconds(5.5);
    private static readonly HttpClient Http = CreateHttpClient();

    private readonly object _lock = new();
    private List<OnlineChartEntry> _cachedEntries = [];
    private DateTimeOffset _lastFetchedUtc = DateTimeOffset.MinValue;
    private Task<IReadOnlyList<OnlineChartEntry>>? _inflightFetch;

    public sealed record OnlineChartEntry(
        int Position,
        string Region,
        string Artist,
        string SongName,
        string Source = "Apple Music");

    public sealed record MatchedChartHit(
        OnlineChartEntry Entry,
        OverviewTrackCard Card,
        bool IsExactSongMatch = true,
        double Score = 0,
        string Badge = "");

    private enum FeedKind
    {
        AppleMarketingTools,
        ItunesRss,
        DeezerPlaylist,
        ListenBrainz,
        BillboardJson
    }

    private sealed record ChartFeedSpec(string Url, string Region, string Source, FeedKind Kind, int MaxItems = 100);

    private static readonly ChartFeedSpec[] PrimaryFeeds =
    [
        new("https://rss.applemarketingtools.com/api/v2/us/music/most-played/100/songs.json", "US", "Apple Music", FeedKind.AppleMarketingTools),
        new("https://rss.applemarketingtools.com/api/v2/gb/music/most-played/50/songs.json", "UK", "Apple Music", FeedKind.AppleMarketingTools, 50),
        new("https://rss.applemarketingtools.com/api/v2/jp/music/most-played/100/songs.json", "JP", "Apple Music", FeedKind.AppleMarketingTools),
        new("https://rss.applemarketingtools.com/api/v2/kr/music/most-played/50/songs.json", "KR", "Apple Music", FeedKind.AppleMarketingTools, 50),
        new("https://rss.applemarketingtools.com/api/v2/tw/music/most-played/50/songs.json", "TW", "Apple Music", FeedKind.AppleMarketingTools, 50),
        new("https://itunes.apple.com/jp/rss/topsongs/limit=100/genre=29/json", "Anime", "iTunes", FeedKind.ItunesRss),
        new("https://itunes.apple.com/us/rss/topsongs/limit=100/genre=16/json", "OST", "iTunes", FeedKind.ItunesRss),
        new("https://itunes.apple.com/jp/rss/topsongs/limit=50/genre=16/json", "JP OST", "iTunes", FeedKind.ItunesRss, 50),
        new("https://itunes.apple.com/us/rss/topsongs/limit=100/genre=14/json", "Pop", "iTunes", FeedKind.ItunesRss),
        new("https://raw.githubusercontent.com/mhollingshead/billboard-hot-100/main/recent.json", "Billboard", "Billboard", FeedKind.BillboardJson),
        new("https://api.listenbrainz.org/1/stats/sitewide/recordings?range=week&count=100", "Global", "ListenBrainz", FeedKind.ListenBrainz)
    ];

    private static readonly string[] HolidayKeywords =
    [
        "christmas", "xmas", "jingle bell", "santa", "sleigh ride", "frosty",
        "rudolph", "mistletoe", "silent night", "first nowell", "holly jolly",
        "feliz navidad", "winter wonderland", "carol of the bells", "rockin around",
        "underneath the tree", "white christmas", "last christmas", "let it snow",
        "its beginning to look like", "what child is this", "god rest ye merry",
        "all alone on christmas", "step into christmas", "fairytale of new york",
        "white tree mix", "music dl christmas"
    ];

    // Cross-script aliases so JP/KR/TW/CN chart entries match romanized MIDI titles and vice versa.
    private static readonly Dictionary<string, string[]> ArtistAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["米津玄師"] = ["kenshi yonezu", "yonezu kenshi"],
        ["kenshi yonezu"] = ["米津玄師", "yonezu kenshi"],
        ["yonezu kenshi"] = ["米津玄師", "kenshi yonezu"],
        ["藤井風"] = ["fujii kaze"],
        ["藤井 風"] = ["fujii kaze"],
        ["fujii kaze"] = ["藤井風"],
        ["あいみょん"] = ["aimyon"],
        ["aimyon"] = ["あいみょん"],
        ["official髭男dism"] = ["official hige dandism", "higedan"],
        ["official hige dandism"] = ["official髭男dism", "higedan"],
        ["宇多田ヒカル"] = ["hikaru utada", "utada hikaru"],
        ["hikaru utada"] = ["宇多田ヒカル", "utada hikaru"],
        ["久石譲"] = ["joe hisaishi", "ghibli", "howls moving castle", "spirited away", "totoro"],
        ["joe hisaishi"] = ["久石譲", "ghibli"],
        ["坂本龍一"] = ["ryuichi sakamoto"],
        ["ryuichi sakamoto"] = ["坂本龍一"],
        ["澤野弘之"] = ["hiroyuki sawano", "sawano", "attack on titan"],
        ["hiroyuki sawano"] = ["澤野弘之", "attack on titan"],
        ["植松伸夫"] = ["nobuo uematsu", "final fantasy"],
        ["nobuo uematsu"] = ["植松伸夫", "final fantasy"],
        ["祖堅正慶"] = ["masayoshi soken", "final fantasy xiv", "ffxiv"],
        ["masayoshi soken"] = ["祖堅正慶", "final fantasy xiv", "ffxiv"],
        ["周杰倫"] = ["jay chou"],
        ["周杰伦"] = ["jay chou"],
        ["jay chou"] = ["周杰倫", "周杰伦"],
        ["林俊傑"] = ["jj lin"],
        ["林俊杰"] = ["jj lin"],
        ["jj lin"] = ["林俊傑", "林俊杰"],
        ["鄧紫棋"] = ["gem", "g e m"],
        ["陳奕迅"] = ["eason chan"],
        ["방탄소년단"] = ["bts"],
        ["bts"] = ["방탄소년단", "jung kook", "jungkook"],
        ["정국"] = ["jung kook", "jungkook", "bts"],
        ["jung kook"] = ["정국", "jungkook", "bts"],
        ["아이유"] = ["iu"],
        ["iu"] = ["아이유"],
        ["블랙핑크"] = ["blackpink"],
        ["로제"] = ["rose", "blackpink"],
        ["rose"] = ["로제"],
        ["제니"] = ["jennie", "blackpink"],
        ["에스파"] = ["aespa"],
        ["아일릿"] = ["illit"],
        ["뉴진스"] = ["newjeans", "new jeans"],
        ["세븐틴"] = ["seventeen"],
        ["스트레이 키즈"] = ["stray kids"],
        ["트와이스"] = ["twice"],
        ["c418"] = ["minecraft"],
        ["toby fox"] = ["undertale", "deltarune"],
        ["koji kondo"] = ["zelda", "mario", "nintendo"],
        ["yoko shimomura"] = ["kingdom hearts", "final fantasy xv"],
        ["keiichi okabe"] = ["nier"],
        ["evan call"] = ["frieren", "violet evergarden"],
        ["radwimps"] = ["your name", "kimi no na wa", "suzume", "weathering with you"],
        ["yoasobi"] = ["oshi no ko", "frieren", "beastars"],
        ["creepy nuts"] = ["mashle", "dandadan"],
        ["lisa"] = ["demon slayer", "kimetsu", "sword art online"]
    };

    private static readonly string[] PreferredSourceOrder =
    [
        "Apple Music", "Deezer", "Billboard", "ListenBrainz", "iTunes"
    ];

    private OnlineChartRankingService()
    {
        TryLoadDiskCache();
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DebraMidiPlayer/1.4.0");
        return client;
    }

    public IReadOnlyList<OnlineChartEntry> GetCachedEntriesSnapshot()
    {
        lock (_lock)
            return _cachedEntries.ToList();
    }

    public Task<IReadOnlyList<OnlineChartEntry>> EnsureChartsLoadedAsync(bool forceRefresh = false)
    {
        lock (_lock)
        {
            if (!forceRefresh && _cachedEntries.Count > 0 && DateTimeOffset.UtcNow - _lastFetchedUtc < CacheTtl)
                return Task.FromResult<IReadOnlyList<OnlineChartEntry>>(_cachedEntries.ToList());

            if (!forceRefresh && _inflightFetch is { IsCompleted: false })
                return _inflightFetch;

            _inflightFetch = FetchChartsCoreAsync();
            return _inflightFetch;
        }
    }

    public static IReadOnlyList<string> GetDistinctSources(IReadOnlyList<OnlineChartEntry> entries)
    {
        if (entries.Count == 0)
            return [];

        var present = new HashSet<string>(
            entries.Select(e => string.IsNullOrWhiteSpace(e.Source) ? "Apple Music" : e.Source),
            StringComparer.OrdinalIgnoreCase);

        var ordered = new List<string>(present.Count);
        foreach (var src in PreferredSourceOrder)
        {
            if (present.Remove(src))
                ordered.Add(src);
        }
        ordered.AddRange(present.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        return ordered;
    }

    public static string FormatRankingSubtitle(IReadOnlyList<OnlineChartEntry> entries)
    {
        if (entries.Count == 0)
            return "Most Popular in Debra & Community";

        var sources = GetDistinctSources(entries);
        if (sources.Count == 0)
            return "Most Popular in Debra & Community";

        var hasAsianOrOst = entries.Any(e =>
            e.Region.Equals("Anime", StringComparison.OrdinalIgnoreCase) ||
            e.Region.Equals("OST", StringComparison.OrdinalIgnoreCase) ||
            e.Region.Equals("JP OST", StringComparison.OrdinalIgnoreCase) ||
            e.Region.Equals("JP", StringComparison.OrdinalIgnoreCase) ||
            e.Region.Equals("KR", StringComparison.OrdinalIgnoreCase));

        var displaySources = sources.Take(3).ToList();
        var joined = string.Join(" + ", displaySources);
        return hasAsianOrOst
            ? $"Live Charts: {joined} + Global/Anime"
            : $"Live Charts: {joined}";
    }

    public static List<MatchedChartHit> MatchChartsAgainstAvailable(
        IReadOnlyList<OnlineChartEntry> chartEntries,
        IReadOnlyList<(OverviewTrackCard Card, string SearchText)> availableTracks,
        int maxResults = 10,
        int rotationSeed = 0,
        DateTime? utcNowOverride = null)
    {
        var results = new List<MatchedChartHit>(maxResults);
        if (chartEntries.Count == 0 || availableTracks.Count == 0 || maxResults <= 0)
            return results;

        var utcNow = utcNowOverride ?? DateTime.UtcNow;
        var dayKey = DateOnly.FromDateTime(utcNow);
        var peakHoliday = IsPeakHolidayWindow(utcNow);
        var indexed = BuildTrackIndex(availableTracks);
        if (indexed.Count == 0)
            return results;

        // Aggregate entries by normalized (song, lead-artist) across all sources so consensus hits get boosted.
        var groupedCharts = GroupChartEntries(chartEntries);
        var exactCandidates = new List<MatchedChartHit>();
        var matchedTrackFullTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in groupedCharts)
        {
            var isHolidayChartSong = IsHolidayOrSeasonalText(group.RawSong, group.RawArtist);
            if (isHolidayChartSong && !peakHoliday && group.DistinctSources.Count < 2 && group.BestPosition > 10)
                continue;

            var songTokens = TokenizeForMatch(group.CleanSong, minLatinLength: 3);
            var strictShortSong = false;
            if (songTokens.Count == 0)
            {
                songTokens = TokenizeForMatch(group.CleanSong, minLatinLength: 2);
                strictShortSong = true;
            }
            if (songTokens.Count == 0)
                continue;

            var artistCandidates = ExpandArtistCandidates(group.RawArtist);
            if (artistCandidates.Count == 0)
                continue;

            IndexedTrack? bestTrack = null;
            double bestScore = -1;

            foreach (var track in indexed)
            {
                if (matchedTrackFullTitles.Contains(track.Card.FullTitle))
                    continue;

                if (!MatchesAnyArtist(track, artistCandidates))
                    continue;

                if (!MatchesSongTokens(track, group.CleanSong, songTokens, strictShortSong))
                    continue;

                var score = ScoreExactHit(track, group, songTokens, dayKey, rotationSeed);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestTrack = track;
                }
            }

            if (bestTrack is not null)
            {
                matchedTrackFullTitles.Add(bestTrack.Card.FullTitle);
                var badge = FormatChartBadge(group.PrimaryEntry);
                exactCandidates.Add(new MatchedChartHit(
                    group.PrimaryEntry,
                    bestTrack.Card,
                    IsExactSongMatch: true,
                    Score: bestScore,
                    Badge: badge));
            }
        }

        // Select top exact hits while enforcing melody dedupe, artist cap, and holiday cap.
        var usedFullTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedMelodies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var holidayCount = 0;
        const int maxArtistSlots = 2;
        const int maxHolidaySlots = 1;

        foreach (var hit in exactCandidates.OrderByDescending(h => h.Score))
        {
            if (results.Count >= maxResults)
                break;

            if (!CanAcceptCandidate(hit.Card, usedFullTitles, usedMelodies, artistCounts, ref holidayCount, maxArtistSlots, maxHolidaySlots))
                continue;

            results.Add(hit);
        }

        // Tier 2: Trending chart artists (when exact single matches < maxResults).
        if (results.Count < maxResults)
        {
            var artistTierCandidates = BuildTrendingArtistCandidates(
                groupedCharts, indexed, usedFullTitles, usedMelodies, artistCounts, dayKey, rotationSeed);

            foreach (var hit in artistTierCandidates.OrderByDescending(h => h.Score))
            {
                if (results.Count >= maxResults)
                    break;

                if (!CanAcceptCandidate(hit.Card, usedFullTitles, usedMelodies, artistCounts, ref holidayCount, maxArtistSlots, maxHolidaySlots))
                    continue;

                results.Add(hit);
            }
        }

        return results;
    }

    public static List<OverviewRankedTrackCard> FillVarietySlotsToTarget(
        List<OverviewRankedTrackCard> existing,
        IEnumerable<CommunitySong> communitySongs,
        IEnumerable<CatalogueTrack> catalogueTracks,
        IEnumerable<Song> librarySongs,
        Func<CommunitySong, OverviewTrackCard> fromCommunity,
        Func<CatalogueTrack, OverviewTrackCard> fromCatalogue,
        Func<Song, string, OverviewTrackCard> fromLibrary,
        int targetCount = 10,
        int rotationSeed = 0,
        DateTime? utcNowOverride = null)
    {
        var dayKey = DateOnly.FromDateTime(utcNowOverride ?? DateTime.UtcNow);
        var usedFullTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedMelodies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artistCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var styleCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var holidayCount = 0;

        foreach (var item in existing)
        {
            usedFullTitles.Add(item.FullTitle);
            var melody = NormalizeMelodyKey(item.FullTitle);
            if (!string.IsNullOrEmpty(melody))
                usedMelodies.Add(melody);
            var artist = ExtractArtistKey(item.Subtitle, item.FullTitle);
            if (!string.IsNullOrEmpty(artist))
                artistCounts[artist] = artistCounts.GetValueOrDefault(artist) + 1;
            if (IsHolidayOrSeasonalText(item.FullTitle, item.Subtitle, item.Track.BadgeText))
                holidayCount++;
            if (!string.IsNullOrWhiteSpace(item.Track.BadgeText))
                styleCounts[item.Track.BadgeText] = styleCounts.GetValueOrDefault(item.Track.BadgeText) + 1;
        }

        if (existing.Count >= targetCount)
            return existing.Take(targetCount).ToList();

        // Build popularity-weighted + style-diverse candidate pool from Community & Catalogue.
        var fallbackPool = new List<(OverviewTrackCard Card, string Badge, double Score)>();

        foreach (var cs in communitySongs.OrderByDescending(c => c.Downloads).Take(120))
        {
            var card = fromCommunity(cs);
            var badge = cs.Downloads > 0 ? $"{cs.Downloads} plays" : "Popular";
            var ostBoost = IsOstOrAnimeOrGameText($"{cs.Genre} {cs.SourceWork}") ? 14.0 : 0.0;
            var popScore = Math.Log10(Math.Max(1, cs.Downloads) + 1) * 18.0;
            var jitter = ComputeRotationJitter(NormalizeMelodyKey(card.FullTitle), dayKey, rotationSeed) * 1.4;
            fallbackPool.Add((card, badge, popScore + ostBoost + jitter));
        }

        foreach (var ct in catalogueTracks)
        {
            var card = fromCatalogue(ct);
            var badge = string.IsNullOrWhiteSpace(card.BadgeText) ? "Top Pick" : card.BadgeText;
            var ostBoost = IsOstOrAnimeOrGameText(ct.StyleName) ? 14.0 : 8.0;
            var recencyBoost = ct.IsNew ? 16.0 : 0.0;
            var jitter = ComputeRotationJitter(NormalizeMelodyKey(card.FullTitle), dayKey, rotationSeed) * 1.6;
            fallbackPool.Add((card, badge, 22.0 + ostBoost + recencyBoost + jitter));
        }

        foreach (var item in fallbackPool.OrderByDescending(x => x.Score))
        {
            if (existing.Count >= targetCount)
                break;

            if (!string.IsNullOrWhiteSpace(item.Card.BadgeText) &&
                styleCounts.GetValueOrDefault(item.Card.BadgeText) >= 3 &&
                fallbackPool.Count > targetCount * 2)
            {
                continue;
            }

            if (!CanAcceptCandidate(item.Card, usedFullTitles, usedMelodies, artistCounts, ref holidayCount, maxArtistSlots: 2, maxHolidaySlots: 1))
                continue;

            if (!string.IsNullOrWhiteSpace(item.Card.BadgeText))
                styleCounts[item.Card.BadgeText] = styleCounts.GetValueOrDefault(item.Card.BadgeText) + 1;

            existing.Add(new OverviewRankedTrackCard
            {
                Rank = existing.Count + 1,
                RankBadge = item.Badge,
                Track = item.Card
            });
        }

        // Second pass relaxing style cap if still < targetCount.
        if (existing.Count < targetCount)
        {
            foreach (var item in fallbackPool.OrderByDescending(x => x.Score))
            {
                if (existing.Count >= targetCount)
                    break;

                if (!CanAcceptCandidate(item.Card, usedFullTitles, usedMelodies, artistCounts, ref holidayCount, maxArtistSlots: 3, maxHolidaySlots: 1))
                    continue;

                existing.Add(new OverviewRankedTrackCard
                {
                    Rank = existing.Count + 1,
                    RankBadge = item.Badge,
                    Track = item.Card
                });
            }
        }

        // Final fallback to local library if Catalogue + Community are empty/small.
        if (existing.Count < targetCount)
        {
            foreach (var song in librarySongs)
            {
                if (existing.Count >= targetCount)
                    break;

                var card = fromLibrary(song, "Library");
                if (!CanAcceptCandidate(card, usedFullTitles, usedMelodies, artistCounts, ref holidayCount, maxArtistSlots: 4, maxHolidaySlots: 2))
                    continue;

                existing.Add(new OverviewRankedTrackCard
                {
                    Rank = existing.Count + 1,
                    RankBadge = "Library",
                    Track = card
                });
            }
        }

        return existing;
    }

    public static bool IsHolidayOrSeasonalText(params string?[] fields)
    {
        foreach (var f in fields)
        {
            if (string.IsNullOrWhiteSpace(f))
                continue;
            var norm = NormalizeText(f);
            foreach (var kw in HolidayKeywords)
            {
                if (norm.Contains(kw, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    public static string NormalizeMelodyKey(string? fullTitle)
    {
        if (string.IsNullOrWhiteSpace(fullTitle))
            return string.Empty;

        var s = fullTitle.Trim();
        var sep = s.IndexOf(" - ", StringComparison.Ordinal);
        if (sep > 0 && sep + 3 < s.Length)
            s = s[(sep + 3)..];

        s = StripParens(s);
        s = NoiseSuffixRegex().Replace(s, " ");
        s = NormalizeText(s);
        s = TrailingIndexRegex().Replace(s, string.Empty).Trim();
        return s;
    }

    private async Task<IReadOnlyList<OnlineChartEntry>> FetchChartsCoreAsync()
    {
        try
        {
            var feedTasks = PrimaryFeeds.Select(FetchFeedAsync).ToList();
            var deezerTask = FetchDeezerResilientAsync();

            var allFeedLists = await Task.WhenAll(feedTasks).ConfigureAwait(false);
            var deezerEntries = await deezerTask.ConfigureAwait(false);

            var lists = new List<List<OnlineChartEntry>>(allFeedLists.Length + 1);
            lists.AddRange(allFeedLists);
            if (deezerEntries.Count > 0)
                lists.Add(deezerEntries);

            // Interleave by chart position across all live sources/regions, deduping per (Source, Region, Artist, Song).
            var merged = new List<OnlineChartEntry>(800);
            var maxCount = lists.Count == 0 ? 0 : lists.Max(l => l.Count);
            var seenPerSourceRegion = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < maxCount; i++)
            {
                foreach (var list in lists)
                {
                    if (i >= list.Count)
                        continue;

                    var entry = list[i];
                    var key = $"{entry.Source}|{entry.Region}|{entry.Artist}|{entry.SongName}";
                    if (seenPerSourceRegion.Add(key))
                        merged.Add(entry);
                }
            }

            if (merged.Count > 0)
            {
                lock (_lock)
                {
                    _cachedEntries = merged;
                    _lastFetchedUtc = DateTimeOffset.UtcNow;
                }
                SaveDiskCache(merged);
            }

            lock (_lock)
                return _cachedEntries.ToList();
        }
        catch
        {
            lock (_lock)
                return _cachedEntries.ToList();
        }
    }

    private static async Task<List<OnlineChartEntry>> FetchFeedAsync(ChartFeedSpec spec)
    {
        return spec.Kind switch
        {
            FeedKind.AppleMarketingTools => await FetchAppleMarketingToolsAsync(spec.Url, spec.Region, spec.Source, spec.MaxItems).ConfigureAwait(false),
            FeedKind.ItunesRss => await FetchItunesRssAsync(spec.Url, spec.Region, spec.Source, spec.MaxItems).ConfigureAwait(false),
            FeedKind.DeezerPlaylist => await FetchDeezerTracksAsync(spec.Url, spec.Region, spec.Source, spec.MaxItems).ConfigureAwait(false),
            FeedKind.ListenBrainz => await FetchListenBrainzAsync(spec.Url, spec.Region, spec.Source, spec.MaxItems).ConfigureAwait(false),
            FeedKind.BillboardJson => await FetchBillboardJsonAsync(spec.Url, spec.Region, spec.Source, spec.MaxItems).ConfigureAwait(false),
            _ => []
        };
    }

    private static async Task<List<OnlineChartEntry>> FetchDeezerResilientAsync()
    {
        // Query Deezer's chart/0 and official global top playlists in parallel so geo-filtered /chart/0 never adds sequential delay.
        var chartTask = FetchDeezerTracksAsync("https://api.deezer.com/chart/0/tracks?limit=100", "Global", "Deezer", 100);
        var worldwideTask = FetchDeezerTracksAsync("https://api.deezer.com/playlist/3155776842/tracks?limit=100", "Global", "Deezer", 100);
        var hitsTask = FetchDeezerTracksAsync("https://api.deezer.com/playlist/1313621735/tracks?limit=100", "Hits", "Deezer", 100);
        await Task.WhenAll(chartTask, worldwideTask, hitsTask).ConfigureAwait(false);

        if (chartTask.Result.Count > 0)
            return chartTask.Result;
        return worldwideTask.Result.Count > 0 ? worldwideTask.Result : hitsTask.Result;
    }

    private static async Task<string?> GetStringWithTimeoutAsync(string url)
    {
        using var cts = new CancellationTokenSource(PerSourceTimeout);
        using var resp = await Http.GetAsync(url, cts.Token).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;
        return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    private static async Task<List<OnlineChartEntry>> FetchAppleMarketingToolsAsync(string url, string region, string source, int maxItems)
    {
        var list = new List<OnlineChartEntry>();
        try
        {
            var json = await GetStringWithTimeoutAsync(url).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return list;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("feed", out var feedEl) ||
                !feedEl.TryGetProperty("results", out var resultsEl) ||
                resultsEl.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            var pos = 0;
            foreach (var item in resultsEl.EnumerateArray())
            {
                if (pos >= maxItems)
                    break;
                pos++;
                var artist = item.TryGetProperty("artistName", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(name))
                    list.Add(new OnlineChartEntry(pos, region, artist.Trim(), name.Trim(), source));
            }
        }
        catch
        {
            // Graceful offline/timeout degradation.
        }
        return list;
    }

    private static async Task<List<OnlineChartEntry>> FetchItunesRssAsync(string url, string region, string source, int maxItems)
    {
        var list = new List<OnlineChartEntry>();
        try
        {
            var json = await GetStringWithTimeoutAsync(url).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return list;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("feed", out var feedEl) ||
                !feedEl.TryGetProperty("entry", out var entryEl) ||
                entryEl.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            var pos = 0;
            foreach (var item in entryEl.EnumerateArray())
            {
                if (pos >= maxItems)
                    break;
                pos++;
                var artist = item.TryGetProperty("im:artist", out var aEl) && aEl.TryGetProperty("label", out var al)
                    ? al.GetString() ?? string.Empty : string.Empty;
                var name = item.TryGetProperty("im:name", out var nEl) && nEl.TryGetProperty("label", out var nl)
                    ? nl.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(name))
                    list.Add(new OnlineChartEntry(pos, region, artist.Trim(), name.Trim(), source));
            }
        }
        catch
        {
            // Graceful offline/timeout degradation.
        }
        return list;
    }

    private static async Task<List<OnlineChartEntry>> FetchDeezerTracksAsync(string url, string region, string source, int maxItems)
    {
        var list = new List<OnlineChartEntry>();
        try
        {
            var json = await GetStringWithTimeoutAsync(url).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return list;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                dataEl.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            var pos = 0;
            foreach (var item in dataEl.EnumerateArray())
            {
                if (pos >= maxItems)
                    break;
                pos++;
                var name = item.TryGetProperty("title_short", out var tsEl) ? tsEl.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(name))
                    name = item.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                var artist = item.TryGetProperty("artist", out var aEl) && aEl.TryGetProperty("name", out var anEl)
                    ? anEl.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(name))
                    list.Add(new OnlineChartEntry(pos, region, artist.Trim(), name.Trim(), source));
            }
        }
        catch
        {
            // Graceful offline/timeout degradation.
        }
        return list;
    }

    private static async Task<List<OnlineChartEntry>> FetchListenBrainzAsync(string url, string region, string source, int maxItems)
    {
        var list = new List<OnlineChartEntry>();
        try
        {
            var json = await GetStringWithTimeoutAsync(url).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return list;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("payload", out var payloadEl) ||
                !payloadEl.TryGetProperty("recordings", out var recEl) ||
                recEl.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            var pos = 0;
            foreach (var item in recEl.EnumerateArray())
            {
                if (pos >= maxItems)
                    break;
                pos++;
                var artist = item.TryGetProperty("artist_name", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
                var name = item.TryGetProperty("track_name", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(name))
                    list.Add(new OnlineChartEntry(pos, region, artist.Trim(), name.Trim(), source));
            }
        }
        catch
        {
            // Graceful offline/timeout degradation.
        }
        return list;
    }

    private static async Task<List<OnlineChartEntry>> FetchBillboardJsonAsync(string url, string region, string source, int maxItems)
    {
        var list = new List<OnlineChartEntry>();
        try
        {
            var json = await GetStringWithTimeoutAsync(url).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(json))
                return list;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var dataEl) ||
                dataEl.ValueKind != JsonValueKind.Array)
            {
                return list;
            }

            foreach (var item in dataEl.EnumerateArray())
            {
                if (list.Count >= maxItems)
                    break;
                var pos = item.TryGetProperty("this_week", out var wEl) && wEl.TryGetInt32(out var rank)
                    ? rank
                    : list.Count + 1;
                var artist = item.TryGetProperty("artist", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
                var name = item.TryGetProperty("song", out var sEl) ? sEl.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(name))
                    list.Add(new OnlineChartEntry(pos, region, artist.Trim(), name.Trim(), source));
            }
        }
        catch
        {
            // Graceful offline/timeout degradation.
        }
        return list;
    }

    private void TryLoadDiskCache()
    {
        try
        {
            if (!File.Exists(AppPaths.ChartRankCacheFile))
                return;

            var json = File.ReadAllText(AppPaths.ChartRankCacheFile);
            var payload = JsonSerializer.Deserialize<DiskChartCache>(json);
            if (payload is { Version: CacheSchemaVersion, Entries.Count: > 0 })
            {
                lock (_lock)
                {
                    _cachedEntries = payload.Entries;
                    _lastFetchedUtc = DateTimeOffset.FromUnixTimeSeconds(payload.FetchedAtUnix);
                }
            }
        }
        catch
        {
            // Ignore stale/corrupt cache.
        }
    }

    private static void SaveDiskCache(List<OnlineChartEntry> entries)
    {
        try
        {
            AppPaths.EnsureCreated();
            var payload = new DiskChartCache(CacheSchemaVersion, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), entries);
            var tmp = AppPaths.ChartRankCacheFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload));
            File.Move(tmp, AppPaths.ChartRankCacheFile, overwrite: true);
        }
        catch
        {
            // Ignore transient IO failures.
        }
    }

    private sealed record IndexedTrack(
        OverviewTrackCard Card,
        string FullNorm,
        string TitleNorm,
        HashSet<string> Tokens,
        bool IsOstOrAnimeOrGame,
        bool IsHoliday,
        string MelodyKey,
        string ArtistKey);

    private sealed class ChartSongGroup
    {
        public required OnlineChartEntry PrimaryEntry { get; set; }
        public required string RawSong { get; init; }
        public required string RawArtist { get; init; }
        public required string CleanSong { get; init; }
        public int BestPosition { get; set; }
        public bool IsOstOrAsianFeed { get; set; }
        public HashSet<string> DistinctSources { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static List<IndexedTrack> BuildTrackIndex(IReadOnlyList<(OverviewTrackCard Card, string SearchText)> availableTracks)
    {
        var list = new List<IndexedTrack>(availableTracks.Count);
        foreach (var (card, hay) in availableTracks)
        {
            var fullNorm = !string.IsNullOrWhiteSpace(hay)
                ? hay
                : NormalizeText($"{card.FullTitle} {card.Subtitle} {card.BadgeText}");
            if (string.IsNullOrWhiteSpace(fullNorm))
                continue;

            var titleNorm = NormalizeText(StripParens(card.Title));
            var tokens = new HashSet<string>(
                fullNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                StringComparer.Ordinal);

            var isOst = IsOstOrAnimeOrGameText($"{card.BadgeText} {card.Subtitle} {card.FullTitle}");
            var isHoliday = IsHolidayOrSeasonalText(card.FullTitle, card.Subtitle, card.BadgeText);
            var melodyKey = NormalizeMelodyKey(card.FullTitle);
            var artistKey = ExtractArtistKey(card.Subtitle, card.FullTitle);

            list.Add(new IndexedTrack(card, fullNorm, titleNorm, tokens, isOst, isHoliday, melodyKey, artistKey));
        }
        return list;
    }

    private static List<ChartSongGroup> GroupChartEntries(IReadOnlyList<OnlineChartEntry> chartEntries)
    {
        var groups = new Dictionary<string, ChartSongGroup>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<ChartSongGroup>();

        foreach (var entry in chartEntries)
        {
            var cleanSong = NormalizeText(StripNoiseFromSongTitle(entry.SongName));
            var leadArtist = NormalizeText(ExtractLeadArtist(entry.Artist));
            if (cleanSong.Length < 2 || leadArtist.Length < 2)
                continue;

            var key = $"{cleanSong}|{leadArtist}";
            var source = string.IsNullOrWhiteSpace(entry.Source) ? "Apple Music" : entry.Source;
            var isOstFeed = IsOstOrAsianRegion(entry.Region);

            if (!groups.TryGetValue(key, out var g))
            {
                g = new ChartSongGroup
                {
                    PrimaryEntry = entry,
                    RawSong = entry.SongName,
                    RawArtist = entry.Artist,
                    CleanSong = cleanSong,
                    BestPosition = entry.Position,
                    IsOstOrAsianFeed = isOstFeed
                };
                g.DistinctSources.Add(source);
                groups[key] = g;
                ordered.Add(g);
            }
            else
            {
                g.DistinctSources.Add(source);
                if (isOstFeed)
                    g.IsOstOrAsianFeed = true;
                if (entry.Position < g.BestPosition)
                {
                    g.BestPosition = entry.Position;
                    g.PrimaryEntry = entry;
                }
            }
        }

        return ordered;
    }

    private static List<string> ExpandArtistCandidates(string rawArtist)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void AddCandidate(string value)
        {
            var norm = NormalizeText(StripParens(value));
            if (norm.Length >= 2 && seen.Add(norm))
                candidates.Add(norm);

            if (ArtistAliases.TryGetValue(value.Trim(), out var aliases))
            {
                foreach (var al in aliases)
                {
                    var alNorm = NormalizeText(al);
                    if (alNorm.Length >= 2 && seen.Add(alNorm))
                        candidates.Add(alNorm);
                }
            }
            if (ArtistAliases.TryGetValue(norm, out var normAliases))
            {
                foreach (var al in normAliases)
                {
                    var alNorm = NormalizeText(al);
                    if (alNorm.Length >= 2 && seen.Add(alNorm))
                        candidates.Add(alNorm);
                }
            }
        }

        AddCandidate(ExtractLeadArtist(rawArtist));
        foreach (var part in ArtistSplitRegex().Split(rawArtist))
        {
            var trimmed = part.Trim();
            if (trimmed.Length >= 2)
                AddCandidate(trimmed);
        }

        return candidates;
    }

    private static bool MatchesAnyArtist(IndexedTrack track, List<string> artistCandidates)
    {
        foreach (var artistNorm in artistCandidates)
        {
            if (ContainsCjk(artistNorm))
            {
                if (track.FullNorm.Contains(artistNorm, StringComparison.Ordinal))
                    return true;
                continue;
            }

            var tokens = artistNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                continue;

            if (tokens.Length == 1)
            {
                if (track.Tokens.Contains(tokens[0]))
                    return true;
            }
            else
            {
                var sig = tokens.Where(t => t.Length >= 2).ToList();
                if (sig.Count > 0 && sig.All(t => track.Tokens.Contains(t)))
                    return true;
            }
        }
        return false;
    }

    private static bool MatchesSongTokens(
        IndexedTrack track,
        string cleanSong,
        List<string> songTokens,
        bool strictShortSong)
    {
        if (strictShortSong)
            return track.TitleNorm.Equals(cleanSong, StringComparison.Ordinal);

        foreach (var tok in songTokens)
        {
            if (ContainsCjk(tok))
            {
                if (!track.FullNorm.Contains(tok, StringComparison.Ordinal))
                    return false;
            }
            else
            {
                if (!track.Tokens.Contains(tok))
                    return false;
            }
        }

        return true;
    }

    private static double ScoreExactHit(
        IndexedTrack track,
        ChartSongGroup group,
        List<string> songTokens,
        DateOnly dayKey,
        int rotationSeed)
    {
        var score = 30.0 + songTokens.Count * 8.0;
        if (track.TitleNorm.Equals(group.CleanSong, StringComparison.Ordinal))
            score += 35.0;
        else if (track.FullNorm.Contains(group.CleanSong, StringComparison.Ordinal))
            score += 18.0;

        // Higher rank (smaller Position) earns higher score.
        score += Math.Max(0, 105 - group.BestPosition) * 0.45;

        // Multi-source consensus bonus.
        if (group.DistinctSources.Count > 1)
            score += (group.DistinctSources.Count - 1) * 22.0;

        // Soundtrack / Anime / Game OST boost.
        if (track.IsOstOrAnimeOrGame || group.IsOstOrAsianFeed)
            score += 10.0;

        // Prefer instant Catalogue tracks slightly over Community downloads on ties.
        if (track.Card.CatalogueTrack is not null)
            score += 4.0;
        else if (track.Card.CommunitySong is { Downloads: > 0 } cs)
            score += Math.Min(6.0, Math.Log10(cs.Downloads + 1) * 2.0);

        // Mild holiday demotion so non-holiday chart hits naturally outrank seasonal repeats.
        if (track.IsHoliday)
            score -= 20.0;

        score += ComputeRotationJitter(track.MelodyKey, dayKey, rotationSeed);
        return score;
    }

    private static List<MatchedChartHit> BuildTrendingArtistCandidates(
        List<ChartSongGroup> groupedCharts,
        List<IndexedTrack> indexed,
        HashSet<string> usedFullTitles,
        HashSet<string> usedMelodies,
        Dictionary<string, int> artistCounts,
        DateOnly dayKey,
        int rotationSeed)
    {
        var candidates = new List<MatchedChartHit>();
        var seenArtistKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in groupedCharts.Where(g => g.BestPosition <= 60))
        {
            if (IsHolidayOrSeasonalText(group.RawSong, group.RawArtist))
                continue;

            var artistCandidates = ExpandArtistCandidates(group.RawArtist);
            if (artistCandidates.Count == 0)
                continue;

            var primaryArtistKey = artistCandidates[0];
            if (!seenArtistKeys.Add(primaryArtistKey))
                continue;
            if (artistCounts.GetValueOrDefault(primaryArtistKey) >= 2)
                continue;

            IndexedTrack? bestTrack = null;
            double bestScore = -1;

            foreach (var track in indexed)
            {
                if (track.IsHoliday || usedFullTitles.Contains(track.Card.FullTitle))
                    continue;
                if (!string.IsNullOrEmpty(track.MelodyKey) && usedMelodies.Contains(track.MelodyKey))
                    continue;
                if (!MatchesAnyArtist(track, artistCandidates))
                    continue;

                var score = Math.Max(0, 65 - group.BestPosition) * 0.45
                            + (group.DistinctSources.Count - 1) * 14.0
                            + (track.IsOstOrAnimeOrGame ? 16.0 : 0.0)
                            + (track.Card.CatalogueTrack is not null ? 5.0 : 0.0)
                            + (track.Card.CommunitySong is { Downloads: > 0 } cs ? Math.Min(10.0, Math.Log10(cs.Downloads + 1) * 3.0) : 0.0)
                            + ComputeRotationJitter(track.MelodyKey, dayKey, rotationSeed) * 1.3;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestTrack = track;
                }
            }

            if (bestTrack is not null)
            {
                var badge = string.IsNullOrWhiteSpace(group.PrimaryEntry.Region)
                    ? "Trending"
                    : $"Trending • {group.PrimaryEntry.Region}";
                candidates.Add(new MatchedChartHit(
                    group.PrimaryEntry,
                    bestTrack.Card,
                    IsExactSongMatch: false,
                    Score: bestScore,
                    Badge: badge));
            }
        }

        return candidates;
    }

    private static bool CanAcceptCandidate(
        OverviewTrackCard card,
        HashSet<string> usedFullTitles,
        HashSet<string> usedMelodies,
        Dictionary<string, int> artistCounts,
        ref int holidayCount,
        int maxArtistSlots,
        int maxHolidaySlots)
    {
        if (usedFullTitles.Contains(card.FullTitle))
            return false;

        var melodyKey = NormalizeMelodyKey(card.FullTitle);
        if (!string.IsNullOrEmpty(melodyKey) && usedMelodies.Contains(melodyKey))
            return false;

        var isHoliday = IsHolidayOrSeasonalText(card.FullTitle, card.Subtitle, card.BadgeText);
        if (isHoliday && holidayCount >= maxHolidaySlots)
            return false;

        var artistKey = ExtractArtistKey(card.Subtitle, card.FullTitle);
        if (!string.IsNullOrEmpty(artistKey) && artistCounts.GetValueOrDefault(artistKey) >= maxArtistSlots)
            return false;

        usedFullTitles.Add(card.FullTitle);
        if (!string.IsNullOrEmpty(melodyKey))
            usedMelodies.Add(melodyKey);
        if (!string.IsNullOrEmpty(artistKey))
            artistCounts[artistKey] = artistCounts.GetValueOrDefault(artistKey) + 1;
        if (isHoliday)
            holidayCount++;

        return true;
    }

    private static string FormatChartBadge(OnlineChartEntry entry)
    {
        var label = string.IsNullOrWhiteSpace(entry.Region) ? entry.Source : entry.Region;
        return $"{label} #{entry.Position}";
    }

    private static bool IsPeakHolidayWindow(DateTime utcNow) =>
        utcNow.Month == 12 && utcNow.Day >= 15 && utcNow.Day <= 26;

    private static bool IsOstOrAsianRegion(string? region) =>
        region is not null && (
            region.Equals("Anime", StringComparison.OrdinalIgnoreCase) ||
            region.Equals("OST", StringComparison.OrdinalIgnoreCase) ||
            region.Equals("JP OST", StringComparison.OrdinalIgnoreCase) ||
            region.Equals("JP", StringComparison.OrdinalIgnoreCase) ||
            region.Equals("KR", StringComparison.OrdinalIgnoreCase) ||
            region.Equals("TW", StringComparison.OrdinalIgnoreCase));

    private static bool IsOstOrAnimeOrGameText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var norm = NormalizeText(text);
        return norm.Contains("anime", StringComparison.Ordinal) ||
               norm.Contains("game", StringComparison.Ordinal) ||
               norm.Contains("ost", StringComparison.Ordinal) ||
               norm.Contains("soundtrack", StringComparison.Ordinal) ||
               norm.Contains("final fantasy", StringComparison.Ordinal) ||
               norm.Contains("ffxiv", StringComparison.Ordinal) ||
               norm.Contains("nier", StringComparison.Ordinal) ||
               norm.Contains("wuxia", StringComparison.Ordinal) ||
               norm.Contains("movies", StringComparison.Ordinal) ||
               norm.Contains("chrono", StringComparison.Ordinal) ||
               norm.Contains("xeno", StringComparison.Ordinal);
    }

    private static double ComputeRotationJitter(string key, DateOnly dayKey, int rotationSeed)
    {
        unchecked
        {
            var hash = (uint)dayKey.DayNumber * 2654435761u ^ (uint)rotationSeed * 2246822519u;
            foreach (var ch in key)
                hash = (hash ^ ch) * 16777619u;
            return (hash % 1000) / 1000.0 * 16.0;
        }
    }

    private static List<string> TokenizeForMatch(string normalizedText, int minLatinLength)
    {
        var result = new List<string>();
        foreach (var tok in normalizedText.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (ContainsCjk(tok) ? tok.Length >= 2 : tok.Length >= minLatinLength)
                result.Add(tok);
        }
        return result;
    }

    private static string ExtractArtistKey(string? subtitle, string? fullTitle)
    {
        if (!string.IsNullOrWhiteSpace(fullTitle))
        {
            var sep = fullTitle.IndexOf(" - ", StringComparison.Ordinal);
            if (sep > 1)
                return NormalizeText(ExtractLeadArtist(fullTitle[..sep]));
        }
        return NormalizeText(ExtractLeadArtist(subtitle ?? string.Empty));
    }

    public static string NormalizeText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var lower = text.ToLowerInvariant().Replace('\'', ' ').Replace('’', ' ');
        var sb = new StringBuilder(lower.Length);
        foreach (var ch in lower)
            sb.Append(char.IsLetterOrDigit(ch) ? ch : ' ');
        return SpaceRegex().Replace(sb.ToString(), " ").Trim();
    }

    private static string StripNoiseFromSongTitle(string text)
    {
        var stripped = StripParens(text);
        stripped = NoiseSuffixRegex().Replace(stripped, " ").Trim();
        return stripped;
    }

    private static string StripParens(string text) => ParenRegex().Replace(text, " ").Trim();

    private static string ExtractLeadArtist(string artist)
    {
        var idx = artist.IndexOfAny([',', '&']);
        if (idx > 1)
            artist = artist[..idx];
        var featIdx = artist.IndexOf(" feat.", StringComparison.OrdinalIgnoreCase);
        if (featIdx > 1)
            artist = artist[..featIdx];
        var ftIdx = artist.IndexOf(" ft.", StringComparison.OrdinalIgnoreCase);
        if (ftIdx > 1)
            artist = artist[..ftIdx];
        var withIdx = artist.IndexOf(" with ", StringComparison.OrdinalIgnoreCase);
        if (withIdx > 1)
            artist = artist[..withIdx];
        return artist.Trim();
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF || ch >= 0x3040 && ch <= 0x30FF || ch >= 0xAC00 && ch <= 0xD7AF)
                return true;
        }
        return false;
    }

    private sealed record DiskChartCache(int Version, long FetchedAtUnix, List<OnlineChartEntry> Entries);

    [GeneratedRegex(@"\([^\)]*\)|\[[^\]]*\]", RegexOptions.Compiled)]
    private static partial Regex ParenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex SpaceRegex();

    [GeneratedRegex(@"(?:,|&|\bfeat\.?|\bft\.?|\bfeaturing\b|\bwith\b|\bx\b|/)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ArtistSplitRegex();

    [GeneratedRegex(@"\b(?:feat\.?|ft\.?|remaster(?:ed)?|radio edit|single version|movie ver\.?|piano ver\.?|acoustic|live|solo|duet|cover|midi|v\d+)\b.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NoiseSuffixRegex();

    [GeneratedRegex(@"\s+\d{1,2}$", RegexOptions.Compiled)]
    private static partial Regex TrailingIndexRegex();
}
