using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PassTunnel.App.State;

namespace PassTunnel.App.Views;

public sealed partial class EditDialog : UserControl
{
    public EditDialog() => InitializeComponent();

    private async void OnReplaceFile(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || DataContext is not EditState edit) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            FileTypeFilter = [new FilePickerFileType("OpenVPN") { Patterns = ["*.ovpn", "*.conf"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) edit.Actions.ReplaceFile(edit, path);
    }
}
