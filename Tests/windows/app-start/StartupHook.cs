using System.Text.RegularExpressions;
using Avalonia.Logging;

/// .NET runs this inside the app before its Main (DOTNET_STARTUP_HOOKS), which is why it has this name and no namespace.
/// It writes what Avalonia warns about to a file, because the app itself keeps no log.
internal static class StartupHook
{
    public const string LogVariable = "PASSTUNNEL_APP_START_LOG";

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(LogVariable) is { Length: > 0 } path) Logger.Sink = new FileSink(path);
    }

    private sealed class FileSink(string path) : ILogSink
    {
        private readonly Lock isWriting = new();

        public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
            Log(level, area, source, messageTemplate, []);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (!IsEnabled(level, area)) return;
            var next = 0;
            var text = Regex.Replace(messageTemplate, @"\{[^{}]+\}", hole => next < propertyValues.Length ? $"{propertyValues[next++]}" : hole.Value);
            lock (isWriting) File.AppendAllText(path, $"{level} [{area}] {text} ({source?.GetType().Name})".ReplaceLineEndings(" ") + "\n");
        }
    }
}
