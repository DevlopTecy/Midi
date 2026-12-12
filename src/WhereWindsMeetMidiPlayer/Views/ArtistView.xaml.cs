using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using WhereWindsMeetMidiPlayer.Services;
using WhereWindsMeetMidiPlayer.ViewModels;

namespace WhereWindsMeetMidiPlayer.Views;

public partial class ArtistView : UserControl
{
    public ArtistView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        OnlineArtworkService.Instance.ArtworkReady -= OnArtworkReady;
        OnlineArtworkService.Instance.ArtworkReady += OnArtworkReady;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        OnlineArtworkService.Instance.ArtworkReady -= OnArtworkReady;
    }

    private void OnArtworkReady(string readyKey)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded || DataContext is not MainViewModel vm)
                return;

            var lead = vm.SelectedArtistLeadTrack;
            if (!string.IsNullOrWhiteSpace(lead) &&
                string.Equals(OnlineArtworkService.NormalizeCacheKey(lead), readyKey, StringComparison.OrdinalIgnoreCase))
            {
                BindingOperations.GetMultiBindingExpression(ArtistAvatarImage, Image.SourceProperty)?.UpdateTarget();
                BindingOperations.GetMultiBindingExpression(ArtistBackdropBrush, ImageBrush.ImageSourceProperty)?.UpdateTarget();
            }
        });
    }
}
