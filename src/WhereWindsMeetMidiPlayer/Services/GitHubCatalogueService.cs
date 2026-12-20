using System.Net.Http;
using System.Text.Json;
using WhereWindsMeetMidiPlayer.Helpers;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.Services.Discord;

namespace WhereWindsMeetMidiPlayer.Services;

/// <summary>
/// Reads the song catalogue from a public GitHub repository: one index
/// (<see cref="SharedCatalogueService.SharedManifestFileName"/>) plus the MIDI files it points
/// to. Anonymous HTTPS only, so the app ships no token. Automatically falls back to the
/// mirror repository (<see cref="FallbackBaseUrl"/>) if the primary upstream host is unreachable.
/// </summary>
public sealed class GitHubCatalogueService
{
    /// <summary>Primary upstream catalogue (raw file host, receives newest community uploads).</summary>
    public const string BaseUrl =
        "https://raw.githubusercontent.com/delkimo-svg/Debra-Midi-Catalogue/main/";

    /// <summary>Safeguard mirror repository under DevlopTecy if upstream ever goes offline.</summary>
    public const string FallbackBaseUrl =
        "https://raw.githubusercontent.com/DevlopTecy/Debra-Midi-Catalogue/main/";

    private static readonly string[] BaseUrls = [BaseUrl, FallbackBaseUrl];

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"DebraMidiPlayer/{AppReleaseInfo.CurrentVersionLabel}");
        return client;
    }

    public async Task<IReadOnlyList<CatalogueTrack>> FetchCatalogueAsync(CancellationToken cancellationToken = default)
    {
        string? json = null;
        string activeBaseUrl = BaseUrl;
        Exception? lastError = null;

        foreach (var candidateBase in BaseUrls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                json = await Http
                    .GetStringAsync(candidateBase + SharedCatalogueService.SharedManifestFileName, cancellationToken)
                    .ConfigureAwait(false);
                activeBaseUrl = candidateBase;
                if (!string.Equals(candidateBase, BaseUrl, StringComparison.OrdinalIgnoreCase))
                    AppPaths.WriteDiagnosticLog("catalogue-github-fallback", new InvalidOperationException($"Loaded catalogue index from safeguard mirror: {candidateBase}"));
                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException
                                       && !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
            }
        }

        if (json is null)
            throw lastError ?? new InvalidOperationException("Could not download the catalogue index.");

        var manifest = JsonSerializer.Deserialize<SharedCatalogueManifest>(json, JsonOptions)
                       ?? throw new InvalidOperationException("The catalogue index is not valid.");

        var tracks = new List<CatalogueTrack>(manifest.Tracks.Count);
        foreach (var track in manifest.Tracks)
        {
            var url = BuildFileUrl(track.BundledMidiPath, activeBaseUrl);
            if (url is null)
                continue;

            track.DownloadUrl = url;
            var cached = CachePathFor(track);
            track.CachedFilePath = File.Exists(cached) ? cached : null;
            MidiFileNameTitleHelper.RefreshCatalogueTrackTitle(track);
            if (track.StyleSortOrder == 0)
                track.StyleSortOrder = DiscordCatalogueOrder.GetSortIndex(track.StyleName);
            tracks.Add(track);
        }

        return tracks
            .OrderBy(t => t.StyleSortOrder)
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Local path of the track's MIDI, downloading it into the cache on first use.</summary>
    public async Task<string> ResolvePlayablePathAsync(CatalogueTrack track, CancellationToken cancellationToken = default)
    {
        var local = SharedCatalogueService.ResolveLocalMidiPath(track, AppContext.BaseDirectory);
        if (local is not null)
            return local;

        if (string.IsNullOrWhiteSpace(track.BundledMidiPath))
            throw new InvalidOperationException(
                "This catalogue entry is out of date. Refresh the catalogue and try again.");

        var target = CachePathFor(track);
        if (File.Exists(target))
        {
            track.CachedFilePath = target;
            return target;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".part";
        Exception? lastError = null;

        foreach (var candidateBase in BaseUrls)
        {
            var url = BuildFileUrl(track.BundledMidiPath, candidateBase);
            if (url is null)
                throw new InvalidOperationException(
                    "This catalogue entry is out of date. Refresh the catalogue and try again.");

            for (var attempt = 1; attempt <= 2; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (attempt > 1)
                        await Task.Delay(TimeSpan.FromMilliseconds(350 * attempt), cancellationToken).ConfigureAwait(false);

                    using var response = await Http
                        .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                        .ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    await using (var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                    await using (var file = File.Create(temp))
                        await stream.CopyToAsync(file, cancellationToken).ConfigureAwait(false);

                    File.Move(temp, target, overwrite: true);
                    track.CachedFilePath = target;
                    track.DownloadUrl = url;
                    return target;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException
                                           && !cancellationToken.IsCancellationRequested)
                {
                    lastError = ex;
                    try { File.Delete(temp); } catch { /* best effort */ }
                }
            }
        }

        throw lastError ?? new InvalidOperationException("Download failed.");
    }

    /// <summary>
    /// Turns the index's relative path into a download URL. Rejects anything that is not a plain
    /// relative path, so a tampered index cannot point the app at another host or folder.
    /// </summary>
    public static string? BuildFileUrl(string? relativePath, string baseUrl = BaseUrl)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        var segments = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".." || s.Contains(':')))
            return null;

        return baseUrl + string.Join('/', segments.Select(Uri.EscapeDataString));
    }

    private static string CachePathFor(CatalogueTrack track)
    {
        var fileName = Path.GetFileName(track.BundledMidiPath!.Replace('\\', '/'));
        return Path.Combine(AppPaths.CatalogueCacheFolder, Sanitize(track.StyleName), Sanitize(fileName));
    }

    private static string Sanitize(string? name)
    {
        name ??= string.Empty;
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? "track" : name.Trim();
    }
}
