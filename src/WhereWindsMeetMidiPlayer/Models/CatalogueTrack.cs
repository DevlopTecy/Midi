using WhereWindsMeetMidiPlayer.Helpers;

namespace WhereWindsMeetMidiPlayer.Models;

/// <summary>MIDI entry discovered from a Discord style channel.</summary>
public sealed class CatalogueTrack
{
    public string Id { get; set; } = string.Empty;
    public string StyleName { get; set; } = string.Empty;
    /// <summary>Lower = earlier in the style list (Discord channel position).</summary>
    public int StyleSortOrder { get; set; }
    public string Title { get; set; } = string.Empty;
    /// <summary>Original Discord attachment file name (source of truth for catalogue titles).</summary>
    public string? SourceFileName { get; set; }
    public long DurationMs { get; set; }

    /// <summary>Title without Debra / Debra Yume prefix for list display.</summary>
    public string DisplayTitle => CatalogueTitleHelper.GetDisplayTitle(
        Title,
        !string.IsNullOrWhiteSpace(CachedFilePath) ? CachedFilePath : SourceFileName);

    public string SongName => CatalogueTitleHelper.SplitArtistAndSong(DisplayTitle).SongName;
    public string ArtistName => CatalogueTitleHelper.SplitArtistAndSong(DisplayTitle).ArtistName;
    public bool HasArtistName => !string.IsNullOrEmpty(ArtistName);
    public string CleanStyleName => CatalogueTitleHelper.FormatStyleLabel(StyleName);
    public bool HasCleanStyleName => !string.IsNullOrEmpty(CleanStyleName);
    public string SubtitleText => HasArtistName
        ? ArtistName
        : (HasCleanStyleName ? CleanStyleName : "Studio Catalogue");
    public bool HasDuration => DurationMs > 0;
    public string DurationDisplay
    {
        get
        {
            if (DurationMs <= 0)
                return string.Empty;
            var ts = TimeSpan.FromMilliseconds(DurationMs);
            return ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
        }
    }
    public ulong GuildId { get; set; }
    public ulong ChannelId { get; set; }
    public ulong MessageId { get; set; }
    public string? AttachmentId { get; set; }
    public string DownloadUrl { get; set; } = string.Empty;
    public string? CachedFilePath { get; set; }
    /// <summary>Relative path under app folder (e.g. catalogue-pack/style/song.mid) for shared offline packs.</summary>
    public string? BundledMidiPath { get; set; }
    public DateTime? PostedAt { get; set; }
    public DateTime? FirstSeenAtUtc { get; set; }

    public bool IsNew
    {
        get
        {
            var cutoff = DateTime.UtcNow.AddDays(-1);
            return IsWithinLastDay(PostedAt, cutoff) || IsWithinLastDay(FirstSeenAtUtc, cutoff);
        }
    }

    /// <summary>0 = new (last 24 hours), 1 = older — for list sorting.</summary>
    public int NewSortRank => IsNew ? 0 : 1;

    public long PostedAtSortTicks
    {
        get
        {
            var postedTicks = ToUtcTicks(PostedAt);
            var firstSeenTicks = ToUtcTicks(FirstSeenAtUtc);
            return Math.Max(postedTicks, firstSeenTicks);
        }
    }

    private static bool IsWithinLastDay(DateTime? timestamp, DateTime cutoffUtc)
    {
        if (timestamp is null)
            return false;

        var utc = timestamp.Value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(timestamp.Value, DateTimeKind.Utc)
            : timestamp.Value.ToUniversalTime();
        return utc >= cutoffUtc;
    }

    private static long ToUtcTicks(DateTime? timestamp)
    {
        if (timestamp is null)
            return long.MinValue;

        var utc = timestamp.Value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(timestamp.Value, DateTimeKind.Utc)
            : timestamp.Value.ToUniversalTime();
        return utc.Ticks;
    }
}
