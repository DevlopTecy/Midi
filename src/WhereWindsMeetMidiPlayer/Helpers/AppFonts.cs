using System.IO;
using System.Windows.Media;

namespace WhereWindsMeetMidiPlayer.Helpers;

/// <summary>
/// Font stacks that include CJK glyphs before Latin-only display faces.
/// </summary>
public static class AppFonts
{
    private static FontFamily? _headerTitle;
    /// <summary>CJK-capable fonts first so mixed Latin + Asian titles shape correctly.</summary>
    public const string UiFamily =
        "Segoe UI Variable Text, Inter, Segoe UI, Microsoft YaHei UI, Yu Gothic UI";

    public const string SongTitleFamily =
        "Segoe UI Variable Text, Inter, Segoe UI, Microsoft YaHei UI, Yu Gothic UI";

    public const string DisplayFamily =
        "Segoe UI Variable Display, Inter, Segoe UI, Microsoft YaHei UI, Yu Gothic UI";

    public static FontFamily Ui => new(UiFamily);
    public static FontFamily SongTitle => new(SongTitleFamily);
    public static FontFamily Display => new(DisplayFamily);

    /// <summary>Clean modern display face for the app header.</summary>
    public static FontFamily HeaderTitle
    {
        get
        {
            if (_headerTitle is not null)
                return _headerTitle;

            _headerTitle = new FontFamily("Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI, Yu Gothic UI");
            return _headerTitle;
        }
    }
}