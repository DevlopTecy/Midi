using System.Text.RegularExpressions;

namespace WhereWindsMeetMidiPlayer.Helpers;

public static class CatalogueTitleHelper
{
    private static readonly Regex DebraPrefix = new(
        @"^debra(?:\s*yume|yume)?\s*[-–—:|_\s]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Appends _1, _2, … when copying duplicate files — hide on display.</summary>
    private static readonly Regex DuplicateIndexSuffix = new(
        @"_\d+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>After underscores become spaces: "Heroes 1" from Heroes_1.mid.</summary>
    private static readonly Regex TrailingSpaceIndexSuffix = new(
        @"\s+\d{1,4}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LeadingNamePrefix = new(
        @"^name\s*:\s*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Prefer the MIDI file name when it is more complete than stored metadata; strip Debra prefix and duplicate _1/_2 suffixes.
    /// </summary>
    public static string GetDisplayTitle(string? title, string? filePath = null)
    {
        var fromFile = string.IsNullOrWhiteSpace(filePath)
            ? string.Empty
            : MidiFileNameTitleHelper.FromFilePath(filePath);

        var stored = title?.Trim() ?? string.Empty;
        string baseTitle;
        if (MidiFileNameTitleHelper.IsInformative(fromFile)
            && (string.IsNullOrWhiteSpace(stored)
                || MidiFileNameTitleHelper.IsMoreInformative(fromFile, stored)
                || fromFile.Length > stored.Length + 1))
            baseTitle = fromFile;
        else
            baseTitle = stored;

        return GetDisplayTitle(baseTitle);
    }

    public static string GetDisplayTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        var trimmed = LeadingNamePrefix.Replace(title.Trim(), string.Empty).Trim();
        var cleaned = DebraPrefix.Replace(trimmed, string.Empty).Trim();
        if (cleaned.StartsWith('-') || cleaned.StartsWith('–') || cleaned.StartsWith('—'))
            cleaned = cleaned[1..].Trim();

        cleaned = StripDuplicateIndexSuffix(cleaned);

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = StripDuplicateIndexSuffix(trimmed);
            return string.IsNullOrWhiteSpace(cleaned) ? trimmed : cleaned;
        }

        return cleaned;
    }

    public static (string SongName, string ArtistName) SplitArtistAndSong(string? displayTitle)
    {
        if (string.IsNullOrWhiteSpace(displayTitle))
            return (string.Empty, string.Empty);

        var cleaned = LeadingNamePrefix.Replace(displayTitle.Trim(), string.Empty).Trim();
        var sep = cleaned.IndexOf(" - ", StringComparison.Ordinal);
        if (sep > 0 && sep + 3 < cleaned.Length)
        {
            var artist = cleaned[..sep].Trim();
            var songName = cleaned[(sep + 3)..].Trim();
            if (!string.IsNullOrEmpty(artist) && !string.IsNullOrEmpty(songName))
                return (songName, artist);
        }

        return (cleaned, string.Empty);
    }

    public static string FormatStyleLabel(string? rawStyle)
    {
        if (string.IsNullOrWhiteSpace(rawStyle))
            return string.Empty;

        var s = rawStyle.Trim();
        var dlIdx = s.IndexOf("music-dl-", StringComparison.OrdinalIgnoreCase);
        if (dlIdx >= 0)
        {
            s = s[(dlIdx + "music-dl-".Length)..];
        }
        else
        {
            var barIdx = s.IndexOf('|');
            if (barIdx < 0)
                barIdx = s.IndexOf('︱');
            if (barIdx >= 0 && barIdx + 1 < s.Length)
                s = s[(barIdx + 1)..];
        }

        s = s.Replace('-', ' ').Trim();
        if (string.IsNullOrWhiteSpace(s))
            return string.Empty;

        if (s.Equals("ffxiv", StringComparison.OrdinalIgnoreCase)) return "FFXIV";
        if (s.Equals("wwm", StringComparison.OrdinalIgnoreCase)) return "WWM";
        if (s.Equals("kpop", StringComparison.OrdinalIgnoreCase)) return "K-Pop";
        if (s.Equals("jpop", StringComparison.OrdinalIgnoreCase)) return "J-Pop";
        if (s.Equals("kpop jpop cpop", StringComparison.OrdinalIgnoreCase)) return "Asian Pop";
        if (s.Equals("pop mainstream", StringComparison.OrdinalIgnoreCase)) return "Pop";
        if (s.Equals("ost", StringComparison.OrdinalIgnoreCase)) return "OST";

        return System.Globalization.CultureInfo.CurrentCulture.TextInfo.ToTitleCase(s.ToLowerInvariant());
    }

    private static string StripDuplicateIndexSuffix(string value)
    {
        var cleaned = DuplicateIndexSuffix.Replace(value, string.Empty).Trim();
        return TrailingSpaceIndexSuffix.Replace(cleaned, string.Empty).Trim();
    }
}