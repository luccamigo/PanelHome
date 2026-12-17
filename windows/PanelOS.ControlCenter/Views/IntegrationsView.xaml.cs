using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PanelOS.ControlCenter.ViewModels;

namespace PanelOS.ControlCenter.Views;

public partial class IntegrationsView : UserControl
{
    private IInputElement? _previousFocus;
    public IntegrationsView()
    {
        InitializeComponent();
        HookDialog.IsVisibleChanged += (_, args) =>
        {
            if (args.NewValue is true)
            {
                _previousFocus = Keyboard.FocusedElement;
                Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => CancelHook.Focus()));
            }
            else _previousFocus?.Focus();
        };
        Unloaded += (_, _) => { if (DataContext is IntegrationsViewModel model) { model.ClearSensitive(); model.HomelabToken = ""; } };
        // A PasswordBox has no bindable text, on purpose. The model empties the token once it was accepted.
        HomelabTokenBox.PasswordChanged += (_, _) => { if (DataContext is IntegrationsViewModel model) model.HomelabToken = HomelabTokenBox.Password; };
        DataContextChanged += (_, args) =>
        {
            if (args.OldValue is IntegrationsViewModel old) old.PropertyChanged -= ModelChanged;
            if (args.NewValue is IntegrationsViewModel model) model.PropertyChanged += ModelChanged;
        };
        PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && DataContext is IntegrationsViewModel { DialogOpen: true } model)
            { model.CancelHookCommand.Execute(null); args.Handled = true; }
        };
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IntegrationsViewModel.HomelabToken) && sender is IntegrationsViewModel { HomelabToken: "" } &&
            HomelabTokenBox.Password.Length > 0) HomelabTokenBox.Clear();
    }
}
