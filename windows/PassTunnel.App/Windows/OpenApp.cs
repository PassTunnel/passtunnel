using PassTunnel.App.Commands;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// The app that this command belongs to.
internal sealed class OpenApp(string folder) : IOpenApp
{
    public static string Program => Path.Combine(AppContext.BaseDirectory, "PassTunnel.exe");

    public bool IsRunning => SingleInstance.IsRunning(folder);

    /// Not on the thread of the command: an app that hangs takes some seconds.
    public Task Tell(CommandNews news) => Task.Run(() => SingleInstance.Tell(folder, news));

    public string? Open()
    {
        const string stays = "PassTunnel was not opened in the notification area";
        // It would have all the rights of the administrator, for as long as it runs.
        if (OwnToken.IsRaised) return $"{stays}, because this terminal runs as administrator. The connection stays.";
        if (!new UpdateInstaller().HasDesktop) return $"{stays}, because this is not the desktop of the user who runs the command. The connection stays.";
        return LeftBehind.Start(Program, PassTunnel.App.Program.InBackground) ? null : $"{stays}: Windows could not start it. The connection stays.";
    }
}
