using System.Text;
using System.Text.RegularExpressions;
using PassTunnel.Setup;

// Called by the installer and the uninstaller (packaging/windows/PassTunnel.nsi), as administrator:
//   install VERSION [--user NAME]     the files are in %ProgramFiles%\PassTunnel.new
//   uninstall [--forget]              with --forget also the profiles of the person who is signed in
//   start                             the app, as the person who is signed in
// and by itself, as that person:
//   forget-mine
// Each takes --log FILE, and --result FILE for the one line that the installer's window shows.
var words = args.ToList();
var (log, result, user) = (Take("--log"), Take("--result"), Take("--user"));
var forgets = words.Remove("--forget");
using var output = new Output(log);
var code = Run();
return (int)code;

ExitCode Run()
{
    try
    {
        switch (words)
        {
            case ["install", var text] when VersionText.Parse(text) is { } version:
                var machine = new WindowsMachine(output.Say);
                var person = user == null ? Person.SignedIn() : Person.Find(user);
                return new Setup(machine).Install(version, person, isNamed: user != null) ? ExitCode.SignInAgain : ExitCode.Ok;
            case ["uninstall"]:
                new Setup(new WindowsMachine(output.Say)).Uninstall(forgets);
                return ExitCode.Ok;
            case ["start"]:
                Person.Start(WindowsMachine.App);
                return ExitCode.Ok;
            case ["forget-mine"]:
                WindowsMachine.DeleteMyProfiles();
                return ExitCode.Ok;
            default:
                Console.Error.WriteLine("This is a part of PassTunnel's installer.");
                return ExitCode.Usage;
        }
    }
    catch (SetupFailed e) { return Tell(e.Message, e.Code); }
    // Before anything was changed: `Setup` turns the others into its own.
    catch (Exception e) { return Tell(e.Message, ExitCode.Failed); }
}

ExitCode Tell(string message, ExitCode code)
{
    output.Say(message);
    try { if (result != null) File.WriteAllText(result, message.ReplaceLineEndings(" "), new UnicodeEncoding(bigEndian: false, byteOrderMark: false)); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { output.Say(e.Message); }
    return code;
}

string? Take(string option)
{
    var at = words.IndexOf(option);
    if (at < 0 || at + 1 >= words.Count) return null;
    var value = words[at + 1];
    words.RemoveRange(at, 2);
    return value;
}

namespace PassTunnel.Setup
{
    /// The three numbers of a release. No others exist.
    internal static partial class VersionText
    {
        public static Version? Parse(string text) => Numbers().IsMatch(text) ? new Version(text) : null;

        [GeneratedRegex(@"\A(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\z")]
        private static partial Regex Numbers();
    }

    /// The installer's window shows it as details.
    internal sealed class Output(string? log) : IDisposable
    {
        private readonly StreamWriter? file = log == null ? null : new StreamWriter(log, append: true) { AutoFlush = true };

        public void Say(string text)
        {
            Console.WriteLine(text);
            file?.WriteLine($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {text}");
        }

        public void Dispose() => file?.Dispose();
    }
}
