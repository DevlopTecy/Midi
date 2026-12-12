using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WhereWindsMeetMidiPlayer.Infrastructure;

namespace WhereWindsMeetMidiPlayer.Services;

/// <summary>
/// Fetches real song/album/OST covers from the public iTunes Search API on a polite background
/// worker, scores candidates to avoid false positives, and caches decoded artwork on disk.
/// </summary>
public sealed partial class OnlineArtworkService
{
    public static OnlineArtworkService Instance { get; } = new();

    private static readonly TimeSpan MissCooldown = TimeSpan.FromDays(7);
    private const int MaxPendingNormalQueue = 32;
    private const int MaxPendingHighQueue = 16;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "from", "feat", "featuring", "ost", "theme",
        "song", "music", "version", "ver", "edit", "mix", "part", "pt"
    };

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly ConcurrentDictionary<string, CachedArtworkRecord> _index = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ImageSource> _loadedImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _pendingOrActiveKeys = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _queueLock = new();
    private readonly LinkedList<ArtworkJob> _highQueue = new();
    private readonly LinkedList<ArtworkJob> _normalQueue = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly object _indexSaveLock = new();

    private volatile bool _indexLoaded;
    private volatile bool _workerStarted;
    private DateTime _rateLimitUntilUtc = DateTime.MinValue;

    public event Action<string>? ArtworkReady;

    private OnlineArtworkService()
    {
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };
        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "DebraMidiPlayer/1.3.3");
        return client;
    }

    public static string NormalizeCacheKey(string? rawTitle)
    {
        var cleaned = CleanRawTitle(rawTitle);
        return cleaned.ToLowerInvariant();
    }

    public bool TryGetCachedImage(string? rawTitle, out ImageSource? image)
    {
        image = null;
        var key = NormalizeCacheKey(rawTitle);
        if (string.IsNullOrWhiteSpace(key) || key.Length < 3)
            return false;

        if (_loadedImages.TryGetValue(key, out var memImg))
        {
            image = memImg;
            return true;
        }

        EnsureIndexLoaded();

        if (!_index.TryGetValue(key, out var record) || !record.IsHit || string.IsNullOrWhiteSpace(record.FileName))
            return false;

        var fullPath = Path.Combine(AppPaths.ArtworkCacheFolder, record.FileName);
        if (!File.Exists(fullPath))
            return false;

        var decoded = LoadFrozenImageFromFile(fullPath);
        if (decoded is null)
            return false;

        _loadedImages[key] = decoded;
        image = decoded;
        return true;
    }

    public void QueueLookup(string? rawTitle, string? hintExtra = null, bool highPriority = false, bool jumpToFront = false)
    {
        var key = NormalizeCacheKey(rawTitle);
        if (!IsEligibleForLookup(key))
            return;

        if (_loadedImages.ContainsKey(key))
            return;

        EnsureIndexLoaded();

        if (_index.TryGetValue(key, out var existing))
        {
            if (existing.IsHit && !string.IsNullOrWhiteSpace(existing.FileName))
            {
                var fullPath = Path.Combine(AppPaths.ArtworkCacheFolder, existing.FileName);
                if (File.Exists(fullPath))
                    return;
            }
            else if (!existing.IsHit && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - existing.CheckedAtUnix < (long)MissCooldown.TotalSeconds)
            {
                return;
            }
        }

        var newlyAdded = _pendingOrActiveKeys.TryAdd(key, 0);
        if (!newlyAdded && !jumpToFront)
            return;

        lock (_queueLock)
        {
            var job = new ArtworkJob(key, rawTitle!.Trim(), hintExtra);
            if (highPriority)
            {
                var shouldRelease = newlyAdded;
                if (!newlyAdded)
                {
                    var removedExisting = RemoveFromList(_highQueue, key) || RemoveFromList(_normalQueue, key);
                    if (!removedExisting)
                        return; // Currently in-flight in WorkerLoopAsync.
                }

                var evictedHigh = false;
                if (_highQueue.Count >= MaxPendingHighQueue && _highQueue.Last is { } oldestHigh)
                {
                    _highQueue.RemoveLast();
                    _pendingOrActiveKeys.TryRemove(oldestHigh.Value.CacheKey, out _);
                    evictedHigh = true;
                }

                if (jumpToFront)
                    _highQueue.AddFirst(job);
                else
                    _highQueue.AddLast(job);

                if (shouldRelease && !evictedHigh)
                    _signal.Release();
            }
            else
            {
                var evictedNormal = false;
                if (_normalQueue.Count >= MaxPendingNormalQueue && _normalQueue.First is { } oldest)
                {
                    _normalQueue.RemoveFirst();
                    _pendingOrActiveKeys.TryRemove(oldest.Value.CacheKey, out _);
                    evictedNormal = true;
                }

                _normalQueue.AddLast(job);
                if (!evictedNormal)
                    _signal.Release();
            }
        }

        EnsureWorkerStarted();
    }

    private static bool RemoveFromList(LinkedList<ArtworkJob> list, string key)
    {
        var removed = false;
        var node = list.First;
        while (node is not null)
        {
            var next = node.Next;
            if (string.Equals(node.Value.CacheKey, key, StringComparison.OrdinalIgnoreCase))
            {
                list.Remove(node);
                removed = true;
            }
            node = next;
        }
        return removed;
    }

    private void EnsureWorkerStarted()
    {
        if (_workerStarted)
            return;

        lock (_queueLock)
        {
            if (_workerStarted)
                return;
            _workerStarted = true;
        }

        _ = Task.Run(WorkerLoopAsync);
    }

    private async Task WorkerLoopAsync()
    {
        while (true)
        {
            await _signal.WaitAsync().ConfigureAwait(false);

            ArtworkJob? job = null;
            lock (_queueLock)
            {
                if (_highQueue.First is { } firstHigh)
                {
                    job = firstHigh.Value;
                    _highQueue.RemoveFirst();
                }
                else if (_normalQueue.Last is { } newestNormal)
                {
                    // LIFO for scrollable lists so currently visible rows resolve before stale ones.
                    job = newestNormal.Value;
                    _normalQueue.RemoveLast();
                }
            }

            if (job is null)
                continue;

            try
            {
                var now = DateTime.UtcNow;
                if (now < _rateLimitUntilUtc)
                    await Task.Delay(_rateLimitUntilUtc - now).ConfigureAwait(false);

                await ProcessJobAsync(job).ConfigureAwait(false);
                await Task.Delay(150).ConfigureAwait(false);
            }
            catch
            {
                // Non-fatal background enrichment.
            }
            finally
            {
                _pendingOrActiveKeys.TryRemove(job.CacheKey, out _);
            }
        }
    }

    private async Task ProcessJobAsync(ArtworkJob job)
    {
        if (_loadedImages.ContainsKey(job.CacheKey))
            return;

        var spec = ParseSearchSpec(job.RawTitle);
        if (string.IsNullOrWhiteSpace(spec.PrimaryQuery))
            return;

        var (bestUrl, transientError) = await FindArtworkUrlAsync(spec).ConfigureAwait(false);
        if (transientError)
            return;

        if (string.IsNullOrWhiteSpace(bestUrl))
        {
            SaveIndexRecord(job.CacheKey, new CachedArtworkRecord(null, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), IsHit: false));
            return;
        }

        var hiResUrl = UpgradeArtworkResolution(bestUrl);
        byte[]? bytes = await DownloadBytesAsync(hiResUrl).ConfigureAwait(false);
        if (bytes is null && !string.Equals(hiResUrl, bestUrl, StringComparison.Ordinal))
            bytes = await DownloadBytesAsync(bestUrl).ConfigureAwait(false);

        if (bytes is null || bytes.Length < 256)
            return;

        var decoded = LoadFrozenImageFromBytes(bytes);
        if (decoded is null)
            return;

        AppPaths.EnsureCreated();
        var fileName = $"{ComputeSha256Hex(job.CacheKey)}.jpg";
        var targetPath = Path.Combine(AppPaths.ArtworkCacheFolder, fileName);
        await File.WriteAllBytesAsync(targetPath, bytes).ConfigureAwait(false);

        _loadedImages[job.CacheKey] = decoded;
        SaveIndexRecord(job.CacheKey, new CachedArtworkRecord(fileName, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), IsHit: true));
        ArtworkReady?.Invoke(job.CacheKey);
    }

    private async Task<(string? Url, bool TransientError)> FindArtworkUrlAsync(SearchSpec spec)
    {
        var queries = new List<string>(3) { spec.PrimaryQuery };
        if (!string.IsNullOrWhiteSpace(spec.SecondaryQuery) &&
            !string.Equals(spec.SecondaryQuery, spec.PrimaryQuery, StringComparison.OrdinalIgnoreCase))
        {
            queries.Add(spec.SecondaryQuery);
        }
        if (!string.IsNullOrWhiteSpace(spec.TertiaryQuery) &&
            !queries.Contains(spec.TertiaryQuery, StringComparer.OrdinalIgnoreCase))
        {
            queries.Add(spec.TertiaryQuery);
        }

        foreach (var query in queries)
        {
            var (results, transientError) = await QueryItunesAsync(query).ConfigureAwait(false);
            if (transientError)
                return (null, true);

            var url = SelectBestArtworkUrl(results, spec);
            if (!string.IsNullOrWhiteSpace(url))
                return (url, false);
        }

        return (null, false);
    }

    private async Task<(List<ItunesTrackResult> Results, bool TransientError)> QueryItunesAsync(string query)
    {
        var list = new List<ItunesTrackResult>();
        var url = $"https://itunes.apple.com/search?media=music&entity=song&limit=8&term={Uri.EscapeDataString(query)}";

        try
        {
            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.TooManyRequests || resp.StatusCode == HttpStatusCode.Forbidden)
            {
                _rateLimitUntilUtc = DateTime.UtcNow.AddSeconds(10);
                return (list, true);
            }

            if (!resp.IsSuccessStatusCode)
                return (list, (int)resp.StatusCode >= 500);

            var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var resultsEl) || resultsEl.ValueKind != JsonValueKind.Array)
                return (list, false);

            foreach (var item in resultsEl.EnumerateArray())
            {
                var art = item.TryGetProperty("artworkUrl100", out var artEl) ? artEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(art))
                    continue;

                var artist = item.TryGetProperty("artistName", out var aEl) ? aEl.GetString() ?? string.Empty : string.Empty;
                var track = item.TryGetProperty("trackName", out var tEl) ? tEl.GetString() ?? string.Empty : string.Empty;
                var album = item.TryGetProperty("collectionName", out var cEl) ? cEl.GetString() ?? string.Empty : string.Empty;
                list.Add(new ItunesTrackResult(artist, track, album, art));
            }

            return (list, false);
        }
        catch
        {
            return (list, true);
        }
    }

    private static async Task<byte[]?> DownloadBytesAsync(string url)
    {
        try
        {
            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;
            return await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static string? SelectBestArtworkUrl(List<ItunesTrackResult> results, SearchSpec spec)
    {
        if (results.Count == 0)
            return null;

        string? bestUrl = null;
        var bestScore = double.NegativeInfinity;

        foreach (var r in results)
        {
            var trackNorm = NormalizeForMatch(r.TrackName);
            var artistNorm = NormalizeForMatch(r.ArtistName);
            var albumNorm = NormalizeForMatch(r.CollectionName);
            var combinedResult = $"{trackNorm} {artistNorm} {albumNorm}";

            var songHits = CountTokenHits(spec.SongTokens, trackNorm, out var songStrongHits);
            var songAlbumHits = songHits > 0 ? songHits : CountTokenHits(spec.SongTokens, albumNorm, out _);

            if (spec.SongTokens.Count > 0)
            {
                var requiredSongHits = spec.SongTokens.Count == 1 ? 1 : Math.Max(1, (int)Math.Ceiling(spec.SongTokens.Count * 0.5));
                if (Math.Max(songHits, songAlbumHits) < requiredSongHits)
                    continue;
            }

            var artistHits = CountTokenHits(spec.ArtistTokens, combinedResult, out var artistDirectHits);
            if (spec.ArtistTokens.Count > 0 && artistHits == 0 && artistDirectHits == 0)
            {
                // Avoid wrong covers for common words like "Bad" without matching artist/series.
                if (spec.SongTokens.Count < 2 || songStrongHits < spec.SongTokens.Count)
                    continue;
            }

            double score = 0;
            if (!string.IsNullOrWhiteSpace(spec.NormalizedSong) && trackNorm == spec.NormalizedSong)
                score += 50;
            else if (!string.IsNullOrWhiteSpace(spec.NormalizedSong) && trackNorm.Contains(spec.NormalizedSong, StringComparison.Ordinal))
                score += 30;

            score += songHits * 18.0;
            score += songAlbumHits * 6.0;
            score += artistHits * 15.0;

            if (!string.IsNullOrWhiteSpace(spec.NormalizedArtist) && artistNorm.Contains(spec.NormalizedArtist, StringComparison.Ordinal))
                score += 25;

            // Prefer official releases over amateur cover / karaoke / music-box uploads when both exist.
            if (IsCoverOrKnockoffRelease(trackNorm, artistNorm, albumNorm))
                score -= 18;

            if (score > bestScore)
            {
                bestScore = score;
                bestUrl = r.ArtworkUrl100;
            }
        }

        return bestScore >= 24.0 ? bestUrl : null;
    }

    private static bool IsCoverOrKnockoffRelease(string trackNorm, string artistNorm, string albumNorm)
    {
        var all = $"{trackNorm} {artistNorm} {albumNorm}";
        return all.Contains("piano cover", StringComparison.Ordinal) ||
               all.Contains("piano covers", StringComparison.Ordinal) ||
               all.Contains("karaoke", StringComparison.Ordinal) ||
               all.Contains("music box", StringComparison.Ordinal) ||
               all.Contains("lullaby", StringComparison.Ordinal) ||
               all.Contains("tribute", StringComparison.Ordinal) ||
               all.Contains("made famous", StringComparison.Ordinal) ||
               all.Contains("8 bit", StringComparison.Ordinal) ||
               all.Contains("synthesia", StringComparison.Ordinal);
    }

    private static int CountTokenHits(List<string> queryTokens, string targetNormalized, out int fullWordHits)
    {
        fullWordHits = 0;
        if (queryTokens.Count == 0 || string.IsNullOrWhiteSpace(targetNormalized))
            return 0;

        var targetWords = targetNormalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var hits = 0;
        foreach (var token in queryTokens)
        {
            if (ContainsCjk(token))
            {
                if (targetNormalized.Contains(token, StringComparison.Ordinal))
                {
                    hits++;
                    fullWordHits++;
                }
                continue;
            }

            if (targetWords.Any(w => w == token))
            {
                hits++;
                fullWordHits++;
            }
            else if (token.Length >= 4 && targetNormalized.Contains(token, StringComparison.Ordinal))
            {
                hits++;
            }
        }
        return hits;
    }

    private static SearchSpec ParseSearchSpec(string rawTitle)
    {
        var cleaned = CleanRawTitle(rawTitle);
        var sepIdx = cleaned.IndexOf(" - ", StringComparison.Ordinal);
        string artistPart = string.Empty;
        string songPart = cleaned;

        if (sepIdx > 0 && sepIdx + 3 < cleaned.Length)
        {
            artistPart = cleaned[..sepIdx].Trim();
            songPart = cleaned[(sepIdx + 3)..].Trim();
        }

        var songNoParens = ParenRegex().Replace(songPart, " ").Trim();
        songNoParens = MultiSpaceRegex().Replace(songNoParens, " ").Trim();
        if (string.IsNullOrWhiteSpace(songNoParens))
            songNoParens = songPart;

        var primary = string.IsNullOrWhiteSpace(artistPart)
            ? songNoParens
            : $"{artistPart} {songNoParens}".Trim();

        // Fallback 1: If artist has franchise/multi-artist prefix (e.g. "Pokemon Yoasobi"), try last artist word + song.
        string? secondary = null;
        if (!string.IsNullOrWhiteSpace(artistPart))
        {
            var artistWords = artistPart.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (artistWords.Length >= 2)
                secondary = $"{artistWords[^1]} {songNoParens}".Trim();
        }

        // Fallback 2: If title included CJK + romanization inside parens, prefer CJK token + first artist word.
        string? tertiary = null;
        if (songPart.Contains('(') && ContainsCjk(songNoParens))
        {
            var cjkPart = ExtractCjkAndAsciiWords(songNoParens);
            if (!string.IsNullOrWhiteSpace(artistPart) && !string.IsNullOrWhiteSpace(cjkPart))
            {
                var leadArtist = RegexStripNonAscii(artistPart);
                if (!string.IsNullOrWhiteSpace(leadArtist))
                    tertiary = $"{leadArtist} {cjkPart}".Trim();
            }
        }

        var artistTokens = TokenizeForMatch(artistPart);
        var songTokens = TokenizeForMatch(songNoParens);
        if (songTokens.Count == 0)
            songTokens = TokenizeForMatch(songPart);

        return new SearchSpec(
            primary,
            secondary,
            tertiary,
            NormalizeForMatch(artistPart),
            NormalizeForMatch(songNoParens),
            artistTokens,
            songTokens);
    }

    private static string CleanRawTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle))
            return string.Empty;

        var s = rawTitle.Trim();
        s = LeadingLabelRegex().Replace(s, string.Empty);
        s = FileExtensionRegex().Replace(s, string.Empty);
        s = LeadingIndexRegex().Replace(s, string.Empty);
        s = NoiseTagRegex().Replace(s, " ");
        s = SuffixNoiseRegex().Replace(s, " ");
        s = s.Replace(" – ", " - ", StringComparison.Ordinal)
             .Replace(" — ", " - ", StringComparison.Ordinal);
        s = DecorationCharsRegex().Replace(s, " ");
        s = MultiSpaceRegex().Replace(s, " ").Trim();
        return s;
    }

    private static List<string> TokenizeForMatch(string text)
    {
        var norm = NormalizeForMatch(text);
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(norm))
            return result;

        foreach (var word in norm.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (ContainsCjk(word))
            {
                result.Add(word);
                continue;
            }

            if (word.Length < 2 || StopWords.Contains(word))
                continue;

            result.Add(word);
        }

        return result;
    }

    private static string NormalizeForMatch(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var lower = text.ToLowerInvariant().Replace('\'', ' ').Replace('’', ' ');
        var sb = new StringBuilder(lower.Length);
        foreach (var ch in lower)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(ch);
            else
                sb.Append(' ');
        }

        return MultiSpaceRegex().Replace(sb.ToString(), " ").Trim();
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

    private static string ExtractCjkAndAsciiWords(string input)
    {
        var sb = new StringBuilder();
        foreach (var ch in input)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF || ch >= 0x3040 && ch <= 0x30FF || ch >= 0xAC00 && ch <= 0xD7AF)
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string RegexStripNonAscii(string input)
    {
        var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.All(c => c < 128 && (char.IsLetterOrDigit(c) || c == '&')));
        return string.Join(' ', parts);
    }

    private static bool IsEligibleForLookup(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length < 3)
            return false;

        return !key.Equals("no song selected", StringComparison.OrdinalIgnoreCase) &&
               !key.Equals("unknown", StringComparison.OrdinalIgnoreCase);
    }

    private static string UpgradeArtworkResolution(string artworkUrl)
    {
        if (artworkUrl.Contains("100x100bb", StringComparison.OrdinalIgnoreCase))
            return artworkUrl.Replace("100x100bb", "300x300bb", StringComparison.OrdinalIgnoreCase);
        return artworkUrl;
    }

    private void EnsureIndexLoaded()
    {
        if (_indexLoaded)
            return;

        lock (_indexSaveLock)
        {
            if (_indexLoaded)
                return;

            try
            {
                if (File.Exists(AppPaths.ArtworkIndexFile))
                {
                    var json = File.ReadAllText(AppPaths.ArtworkIndexFile);
                    var dict = JsonSerializer.Deserialize<Dictionary<string, CachedArtworkRecord>>(json);
                    if (dict is not null)
                    {
                        foreach (var kv in dict)
                            _index[kv.Key] = kv.Value;
                    }
                }
            }
            catch
            {
                // Start clean on corrupt index.
            }

            _indexLoaded = true;
        }
    }

    private void SaveIndexRecord(string key, CachedArtworkRecord record)
    {
        _index[key] = record;

        lock (_indexSaveLock)
        {
            try
            {
                AppPaths.EnsureCreated();
                var snapshot = new Dictionary<string, CachedArtworkRecord>(_index, StringComparer.OrdinalIgnoreCase);
                var tmp = AppPaths.ArtworkIndexFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot));
                File.Move(tmp, AppPaths.ArtworkIndexFile, overwrite: true);
            }
            catch
            {
                // Ignore transient IO failures.
            }
        }
    }

    private static ImageSource? LoadFrozenImageFromFile(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            return LoadFrozenImageFromBytes(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static ImageSource? LoadFrozenImageFromBytes(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelWidth = 300;
            img.StreamSource = ms;
            img.EndInit();
            img.Freeze();
            return img;
        }
        catch
        {
            return null;
        }
    }

    private static string ComputeSha256Hex(string input)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes)[..24].ToLowerInvariant();
    }

    private sealed record CachedArtworkRecord(string? FileName, long CheckedAtUnix, bool IsHit);
    private sealed record ArtworkJob(string CacheKey, string RawTitle, string? HintExtra);
    private sealed record ItunesTrackResult(string ArtistName, string TrackName, string CollectionName, string ArtworkUrl100);
    private sealed record SearchSpec(
        string PrimaryQuery,
        string? SecondaryQuery,
        string? TertiaryQuery,
        string NormalizedArtist,
        string NormalizedSong,
        List<string> ArtistTokens,
        List<string> SongTokens);

    [GeneratedRegex(@"^(name|song|title|artist|by|chris|debrayume)\s*:?\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LeadingLabelRegex();

    [GeneratedRegex(@"\.(mid|midi)$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FileExtensionRegex();

    [GeneratedRegex(@"^\d{1,3}[\.\)\-\s]+", RegexOptions.Compiled)]
    private static partial Regex LeadingIndexRegex();

    [GeneratedRegex(@"[\(\[\{]\s*(solo|duo|trio|ensemble|quartet|midi|cover|piano|harp|guqin|wwm|ffxiv|ff14|21\s*keys?|36\s*keys?|88\s*keys?|by\s+[^\)\]\}]*)\s*[\)\]\}]", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex NoiseTagRegex();

    [GeneratedRegex(@"\b(rmx|remix|v\d+)\b\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SuffixNoiseRegex();

    [GeneratedRegex(@"\([^\)]*\)|\[[^\]]*\]", RegexOptions.Compiled)]
    private static partial Regex ParenRegex();

    [GeneratedRegex(@"[^\p{L}\p{N}\s\-\&\(\)'’]", RegexOptions.Compiled)]
    private static partial Regex DecorationCharsRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiSpaceRegex();
}
