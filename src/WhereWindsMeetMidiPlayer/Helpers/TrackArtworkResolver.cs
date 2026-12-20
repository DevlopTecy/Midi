using System.Collections.Concurrent;
using System.Windows.Media;
using WhereWindsMeetMidiPlayer.Models;

namespace WhereWindsMeetMidiPlayer.Helpers;

/// <summary>
/// Maps any song, catalogue track, community entry, or history record to one of Toya's
/// 20 curated anime & game music covers using thematic keyword rules and deterministic hashing.
/// </summary>
public static class TrackArtworkResolver
{
    private static readonly ConcurrentDictionary<string, ImageSource> Cache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] AnimeCovers =
    [
        "Toya/Covers/anime_01.png",
        "Toya/Covers/anime_02.png",
        "Toya/Covers/anime_03.png",
        "Toya/Covers/anime_04.png",
        "Toya/Covers/anime_05.png",
        "Toya/Covers/anime_06.png",
        "Toya/Covers/anime_07.png",
        "Toya/Covers/anime_08.png",
        "Toya/Covers/anime_09.png",
        "Toya/Covers/anime_10.png"
    ];

    private static readonly string[] GameCovers =
    [
        "Toya/Covers/game_01.png",
        "Toya/Covers/game_02.png",
        "Toya/Covers/game_03.png",
        "Toya/Covers/game_04.png",
        "Toya/Covers/game_05.png",
        "Toya/Covers/game_06.png",
        "Toya/Covers/game_07.png",
        "Toya/Covers/game_08.png",
        "Toya/Covers/game_09.png",
        "Toya/Covers/game_10.png"
    ];

    private static readonly (string Cover, string[] Keywords)[] KeywordRules =
    [
        // Game-specific cues
        ("Toya/Covers/game_01.png", ["where winds meet", "wuxia", "guqin", "erhu", "jade", "bamboo", "liyue", "genshin", "wukong", "black myth", "sekiro", "tsushima"]),
        ("Toya/Covers/game_02.png", ["final fantasy", "ffxiv", "ff14", "ffvii", "ff7", "ffx", "ffxv", "ff16", "eorzea", "zanarkand", "aerith", "tifa", "crystal", "soken", "uematsu"]),
        ("Toya/toya-cover-nte.png", ["neverness to everness", "hethereau"]),
        ("Toya/Covers/game_03.png", ["nier", "automata", "replicant", "kaine", "weight of the world", "2b", "okabe"]),
        ("Toya/Covers/game_04.png", ["zelda", "hyrule", "ocarina", "xenoblade", "xeno", "chrono", "skyrim", "witcher", "morrowind", "oblivion"]),
        ("Toya/Covers/game_05.png", ["elden ring", "dark souls", "bloodborne", "hollow knight", "castlevania", "cathedral", "requiem"]),
        ("Toya/Covers/game_06.png", ["persona", "undertale", "deltarune", "omori", "celeste", "stardew", "animal crossing", "megalovania"]),
        ("Toya/Covers/game_07.png", ["arcane", "league of legends", "valorant", "cyberpunk", "doom", "halo", "destiny", "devil may cry"]),
        ("Toya/Covers/game_08.png", ["kingdom hearts", "dearly beloved", "honkai", "star rail", "arknights", "blue archive", "astral"]),
        ("Toya/Covers/game_09.png", ["minecraft", "terraria", "octopath", "fire emblem", "tavern", "hearthstone", "cozy"]),
        ("Toya/Covers/game_10.png", ["touhou", "sonic", "mario", "kirby", "pokemon", "nintendo", "bad apple"]),

        // Anime-specific cues
        ("Toya/Covers/anime_01.png", ["sakura", "clannad", "your lie in april", "shigatsu", "silent voice", "violet evergarden", "blossom"]),
        ("Toya/Covers/anime_02.png", ["lofi", "tokyo", "rain", "yorushika", "zutomayo", "wave to earth", "city pop", "midnight", "study"]),
        ("Toya/Covers/anime_03.png", ["ghibli", "totoro", "spirited away", "howl", "mononoke", "laputa", "hisaishi", "wind rises"]),
        ("Toya/Covers/anime_04.png", ["kenshin", "demon slayer", "kimetsu", "naruto", "inuyasha", "jujutsu", "bleach", "attack on titan", "shingeki", "samurai"]),
        ("Toya/Covers/anime_05.png", ["your name", "kimi no na wa", "suzume", "weathering", "radwimps", "shinkai", "sparkle"]),
        ("Toya/Covers/anime_06.png", ["evangelion", "steins", "edgerunners", "vocaloid", "hatsune miku", "yoasobi", "idol", "neon", "synth"]),
        ("Toya/Covers/anime_07.png", ["one piece", "dragon ball", "hero academia", "fairy tail", "hunter x hunter", "fullmetal", "gurenge"]),
        ("Toya/Covers/anime_08.png", ["frieren", "mushishi", "tokyo ghoul", "unravel", "gibran", "alcocer", "idea10", "idea12", "chopin", "debussy"]),
        ("Toya/Covers/anime_09.png", ["jay chou", "bocchi", "k-on", "oshi no ko", "kpop", "jpop", "cpop", "bts", "blackpink", "twice"]),
        ("Toya/Covers/anime_10.png", ["cowboy bebop", "champloo", "baccano", "jazz", "blues", "swing", "sax", "lounge"])
    ];

    public static ImageSource ResolveForItem(object? item)
    {
        if (item is SavedPlaylistEntry playlistEntry)
            return PlaylistCollageRenderer.ResolvePlaylistCover(playlistEntry);

        if (TryResolveLookupTitle(item, out var lookupTitle, out var hint))
        {
            if (Services.OnlineArtworkService.Instance.TryGetCachedImage(lookupTitle, out var realCover) &&
                realCover is not null)
            {
                return realCover;
            }

            Services.OnlineArtworkService.Instance.QueueLookup(lookupTitle, hint, highPriority: false);
        }

        var relativePath = ResolveRelativePathForItem(item);
        return LoadCached(relativePath);
    }

    public static ImageSource ResolveForNowPlaying(string? title, string? subtitle)
    {
        if (string.IsNullOrWhiteSpace(title) ||
            title.Equals("No song selected", StringComparison.OrdinalIgnoreCase))
        {
            return LoadCached(Themes.ThemeService.GetPlayerThumbFile());
        }

        if (Services.OnlineArtworkService.Instance.TryGetCachedImage(title, out var realCover) &&
            realCover is not null)
        {
            return realCover;
        }

        Services.OnlineArtworkService.Instance.QueueLookup(title, subtitle, highPriority: true, jumpToFront: true);
        var relativePath = ResolveRelativePath(title, subtitle, string.Empty);
        return LoadCached(relativePath);
    }

    public static void PrefetchHighPriority(string? title, string? hint = null, bool jumpToFront = false)
    {
        if (!string.IsNullOrWhiteSpace(title))
            Services.OnlineArtworkService.Instance.QueueLookup(title, hint, highPriority: true, jumpToFront: jumpToFront);
    }

    public static bool TryResolveLookupTitle(object? item, out string title, out string? hint)
    {
        switch (item)
        {
            case CatalogueTrack ct:
                title = ct.DisplayTitle;
                hint = ct.StyleName;
                return !string.IsNullOrWhiteSpace(title);
            case CommunitySong cs:
                var baseTitle = cs.DisplayTitle;
                if (!string.IsNullOrWhiteSpace(baseTitle) && !baseTitle.Contains(" - ", StringComparison.Ordinal))
                {
                    if (!string.IsNullOrWhiteSpace(cs.DisplayArtist))
                        baseTitle = $"{cs.DisplayArtist} - {baseTitle}";
                    else if (!string.IsNullOrWhiteSpace(cs.SourceWork) && cs.SourceWork != "?")
                        baseTitle = $"{cs.SourceWork} - {baseTitle}";
                }
                title = baseTitle;
                hint = $"{cs.SourceWork} {cs.Artist}".Trim();
                return !string.IsNullOrWhiteSpace(title);
            case Song s:
                title = s.DisplayTitle;
                hint = s.DetectedKey;
                return !string.IsNullOrWhiteSpace(title);
            case HistoryItem h:
                title = h.SongTitle;
                hint = null;
                return !string.IsNullOrWhiteSpace(title);
            case OverviewTrackCard oc:
                if (oc.CatalogueTrack is not null)
                    return TryResolveLookupTitle(oc.CatalogueTrack, out title, out hint);
                if (oc.CommunitySong is not null)
                    return TryResolveLookupTitle(oc.CommunitySong, out title, out hint);
                if (oc.LibrarySong is not null)
                    return TryResolveLookupTitle(oc.LibrarySong, out title, out hint);
                title = oc.FullTitle;
                hint = oc.Subtitle;
                return !string.IsNullOrWhiteSpace(title);
            case OverviewMixCard mix:
                title = mix.LeadTrackTitle;
                hint = mix.StyleTag;
                return !string.IsNullOrWhiteSpace(title);
            case OverviewArtistCard artist:
                title = artist.LeadTrackTitle;
                hint = artist.PrimaryStyle;
                return !string.IsNullOrWhiteSpace(title);
            case OverviewRankedTrackCard ranked:
                return TryResolveLookupTitle(ranked.Track, out title, out hint);
            case ArtistTrackRow row:
                return TryResolveLookupTitle(row.Card, out title, out hint);
            case ViewModels.RecommendedTrackItem rec:
                title = rec.FullTitle;
                hint = rec.StyleLabel;
                return !string.IsNullOrWhiteSpace(title);
            default:
                title = string.Empty;
                hint = null;
                return false;
        }
    }

    public static string ResolveRelativePathForItem(object? item) => item switch
    {
        CatalogueTrack ct => ResolveRelativePath(ct.DisplayTitle, ct.StyleName, ct.Title),
        CommunitySong cs => ResolveRelativePath(cs.DisplayTitle, $"{cs.Genre} {cs.SourceWork} {cs.Artist}", cs.Creator),
        Song s => ResolveRelativePath(s.DisplayTitle, s.DetectedKey, s.FilePath),
        HistoryItem h => ResolveRelativePath(h.SongTitle, h.FilePath, string.Empty),
        OverviewTrackCard oc => ResolveRelativePath(oc.FullTitle, oc.Subtitle, oc.BadgeText),
        OverviewMixCard mix => ResolveRelativePath(mix.LeadTrackTitle, mix.StyleTag, mix.Title),
        OverviewArtistCard artist => ResolveRelativePath(artist.LeadTrackTitle, artist.PrimaryStyle, artist.ArtistName),
        OverviewRankedTrackCard ranked => ResolveRelativePath(ranked.FullTitle, ranked.Subtitle, ranked.RankBadge),
        ArtistTrackRow row => ResolveRelativePath(row.FullTitle, row.Subtitle, row.SourceTag),
        ViewModels.RecommendedTrackItem rec => ResolveRelativePath(rec.FullTitle, rec.StyleLabel, string.Empty),
        SavedPlaylistEntry pe => ResolveRelativePath(pe.Name, "playlist", pe.FilePath),
        string text => ResolveRelativePath(text, string.Empty, string.Empty),
        _ => "Toya/toya-cover-studio.png"
    };

    public static string ResolveRelativePath(string? title, string? styleOrGenre, string? extra)
    {
        var combined = $"{title} {styleOrGenre} {extra}".ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(combined))
            return "Toya/toya-cover-studio.png";

        foreach (var (cover, keywords) in KeywordRules)
        {
            foreach (var kw in keywords)
            {
                if (combined.Contains(kw, StringComparison.Ordinal))
                    return cover;
            }
        }

        var style = (styleOrGenre ?? string.Empty).ToLowerInvariant();
        var hash = ComputeStableHash(title ?? combined);

        if (style.Contains("wuxia", StringComparison.Ordinal))
            return "Toya/Covers/game_01.png";
        if (style.Contains("final-fantasy", StringComparison.Ordinal))
            return hash % 2 == 0 ? "Toya/Covers/game_02.png" : "Toya/Covers/game_08.png";
        if (style.Contains("nier", StringComparison.Ordinal))
            return "Toya/Covers/game_03.png";
        if (style.Contains("chrono", StringComparison.Ordinal) || style.Contains("xeno", StringComparison.Ordinal))
            return hash % 2 == 0 ? "Toya/Covers/game_04.png" : "Toya/Covers/game_08.png";
        if (style.Contains("game", StringComparison.Ordinal))
            return GameCovers[hash % GameCovers.Length];

        if (style.Contains("anime", StringComparison.Ordinal) ||
            style.Contains("kpop", StringComparison.Ordinal) ||
            style.Contains("jpop", StringComparison.Ordinal) ||
            style.Contains("cpop", StringComparison.Ordinal))
            return AnimeCovers[hash % AnimeCovers.Length];

        if (style.Contains("jazz", StringComparison.Ordinal) || style.Contains("blues", StringComparison.Ordinal))
            return "Toya/Covers/anime_10.png";
        if (style.Contains("classic", StringComparison.Ordinal))
            return hash % 2 == 0 ? "Toya/Covers/anime_08.png" : "Toya/Covers/anime_03.png";
        if (style.Contains("rock", StringComparison.Ordinal))
            return hash % 2 == 0 ? "Toya/Covers/game_07.png" : "Toya/Covers/anime_06.png";
        if (style.Contains("pop", StringComparison.Ordinal))
            return hash % 2 == 0 ? "Toya/Covers/anime_02.png" : "Toya/Covers/anime_09.png";

        // Balanced pool across all 20 anime & game covers for general/local songs
        var idx = hash % 20;
        return idx < 10 ? AnimeCovers[idx] : GameCovers[idx - 10];
    }

    private static ImageSource LoadCached(string relativePath)
    {
        if (Cache.TryGetValue(relativePath, out var cached))
            return cached;

        var loaded = AssetImage.Load(relativePath)
                     ?? AssetImage.LoadOrPlaceholder("Toya/toya-cover-studio.png");
        Cache.TryAdd(relativePath, loaded);
        return loaded;
    }

    private static int ComputeStableHash(string input)
    {
        unchecked
        {
            uint hash = 2166136261;
            foreach (var c in input)
            {
                hash ^= char.ToLowerInvariant(c);
                hash *= 16777619;
            }
            return (int)(hash & 0x7FFFFFFF);
        }
    }
}
