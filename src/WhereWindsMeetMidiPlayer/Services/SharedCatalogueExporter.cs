using System.Text;
using System.Text.Json;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.Services.Discord;

namespace WhereWindsMeetMidiPlayer.Services;

/// <summary>
/// Builds shared-catalogue.json + catalogue-pack/ from the Discord style channels (maintainer
/// only). The output folder is what gets pushed to the public catalogue repository read by
/// <see cref="GitHubCatalogueService"/>. Re-running it on the same folder only downloads new
/// songs and removes the files of songs that left Discord.
/// </summary>
public sealed class SharedCatalogueExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly DiscordCatalogueService _discord = new();

    public async Task<SharedCatalogueManifest> ExportAsync(
        string botToken,
        ulong guildId,
        ulong? categoryChannelId,
        string outputDirectory,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        progress?.Report("Fetching tracks from Discord…");
        var tracks = await _discord.FetchCatalogueAsync(
            botToken, guildId, categoryChannelId, null, progress, cancellationToken).ConfigureAwait(false);

        var packRoot = Path.Combine(outputDirectory, SharedCatalogueService.CataloguePackFolderName);
        Directory.CreateDirectory(packRoot);

        var previous = LoadPreviousPaths(outputDirectory);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exported = new List<CatalogueTrack>();
        var downloaded = 0;
        var index = 0;
        foreach (var track in tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;

            string relative;
            if (previous.TryGetValue(track.Id, out var known)
                && File.Exists(ToLocalPath(outputDirectory, known))
                && usedPaths.Add(known))
            {
                relative = known;
            }
            else
            {
                progress?.Report($"Downloading {index}/{tracks.Count}: {track.Title}");

                // The download lands in this PC's player cache under a name that may carry a
                // "_1" suffix and overwrites the title with it; keep the Discord title and name.
                var title = track.Title;
                var cachePath = await _discord.DownloadToCacheAsync(track, botToken, cancellationToken).ConfigureAwait(false);
                track.Title = title;

                var styleFolder = SanitizeName(track.StyleName, "style");
                relative = UniqueRelativePath(styleFolder, ChooseFileName(track, cachePath), usedPaths);
                var destPath = ToLocalPath(outputDirectory, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                File.Move(cachePath, destPath, overwrite: true);
                downloaded++;
            }

            // Published to everyone: no local path, no expiring Discord link.
            track.BundledMidiPath = relative;
            track.CachedFilePath = null;
            track.DownloadUrl = string.Empty;
            exported.Add(track);
        }

        var removed = RemoveUnreferencedFiles(packRoot, outputDirectory, usedPaths);

        var manifest = new SharedCatalogueManifest
        {
            Name = "Debra Community Catalogue",
            UpdatedAt = DateTime.UtcNow,
            Tracks = exported
        };

        new SharedCatalogueService().SaveBundledManifest(manifest, outputDirectory);
        progress?.Report(
            $"Done — {exported.Count} tracks in {outputDirectory} ({downloaded} downloaded, {removed} removed)");
        return manifest;
    }

    private static Dictionary<string, string> LoadPreviousPaths(string outputDirectory)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = Path.Combine(outputDirectory, SharedCatalogueService.SharedManifestFileName);
        if (!File.Exists(path))
            return result;

        try
        {
            var manifest = JsonSerializer.Deserialize<SharedCatalogueManifest>(
                File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            foreach (var track in manifest?.Tracks ?? [])
            {
                if (!string.IsNullOrWhiteSpace(track.Id) && !string.IsNullOrWhiteSpace(track.BundledMidiPath))
                    result[track.Id] = track.BundledMidiPath;
            }
        }
        catch
        {
            // Unreadable previous index: export everything again.
        }

        return result;
    }

    private static string ChooseFileName(CatalogueTrack track, string cachePath)
    {
        var source = track.SourceFileName;
        if (!string.IsNullOrWhiteSpace(source))
        {
            var name = SanitizeName(Path.GetFileName(source.Replace('\\', '/')), string.Empty);
            var ext = Path.GetExtension(name);
            if (name.Length > ext.Length &&
                (ext.Equals(".mid", StringComparison.OrdinalIgnoreCase) || ext.Equals(".midi", StringComparison.OrdinalIgnoreCase)))
                return name;
        }

        return Path.GetFileName(cachePath);
    }

    private static string UniqueRelativePath(string styleFolder, string fileName, HashSet<string> usedPaths)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var i = 1; ; i++)
        {
            var candidate = i == 1 ? fileName : $"{stem} ({i}){ext}";
            var relative = $"{SharedCatalogueService.CataloguePackFolderName}/{styleFolder}/{candidate}";
            if (usedPaths.Add(relative))
                return relative;
        }
    }

    private static int RemoveUnreferencedFiles(string packRoot, string outputDirectory, HashSet<string> usedPaths)
    {
        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(packRoot, "*", SearchOption.AllDirectories).ToList())
        {
            var relative = Path.GetRelativePath(outputDirectory, file).Replace('\\', '/');
            if (usedPaths.Contains(relative))
                continue;

            File.Delete(file);
            removed++;
        }

        foreach (var dir in Directory.EnumerateDirectories(packRoot).ToList())
        {
            if (!Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }

        return removed;
    }

    private static string ToLocalPath(string outputDirectory, string relative) =>
        Path.Combine(outputDirectory, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string SanitizeName(string name, string fallback)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        return string.IsNullOrWhiteSpace(name) ? fallback : name.Trim();
    }
}
