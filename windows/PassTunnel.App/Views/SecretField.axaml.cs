using Avalonia.Controls;
using Avalonia.Interactivity;
using PassTunnel.App.State;

namespace PassTunnel.App.Views;

public sealed partial class SecretField : UserControl
{
    public SecretField() => InitializeComponent();

    private void OnLeft(object? sender, RoutedEventArgs e) => (DataContext as SecretState)?.Finish();
}
