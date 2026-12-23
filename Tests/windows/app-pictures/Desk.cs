using Avalonia.Controls;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace PassTunnel.App.Pictures;

/// What is behind the flyout and the notifications.
internal sealed class Desk : ContentControl
{
    protected override Type StyleKeyOverride => typeof(ContentControl);

    public Desk()
    {
        HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center;
        VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Center;
        this[!BackgroundProperty] = new DynamicResourceExtension("Track");
    }
}
