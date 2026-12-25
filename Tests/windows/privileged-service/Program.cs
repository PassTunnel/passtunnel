using System.ComponentModel;
using System.Text;
using PassTunnel.Service.Tests;
using PassTunnel.ServiceClient;

// The checks of the service that need no Windows, a client as the app contains one, and the hostile clients of
// Tests/windows/run-privileged-service-proof.ps1.
return await Run(args);

static async Task<int> Run(string[] args)
{
    switch (args)
    {
        case ["status"] or ["disconnect"]:
            await Print(() => PipeClient.Send(new Request(args[0])));
            return 0;
        case ["connect", var profile]:
            await Print(async () => await PipeClient.Send(new Request("connect", await File.ReadAllBytesAsync(profile))));
            return 0;
        // As the app does it, which names the profile.
        case ["connect-as", var id, var profile]:
            await Print(async () => await PipeClient.Send(new Request("connect", await File.ReadAllBytesAsync(profile), ProfileId: id)));
            return 0;
        // Which names the session too.
        case ["connect-as", var id, var profile, var session]:
            await Print(async () => await PipeClient.Send(new Request("connect", await File.ReadAllBytesAsync(profile), ProfileId: id, SessionId: session)));
            return 0;
        // The cookie comes on standard input, as the secret below.
        case ["connect-anyconnect", var id, var port, var address, var pin, .. var more] when more.Length <= 1:
            var cookie = Encoding.ASCII.GetBytes(Console.In.ReadLine() ?? "");
            await Print(() => PipeClient.Send(new Request("connect", ProfileId: id, SessionId: more.ElementAtOrDefault(0), AnyConnect: new(address, int.Parse(port), address, pin, cookie))));
            return 0;
        case ["sessions"]:
            await Print(() => PipeClient.Send(new Request("status", All: true)));
            return 0;
        case ["end", var session]:
            await Print(() => PipeClient.Send(new Request("disconnect", SessionId: session)));
            return 0;
        // The secret comes on standard input: a command line is visible to others.
        case ["connect", var profile, var user, "one-time" or "password"]:
            var secret = Console.In.ReadLine() ?? "";
            await Print(async () => await PipeClient.Send(new Request(
                "connect", await File.ReadAllBytesAsync(profile), Encoding.UTF8.GetBytes(user), Encoding.UTF8.GetBytes(secret),
                args[3] == "one-time")));
            return 0;
        case ["policy-checks", ..] when args.Length <= 2:
            return PolicyChecks.Run(args.ElementAtOrDefault(1));
        case ["sign-in-checks", var openvpn, var library]:
            return SignInChecks.Run(openvpn, library);
        case ["connect", _, _, _, _, _]:
            return ConnectTests.Run(args[1..]);
        case ["adapter", var name, .. var what]:
            return AdapterProbe.Run(name, denies: what is ["deny"], holds: what is ["hold"]);
        case ["tap", var name]:
            return AdapterProbe.OpenTap(name);
        case ["hostile", ..]:
            await Print(() => HostileClient.Run(args[1..]));
            return 0;
        // One request for each line, with tabs between the words: all of them by one process, so with the groups its user had when it was started.
        case ["follow"]:
            while (Console.In.ReadLine() is { } line) await Run(line.Split('\t'));
            return 0;
        default:
            Console.Error.WriteLine("""
                usage: status | disconnect | connect PROFILE [USER one-time|password] | hostile ... | follow
                       connect-anyconnect ID PORT ADDRESS PIN [SESSION]
                       connect-as ID PROFILE [SESSION] | sessions | end SESSION
                       adapter NAME [deny|hold] | tap NAME
                       policy-checks [SERVICE_CORE_LIBRARY] | sign-in-checks OPENVPN SERVICE_CORE_LIBRARY
                """);
            return 2;
    }
}

static async Task Print(Func<Task<Reply>> action)
{
    Reply reply;
    try { reply = await action(); }
    catch (RefusedException e) { reply = e.Reply; }
    catch (Win32Exception e) { reply = new Reply("win32", e.NativeErrorCode.ToString()); }
    catch (UnauthorizedAccessException) { reply = new Reply("win32", "5"); }
    catch (Exception e) when (e is IOException or OperationCanceledException) { reply = new Reply("no_reply", e.Message); }
    Console.WriteLine(Frame.ToJson(reply));
}
