using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using WhereWindsMeetMidiPlayer.Helpers;
using WhereWindsMeetMidiPlayer.ViewModels;

namespace WhereWindsMeetMidiPlayer.Controls;

public partial class DebraSidebar : UserControl
{
    public static readonly DependencyProperty NavItemsProperty =
        DependencyProperty.Register(
            nameof(NavItems),
            typeof(ObservableCollection<NavItemViewModel>),
            typeof(DebraSidebar));

    public ImageSource? ProfileAvatarSource { get; } =
        AssetImage.Load("Toya/Covers/anime_05.png")
        ?? AssetImage.Load("Toya/toya-icon.png");

    public DebraSidebar()
    {
        InitializeComponent();
    }

    public ObservableCollection<NavItemViewModel>? NavItems
    {
        get => (ObservableCollection<NavItemViewModel>?)GetValue(NavItemsProperty);
        set => SetValue(NavItemsProperty, value);
    }
}
