using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WhereWindsMeetMidiPlayer.Behaviors;

/// <summary>
/// Plays a compact scale bounce animation on a favorite heart glyph (or button) whenever
/// its hosting button is clicked, without moving sibling text.
/// </summary>
public static class HeartPopBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(HeartPopBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty HostButtonProperty =
        DependencyProperty.RegisterAttached(
            "HostButton",
            typeof(ButtonBase),
            typeof(HeartPopBehavior),
            new PropertyMetadata(null));

    private static readonly DependencyProperty ClickHandlerProperty =
        DependencyProperty.RegisterAttached(
            "ClickHandler",
            typeof(RoutedEventHandler),
            typeof(HeartPopBehavior),
            new PropertyMetadata(null));

    public static bool GetIsEnabled(DependencyObject obj) => (bool)obj.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject obj, bool value) => obj.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;

        element.Loaded -= Element_OnLoaded;
        element.Unloaded -= Element_OnUnloaded;

        if (e.NewValue is true)
        {
            element.Loaded += Element_OnLoaded;
            element.Unloaded += Element_OnUnloaded;
            if (element.IsLoaded)
                AttachToHostButton(element);
        }
        else
        {
            DetachFromHostButton(element);
        }
    }

    private static void Element_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
            AttachToHostButton(element);
    }

    private static void Element_OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
            DetachFromHostButton(element);
    }

    private static void AttachToHostButton(FrameworkElement element)
    {
        DetachFromHostButton(element);
        var host = FindHostButton(element);
        if (host is null)
            return;

        element.RenderTransformOrigin = new Point(0.5, 0.5);
        if (element.RenderTransform is not ScaleTransform)
            element.RenderTransform = new ScaleTransform(1.0, 1.0);

        RoutedEventHandler handler = (_, _) => PlayPop(element);
        host.Click += handler;
        element.SetValue(HostButtonProperty, host);
        element.SetValue(ClickHandlerProperty, handler);
    }

    private static void DetachFromHostButton(FrameworkElement element)
    {
        if (element.GetValue(HostButtonProperty) is ButtonBase host &&
            element.GetValue(ClickHandlerProperty) is RoutedEventHandler handler)
        {
            host.Click -= handler;
        }

        element.ClearValue(HostButtonProperty);
        element.ClearValue(ClickHandlerProperty);
    }

    private static ButtonBase? FindHostButton(DependencyObject element)
    {
        DependencyObject? cur = element;
        while (cur is not null)
        {
            if (cur is ButtonBase btn)
                return btn;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return null;
    }

    private static void PlayPop(FrameworkElement element)
    {
        if (element.RenderTransform is not ScaleTransform scale)
        {
            scale = new ScaleTransform(1.0, 1.0);
            element.RenderTransform = scale;
        }

        var animX = new DoubleAnimationUsingKeyFrames();
        animX.KeyFrames.Add(new DiscreteDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animX.KeyFrames.Add(new EasingDoubleKeyFrame(1.42, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(95)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        animX.KeyFrames.Add(new EasingDoubleKeyFrame(0.90, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(195)),
            new CubicEase { EasingMode = EasingMode.EaseInOut }));
        animX.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(285)),
            new CubicEase { EasingMode = EasingMode.EaseOut }));

        var animY = animX.Clone();
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animX);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animY);
    }
}
