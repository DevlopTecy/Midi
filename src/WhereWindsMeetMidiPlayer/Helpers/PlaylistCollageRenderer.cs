using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;

namespace WhereWindsMeetMidiPlayer.Helpers;

/// <summary>
/// Resolves custom user playlist covers or renders Spotify-style 2x2 album collages from playlist songs.
/// </summary>
public static class PlaylistCollageRenderer
{
    private const int TileSize = 80;
    private const int CollageSize = TileSize * 2;
    private const int ImportedCoverSize = 256;

    private static readonly ConcurrentDictionary<string, ImageSource> CollageCache = new(StringComparer.OrdinalIgnoreCase);

    public static ImageSource ResolvePlaylistCover(SavedPlaylistEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);

        if (!string.IsNullOrWhiteSpace(entry.CoverImagePath) && File.Exists(entry.CoverImagePath))
        {
            var custom = LoadFrozenBitmap(entry.CoverImagePath);
            if (custom is not null)
                return custom;
        }

        if (entry.CollageTitles.Count >= 2)
        {
            var tiles = CollectFourTiles(entry.CollageTitles);
            return RenderOrGetCollage(entry.FilePath, tiles);
        }

        if (entry.CollageTitles.Count == 1)
            return TrackArtworkResolver.ResolveForItem(entry.CollageTitles[0]);

        var fallbackPath = TrackArtworkResolver.ResolveRelativePath(entry.Name, "playlist", entry.FilePath);
        return AssetImage.LoadOrPlaceholder(fallbackPath);
    }

    public static ImageSource ResolvePlaylistCover(Playlist? playlist, string? playlistPath, IEnumerable<Song> songs)
    {
        if (playlist is not null && !string.IsNullOrWhiteSpace(playlist.CoverImagePath) && File.Exists(playlist.CoverImagePath))
        {
            var custom = LoadFrozenBitmap(playlist.CoverImagePath);
            if (custom is not null)
                return custom;
        }

        var titles = songs
            .Select(s => s.DisplayTitle)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

        if (titles.Count >= 2)
        {
            var tiles = CollectFourTiles(titles);
            return RenderOrGetCollage(playlistPath ?? playlist?.Id ?? "active", tiles);
        }

        if (titles.Count == 1)
            return TrackArtworkResolver.ResolveForItem(titles[0]);

        var name = string.IsNullOrWhiteSpace(playlist?.Name) ? "New Playlist" : playlist.Name;
        var fallbackPath = TrackArtworkResolver.ResolveRelativePath(name, "playlist", playlistPath ?? name);
        return AssetImage.LoadOrPlaceholder(fallbackPath);
    }

    public static string? RenderCollageToDiskFile(string cacheKeySeed, IReadOnlyList<string> songTitles)
    {
        if (songTitles.Count < 2)
            return null;

        var tiles = CollectFourTiles(songTitles);
        var rendered = RenderOrGetCollage(cacheKeySeed, tiles);
        return SaveBitmapSourcePng(rendered, GetCollageDiskPath(cacheKeySeed, tiles));
    }

    public static string ImportCustomCoverImage(string sourceImagePath, string playlistId)
    {
        if (string.IsNullOrWhiteSpace(sourceImagePath) || !File.Exists(sourceImagePath))
            throw new FileNotFoundException("Cover image file not found.", sourceImagePath);

        AppPaths.EnsureCreated();
        var coversDir = Path.Combine(AppPaths.PlaylistsFolder, "Covers");
        Directory.CreateDirectory(coversDir);

        var safeId = string.Concat((string.IsNullOrWhiteSpace(playlistId) ? "playlist" : playlistId)
            .Select(c => char.IsLetterOrDigit(c) ? c : '_'));
        var destPath = Path.Combine(coversDir, $"{safeId}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.png");

        var loaded = new BitmapImage();
        loaded.BeginInit();
        loaded.CacheOption = BitmapCacheOption.OnLoad;
        loaded.UriSource = new Uri(sourceImagePath, UriKind.Absolute);
        loaded.EndInit();
        loaded.Freeze();

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var srcW = Math.Max(1.0, loaded.PixelWidth);
            var srcH = Math.Max(1.0, loaded.PixelHeight);
            var side = Math.Min(srcW, srcH);
            var cropX = (srcW - side) / 2.0;
            var cropY = (srcH - side) / 2.0;

            var brush = new ImageBrush(loaded)
            {
                Viewbox = new Rect(cropX / srcW, cropY / srcH, side / srcW, side / srcH),
                ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
                Stretch = Stretch.UniformToFill
            };
            dc.DrawRectangle(brush, null, new Rect(0, 0, ImportedCoverSize, ImportedCoverSize));
        }

        var rtb = new RenderTargetBitmap(ImportedCoverSize, ImportedCoverSize, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        SaveBitmapSourcePng(rtb, destPath);
        InvalidateKeyPrefix(destPath);
        return destPath;
    }

    public static void InvalidateForPlaylist(string? playlistPathOrId)
    {
        if (string.IsNullOrWhiteSpace(playlistPathOrId))
            return;

        foreach (var key in CollageCache.Keys.ToList())
        {
            if (key.Contains(playlistPathOrId, StringComparison.OrdinalIgnoreCase))
                CollageCache.TryRemove(key, out _);
        }
    }

    private static void InvalidateKeyPrefix(string path) => InvalidateForPlaylist(path);

    private static List<string> CollectFourTiles(IReadOnlyList<string> titles)
    {
        var distinct = titles
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();

        if (distinct.Count == 0)
            return [];

        return distinct.Count switch
        {
            1 => [distinct[0], distinct[0], distinct[0], distinct[0]],
            2 => [distinct[0], distinct[1], distinct[1], distinct[0]],
            3 => [distinct[0], distinct[1], distinct[2], distinct[0]],
            _ => distinct
        };
    }

    private static BitmapSource RenderOrGetCollage(string seed, IReadOnlyList<string> fourTitles)
    {
        var cacheKey = $"{seed}::{string.Join("|", fourTitles)}";
        if (CollageCache.TryGetValue(cacheKey, out var cached) && cached is BitmapSource existingBmp)
            return existingBmp;

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var quadrants = new[]
            {
                new Rect(0, 0, TileSize, TileSize),
                new Rect(TileSize, 0, TileSize, TileSize),
                new Rect(0, TileSize, TileSize, TileSize),
                new Rect(TileSize, TileSize, TileSize, TileSize)
            };

            for (var i = 0; i < 4; i++)
            {
                var img = TrackArtworkResolver.ResolveForItem(fourTitles[i]);
                dc.DrawImage(img, quadrants[i]);
            }

            var dividerPen = new Pen(new SolidColorBrush(Color.FromArgb(72, 0, 0, 0)), 1);
            dividerPen.Freeze();
            dc.DrawLine(dividerPen, new Point(TileSize, 0), new Point(TileSize, CollageSize));
            dc.DrawLine(dividerPen, new Point(0, TileSize), new Point(CollageSize, TileSize));
        }

        var rtb = new RenderTargetBitmap(CollageSize, CollageSize, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        CollageCache[cacheKey] = rtb;
        return rtb;
    }

    private static ImageSource? LoadFrozenBitmap(string filePath)
    {
        try
        {
            var stamp = File.GetLastWriteTimeUtc(filePath).Ticks;
            var cacheKey = $"file::{filePath}::{stamp}";
            if (CollageCache.TryGetValue(cacheKey, out var cached))
                return cached;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(filePath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();

            CollageCache[cacheKey] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static string GetCollageDiskPath(string seed, IReadOnlyList<string> fourTitles)
    {
        AppPaths.EnsureCreated();
        var raw = Encoding.UTF8.GetBytes($"{seed}|{string.Join("|", fourTitles)}");
        var hash = Convert.ToHexString(SHA256.HashData(raw))[..16].ToLowerInvariant();
        return Path.Combine(AppPaths.ArtworkCacheFolder, $"playlist-collage-{hash}.png");
    }

    private static string SaveBitmapSourcePng(BitmapSource bmp, string destPath)
    {
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(destPath);
        enc.Save(fs);
        return destPath;
    }
}
