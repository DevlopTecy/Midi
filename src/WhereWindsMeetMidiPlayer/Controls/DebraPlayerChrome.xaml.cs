using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using WhereWindsMeetMidiPlayer.Services;
using WhereWindsMeetMidiPlayer.Themes;
using WhereWindsMeetMidiPlayer.ViewModels;

namespace WhereWindsMeetMidiPlayer.Controls;

public partial class DebraPlayerChrome : UserControl
{
    private readonly DispatcherTimer _carouselTimer;
    private MainViewModel? _vm;
    private bool _carouselHovered;

    public DebraPlayerChrome()
    {
        InitializeComponent();
        _carouselTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _carouselTimer.Tick += CarouselTimer_OnTick;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += (_, _) => SyncCarouselTimer();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.RecommendationSlideDirection -= OnRecommendationSlideDirection;
        }

        _vm = e.NewValue as MainViewModel;
        if (_vm is not null)
        {
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.RecommendationSlideDirection += OnRecommendationSlideDirection;
        }

        SyncCarouselTimer();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ShowNowPlayingRecommendations))
        {
            SyncCarouselTimer();
            return;
        }

        if (e.PropertyName != nameof(MainViewModel.NowPlayingTitle))
            return;

        PlayerThumb.Opacity = 1.0;
        var fade = new DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        PlayerThumb.BeginAnimation(OpacityProperty, fade);
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ThemeService.ThemeChanged -= OnThemeChanged;
        ThemeService.ThemeChanged += OnThemeChanged;
        OnlineArtworkService.Instance.ArtworkReady -= OnArtworkReady;
        OnlineArtworkService.Instance.ArtworkReady += OnArtworkReady;
        ApplyThemeArt();
        SyncCarouselTimer();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ThemeService.ThemeChanged -= OnThemeChanged;
        OnlineArtworkService.Instance.ArtworkReady -= OnArtworkReady;
        _carouselTimer.Stop();
    }

    private void OnArtworkReady(string readyKey)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_vm is null || !IsLoaded)
                return;

            var activeRecTitle = _vm.ActiveRecommendation?.FullTitle;
            if (!string.IsNullOrWhiteSpace(activeRecTitle) &&
                string.Equals(OnlineArtworkService.NormalizeCacheKey(activeRecTitle), readyKey, StringComparison.OrdinalIgnoreCase))
            {
                BindingOperations.GetMultiBindingExpression(RecommendationCoverImage, Image.SourceProperty)?.UpdateTarget();
                BindingOperations.GetMultiBindingExpression(RecommendationBackdropBrush, ImageBrush.ImageSourceProperty)?.UpdateTarget();
            }

            var nowPlayingTitle = _vm.NowPlayingTitle;
            if (!string.IsNullOrWhiteSpace(nowPlayingTitle) &&
                string.Equals(OnlineArtworkService.NormalizeCacheKey(nowPlayingTitle), readyKey, StringComparison.OrdinalIgnoreCase))
            {
                BindingOperations.GetMultiBindingExpression(PlayerThumb, Image.SourceProperty)?.UpdateTarget();
            }
        });
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyThemeArt();

    private void CarouselTimer_OnTick(object? sender, EventArgs e)
    {
        if (_vm is null || !_vm.ShowNowPlayingRecommendations || _carouselHovered || !IsVisible)
            return;

        _vm.NextRecommendationCommand.Execute(null);
    }

    private void SyncCarouselTimer()
    {
        var shouldRun = IsLoaded && IsVisible && _vm is { ShowNowPlayingRecommendations: true, RecommendedTracks.Count: > 1 };
        if (shouldRun)
        {
            _carouselTimer.Stop();
            _carouselTimer.Start();
        }
        else
        {
            _carouselTimer.Stop();
        }
    }

    private void OnRecommendationSlideDirection(int direction)
    {
        // Reset the 8s countdown cleanly on any manual or automatic slide change.
        if (_carouselTimer.IsEnabled)
        {
            _carouselTimer.Stop();
            _carouselTimer.Start();
        }

        var offset = direction >= 0 ? 44.0 : -44.0;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var slideAnim = new DoubleAnimation(offset, 0.0, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = ease
        };
        var fadeAnim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(280))
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };

        RecommendationSlidePanel.Opacity = 1.0;
        RecommendationSlideTranslate.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, slideAnim);
        RecommendationSlidePanel.BeginAnimation(OpacityProperty, fadeAnim);
    }

    private void RecommendationCarousel_OnMouseEnter(object sender, MouseEventArgs e) =>
        _carouselHovered = true;

    private void RecommendationCarousel_OnMouseLeave(object sender, MouseEventArgs e) =>
        _carouselHovered = false;

    private void RecommendationSlide_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm?.PlayActiveRecommendationCommand.CanExecute(null) == true)
        {
            _vm.PlayActiveRecommendationCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void ApplyThemeArt()
    {
        BindingOperations.GetMultiBindingExpression(PlayerThumb, Image.SourceProperty)?.UpdateTarget();
    }

    private void SeekBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement host || DataContext is not MainViewModel vm)
            return;

        if (host.ActualWidth <= 0)
            return;

        var x = e.GetPosition(host).X;
        var normalized = x / host.ActualWidth;
        vm.SeekToPositionCommand.Execute(Math.Clamp(normalized, 0, 1));
        e.Handled = true;
    }
}
