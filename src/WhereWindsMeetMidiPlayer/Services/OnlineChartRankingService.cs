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
/// Fetches public Apple Music / iTunes Top 100 charts (US &amp; JP), caches them locally,
/// and cross-matches them against songs available in Debra's Catalogue &amp; Community.
/// </summary>
public sealed partial class OnlineChartRankingService
{
    public static OnlineChartRankingService Instance { get; } = new();

    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);
    private static readonly HttpClient Http = CreateHttpClient();

    private readonly object _lock = new();
    private List<OnlineChartEntry> _cachedEntries = [];
    private DateTimeOffset _lastFetchedUtc = DateTimeOffset.MinValue;
    private Task<IReadOnlyList<OnlineChartEntry>>? _inflightFetch;

    public sealed record OnlineChartEntry(int Position, string Region, string Artist, string SongName);
    public sealed record MatchedChartHit(OnlineChartEntry Entry, OverviewTrackCard Card);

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
            Timeout = TimeSpan.FromSeconds(7)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DebraMidiPlayer/1.3.3");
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

            if (_inflightFetch is { IsCompleted: false })
                return _inflightFetch;

            _inflightFetch = FetchChartsCoreAsync();
            return _inflightFetch;
        }
    }

    public static List<MatchedChartHit> MatchChartsAgainstAvailable(
        IReadOnlyList<OnlineChartEntry> chartEntries,
        IReadOnlyList<(OverviewTrackCard Card, string SearchText)> availableTracks,
        int maxResults = 10)
    {
        var results = new List<MatchedChartHit>(maxResults);
        if (chartEntries.Count == 0 || availableTracks.Count == 0)
            return results;

        var usedFullTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in chartEntries)
        {
            if (results.Count >= maxResults)
                break;

            var cleanSong = NormalizeText(StripParens(entry.SongName));
            var cleanArtist = NormalizeText(ExtractLeadArtist(entry.Artist));
            if (cleanSong.Length < 2 || cleanArtist.Length < 2)
                continue;

            var songTokens = cleanSong.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(t => ContainsCjk(t) ? t.Length >= 2 : t.Length >= 3)
                .ToList();
            var artistTokens = cleanArtist.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(t => ContainsCjk(t) ? t.Length >= 2 : t.Length >= 3)
                .ToList();

            if (songTokens.Count == 0 || artistTokens.Count == 0)
                continue;

            OverviewTrackCard? bestCard = null;
            var bestScore = 0;

            foreach (var (card, hay) in availableTracks)
            {
                if (usedFullTitles.Contains(card.FullTitle))
                    continue;

                if (!hay.Contains(artistTokens[0], StringComparison.Ordinal))
                    continue;

                var allSongTokensPresent = songTokens.All(tok => hay.Contains(tok, StringComparison.Ordinal));
                if (!allSongTokensPresent)
                    continue;

                var score = 10 + songTokens.Count * 5;
                if (hay.Contains(cleanSong, StringComparison.Ordinal))
                    score += 20;
                if (hay.Contains(cleanArtist, StringComparison.Ordinal))
                    score += 15;
                if (card.CatalogueTrack is not null)
                    score += 3; // Prefer instant Discord catalogue items when tied.

                if (score > bestScore)
                {
                    bestScore = score;
                    bestCard = card;
                }
            }

            if (bestCard is not null && usedFullTitles.Add(bestCard.FullTitle))
                results.Add(new MatchedChartHit(entry, bestCard));
        }

        return results;
    }

    private async Task<IReadOnlyList<OnlineChartEntry>> FetchChartsCoreAsync()
    {
        try
        {
            var usMostPlayedTask = FetchAppleMarketingToolsAsync("https://rss.applemarketingtools.com/api/v2/us/music/most-played/100/songs.json", "Global");
            var jpTopTask = FetchItunesRssAsync("https://itunes.apple.com/jp/rss/topsongs/limit=100/json", "JP");
            var usTopTask = FetchItunesRssAsync("https://itunes.apple.com/us/rss/topsongs/limit=100/json", "US");

            await Task.WhenAll(usMostPlayedTask, jpTopTask, usTopTask).ConfigureAwait(false);

            var usMost = usMostPlayedTask.Result;
            var jpTop = jpTopTask.Result;
            var usTop = usTopTask.Result;

            // Interleave by chart rank so US/Global & JP/Anime top charts get fair representation.
            var merged = new List<OnlineChartEntry>(300);
            var maxCount = Math.Max(usMost.Count, Math.Max(jpTop.Count, usTop.Count));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (var i = 0; i < maxCount; i++)
            {
                if (i < usMost.Count && seen.Add($"{usMost[i].Artist}|{usMost[i].SongName}"))
                    merged.Add(usMost[i]);
                if (i < jpTop.Count && seen.Add($"{jpTop[i].Artist}|{jpTop[i].SongName}"))
                    merged.Add(jpTop[i]);
                if (i < usTop.Count && seen.Add($"{usTop[i].Artist}|{usTop[i].SongName}"))
                    merged.Add(usTop[i]);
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

    private static async Task<List<OnlineChartEntry>> FetchAppleMarketingToolsAsync(string url, string region)
    {
        var list = new List<OnlineChartEntry>();
        try
        {
            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return list;

            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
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
                pos++;
                var artist = item.TryGetProperty("artistName", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
                var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(name))
                    list.Add(new OnlineChartEntry(pos, region, artist.Trim(), name.Trim()));
            }
        }
        catch
        {
            // Offline or timeout fallback.
        }
        return list;
    }

    private static async Task<List<OnlineChartEntry>> FetchItunesRssAsync(string url, string region)
    {
        var list = new List<OnlineChartEntry>();
        try
        {
            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return list;

            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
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
                pos++;
                var artist = item.TryGetProperty("im:artist", out var aEl) && aEl.TryGetProperty("label", out var al)
                    ? al.GetString() ?? string.Empty : string.Empty;
                var name = item.TryGetProperty("im:name", out var nEl) && nEl.TryGetProperty("label", out var nl)
                    ? nl.GetString() ?? string.Empty : string.Empty;
                if (!string.IsNullOrWhiteSpace(artist) && !string.IsNullOrWhiteSpace(name))
                    list.Add(new OnlineChartEntry(pos, region, artist.Trim(), name.Trim()));
            }
        }
        catch
        {
            // Offline or timeout fallback.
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
            if (payload?.Entries is { Count: > 0 })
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
            // Ignore stale cache.
        }
    }

    private static void SaveDiskCache(List<OnlineChartEntry> entries)
    {
        try
        {
            AppPaths.EnsureCreated();
            var payload = new DiskChartCache(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), entries);
            var tmp = AppPaths.ChartRankCacheFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(payload));
            File.Move(tmp, AppPaths.ChartRankCacheFile, overwrite: true);
        }
        catch
        {
            // Ignore transient IO failures.
        }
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

    private static string StripParens(string text) => ParenRegex().Replace(text, " ").Trim();

    private static string ExtractLeadArtist(string artist)
    {
        var idx = artist.IndexOfAny([',', '&']);
        if (idx > 1)
            artist = artist[..idx];
        var featIdx = artist.IndexOf(" feat.", StringComparison.OrdinalIgnoreCase);
        if (featIdx > 1)
            artist = artist[..featIdx];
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

    private sealed record DiskChartCache(long FetchedAtUnix, List<OnlineChartEntry> Entries);

    [GeneratedRegex(@"\([^\)]*\)|\[[^\]]*\]", RegexOptions.Compiled)]
    private static partial Regex ParenRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex SpaceRegex();
}
