using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace PassTunnel.App.Views;

/// The flyout in the corner where the notification area is.
public sealed partial class FlyoutWindow : Window
{
    private const int Gap = 12;
    private DateTime hiddenAt;

    public FlyoutWindow()
    {
        InitializeComponent();
        Deactivated += (_, _) => Hide();
        SizeChanged += (_, _) => Place();
    }

    public void Toggle()
    {
        // A click on the icon takes the focus first, which hides the flyout: the click must not open it again.
        if (IsVisible || DateTime.UtcNow - hiddenAt < TimeSpan.FromMilliseconds(300)) return;
        Show();
        Place();
        Activate();
    }

    public override void Hide()
    {
        if (IsVisible) hiddenAt = DateTime.UtcNow;
        base.Hide();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape) Hide();
    }

    private void Place()
    {
        if (Screens.Primary is not { } screen) return;
        var size = PixelSize.FromSize(ClientSize, screen.Scaling);
        var gap = (int)(Gap * screen.Scaling);
        Position = new PixelPoint(screen.WorkingArea.Right - size.Width - gap, screen.WorkingArea.Bottom - size.Height - gap);
    }
}
