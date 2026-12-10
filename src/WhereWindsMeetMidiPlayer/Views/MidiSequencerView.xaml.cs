using System.Windows.Controls;
using System.Windows.Input;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.ViewModels;

namespace WhereWindsMeetMidiPlayer.Views;

public partial class MidiSequencerView : UserControl
{
    public MidiSequencerView()
    {
        InitializeComponent();
    }

    private void InstrumentList_OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MidiSequencerViewModel vm && e.AddedItems.Count > 0)
            vm.IsInstrumentDropdownOpen = false;
    }

    private void AppImportList_OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MidiSequencerViewModel vm
            && sender is ListBox { SelectedItem: Song song }
            && vm.ImportSongFromAppCommand.CanExecute(song))
        {
            vm.ImportSongFromAppCommand.Execute(song);
        }
    }
}
