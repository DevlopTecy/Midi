using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace WhereWindsMeetMidiPlayer.Views;

public partial class OverviewView : UserControl
{
    public OverviewView()
    {
        InitializeComponent();
    }

    private void ScrollRankedLeft_OnClick(object sender, RoutedEventArgs e) => ScrollShelf(RankedScrollViewer, -340);
    private void ScrollRankedRight_OnClick(object sender, RoutedEventArgs e) => ScrollShelf(RankedScrollViewer, 340);
    private void ScrollMixesLeft_OnClick(object sender, RoutedEventArgs e) => ScrollShelf(MixesScrollViewer, -320);
    private void ScrollMixesRight_OnClick(object sender, RoutedEventArgs e) => ScrollShelf(MixesScrollViewer, 320);
    private void ScrollRecommendedLeft_OnClick(object sender, RoutedEventArgs e) => ScrollShelf(RecommendedScrollViewer, -320);
    private void ScrollRecommendedRight_OnClick(object sender, RoutedEventArgs e) => ScrollShelf(RecommendedScrollViewer, 320);
    private void ScrollMoreLeft_OnClick(object sender, RoutedEventArgs e) => ScrollShelf(MoreMusicScrollViewer, -320);
    private void ScrollMoreRight_OnClick(object sender, RoutedEventArgs e) => ScrollShelf(MoreMusicScrollViewer, 320);

    private static void ScrollShelf(ScrollViewer? viewer, double delta)
    {
        if (viewer is null)
            return;
        viewer.ScrollToHorizontalOffset(Math.Clamp(viewer.HorizontalOffset + delta, 0, viewer.ScrollableWidth));
    }

    private void HorizontalShelf_OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
            return;

        // Allow vertical scrolling normally unless Shift is held or shelf actually wants horizontal scroll at edges.
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && viewer.ScrollableWidth > 0)
        {
            viewer.ScrollToHorizontalOffset(Math.Clamp(viewer.HorizontalOffset - e.Delta * 0.75, 0, viewer.ScrollableWidth));
            e.Handled = true;
        }
    }
}
