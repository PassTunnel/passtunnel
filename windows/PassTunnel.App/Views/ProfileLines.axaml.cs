using Avalonia;
using Avalonia.Controls;
using PassTunnel.App.State;

namespace PassTunnel.App.Views;

public sealed partial class ProfileLines : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<ProfileLine>?> LinesProperty =
        AvaloniaProperty.Register<ProfileLines, IReadOnlyList<ProfileLine>?>(nameof(Lines));

    public ProfileLines() => InitializeComponent();

    public IReadOnlyList<ProfileLine>? Lines { get => GetValue(LinesProperty); set => SetValue(LinesProperty, value); }
}
