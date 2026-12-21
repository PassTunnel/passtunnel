using System.ComponentModel;
using PassTunnel.WindowsPrototype;

// Prototype for issue #384, not shipped. One executable holds the service, the client the app would
// contain, and the hostile clients of the proof (a product would leave HostileClient and PolicyChecks out).
switch (args)
{
    case ["service"]:
        return ServiceHost.Run();
    case ["status"] or ["disconnect"]:
        await Print(() => PipeClient.Send(new Request(args[0])));
        return 0;
    case ["connect", _, ..]:
        foreach (var profile in args.Skip(1))
            await Print(async () => await PipeClient.Send(new Request("connect", await File.ReadAllTextAsync(profile))));
        return 0;
    case ["policy-checks"]:
        return PolicyChecks.Run();
    case ["hostile", ..]:
        await Print(() => HostileClient.Run(args[1..]));
        return 0;
    default:
        Console.Error.WriteLine("usage: service | status | connect PROFILE... | disconnect | policy-checks | hostile ...");
        return 2;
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
