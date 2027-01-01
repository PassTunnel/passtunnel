using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// Profiles that Windows Hello protects.
internal static class HelloChecks
{
    public static IReadOnlyList<(string Name, Action Check)> All { get; } =
    [
        ("hello: what is saved can only be decrypted with a signature", File),
        ("hello: the signature has to be the same each time", Proof),
        ("hello: another configuration, place or profile decrypts nothing", Bound),
        ("hello: a file that was made weaker by hand is damaged", Weaker),
        ("hello: only what changes a secret asks", Plans),
        ("hello: a lost key is replaced only together with all secrets", Lost),
        ("hello: an answer about what was changed meanwhile does nothing", Meanwhile),
        ("hello: a cancelled, missing or late answer changes nothing", Refused),
        ("hello: an account", Account),
        ("hello: a configuration that the library does not take is not saved", OnlyConfigurations),
        ("hello: after the limit or a cancel no answer of Windows counts", Late)
    ];

    private const string Name = "profiles/work.json";

    /// The store alone, without an app.
    private sealed class Safe
    {
        private readonly Secrets secrets = new();
        public FakeFiles Files { get; } = new();
        public FakeProtector Protector { get; } = new();
        public FakeHello Hello { get; } = new();
        public ProfileStore Store { get; }
        public Confirmation Confirmation { get; }

        public Safe()
        {
            Store = new(Files, Protector, World.Library);
            Confirmation = new(Hello, Store);
        }

        public StoredProfile Now
        {
            get
            {
                Store.Load();
                return Store.All.Single();
            }
        }

        public StoredProfile Add(string? secret = Secret)
        {
            using var report = World.Library.Review(Encoding.UTF8.GetBytes(Profile), null);
            return Store.Add(new() { Name = "Work", UserName = "alice", Report = report, FileName = "Work.ovpn", Password = Password, CodeKey = secret == null ? null : World.Library.ReadSecret(secret) });
        }

        public StoredProfile Change(ProfileChange change) => Confirmation.Change(Now, change, default).GetAwaiter().GetResult();
        public OpenedSecrets Open() => Confirmation.Open(Now, default).GetAwaiter().GetResult();

        public StoredProfile Protect()
        {
            Add();
            var made = Change(new() { Protects = true });
            Hello.Asked.Clear();
            return made;
        }

        public JsonObject File
        {
            get => JsonNode.Parse(Files.Contents[Name])!.AsObject();
            set => Files.Contents[Name] = Encoding.UTF8.GetBytes(value.ToJsonString());
        }

        public void Edit(Action<JsonObject> edit)
        {
            var file = File;
            edit(file);
            File = file;
        }

        /// Nothing that was decrypted or signed is left in the memory.
        public void IsWiped() => secrets.AreWiped("the store");
    }

    private static string Text(byte[]? bytes) => Encoding.UTF8.GetString(bytes!);

    private static Refusal? Why(Action action)
    {
        try { action(); }
        catch (NotConfirmed e) { return e.Why; }
        return null;
    }

    private static void HasBoth(Safe safe, string password = Password, string secret = Secret)
    {
        using var opened = safe.Open();
        Same(password, Text(opened.Password), "the password");
        using var key = World.Library.ReadSecret(secret);
        Same(Text(key.Hex), Text(opened.CodeSecret), "the code secret");
    }

    private static void File()
    {
        var safe = new Safe();
        var plain = safe.Add();
        var before = safe.File;
        Same(1, (int)before["version"]!, "the version of one that is not protected");
        That(!before.ContainsKey("protected") && (string?)before["profile"]!["require_auth"] is null or "off", "a profile that is not protected has something new");
        That(safe.Hello.Asked.Count == 0, "asked for nothing");

        var made = safe.Change(new() { Protects = true });
        Same("make,sign,sign", string.Join(',', safe.Hello.Asked), "the questions");
        var file = safe.File;
        Same(3, (int)file["version"]!, "the version");
        Same("always", (string?)file["profile"]!["require_auth"], "the setting");
        That(made.IsProtected && made.HasCodes && made.SignsIn && made.Mark == plain.Mark, "it is not what it was before");
        Same((string?)before["config"], (string?)file["config"], "the configuration");
        using var codeKey = World.Library.ReadSecret(Secret);
        foreach (var (key, purpose) in new[] { ("password", "password"), ("code_secret", "code secret") })
        {
            // It is there when Windows alone encrypts it, so the look below would find it.
            var plainly = safe.Protector.Unprotect(Convert.FromBase64String((string)before[key]!), purpose);
            That(plainly.AsSpan().SequenceEqual(key == "password" ? Encoding.UTF8.GetBytes(Password) : codeKey.Hex), $"{key} is something else");
            SecretBytes.Wipe(plainly);
            var data = Convert.FromBase64String((string)file[key]!);
            var isRefused = false;
            try { safe.Protector.Unprotect(data, purpose); }
            catch (CryptographicException) { isRefused = true; }
            That(isRefused, $"{key} is encrypted as before");
            // What a program of the same user gets without the question.
            var inner = safe.Protector.Unprotect(data, "protected " + purpose);
            That(inner.AsSpan().IndexOf(key == "password" ? Encoding.UTF8.GetBytes(Password) : codeKey.Hex) < 0, $"{key} is there without the question");
            SecretBytes.Wipe(inner);
        }
        That(safe.Store.CanReadSecrets(safe.Now), "it seems to be lost");
        safe.Hello.Asked.Clear();
        HasBoth(safe);
        Same("sign", string.Join(',', safe.Hello.Asked), "the questions to open it");
        Same(null, Why(() => safe.Change(new() { Protects = false })), "turning it off");
        Same(2, safe.Hello.Asked.Count, "the questions to open it and to turn it off");
        file = safe.File;
        That((int)file["version"]! == 1 && !file.ContainsKey("protected") && (string?)file["profile"]!["require_auth"] is null or "off", "it is still protected");
        HasBoth(safe);
        Same(2, safe.Hello.Asked.Count, "the questions of one that is not protected");
        safe.IsWiped();

        // One of a version before marks. What it gets says that it came later, so that whoever has read it before knows it again.
        safe.Edit(old => old.Remove("mark"));
        var old = safe.Now;
        That(safe.Change(new() { Protects = true }).Mark is { Length: > 32 } mark && old.IsStill(mark), "it has no mark, or is another one");
        That(!old.IsStill(plain.Mark) && !plain.IsStill(null) && !plain.IsStill(safe.Now.Mark), "every mark is the same one");
        HasBoth(safe);
    }

    private static void Proof()
    {
        var safe = new Safe();
        safe.Add();
        var before = safe.Files.Contents[Name];
        void Stays(Refusal why, string what)
        {
            Same(why, Why(() => safe.Change(new() { Protects = true })), what);
            That(before.AsSpan().SequenceEqual(safe.Files.Contents[Name]), $"{what}: the file was changed");
            safe.IsWiped();
        }
        safe.Hello.Padding = RSASignaturePadding.Pss;
        Stays(Refusal.Unusable, "a signature that is another one each time");
        safe.Hello.Padding = RSASignaturePadding.Pkcs1;
        // Another key answers the second time.
        var asked = 0;
        safe.Hello.Answering = () => { if (++asked == 1) safe.Hello.Replace(); };
        Stays(Refusal.Unusable, "another key");
        safe.Hello.Answering = safe.Hello.Lose;
        Stays(Refusal.Unusable, "a key that does not stay");
        safe.Hello.Answering = null;
        foreach (var cancelled in new[] { 1, 2, 3 })
        {
            safe.Hello.Lose();
            var question = 0;
            safe.Hello.Answers = () => Task.FromResult(++question == cancelled ? HelloOutcome.Cancelled : HelloOutcome.Confirmed);
            Stays(Refusal.Cancelled, $"cancelled at question {cancelled}");
        }
        // Protected already, and the signature is another kind now: nothing is decrypted, and nothing is called lost.
        safe.Hello.Answers = () => Task.FromResult(HelloOutcome.Confirmed);
        safe.Change(new() { Protects = true });
        safe.Hello.Padding = RSASignaturePadding.Pss;
        Same(Refusal.Unusable, Why(() => safe.Open()), "another kind of signature");
    }

    private static void Bound()
    {
        var safe = new Safe();
        safe.Protect();
        var good = safe.File.ToJsonString();
        void Fails(Action<JsonObject> edit, Refusal why, string what)
        {
            safe.File = JsonNode.Parse(good)!.AsObject();
            safe.Edit(edit);
            Same(why, Why(() => safe.Open()), what);
        }
        // The server of somebody else, encrypted for this user as any program of theirs can.
        Fails(file => file["config"] = Convert.ToBase64String(safe.Protector.Protect(Encoding.UTF8.GetBytes(Profile.Replace("vpn.example.com", "vpn.example.net")), "configuration")),
            Refusal.Altered, "another configuration");
        Fails(file => file["mark"] = new string('a', 32), Refusal.Altered, "another profile");
        Fails(file => file["protected"]!["challenge"] = Convert.ToBase64String(new byte[32]), Refusal.Altered, "another challenge");
        Fails(file => file["protected"]!["key"] = Convert.ToBase64String(new byte[32]), Refusal.KeyLost, "another key");
        // Also with the outer layer of the other place, which any program of this user can make.
        Fails(file =>
        {
            byte[] Inner(string key, string purpose) => safe.Protector.Unprotect(Convert.FromBase64String((string)file[key]!), "protected " + purpose);
            var (password, secret) = (Inner("password", "password"), Inner("code_secret", "code secret"));
            file["password"] = Convert.ToBase64String(safe.Protector.Protect(secret, "protected password"));
            file["code_secret"] = Convert.ToBase64String(safe.Protector.Protect(password, "protected code secret"));
        }, Refusal.Altered, "password and code secret swapped");
        Fails(file => file["password"] = Convert.ToBase64String(safe.Protector.Protect([1, 2, 3], "protected password")), Refusal.Altered, "too short");

        // Nor is anything new encrypted for the server of somebody else.
        void Replaces(ProfileChange change, Refusal? why, string what)
        {
            safe.File = JsonNode.Parse(good)!.AsObject();
            safe.Edit(file => file["config"] = Convert.ToBase64String(safe.Protector.Protect(Encoding.UTF8.GetBytes(Profile.Replace("vpn.example.com", "vpn.example.net")), "configuration")));
            Same(why, Why(() => safe.Change(change)), what);
        }
        Replaces(new() { Password = "another" }, Refusal.Altered, "a new password alone");
        Replaces(new() { Password = "another", CodeKey = World.Library.ReadSecret(Secret) }, Refusal.Altered, "all secrets, with the configuration that somebody else has changed");
        using var report = World.Library.Review(Encoding.UTF8.GetBytes(Profile), null);
        Replaces(new() { Report = report, FileName = "Work.ovpn", Password = "another" }, Refusal.Altered, "one secret that stays");
        Replaces(new() { Report = report, FileName = "Work.ovpn", Password = "another", CodeKey = World.Library.ReadSecret(Secret) }, null, "all anew");
        HasBoth(safe, "another");

        // Simply swapped, Windows refuses them before anybody is asked.
        safe.File = JsonNode.Parse(good)!.AsObject();
        safe.Edit(file => (file["password"], file["code_secret"]) = (file["code_secret"]!.DeepClone(), file["password"]!.DeepClone()));
        That(!safe.Store.CanReadSecrets(safe.Now), "swapped ones can be read");

        // What does not say where the password goes may change.
        safe.File = JsonNode.Parse(good)!.AsObject();
        safe.Hello.Asked.Clear();
        safe.Edit(file => file["profile"]!["username"] = "bob");
        HasBoth(safe);
        // Turned off by hand, it asks nevertheless.
        safe.Edit(file => file["profile"]!["require_auth"] = "off");
        HasBoth(safe);
        Same(2, safe.Hello.Asked.Count, "the questions");
    }

    private static void Weaker()
    {
        var safe = new Safe();
        safe.Protect();
        var good = safe.File.ToJsonString();
        void IsDamaged(Action<JsonObject> edit, string what)
        {
            var store = new ProfileStore(safe.Files, safe.Protector, World.Library);
            safe.File = JsonNode.Parse(good)!.AsObject();
            safe.Edit(edit);
            store.Load();
            Same("work.json", string.Join(',', store.Damaged), what);
        }
        string Plain(string text, string purpose) => Convert.ToBase64String(safe.Protector.Protect(Encoding.UTF8.GetBytes(text), purpose));
        IsDamaged(file => file["password"] = Plain("another", "password"), "a password that only Windows encrypts");
        IsDamaged(file => file["code_secret"] = Plain("3132", "code secret"), "a code secret that only Windows encrypts");
        IsDamaged(file => file.Remove("protected"), "without what protects it");
        IsDamaged(file => file["version"] = 1, "with the version of one that is not protected");
        IsDamaged(file => file["protected"]!["format"] = 2, "a format of a later version");
        IsDamaged(file => file["protected"]!["challenge"] = "AAAA", "a short challenge");
        IsDamaged(file => file.Remove("mark"), "without a mark");
        IsDamaged(file => (file["password"], file["code_secret"], file["profile"]!["otp_mode"]) = (null, null, "none"), "without a secret");

        // `protected` and the version gone: what is there cannot be decrypted, and nothing is sent.
        safe.File = JsonNode.Parse(good)!.AsObject();
        safe.Edit(file =>
        {
            file.Remove("protected");
            file["version"] = 1;
        });
        That(!safe.Store.CanReadSecrets(safe.Now), "it can be read without Windows Hello");
    }

    private static void Plans()
    {
        var safe = new Safe();
        safe.Protect();
        void Asks(int questions, ProfileChange change, string what)
        {
            safe.Hello.Asked.Clear();
            safe.Change(change);
            Same(questions, safe.Hello.Asked.Count, $"the questions: {what}");
            That(safe.Now.IsProtected, $"{what}: not protected any more");
            safe.IsWiped();
        }
        Asks(0, new() { Name = "Office", UserName = "bob", Format = CodeFormat.Prepend, Reconnects = true }, "settings");
        Asks(0, new() { Protects = true }, "nothing new");
        Asks(1, new() { Password = "another" }, "the password");
        HasBoth(safe, "another");
        const string other = "GEZDGNBVGY3TQOJQ";
        Asks(1, new() { CodeKey = World.Library.ReadSecret(other) }, "the code secret");
        HasBoth(safe, "another", other);
        using var report = World.Library.Review(Encoding.UTF8.GetBytes(Profile.Replace("1194", "1195")), null);
        Asks(1, new() { Report = report, FileName = "Other.ovpn" }, "the configuration");
        HasBoth(safe, "another", other);
        Asks(1, new() { RemovesCode = true }, "no code any more");
        using (var opened = safe.Open()) That(opened is { CodeSecret: null, Password: not null }, "the wrong one was removed");
        // Without the last one the protection ends, so that asks as well. Also when the store alone is asked.
        var good = safe.Files.Contents[Name];
        foreach (var outcome in new[] { HelloOutcome.Cancelled, HelloOutcome.Unavailable })
        {
            safe.Hello.Answers = () => Task.FromResult(outcome);
            That(Why(() => safe.Change(new() { AsksPassword = true })) != null && good.AsSpan().SequenceEqual(safe.Files.Contents[Name]), $"the last one is gone: {outcome}");
        }
        Same(Refusal.Changed, Why(() => safe.Store.Change(safe.Now, new ProfileChange { AsksPassword = true })), "without a question");
        safe.Hello.Answers = () => Task.FromResult(HelloOutcome.Confirmed);
        safe.Hello.Asked.Clear();
        safe.Change(new() { AsksPassword = true });
        That(safe.Hello.Asked.Count == 1 && safe.Now is { IsProtected: false, AsksPassword: true, Password: null }, "still protected, without a secret");
        Same(2, (int)safe.File["version"]!, "the version");
        safe.IsWiped();
        safe.Hello.Asked.Clear();
        var isRefused = false;
        try { safe.Change(new() { Protects = true }); }
        catch (RefusedInput) { isRefused = true; }
        That(isRefused && safe.Hello.Asked.Count == 0, "protected, with nothing saved");
    }

    private static void Lost()
    {
        foreach (var lose in new Action<FakeHello>[] { hello => hello.Lose(), hello => hello.Replace() })
        {
            var safe = new Safe();
            safe.Protect();
            var (before, old) = (safe.Files.Contents[Name], safe.Now.Protection!);
            lose(safe.Hello);
            void Refuses(ProfileChange change, string what)
            {
                Same(Refusal.KeyLost, Why(() => safe.Change(change)), what);
                That(before.AsSpan().SequenceEqual(safe.Files.Contents[Name]), $"{what}: the file was changed");
            }
            Same(Refusal.KeyLost, Why(() => safe.Open()), "opening it");
            Refuses(new() { Password = "another" }, "the password alone");
            Refuses(new() { CodeKey = World.Library.ReadSecret(Secret) }, "the code secret alone");
            Refuses(new() { Protects = false }, "turning it off");
            Refuses(new() { Protects = false, Password = "another" }, "turning it off with a new password alone");
            safe.Hello.Answers = () => Task.FromResult(HelloOutcome.Unavailable);
            That(Why(() => safe.Change(new() { Password = "another", CodeKey = World.Library.ReadSecret(Secret) })) is Refusal.Unavailable, "no answer, and saved");
            safe.Hello.Answers = () => Task.FromResult(HelloOutcome.Confirmed);

            safe.Change(new() { Password = "another", CodeKey = World.Library.ReadSecret(Secret) });
            That(!safe.Now.Protection!.Challenge.AsSpan().SequenceEqual(old.Challenge) && !safe.Now.Protection!.KeyHash.AsSpan().SequenceEqual(old.KeyHash), "the old key or challenge");
            HasBoth(safe, "another");
            safe.IsWiped();

            // One that the user wants to be asked for needs no key any more, and the other one is new.
            lose(safe.Hello);
            safe.Change(new() { Password = "third", RemovesCode = true });
            using (var opened = safe.Open()) Same("third", Text(opened.Password), "the password");
            lose(safe.Hello);
            safe.Change(new() { Password = "fourth", Protects = false });
            That(!safe.Now.IsProtected, "still protected");
            Same("fourth", Text(safe.Store.Password(safe.Now)), "the password");

            // Nothing that is saved stays, and nobody could use it anyway.
            safe = new();
            safe.Protect();
            lose(safe.Hello);
            safe.Change(new() { AsksPassword = true, AsksCode = true });
            That(safe.Now is { IsProtected: false, Password: null, CodeSecret: null }, "without secrets and a key, and still protected");
            safe.IsWiped();

            // A file that signs in with its certificate alone.
            safe = new();
            safe.Protect();
            using var report = World.Library.Review(Encoding.UTF8.GetBytes(Profile.Replace("auth-user-pass\n", "")), null);
            before = safe.Files.Contents[Name];
            safe.Hello.Answers = () => Task.FromResult(HelloOutcome.Cancelled);
            Same(Refusal.Cancelled, Why(() => safe.Change(new() { Report = report, FileName = "Other.ovpn" })), "a configuration without a sign-in");
            That(before.AsSpan().SequenceEqual(safe.Files.Contents[Name]), "it was saved without a yes");
            safe.Hello.Answers = () => Task.FromResult(HelloOutcome.Confirmed);
            lose(safe.Hello);
            safe.Change(new() { Report = report, FileName = "Other.ovpn" });
            That(safe.Now is { IsProtected: false, SignsIn: false }, "still protected, without a sign-in");
        }
    }

    private static void Meanwhile()
    {
        foreach (var isDeleted in new[] { false, true })
        {
            var safe = new Safe();
            safe.Protect();
            safe.Hello.Answering = () =>
            {
                if (isDeleted) safe.Files.Contents.Remove(Name);
                // One byte is enough.
                else safe.Files.Contents[Name] = [.. safe.Files.Contents[Name], (byte)' '];
            };
            Same(Refusal.Changed, Why(() => safe.Open()), $"opening it, deleted: {isDeleted}");
            if (isDeleted) safe = Again();
            var before = safe.Files.Contents[Name];
            Same(Refusal.Changed, Why(() => safe.Change(new() { Password = "another" })), $"a new password, deleted: {isDeleted}");
            That(safe.Files.Contents.TryGetValue(Name, out var now) ? now.Length == before.Length + 1 : isDeleted, "it was written over");
            safe.IsWiped();

            Safe Again()
            {
                var another = new Safe();
                another.Protect();
                another.Hello.Answering = () => another.Files.Contents.Remove(Name);
                return another;
            }
        }

        // Turned on by the command line since the window has read it: a password without a question would not be protected.
        var other = new Safe();
        var read = other.Add();
        other.Change(new() { Protects = true });
        var protectedNow = other.Files.Contents[Name];
        Same(Refusal.Changed, Why(() => other.Confirmation.Change(read, new() { Password = "another" }, default).GetAwaiter().GetResult()), "a password for what was not protected");
        That(protectedNow.AsSpan().SequenceEqual(other.Files.Contents[Name]), "it was written over");
        other.Confirmation.Change(read, new() { Name = "Office" }, default).GetAwaiter().GetResult();
        HasBoth(other);
    }

    private static void Refused()
    {
        var safe = new Safe();
        safe.Protect();
        var before = safe.Files.Contents[Name];
        foreach (var (outcome, why) in new[] { (HelloOutcome.Cancelled, Refusal.Cancelled), (HelloOutcome.Unavailable, Refusal.Unavailable) })
        {
            safe.Hello.Answers = () => Task.FromResult(outcome);
            Same(why, Why(() => safe.Open()), $"opening, {outcome}");
            Same(why, Why(() => safe.Change(new() { Password = "another" })), $"a new password, {outcome}");
            // Also with all that is needed if the key were lost: it is not.
            Same(why, Why(() => safe.Change(new() { Password = "another", RemovesCode = true })), $"all anew, {outcome}");
            Same(why, Why(() => safe.Change(new() { Protects = false })), $"turning it off, {outcome}");
        }
        var loop = new Loop();
        SynchronizationContext.SetSynchronizationContext(loop);
        var answer = new TaskCompletionSource<HelloOutcome>();
        safe.Hello.Answers = () => answer.Task;
        using var cancel = new CancellationTokenSource();
        var saving = safe.Confirmation.Change(safe.Now, new() { Password = "another" }, cancel.Token);
        loop.Settle();
        That(!saving.IsCompleted && !safe.Files.IsHeld, "it does not wait, or holds the files meanwhile");
        cancel.Cancel();
        loop.Until(() => saving.IsCompleted, "the end of the wait");
        answer.SetResult(HelloOutcome.Confirmed);
        loop.Settle();
        Same(Refusal.Cancelled, (saving.Exception?.InnerException as NotConfirmed)?.Why, "nobody waits any more");
        loop.Until(() => safe.Hello.GivenOut.All(bytes => bytes.All(one => one == 0)), "the late signature to be wiped");
        That(before.AsSpan().SequenceEqual(safe.Files.Contents[Name]), "it was written over");
    }

    private static void OnlyConfigurations()
    {
        var safe = new Safe();
        safe.Protect();
        var before = safe.Files.Contents[Name];
        foreach (var wrong in new[] { new byte[200], "client\n"u8.ToArray(), [] })
        {
            using var report = World.Library.Review(Encoding.UTF8.GetBytes(Profile), null);
            var isRefused = false;
            try { safe.Change(new() { Report = report with { Stored = wrong }, FileName = "Work.ovpn" }); }
            catch (Exception e) when (e is RefusedInput or CoreInterface.CoreException) { isRefused = true; }
            That(isRefused && before.AsSpan().SequenceEqual(safe.Files.Contents[Name]), $"saved: {wrong.Length} bytes");
        }
        HasBoth(safe);
        safe.IsWiped();
    }

    /// `Windows.WindowsHello.Next`, which needs no Windows.
    private static void Late()
    {
        const int started = 0, completed = 1, canceled = 2, error = 3;
        var limit = TimeSpan.FromMinutes(3);
        WindowsHello.Step Next(int status, double now, double? calledOff = null, bool isCancelled = false) =>
            WindowsHello.Next(status, TimeSpan.FromSeconds(now), limit, calledOff is { } since ? TimeSpan.FromSeconds(since) : null, isCancelled);
        Same(WindowsHello.Step.Wait, Next(started, 100), "it waits");
        Same(WindowsHello.Step.Take, Next(completed, 100), "an answer");
        foreach (var status in new[] { canceled, error }) Same(WindowsHello.Step.Fail, Next(status, 100), $"state {status}");
        // Too late, or nobody wants to know: the question is closed, and its end is waited for.
        Same(WindowsHello.Step.CallOff, Next(started, 181), "the limit");
        Same(WindowsHello.Step.CallOff, Next(started, 100, isCancelled: true), "cancelled");
        Same(WindowsHello.Step.Wait, Next(started, 182, 181), "it closes");
        Same(WindowsHello.Step.GiveUp, Next(started, 185, 181), "it does not close");
        foreach (var status in new[] { completed, canceled, error })
        {
            Same(WindowsHello.Step.GiveUp, Next(status, 182, 181), $"state {status} after it was called off");
            Same(WindowsHello.Step.GiveUp, Next(status, 181), $"state {status} after the limit");
            Same(WindowsHello.Step.GiveUp, Next(status, 100, isCancelled: true), $"state {status} after a cancel");
        }
    }

    private static void Account()
    {
        var safe = new Safe();
        safe.Store.Add(new() { IsAccount = true, Name = "Work", UserName = "alice", Password = Password, CodeKey = World.Library.ReadSecret(Secret) });
        safe.Change(new() { Protects = true });
        That(safe.Now is { IsAccount: true, IsProtected: true }, "not protected");
        HasBoth(safe);
        safe.Change(new() { RemovesPassword = true });
        using (var opened = safe.Open()) That(opened is { Password: null, CodeSecret: not null }, "the password is still there");
        safe.Change(new() { RemovesCode = true });
        That(!safe.Now.IsProtected, "protected, with nothing saved");
    }
}
