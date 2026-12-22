using Avalonia.Controls;
using Avalonia.Input;
using PassTunnel.App.State;

namespace PassTunnel.App.Views;

public sealed partial class Sidebar : UserControl
{
    public Sidebar() => InitializeComponent();

    public void FocusSearch() => SearchField.Focus();

    public void FocusProfiles()
    {
        if (ProfileList.ContainerFromIndex(Math.Max(0, ProfileList.SelectedIndex)) is { } row) row.Focus();
    }

    // Enter and a double click do what the page's main button does, as on the Mac.
    private void OnDoubleTapped(object? sender, TappedEventArgs e) => (DataContext as AppState)?.Selected?.Act.Execute(null);

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if ((DataContext as AppState)?.Selected is not { } profile) return;
        if (e.Key == Key.Enter) profile.Act.Execute(null);
        else if (e.Key == Key.Delete) profile.Delete.Execute(null);
        else return;
        e.Handled = true;
    }
}
