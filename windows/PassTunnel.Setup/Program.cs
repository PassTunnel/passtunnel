using System.Text;
using PassTunnel.Setup;
using PassTunnel.Shared;

// Called by the installer and the uninstaller (packaging/windows/PassTunnel.nsi), as administrator:
//   install VERSION [--user NAME [--confirmed]] [--update [--ends-connection] [--silent]]
//                                                   the files are in %ProgramFiles%\PassTunnel.new. Confirmed: the installer's window has shown the name.
//                                                   Update: it has asked nothing, so nobody gets into the group and no connection ends without the word
//                                                   for it. Silent: it has no window either, so no app is closed and nobody is told anything
//   uninstall [--forget]                            with --forget also the profiles of the person who is signed in
//   start                                           the app, as the person who is signed in
//   name NAME                                       the user with this name, as Windows writes it
// by the app and `passtunnel update`, for which Windows asks for an administrator, or by the service, and then by itself (Update.cs):
//   update VERSION SHA256 [--ends-connection]       what the person has chosen. The files are where the app has put them for the person who is signed in
//   update VERSION SHA256 --for SESSION SID [--background]
//                                                   by the service, which has the files from that user and has put them into its own folder
//   finish-update, with the same words              reads one more from its input, without which it starts nothing
//   tidy
// and by itself, as that person:
//   forget-mine
// The one line that the installer's window shows goes to `WindowsMachine.Result`, and what happened to `Output.Log`. No path comes from outside:
// an administrator who allows the installer to start does not see with what words it was started, or by which program.
var words = args.ToList();
var user = Take("--user");
var (forgets, isConfirmed) = (words.Remove("--forget"), words.Remove("--confirmed"));
var (isUpdate, isSilent, ends) = (words.Remove("--update"), words.Remove("--silent"), words.Remove(Chosen.Ends));
// The service has no word for the end of a connection.
var isRight = Asker.Take(words, out var asker) && (asker == null || !ends && words is ["update" or "finish-update", ..]);
var isForInstaller = words is ["install" or "uninstall" or "start" or "name", ..];
var output = new Output(words is ["forget-mine"] ? null : Output.MakeLog());
var code = Run();
return (int)code;

ExitCode Run()
{
    try
    {
        if (!isRight) words.Clear();
        switch (words)
        {
            case ["install", var text] when ReleaseVersion.Parse(text) is { } version:
                output.Say($"Installing PassTunnel {version}");
                var machine = new WindowsMachine(output.Say);
                var person = user == null ? Person.SignedIn() : Person.Find(user);
                if (user != null) output.Say($"{person!.Name} was named when the installer was started{(isConfirmed ? ", which was shown and confirmed" : ". There is no window to confirm it in")}");
                var result = new Setup(machine).Install(version, person, isNamed: user != null, isConfirmed, isUpdate, ends, isSilent);
                if (result == ExitCode.NobodyMay) Show(Setup.NobodyMay);
                if (result == ExitCode.Restart) Show(Setup.NeedsRestart);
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
            case ["update", var text, var hash] when ReleaseVersion.Parse(text) is { } version && UpdateStatement.IsHash(hash):
                return Update.Start(new(version, hash, ends, asker));
            case ["finish-update", var text, var hash] when ReleaseVersion.Parse(text) is { } version && UpdateStatement.IsHash(hash):
                Update.Finish(new(version, hash, ends, asker), output.Say, Console.In);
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
