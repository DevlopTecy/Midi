using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Animation;
using WhereWindsMeetMidiPlayer.Themes;
using WhereWindsMeetMidiPlayer.ViewModels;

namespace WhereWindsMeetMidiPlayer.Controls;

public partial class DebraPlayerChrome : UserControl
{
    private INotifyPropertyChanged? _observedVm;

    public DebraPlayerChrome()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
        ThemeService.ThemeChanged += OnThemeChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_observedVm is not null)
            _observedVm.PropertyChanged -= OnViewModelPropertyChanged;

        _observedVm = e.NewValue as INotifyPropertyChanged;
        if (_observedVm is not null)
            _observedVm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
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
        Loaded -= OnLoaded;
        ApplyThemeArt();
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ApplyThemeArt();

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
