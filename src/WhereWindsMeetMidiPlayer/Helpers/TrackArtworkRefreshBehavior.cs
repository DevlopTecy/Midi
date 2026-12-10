using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using WhereWindsMeetMidiPlayer.Services;

namespace WhereWindsMeetMidiPlayer.Helpers;

/// <summary>
/// Attached behavior for virtualized list row thumbnails so they refresh seamlessly
/// when background online artwork fetching finishes for the currently bound song.
/// </summary>
public static class TrackArtworkRefreshBehavior
{
    public static readonly DependencyProperty EnableProperty =
        DependencyProperty.RegisterAttached(
            "Enable",
            typeof(bool),
            typeof(TrackArtworkRefreshBehavior),
            new PropertyMetadata(false, OnEnableChanged));

    private static readonly DependencyProperty HandlerProperty =
        DependencyProperty.RegisterAttached(
            "Handler",
            typeof(Action<string>),
            typeof(TrackArtworkRefreshBehavior));

    public static bool GetEnable(DependencyObject obj) => (bool)obj.GetValue(EnableProperty);
    public static void SetEnable(DependencyObject obj, bool value) => obj.SetValue(EnableProperty, value);

    private static void OnEnableChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
            return;

        if ((bool)e.NewValue)
        {
            image.Loaded += Image_OnLoaded;
            image.Unloaded += Image_OnUnloaded;
            if (image.IsLoaded)
                Attach(image);
        }
        else
        {
            image.Loaded -= Image_OnLoaded;
            image.Unloaded -= Image_OnUnloaded;
            Detach(image);
        }
    }

    private static void Image_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image)
            Attach(image);
    }

    private static void Image_OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Image image)
            Detach(image);
    }

    private static void Attach(Image image)
    {
        if (image.GetValue(HandlerProperty) is Action<string>)
            return;

        var weakImage = new WeakReference<Image>(image);
        void OnArtworkReady(string readyKey)
        {
            if (!weakImage.TryGetTarget(out var target))
            {
                OnlineArtworkService.Instance.ArtworkReady -= OnArtworkReady;
                return;
            }

            target.Dispatcher.BeginInvoke(() =>
            {
                if (!weakImage.TryGetTarget(out var liveImg) || !liveImg.IsLoaded)
                    return;

                if (TrackArtworkResolver.TryResolveLookupTitle(liveImg.DataContext, out var title, out _) &&
                    string.Equals(OnlineArtworkService.NormalizeCacheKey(title), readyKey, StringComparison.OrdinalIgnoreCase))
                {
                    BindingOperations.GetBindingExpression(liveImg, Image.SourceProperty)?.UpdateTarget();
                }
            });
        }

        image.SetValue(HandlerProperty, (Action<string>)OnArtworkReady);
        OnlineArtworkService.Instance.ArtworkReady += OnArtworkReady;

        // Catch downloads that finished between DataTemplate binding evaluation and Loaded.
        if (TrackArtworkResolver.TryResolveLookupTitle(image.DataContext, out var currentTitle, out _) &&
            OnlineArtworkService.Instance.TryGetCachedImage(currentTitle, out var cachedImg) &&
            cachedImg is not null &&
            !ReferenceEquals(image.Source, cachedImg))
        {
            BindingOperations.GetBindingExpression(image, Image.SourceProperty)?.UpdateTarget();
        }
    }

    private static void Detach(Image image)
    {
        if (image.GetValue(HandlerProperty) is Action<string> handler)
        {
            OnlineArtworkService.Instance.ArtworkReady -= handler;
            image.ClearValue(HandlerProperty);
        }
    }
}
