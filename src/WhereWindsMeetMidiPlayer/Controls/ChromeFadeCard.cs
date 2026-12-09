using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using WhereWindsMeetMidiPlayer.Behaviors;

namespace WhereWindsMeetMidiPlayer.Controls;

/// <summary>Card/panel with a chrome-opacity surface and smooth entrance transition.</summary>
public class ChromeFadeCard : ContentControl
{
    public static readonly DependencyProperty SurfaceBackgroundProperty =
        DependencyProperty.Register(nameof(SurfaceBackground), typeof(Brush), typeof(ChromeFadeCard));

    public static readonly DependencyProperty CornerRadiusProperty =
        Border.CornerRadiusProperty.AddOwner(typeof(ChromeFadeCard));

    public static readonly DependencyProperty CardEffectProperty =
        DependencyProperty.Register(nameof(CardEffect), typeof(Effect), typeof(ChromeFadeCard));

    public static readonly DependencyProperty EnableEntranceAnimationProperty =
        DependencyProperty.Register(nameof(EnableEntranceAnimation), typeof(bool), typeof(ChromeFadeCard),
            new PropertyMetadata(true));

    public ChromeFadeCard()
    {
        IsVisibleChanged += OnCardVisibleChanged;
    }

    private void OnCardVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && EnableEntranceAnimation && IsLoaded)
            SmoothTransitionBehavior.PlayPanelEntrance(this, slideDistance: 9.0, durationMs: 185);
    }

    public Brush? SurfaceBackground
    {
        get => (Brush?)GetValue(SurfaceBackgroundProperty);
        set => SetValue(SurfaceBackgroundProperty, value);
    }

    public CornerRadius CornerRadius
    {
        get => (CornerRadius)GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public Effect? CardEffect
    {
        get => (Effect?)GetValue(CardEffectProperty);
        set => SetValue(CardEffectProperty, value);
    }

    public bool EnableEntranceAnimation
    {
        get => (bool)GetValue(EnableEntranceAnimationProperty);
        set => SetValue(EnableEntranceAnimationProperty, value);
    }
}
