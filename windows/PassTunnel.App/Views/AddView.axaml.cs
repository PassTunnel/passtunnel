using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PassTunnel.App.State;

namespace PassTunnel.App.Views;

public sealed partial class AddView : UserControl
{
    public AddView()
    {
        InitializeComponent();
        DropArea.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var isFile = e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = isFile ? DragDropEffects.Copy : DragDropEffects.None;
            DropEdge.StrokeThickness = isFile ? 3 : 1.5;
        });
        DropArea.AddHandler(DragDrop.DragLeaveEvent, (_, _) => DropEdge.StrokeThickness = 1.5);
        DropArea.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            DropEdge.StrokeThickness = 1.5;
            Open(e.DataTransfer.TryGetFile());
        });
    }

    private async void OnChooseFile(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            FileTypeFilter = [new FilePickerFileType("OpenVPN, PassTunnel") { Patterns = ["*.ovpn", "*.conf", "*.passtunnel"] }]
        });
        Open(files.FirstOrDefault());
    }

    private void Open(IStorageItem? file)
    {
        if (file?.TryGetLocalPath() is { } path && TopLevel.GetTopLevel(this)?.DataContext is AppState app) app.OpenFile(path);
    }
}
