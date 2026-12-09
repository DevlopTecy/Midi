using System.Globalization;
using System.Windows.Data;
using WhereWindsMeetMidiPlayer.Helpers;

namespace WhereWindsMeetMidiPlayer.Converters;

/// <summary>
/// Resolves a track/song item or (NowPlayingTitle, NowPlayingSubtitle) pair to one of Toya's
/// 20 curated anime &amp; game music cover images.
/// </summary>
public sealed class TrackCoverConverter : IValueConverter, IMultiValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        TrackArtworkResolver.ResolveForItem(value);

    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var title = values.Length > 0 ? values[0] as string : null;
        var subtitle = values.Length > 1 ? values[1] as string : null;
        return TrackArtworkResolver.ResolveForNowPlaying(title, subtitle);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
