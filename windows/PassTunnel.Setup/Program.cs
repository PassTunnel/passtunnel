using System.Security.AccessControl;
using System.Text;
using PassTunnel.Setup;
using PassTunnel.Shared;

// Called by the installer and the uninstaller (packaging/windows/PassTunnel.nsi), as administrator:
//   install VERSION [--user NAME [--confirmed]]     the files are in %ProgramFiles%\PassTunnel.new. Confirmed: the installer's window has shown the name
//   uninstall [--forget]                            with --forget also the profiles of the person who is signed in
//   start                                           the app, as the person who is signed in
//   name NAME                                       the user with this name, as Windows writes it
// by the app and `passtunnel update`, for which Windows asks for an administrator, and then by itself (Update.cs):
//   update                                          the files are where the app has put them for the person who is signed in
//   finish-update VERSION
//   tidy
// and by itself, as that person:
//   forget-mine
// The one line that the installer's window shows goes to `WindowsMachine.Result`, and what happened to `Output.Log`. No path comes from outside:
// an administrator who allows the installer to start does not see with what words it was started, or by which program.
var words = args.ToList();
var user = Take("--user");
var (forgets, isConfirmed) = (words.Remove("--forget"), words.Remove("--confirmed"));
var isAdministrator = words is not ["forget-mine"];
var isForInstaller = words is ["install" or "uninstall" or "start" or "name", ..];
using var output = new Output(isAdministrator);
var code = Run();
return (int)code;

ExitCode Run()
{
    try
    {
        switch (words)
        {
            case ["install", var text] when ReleaseVersion.Parse(text) is { } version:
                output.Say($"Installing PassTunnel {version}");
                var machine = new WindowsMachine(output.Say);
                var person = user == null ? Person.SignedIn() : Person.Find(user);
                if (user != null) output.Say($"{person!.Name} was named when the installer was started{(isConfirmed ? ", which was shown and confirmed" : ". There is no window to confirm it in")}");
                var result = new Setup(machine).Install(version, person, isNamed: user != null, isConfirmed);
                if (result == ExitCode.NobodyMay) Show(Setup.NobodyMay);
                return result;
            case ["uninstall"]:
                output.Say("Removing PassTunnel");
                new Setup(new WindowsMachine(output.Say)).Uninstall(forgets);
                return ExitCode.Ok;
            case ["start"]:
                Person.Start(WindowsMachine.App);
                return ExitCode.Ok;
            case ["name", var name]:
                Show(Person.Find(name).Name);
                return ExitCode.Ok;
            case ["update"]:
                Update.Start(output.Say);
                return ExitCode.Ok;
            case ["finish-update", var text] when ReleaseVersion.Parse(text) is { } version:
                Update.Finish(version, output.Say);
                return ExitCode.Ok;
            case ["tidy"]:
                Update.Tidy();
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
    if (isForInstaller) Show(message);
    return code;
}

// Only for the installer, which has made the folder.
void Show(string text)
{
    if (!Directory.Exists(Path.GetDirectoryName(WindowsMachine.Result))) return;
    try { File.WriteAllText(WindowsMachine.Result, Output.Line(text), new UnicodeEncoding(bigEndian: false, byteOrderMark: false)); }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { output.Say(e.Message); }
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
    /// The installer's window shows it as details.
    internal sealed class Output(bool isAdministrator) : IDisposable
    {
        private const long Longest = 1 << 20;

        /// Always this one. Windows' own setups write there, and administrators alone can change or read ours.
        public static readonly string Log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Logs", "PassTunnel", "setup.log");

        // Not before there is something to write: `finish-update` waits for an installer that writes there too.
        private readonly Lazy<StreamWriter?> file = new(() => isAdministrator ? Open() : null);

        /// Null: a log that cannot be written stops no installation.
        private static StreamWriter? Open()
        {
            try
            {
                var security = new DirectorySecurity();
                security.SetSecurityDescriptorSddlForm("O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)");
                var folder = new DirectoryInfo(Path.GetDirectoryName(Log)!);
                if (folder.Exists) folder.SetAccessControl(security);
                else folder.Create(security);
                if (new FileInfo(Log) is { Exists: true, Length: > Longest } old) old.Delete();
                return new(new FileStream(Log, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"No log: {e.Message}");
                return null;
            }
        }

        /// Whatever a name or a message of another program has in it, it stays one line.
        public static string Line(string text) => new([.. text.ReplaceLineEndings(" ").Select(letter => char.IsControl(letter) ? ' ' : letter)]);

        public void Say(string text)
        {
            Console.WriteLine(Line(text));
            file.Value?.WriteLine($"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} {Line(text)}");
        }

        public void Dispose()
        {
            if (file.IsValueCreated) file.Value?.Dispose();
        }
    }
}
