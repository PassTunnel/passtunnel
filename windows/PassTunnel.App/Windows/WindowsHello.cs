using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// Windows Hello through `KeyCredentialManager`, which is WinRT. Microsoft's package for it would add 24 MB, so the few calls are made by hand: each
/// number is the place of a function in its interface, as in windows.security.credentials.h. The first six are the same in all of them.
public sealed partial class WindowsHello(string name) : IHello
{
    private const string Name = "PassTunnel";

    /// For what asks nobody, and for a question. Windows ends one by itself when nobody answers, but does not say when.
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(20), Question = TimeSpan.FromMinutes(3);

    /// How long a question that was called off may take to go away.
    private static readonly TimeSpan Ending = TimeSpan.FromSeconds(3);

    private readonly SemaphoreSlim oneAtATime = new(1);

    public WindowsHello() : this(Name) { }

    public async Task<bool> IsAvailable() => (await Apart(Supports, CancellationToken.None).ConfigureAwait(false)).Outcome == HelloOutcome.Confirmed;

    private async Task<HelloAnswer> Run(Func<HelloAnswer> work, CancellationToken cancel)
    {
        try { await oneAtATime.WaitAsync(cancel).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(HelloOutcome.Cancelled); }
        try { return await Apart(work, cancel).ConfigureAwait(false); }
        finally { oneAtATime.Release(); }
    }

    /// On a thread of its own, which waits for the user as long as it takes.
    private static Task<HelloAnswer> Apart(Func<HelloAnswer> work, CancellationToken cancel) =>
        Task.Factory.StartNew(() => Answer(work, cancel), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}

// What is done on that thread.
public sealed unsafe partial class WindowsHello
{
    // KeyCredentialStatus
    private const int Success = 0, NotFound = 2, UserCanceled = 3, UserPrefersPassword = 4, AlreadyExists = 5;
    private const int FailIfExists = 1, SubjectPublicKeyInfo = 0;
    // AsyncStatus
    private const int Started = 0, Completed = 1, Canceled = 2;

    /// Ends what is being done, with what the caller gets to know.
    private sealed class Ended(HelloOutcome outcome, string detail) : Exception
    {
        public HelloAnswer Answer => new(outcome, Detail: detail);
    }

    private HelloAnswer Supports()
    {
        using var manager = Manager();
        using var operation = Get(manager, 6, "IsSupportedAsync");
        Wait(operation, "IsSupportedAsync", Quick, CancellationToken.None, isQuestion: false);
        byte isSupported = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, byte*, int>)operation[8])(operation.Pointer, &isSupported), "IsSupportedAsync");
        return new(isSupported != 0 ? HelloOutcome.Confirmed : HelloOutcome.Unavailable);
    }

    public Task<HelloAnswer> Prepare(CancellationToken cancel) => Run(() =>
    {
        using var manager = Manager();
        using var key = Open(manager, cancel) ?? Create(manager, cancel) ?? Open(manager, cancel)
            ?? throw new Ended(HelloOutcome.Unavailable, "there is a key, but it cannot be opened");
        return new(HelloOutcome.Confirmed, PublicKeyOf(key));
    }, cancel);

    public Task<HelloAnswer> Sign(byte[] challenge, CancellationToken cancel) => Run(() =>
    {
        using var manager = Manager();
        using var key = Open(manager, cancel) ?? throw new Ended(HelloOutcome.KeyMissing, "no key");
        var publicKey = PublicKeyOf(key);
        using var data = BufferWith(challenge);
        cancel.ThrowIfCancellationRequested();
        nint started = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)key[9])(key.Pointer, data.Pointer, &started), "RequestSignAsync");
        using var operation = new Com(started);
        Wait(operation, "RequestSignAsync", Question, cancel, isQuestion: true);
        using var result = ResultOf(operation, "RequestSignAsync");
        var status = StatusOf(result);
        if (status != Success) throw EndedWith(status, "RequestSignAsync", ifNotFound: HelloOutcome.KeyMissing);
        using var signature = Get(result, 6, "Result");
        return new(HelloOutcome.Confirmed, publicKey, BytesOf(signature, isSecret: true));
    }, cancel);

    /// For the checks.
    internal Task<HelloAnswer> Delete() => Run(() =>
    {
        using var manager = Manager();
        using var text = new Text(name);
        nint started = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)manager[10])(manager.Pointer, text.Handle, &started), "DeleteAsync");
        using var operation = new Com(started);
        Wait(operation, "DeleteAsync", Quick, CancellationToken.None, isQuestion: false);
        return new(HelloOutcome.Confirmed);
    }, CancellationToken.None);

    /// For the checks: through the memory of Windows and back.
    internal static byte[] ThroughBuffer(byte[] value)
    {
        using var buffer = BufferWith(value);
        return BytesOf(buffer);
    }

    // MARK: steps

    private static HelloAnswer Answer(Func<HelloAnswer> work, CancellationToken cancel)
    {
        // Services and SSH have no desktop where Windows could ask.
        using (var own = Process.GetCurrentProcess())
            if (own.SessionId == 0) return new(HelloOutcome.Unavailable, Detail: "no desktop");
        try
        {
            var answer = work();
            if (!cancel.IsCancellationRequested) return answer;
            SecretBytes.Wipe(answer.Signature);
            return new(HelloOutcome.Cancelled);
        }
        catch (Ended e) { return e.Answer; }
        catch (OperationCanceledException) { return new(HelloOutcome.Cancelled); }
        // An edition of Windows without it.
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { return new(HelloOutcome.Unavailable, Detail: e.GetType().Name); }
    }

    private static Com Manager() => Factory("Windows.Security.Credentials.KeyCredentialManager", new("6AAC468B-0EF1-4CE0-8290-4106DA6A63B5"));

    private static Com Factory(string type, Guid kind)
    {
        using var text = new Text(type);
        nint factory = 0;
        Check(RoGetActivationFactory(text.Handle, &kind, &factory), type);
        return new(factory);
    }

    /// Asks nobody. Null when there is none.
    private Com? Open(Com manager, CancellationToken cancel)
    {
        using var text = new Text(name);
        nint started = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)manager[9])(manager.Pointer, text.Handle, &started), "OpenAsync");
        using var operation = new Com(started);
        Wait(operation, "OpenAsync", Quick, cancel, isQuestion: false);
        return KeyOf(operation, "OpenAsync", NotFound);
    }

    /// Null when another program of the user has made it meanwhile.
    private Com? Create(Com manager, CancellationToken cancel)
    {
        using var text = new Text(name);
        cancel.ThrowIfCancellationRequested();
        nint started = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int, nint*, int>)manager[8])(manager.Pointer, text.Handle, FailIfExists, &started), "RequestCreateAsync");
        using var operation = new Com(started);
        Wait(operation, "RequestCreateAsync", Question, cancel, isQuestion: true);
        return KeyOf(operation, "RequestCreateAsync", AlreadyExists);
    }

    private static Com? KeyOf(Com operation, string what, int none)
    {
        using var result = ResultOf(operation, what);
        var status = StatusOf(result);
        if (status == none) return null;
        // Not found while making one: no PIN is set up.
        return status == Success ? Get(result, 6, "Credential") : throw EndedWith(status, what, ifNotFound: HelloOutcome.Unavailable);
    }

    private static Ended EndedWith(int status, string what, HelloOutcome ifNotFound) => new(status switch
    {
        UserCanceled or UserPrefersPassword => HelloOutcome.Cancelled,
        NotFound => ifNotFound,
        _ => HelloOutcome.Unavailable
    }, $"{what}: status {status}");

    private static byte[] PublicKeyOf(Com key)
    {
        nint buffer = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, int, nint*, int>)key[8])(key.Pointer, SubjectPublicKeyInfo, &buffer), "RetrievePublicKey");
        using var found = new Com(buffer);
        return BytesOf(found);
    }

    /// Until Windows is done. Throws `Ended` or `OperationCanceledException` when nothing came of it.
    private static void Wait(Com operation, string what, TimeSpan limit, CancellationToken cancel, bool isQuestion)
    {
        using var info = operation.As(new("00000036-0000-0000-C000-000000000046"));
        var clock = Stopwatch.StartNew();
        TimeSpan? calledOff = null;
        var front = new Front();
        while (true)
        {
            // In this order: what comes after the limit must not count as if it came before.
            var status = Number(info, 7, "Status");
            var now = clock.Elapsed;
            switch (Next(status, now, limit, calledOff, cancel.IsCancellationRequested))
            {
                case Step.Take: return;
                case Step.Fail: throw new Ended(status == Canceled ? HelloOutcome.Cancelled : HelloOutcome.Unavailable, $"{what}: 0x{Number(info, 8, "ErrorCode"):X8}");
                case Step.GiveUp:
                    cancel.ThrowIfCancellationRequested();
                    throw new Ended(HelloOutcome.Unavailable, $"{what}: no answer");
                case Step.CallOff:
                    calledOff = now;
                    _ = ((delegate* unmanaged[Stdcall]<nint, int>)info[9])(info.Pointer);
                    break;
                case Step.Wait when isQuestion && calledOff == null: front.Look(now); break;
            }
            Thread.Sleep(50);
        }
    }

    internal enum Step { Wait, Take, Fail, CallOff, GiveUp }

    /// What to do about the state that Windows gives. After the limit, or when nobody waits any more, no answer counts, also one that says yes: Windows takes a
    /// moment to close its question.
    internal static Step Next(int status, TimeSpan now, TimeSpan limit, TimeSpan? calledOff, bool isCancelled)
    {
        if (calledOff == null && !isCancelled && now <= limit) return status switch { Started => Step.Wait, Completed => Step.Take, _ => Step.Fail };
        if (status != Started || now - calledOff > Ending) return Step.GiveUp;
        return calledOff == null ? Step.CallOff : Step.Wait;
    }

    /// Windows opens its question behind the other windows when a program like this one asks. So it is looked for, and brought to the front as soon as it is
    /// there. Only once for each window: whoever then goes to another one means it.
    private struct Front
    {
        private nint seen;
        private TimeSpan since;

        public void Look(TimeSpan now)
        {
            var window = FindWindow("Credential Dialog Xaml Host", null);
            if (window == 0 || !IsWindowVisible(window)) return;
            if (window != seen) (seen, since) = (window, now);
            // The first try can come before the window is ready.
            if (now - since < TimeSpan.FromSeconds(1) && GetForegroundWindow() != window) SetForegroundWindow(window);
        }
    }

    // MARK: WinRT

    /// A reference that is given back.
    private sealed class Com(nint pointer) : IDisposable
    {
        public nint Pointer { get; private set; } = pointer != 0 ? pointer : throw new Ended(HelloOutcome.Unavailable, "Windows gave nothing");

        /// The function at this place of the interface.
        public nint this[int place] => (*(nint**)Pointer)[place];

        public Com As(Guid kind)
        {
            nint other = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)this[0])(Pointer, &kind, &other), "QueryInterface");
            return new(other);
        }

        public void Dispose()
        {
            if (Pointer != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)this[2])(Pointer);
            Pointer = 0;
        }
    }

    private sealed class Text : IDisposable
    {
        public nint Handle { get; }

        public Text(string value)
        {
            nint made = 0;
            Check(WindowsCreateString(value, (uint)value.Length, &made), "WindowsCreateString");
            Handle = made;
        }

        public void Dispose() => _ = WindowsDeleteString(Handle);
    }

    private static Com Get(Com from, int place, string what)
    {
        nint found = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)from[place])(from.Pointer, &found), what);
        return new(found);
    }

    private static int Number(Com from, int place, string what)
    {
        var value = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)from[place])(from.Pointer, &value), what);
        return value;
    }

    private static Com ResultOf(Com operation, string what) => Get(operation, 8, what);
    private static int StatusOf(Com result) => Number(result, 7, "Status");

    private static Com BufferWith(byte[] value)
    {
        using var factory = Factory("Windows.Security.Cryptography.CryptographicBuffer", new("320B7E22-3CB0-4CDF-8663-1D28910065EB"));
        nint made = 0;
        fixed (byte* start = value)
            Check(((delegate* unmanaged[Stdcall]<nint, uint, byte*, nint*, int>)factory[9])(factory.Pointer, (uint)value.Length, start, &made), "CreateFromByteArray");
        return new(made);
    }

    /// Into an array that can be wiped. What Windows had of a secret is wiped here.
    private static byte[] BytesOf(Com buffer, bool isSecret = false)
    {
        var length = Number(buffer, 7, "Length");
        using var access = buffer.As(new("905A0FEF-BC53-11DF-8C49-001E4FC686DA"));
        byte* start = null;
        Check(((delegate* unmanaged[Stdcall]<nint, byte**, int>)access[3])(access.Pointer, &start), "Buffer");
        var found = new Span<byte>(start, length);
        var copy = SecretBytes.Copy(found);
        if (isSecret) CryptographicOperations.ZeroMemory(found);
        return copy;
    }

    private static void Check(int result, string what)
    {
        if (result < 0) throw new Ended(HelloOutcome.Unavailable, $"{what}: 0x{result:X8}");
    }

    [DllImport("combase")]
    private static extern int RoGetActivationFactory(nint type, Guid* kind, nint* factory);

    [DllImport("combase", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string text, uint length, nint* made);

    [DllImport("combase")]
    private static extern int WindowsDeleteString(nint text);

    [DllImport("user32", EntryPoint = "FindWindowW", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string kind, string? title);

    [DllImport("user32")]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32")]
    private static extern bool SetForegroundWindow(nint window);
}
