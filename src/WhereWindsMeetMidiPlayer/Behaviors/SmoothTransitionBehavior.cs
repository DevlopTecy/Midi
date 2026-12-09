using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WhereWindsMeetMidiPlayer.Behaviors;

/// <summary>
/// Adds crisp, non-blocking CubicEase fade/slide/scale entrance transitions when a
/// framework element becomes visible (tab switch, panel reveal, or modal popup).
/// </summary>
public static class SmoothTransitionBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(SmoothTransitionBehavior),
            new PropertyMetadata(false, OnPropertyChanged));

    public static readonly DependencyProperty IsModalProperty =
        DependencyProperty.RegisterAttached(
            "IsModal",
            typeof(bool),
            typeof(SmoothTransitionBehavior),
            new PropertyMetadata(false, OnPropertyChanged));

    public static readonly DependencyProperty SlideDistanceProperty =
        DependencyProperty.RegisterAttached(
            "SlideDistance",
            typeof(double),
            typeof(SmoothTransitionBehavior),
            new PropertyMetadata(10.0));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    public static bool GetIsModal(DependencyObject obj) => (bool)obj.GetValue(IsModalProperty);
    public static void SetIsModal(DependencyObject obj, bool value) => obj.SetValue(IsModalProperty, value);

    public static double GetSlideDistance(DependencyObject obj) => (double)obj.GetValue(SlideDistanceProperty);
    public static void SetSlideDistance(DependencyObject obj, double value) => obj.SetValue(SlideDistanceProperty, value);

    private static void OnPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        element.IsVisibleChanged -= Element_OnIsVisibleChanged;
        if (GetIsEnabled(element) || GetIsModal(element))
            element.IsVisibleChanged += Element_OnIsVisibleChanged;
    }

    private static void Element_OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || e.NewValue is not true)
            return;

        if (GetIsModal(element))
            PlayModalEntrance(element);
        else
            PlayPanelEntrance(element, GetSlideDistance(element));
    }

    public static void PlayPanelEntrance(FrameworkElement element, double slideDistance = 10.0, int durationMs = 185)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var translate = EnsureTranslateTransform(element);
        element.Opacity = 1.0;
        translate.Y = 0;

        var fadeAnim = new DoubleAnimation(0.0, 1.0, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };
        var slideAnim = new DoubleAnimation(slideDistance, 0.0, duration)
        {
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };

        element.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
        translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
    }

    public static void PlayModalEntrance(FrameworkElement element, int durationMs = 190)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var (scale, translate) = EnsureModalTransforms(element);
        element.Opacity = 1.0;
        scale.ScaleX = 1.0;
        scale.ScaleY = 1.0;
        translate.Y = 0;

        var fadeAnim = new DoubleAnimation(0.0, 1.0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        var scaleAnim = new DoubleAnimation(0.95, 1.0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        var slideAnim = new DoubleAnimation(8.0, 0.0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };

        element.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
        translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
    }

    private static TranslateTransform EnsureTranslateTransform(FrameworkElement element)
    {
        if (element.RenderTransform is TranslateTransform existing)
            return existing;

        if (element.RenderTransform is TransformGroup group)
        {
            var found = group.Children.OfType<TranslateTransform>().FirstOrDefault();
            if (found is not null)
                return found;
            var added = new TranslateTransform();
            group.Children.Add(added);
            return added;
        }

        var transform = new TranslateTransform();
        element.RenderTransform = transform;
        return transform;
    }

    private static (ScaleTransform Scale, TranslateTransform Translate) EnsureModalTransforms(FrameworkElement element)
    {
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        if (element.RenderTransform is TransformGroup group)
        {
            var s = group.Children.OfType<ScaleTransform>().FirstOrDefault();
            var t = group.Children.OfType<TranslateTransform>().FirstOrDefault();
            if (s is not null && t is not null)
                return (s, t);
        }

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0, 0);
        var newGroup = new TransformGroup();
        newGroup.Children.Add(scale);
        newGroup.Children.Add(translate);
        element.RenderTransform = newGroup;
        return (scale, translate);
    }
}
