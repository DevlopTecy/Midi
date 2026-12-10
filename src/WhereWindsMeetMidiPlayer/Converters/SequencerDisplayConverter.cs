using System.Globalization;
using System.Windows.Data;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;

namespace WhereWindsMeetMidiPlayer.Converters;

public sealed class SequencerDisplayConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value switch
        {
            SequencerGridSnap snap => SequencerInstrumentCatalog.GetGridSnapLabel(snap),
            SequencerTimeSignature ts => ts switch
            {
                SequencerTimeSignature.ThreeFour => "3/4",
                SequencerTimeSignature.SixEight => "6/8",
                _ => "4/4"
            },
            SequencerKeyGuideMode guide => guide switch
            {
                SequencerKeyGuideMode.WhereWindsMeet36 => "WWM 36 Keys (C3–B5)",
                SequencerKeyGuideMode.FinalFantasyXiv37 => "FFXIV 37 Keys (C3–C6)",
                SequencerKeyGuideMode.CMajor => "C Major",
                SequencerKeyGuideMode.AMinor => "A Minor",
                SequencerKeyGuideMode.Pentatonic => "C Pentatonic",
                _ => "No Key Guide"
            },
            _ => value?.ToString()
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
