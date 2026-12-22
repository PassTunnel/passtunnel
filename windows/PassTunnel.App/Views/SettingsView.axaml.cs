using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace PassTunnel.App.Views;

public sealed partial class SettingsView : UserControl
{
    public static readonly IValueConverter OnOff = new FuncValueConverter<bool, string>(isOn => isOn ? Texts.On : Texts.Off);

    public SettingsView() => InitializeComponent();
}
