using System.Windows.Controls;

namespace PanelOS.ControlCenter.Views;

public partial class StreamDeckView : UserControl
{
    public StreamDeckView() => InitializeComponent();

    private void OnProgramsOpened(object? sender, EventArgs e) =>
        (DataContext as ViewModels.StreamDeckEditorViewModel)?.RefreshPrograms();
}
