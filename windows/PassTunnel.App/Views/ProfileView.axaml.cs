using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PassTunnel.App.State;

namespace PassTunnel.App.Views;

public sealed partial class ProfileView : UserControl
{
    public ProfileView() => InitializeComponent();

    private async void OnShare(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || DataContext is not ProfileState profile) return;
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = string.Concat(profile.Name.Split(Path.GetInvalidFileNameChars())), DefaultExtension = "passtunnel",
            FileTypeChoices = [new FilePickerFileType(Texts.SharedProfile) { Patterns = ["*.passtunnel"] }]
        });
        if (file?.TryGetLocalPath() is { } path) profile.App.Actions.Share(profile, path);
    }
}
