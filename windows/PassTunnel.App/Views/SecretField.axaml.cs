using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using PassTunnel.App.State;

namespace PassTunnel.App.Views;

public sealed partial class SecretField : UserControl
{
    /// The whole form around the field, which is easier to hit.
    private UserControl? form;

    public SecretField() => InitializeComponent();

    private void OnLeft(object? sender, RoutedEventArgs e) => (DataContext as SecretState)?.Finish();

    private async void OnChooseImage(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage || DataContext is not SecretState secret) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            FileTypeFilter = [new FilePickerFileType(Texts.Images) { Patterns = ImageFiles.Patterns }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path) secret.ReadPicture(path);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if ((form = this.FindAncestorOfType<UserControl>()) == null) return;
        DragDrop.SetAllowDrop(form, true);
        form.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        form.AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        form.AddHandler(DragDrop.DropEvent, OnDrop);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (form == null) return;
        form.RemoveHandler(DragDrop.DragOverEvent, OnDragOver);
        form.RemoveHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        form.RemoveHandler(DragDrop.DropEvent, OnDrop);
        form = null;
    }

    /// Null when it is no image, or when there is no place for a secret now.
    private string? Dropped(DragEventArgs e) =>
        IsEffectivelyVisible && DataContext is SecretState { IsNotAdded: true } && e.DataTransfer.TryGetFile()?.TryGetLocalPath() is { } path
        && ImageFiles.Has(path) ? path : null;

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        var isImage = Dropped(e) != null;
        Field.Classes.Set("drop", isImage);
        e.DragEffects = isImage ? DragDropEffects.Copy : DragDropEffects.None;
        if (isImage) this.BringIntoView();
    }

    private void OnDragLeave(object? sender, RoutedEventArgs e) => Field.Classes.Set("drop", false);

    private void OnDrop(object? sender, DragEventArgs e)
    {
        Field.Classes.Set("drop", false);
        if (Dropped(e) is { } path) (DataContext as SecretState)?.ReadPicture(path);
    }
}
