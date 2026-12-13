using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WhereWindsMeetMidiPlayer.ViewModels;

namespace WhereWindsMeetMidiPlayer.Views;

public partial class AudioMicPlayerView : UserControl
{
    public AudioMicPlayerView()
    {
        InitializeComponent();
    }

    private void SeekSlider_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is AudioMicPlayerViewModel vm)
            vm.BeginSeek();
    }

    private void SeekSlider_OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is AudioMicPlayerViewModel vm && sender is Slider slider)
            vm.CommitSeek(slider.Value);
    }
}
