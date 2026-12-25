using System.Text;
using System.Text.Json;
using PassTunnel.App.State;
using PassTunnel.ServiceClient;

namespace PassTunnel.App.Live;

/// Starts `passtunnel-connect.exe signin` (docs/WINDOWS_CONNECT_PROGRAM.md). The checks have another one, so that they run without it.
public interface ISignInPrograms
{
    /// Not on the thread of the window: a virus scanner can hold up the start.
    /// <exception cref="Exception">It is not there or did not start.</exception>
    Task<ISignInProcess> Start();
}

/// One that runs.
public interface ISignInProcess : IDisposable
{
    /// Closing it tells the program to stop.
    Stream Input { get; }
    Stream Output { get; }
    void Kill();
}

/// How a sign-in ended.
/// <param name="Why">`why` of the page, or one of the words of `SignInProgram`. Null: the user is signed in, and there is a session.</param>
/// <param name="PasswordSent">Also when that is not known. So is <paramref name="CodeSent"/>.</param>
public sealed record SignInResult(string? Why, bool PasswordSent, bool CodeSent, AnyConnectSession? Session = null)
{
    /// A server can ask for a code before it asks for the password.
    public bool IsSent => PasswordSent || CodeSent;

    public string? What { get; init; }
    public string? Message { get; init; }
    public string? Problem { get; init; }
    public string? Pin { get; init; }
    public string? Subject { get; init; }
    public string? Issuer { get; init; }
    public string? Host { get; init; }
    public int? Port { get; init; }
    public string? Field { get; init; }
    public string? Detail { get; init; }
    public IReadOnlyList<string> Groups { get; init; } = [];

    /// The server had asked for a code and was still without one.
    public bool IsUnanswered { get; init; }

    /// Why this PC could not answer a question, for example because Windows cannot decrypt the secret.
    public Exception? Error { get; init; }
}

/// The server has asked for a code. Another question is another one of these.
/// <param name="Words">The server's own, or null.</param>
/// <param name="IsClear">It wants a code, as far as the program can tell. Otherwise the password, or the last code, can have been wrong.</param>
public sealed class SignInQuestion(string? words, bool isClear)
{
    public string? Words => words;
    public bool IsClear => isClear;
}

/// What the program is to be told: the password, or the code for a question. In two steps, so that nothing waits between the second one and the writing.
public interface ISignInAnswers
{
    /// Waits for whatever has to be known or decided before: the user, a fresh code, the service.
    /// <param name="question">Null: it is about the password. The program waits only a few seconds for that.</param>
    /// <param name="gone">Nobody needs the answer any more.</param>
    /// <returns>False: there is no answer, which ends the sign-in.</returns>
    Task<bool> Prepare(SignInQuestion? question, CancellationToken gone);

    /// Right before it is written, and only then. So a code in it is as fresh as it can be, and one that was taken has gone out, or may have.
    /// <returns>The password, with a code in the same field the whole of it, or the code. The caller wipes it. Null: it is not good any more, and `Prepare` is
    /// asked once more.</returns>
    byte[]? Take(SignInQuestion? question);

    /// The program had ended before the answer that `Take` gave last could be written. So that one went nowhere, whatever is said of those before it.
    void Lost();

    /// What the server says to the user.
    void Hear(ServerWords words);
}

/// Talks with the program for one sign-in: gives it what it needs, answers its questions and hears how it ended. What it says for its log is not kept.
/// Everything runs on the thread of the caller.
/// <param name="stopped">The user does not want it any more.</param>
public sealed class SignInProgram(ISignInPrograms programs, TimeProvider time, ISignInAnswers answers, Task stopped)
{
    /// Of this class, beside those of the page.
    public const string NotStarted = "not_started", Broken = "broken", WrongVersion = "wrong_version";

    private const int Contract = 1, MaxLine = 128 * 1024, MaxGroups = 64;

    /// The server has 60 s in all, and the question 300 s of its own. Longer than both, for a program that hangs.
    private static readonly TimeSpan ServerLimit = TimeSpan.FromSeconds(90), QuestionLimit = TimeSpan.FromSeconds(320), StopLimit = TimeSpan.FromSeconds(5);

    private readonly byte[] buffer = SecretBytes.New(MaxLine + 1);
    private int length;
    private ISignInProcess process = null!;
    private bool isStarted, isTold, isAnswered, isClosed;

    /// The one that has no answer yet. `isOpen` is still true when the answer could not be written: then the program was gone before it came.
    private SignInQuestion? question;
    private bool isOpen;

    public async Task<SignInResult> Run(SignInTarget target)
    {
        // A line break in one of them would begin a line of its own.
        if (Wrong(target) is { } field) return new("bad_input", false, false) { Field = field };
        try { process = await programs.Start(); }
        catch (Exception) { return new(NotStarted, false, false); }
        try { return await Talk(target); }
        finally
        {
            SecretBytes.Wipe(buffer);
            Close();
            process.Dispose();
        }
    }

    private static string? Wrong(SignInTarget target)
    {
        foreach (var (name, value) in new[] { ("host", target.Host), ("user_group", target.UserGroup), ("group", target.Group), ("username", target.UserName), ("pin", target.Pin) })
            if (value.Any(char.IsControl)) return name;
        return null;
    }

    private static bool IsLine(byte[] secret) => secret.Length > 0 && !Array.Exists(secret, letter => letter is < 32 or 127);

    private async Task<SignInResult> Talk(SignInTarget target)
    {
        SignInResult? result = null;
        Exception? error = null;
        using var gone = new CancellationTokenSource();
        Task<bool>? preparing = null;
        var reading = ReadLine();
        while (true)
        {
            using var waited = new CancellationTokenSource();
            var limit = isClosed || result != null ? StopLimit : question != null ? QuestionLimit : ServerLimit;
            var tooLong = Task.Delay(limit, time, waited.Token);
            var waits = new List<Task> { reading, tooLong };
            if (preparing != null) waits.Add(preparing);
            if (!isClosed) waits.Add(stopped);
            var first = await Task.WhenAny(waits);
            waited.Cancel();
            // What the program says comes first: it can have ended while the user typed.
            if (reading.IsCompleted)
            {
                if (await reading is not { } count) break;
                try { result = Take(buffer.AsSpan(0, count), result); }
                catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { /* Not a line of the page. */ }
                Drop(count);
                reading = ReadLine();
                if (result != null)
                {
                    gone.Cancel();
                    if (!isTold) Close();
                }
                // The user can have given up while it started.
                else if (isStarted && !isTold && stopped.IsCompleted) Close();
                else if (preparing == null && !isClosed && (isStarted && !isTold || question != null)) preparing = answers.Prepare(question, gone.Token);
            }
            else if (first == tooLong)
            {
                process.Kill();
                break;
            }
            else if (preparing is { IsCompleted: true })
            {
                var (isReady, taken) = (false, (byte[]?)null);
                // What is wrong with it, for example that no secret can be read, comes out below.
                try
                {
                    isReady = await preparing && result == null && !isClosed && !stopped.IsCompleted;
                    if (isReady) taken = answers.Take(question);
                }
                catch (Exception e) when (e is not OperationCanceledException) { (error, isReady) = (e, false); }
                catch (OperationCanceledException) { /* As without an answer. */ }
                preparing = null;
                if (!isReady) Close();
                else if (taken == null) preparing = answers.Prepare(question, gone.Token);
                else
                {
                    try { result = await Tell(target, taken); }
                    finally { SecretBytes.Wipe(taken); }
                }
            }
            else Close();
        }
        gone.Cancel();
        if (preparing != null) _ = Forget(preparing);
        // It ended without a word: nobody knows what the server has.
        return (result ?? new(Broken, isTold, isAnswered)) with { Error = error };
    }

    /// One that nobody waits for any more.
    private static async Task Forget(Task preparing)
    {
        try { await preparing; }
        catch (Exception) { /* It was told to stop. */ }
    }

    private void Close()
    {
        if (isClosed) return;
        isClosed = true;
        try { process.Input.Dispose(); }
        catch (IOException) { /* The program has ended. */ }
    }

    // MARK: what the program is told

    /// <param name="taken">The password, or the code for `question`.</param>
    /// <returns>How it ended, if it cannot be told.</returns>
    private async Task<SignInResult?> Tell(SignInTarget target, byte[] taken)
    {
        using var lines = new SecretLines();
        if (!IsLine(taken))
        {
            Close();
            return new("bad_input", isTold, isAnswered) { Field = isTold ? "code" : "password" };
        }
        if (!isTold)
        {
            isTold = true;
            // An empty pin is left out, and then Windows decides whether the server is trusted.
            lines.Add("protocol", "anyconnect").Add("host", target.Host).Add("port", $"{target.Port}").Add("user_group", target.UserGroup).Add("group", target.Group)
                .Add("username", target.UserName).Add("password", taken).Add("pin", target.Pin).End();
            await Write(lines.Written);
            return null;
        }
        question = null;
        if (await Write(lines.Add("code", taken).Written)) (isAnswered, isOpen) = (true, false);
        else answers.Lost();
        return null;
    }

    private async Task<bool> Write(ReadOnlyMemory<byte> lines)
    {
        try
        {
            await process.Input.WriteAsync(lines);
            await process.Input.FlushAsync();
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { return false; /* The program has ended. Its last words say why. */ }
    }

    // MARK: what it says

    /// How many bytes at the start of `buffer` are the next line, without its end. Null when there is no more.
    private async Task<int?> ReadLine()
    {
        var searched = 0;
        while (true)
        {
            if (buffer.AsSpan(searched, length - searched).IndexOf((byte)'\n') is >= 0 and var end) return searched + end;
            searched = length;
            if (length == buffer.Length)
            {
                process.Kill();
                return null;
            }
            int count;
            try { count = await process.Output.ReadAsync(buffer.AsMemory(length)); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { return null; }
            if (count == 0) return null;
            length += count;
        }
    }

    private void Drop(int count)
    {
        var rest = buffer.AsSpan(count + 1, length - count - 1);
        rest.CopyTo(buffer);
        buffer.AsSpan(rest.Length, length - rest.Length).Clear();
        length = rest.Length;
    }

    private SignInResult? Take(ReadOnlySpan<byte> line, SignInResult? result)
    {
        var reader = new Utf8JsonReader(line);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return result;
        var fields = new Dictionary<string, JsonElement>();
        byte[]? cookie = null;
        try
        {
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString()!;
                // It can have anything in it, so nobody even reads it.
                if (name == "log") return result;
                reader.Read();
                if (name == "cookie" && reader.TokenType == JsonTokenType.String) cookie = Pinned.ReadString(ref reader);
                else fields[name] = JsonElement.ParseValue(ref reader);
            }
            // Only the first end counts.
            if (result != null) return result;
            string? Text(string name) => fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            int? Number(string name) => fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;
            // Anything but a clear no is a yes.
            bool Is(string name) => !fields.TryGetValue(name, out var value) || value.ValueKind != JsonValueKind.False;
            switch (Text("event"))
            {
                case "started" when Number("contract") == Contract: isStarted = true; return null;
                case "started": return new(WrongVersion, isTold, isAnswered);
                case "message" when Text("text") is { Length: > 0 } text:
                    answers.Hear(new(Text("kind") switch { "banner" => ServerWordsKind.Banner, "error" => ServerWordsKind.Error, _ => ServerWordsKind.Notice }, text));
                    return null;
                // From one that has not said who it is, or was told nothing, or is to stop, it is no question and no session.
                case "question" when !isTold || isClosed: return null;
                case "question" when Text("what") != "code": Close(); return null;
                case "question":
                    question ??= new(Text("message"), Is("clear"));
                    isOpen = true;
                    return null;
                case "signed_in" when isTold && cookie != null && Text("host") is { } host && Number("port") is { } port && Text("address") is { } address && Text("pin") is { } pin:
                    var session = new AnyConnectSession(host, port, address, pin, cookie);
                    cookie = null;
                    return new(null, true, isAnswered, session);
                case "ended":
                    var isCodeSent = isAnswered && Is("code_sent");
                    return new(Text("why") ?? Broken, isTold && Is("password_sent"), isCodeSent)
                    {
                        What = Text("what"), Message = Text("message"), Problem = Text("problem"), Pin = Text("pin"), Subject = Text("subject"), Issuer = Text("issuer"),
                        Host = Text("host"), Port = Number("port"), Field = Text("field"), Detail = Text("detail"), IsUnanswered = isOpen || isAnswered && !isCodeSent,
                        Groups = fields.TryGetValue("groups", out var groups) && groups.ValueKind == JsonValueKind.Array
                            ? [.. groups.EnumerateArray().Where(group => group.ValueKind == JsonValueKind.String).Select(group => group.GetString()!).Where(group => group.Length > 0).Distinct().Take(MaxGroups)] : []
                    };
                default: return null;
            }
        }
        finally { SecretBytes.Wipe(cookie); }
    }
}

/// Lines `name=value` with secrets, in memory that can be wiped.
internal sealed class SecretLines : IDisposable
{
    private byte[] buffer = SecretBytes.New(16 * 1024);
    private int length;

    public ReadOnlyMemory<byte> Written => buffer.AsMemory(0, length);

    /// An empty one is left out.
    public SecretLines Add(string name, ReadOnlySpan<byte> value) => value.Length == 0 ? this : Raw(Encoding.ASCII.GetBytes(name + "=")).Raw(value).Raw("\n"u8);
    public SecretLines Add(string name, string value) => Add(name, Encoding.UTF8.GetBytes(value));
    public SecretLines End() => Raw("\n"u8);

    private SecretLines Raw(ReadOnlySpan<byte> value)
    {
        if (length + value.Length > buffer.Length)
        {
            var larger = SecretBytes.New(Math.Max(buffer.Length * 2, length + value.Length));
            buffer.AsSpan(0, length).CopyTo(larger);
            SecretBytes.Wipe(buffer);
            buffer = larger;
        }
        value.CopyTo(buffer.AsSpan(length));
        length += value.Length;
        return this;
    }

    public void Dispose()
    {
        SecretBytes.Wipe(buffer);
        length = 0;
    }
}
