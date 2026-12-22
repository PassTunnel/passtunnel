using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PassTunnel.App.State;

namespace PassTunnel.App.Views;

/// All of the window: the list, the page beside it, and a dialog over both.
public sealed partial class MainView : UserControl
{
    private const double WideFrom = 900, WideList = 292, NarrowList = 232;
    private AppState? shown;
    private IInputElement? focusBefore;
    private bool hadDialog;

    public MainView() => InitializeComponent();

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        List.Width = e.NewSize.Width >= WideFrom ? WideList : NarrowList;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (shown != null) shown.PropertyChanged -= OnStateChanged;
        shown = DataContext as AppState;
        if (shown != null) shown.PropertyChanged += OnStateChanged;
    }

    /// The keyboard goes into a dialog when it opens, and back to where it was when it closes.
    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (shown == null || shown.HasDialog == hadDialog) return;
        hadDialog = shown.HasDialog;
        if (hadDialog) focusBefore = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        Dispatcher.UIThread.Post(() =>
        {
            if (hadDialog) DialogFrame.GetVisualDescendants().OfType<InputElement>().FirstOrDefault(CanFocus)?.Focus();
            else if (focusBefore is Visual visual && visual.IsAttachedToVisualTree()) focusBefore.Focus();
            else List.FocusProfiles();
        }, DispatcherPriority.Loaded);
    }

    private static bool CanFocus(InputElement element) =>
        element is { Focusable: true, IsEffectivelyEnabled: true, IsEffectivelyVisible: true };

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || shown == null) return;
        var control = e.KeyModifiers == KeyModifiers.Control;
        switch (e.Key)
        {
            case Key.Escape when shown.Dialog is { } dialog: dialog.Close.Execute(null); break;
            case var _ when shown.HasDialog: return;
            case Key.Escape when shown.Selected == null && !shown.IsEmpty: shown.ShowProfile(); break;
            case Key.F when control: List.FocusSearch(); break;
            case Key.N when control: shown.StartAdd(); break;
            case Key.OemComma when control: shown.OpenSettings.Execute(null); break;
            case Key.E when control && shown.Selected is { } profile: shown.StartEdit(profile); break;
            default: return;
        }
        e.Handled = true;
    }
}
