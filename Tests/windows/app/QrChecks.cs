using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using PassTunnel.App.Live;
using PassTunnel.App.State;
using PassTunnel.App.Windows;
using SkiaSharp;
using ZXing;
using ZXing.QrCode;
using ZXing.QrCode.Internal;
using static PassTunnel.App.Checks.World;

namespace PassTunnel.App.Checks;

/// A code secret from a QR code.
internal static class QrChecks
{
    public const string Link = $"otpauth://totp/Acme:alice?secret={Secret}&issuer=Acme&digits=8&period=60&algorithm=SHA256";
    private const string Page = "https://vpn.example.com", Export = "otpauth-migration://offline?data=CjEKCkhlbGxvId6tvu8SGEV4YW1wbGU";

    public static IReadOnlyList<(string, Action)> All { get; } =
    [
        ("a QR code in a file is read with its settings", FromFile),
        ("QR code: every format, size, angle and shade that is usual", Usual),
        ("QR code: a bitmap of the clipboard becomes a file", Bitmaps),
        ("QR code: what is in the clipboard is read, a picture before text", Copied),
        ("QR code: the screens are read, and the link is found among others", OnScreen),
        ("QR code: what cannot be used is said", Refused),
        ("QR code: a picture that is too large is not opened", TooLarge),
        ("QR code: a made-up picture does not keep the app busy", Hostile),
        ("QR code: damaged files are survived", Damaged),
        ("QR code: nothing is kept", NothingKept),
        ("QR code: what the user does meanwhile counts", Meanwhile),
        ("QR code: an account takes one as a profile does", InAccount),
        ("QR code: a code that is asked each time ends the search", AskedMeanwhile),
        ("QR code: a file that is never read does not keep the form busy", NeverRead),
        ("QR code: a slow clipboard does not hold up the window", SlowClipboard),
        ("QR code: one picture at a time, and none for nobody", OneAtATime),
        ("QR code: a search ends when it is stopped", Stopped),
        ("QR code: a file that breaks off is not kept", BreaksOff),
        ("QR code: the app's windows come back when Windows does not answer", WindowsComeBack),
        ("QR code: the first screens are not kept when another one fails", OtherScreenFails)
    ];

    // MARK: pictures

    /// <param name="module">Pixels of one small square.</param>
    public static SKBitmap Draw(string text, int module = 5, int margin = 4, SKColor? dark = null, SKColor? light = null)
    {
        var hints = new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.MARGIN] = 0, [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M, [EncodeHintType.CHARACTER_SET] = "UTF-8",
            [EncodeHintType.DISABLE_ECI] = true
        };
        var code = new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, 0, 0, hints);
        var size = (code.Width + 2 * margin) * module;
        var picture = new SKBitmap(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(picture);
        canvas.Clear(light ?? SKColors.White);
        using var paint = new SKPaint { Color = dark ?? SKColors.Black, IsAntialias = false };
        for (var y = 0; y < code.Height; y++)
            for (var x = 0; x < code.Width; x++)
                if (code[x, y]) canvas.DrawRect((x + margin) * module, (y + margin) * module, module, module, paint);
        return picture;
    }

    private static SKBitmap Canvas(int width, int height, Action<SKCanvas> draw)
    {
        var picture = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(picture);
        canvas.Clear(SKColors.White);
        draw(canvas);
        return picture;
    }

    public static byte[] Encode(SKBitmap picture, SKEncodedImageFormat format = SKEncodedImageFormat.Png, int quality = 90)
    {
        using var data = picture.Encode(format, quality);
        return data.ToArray();
    }

    public static GrayPicture Gray(SKBitmap picture) => GrayPicture.From(picture.GetPixelSpan(), picture.Width, picture.Height, isOpaque: true);

    /// A screen with some text and with codes on it.
    private static SKBitmap Screen(int width, int height, params (SKBitmap Code, int X, int Y)[] codes) => Canvas(width, height, canvas =>
    {
        canvas.Clear(new SKColor(243, 243, 243));
        using var paint = new SKPaint { Color = SKColors.DimGray };
        for (var y = 40; y < height; y += 18)
            for (var x = 20; x < width - 30; x += 9) if ((x * 7 + y * 3) % 5 != 0) canvas.DrawRect(x, y, 2 + x % 5, 9, paint);
        foreach (var (code, x, y) in codes) canvas.DrawBitmap(code, x, y);
    });

    private static PictureProblem? Problem(Func<string> read)
    {
        try { read(); }
        catch (PictureRefused e) { return e.Why; }
        return null;
    }

    private static SecretState Wait(World world, SecretState secret)
    {
        world.Loop.Until(() => !secret.IsReading, "the QR code");
        return secret;
    }

    // MARK: checks

    private static void FromFile()
    {
        var world = new World();
        var review = world.Review();
        (review.UserName, review.Password) = ("alice", Password);
        review.Secret.ReadPicture(Write("code.png", Encode(Draw(Link))));
        That(review.Secret.IsReading && !review.IsComplete, "it can be added without the code that is being read");
        Same(Texts.AddSecretToFinish, review.NextStep, "next step");
        var secret = Wait(world, review.Secret);
        Same((new CodeSettings(8, 60, "sha256"), true), (secret.Settings, secret.ShowsSettings), "settings");
        Same(Code(Start, Link), secret.Code!.Current, "code");
        review.Add.Execute(null);
        world.Restart();
        Same((Code(Start, Link), 60), (world.Find("Work").Code!.Current, world.Find("Work").Codes.Period), "the code of the profile");

        // In the editor, in the place of another one.
        var work = world.Find("Work");
        work.Edit.Execute(null);
        var edit = (EditState)world.App.Dialog!;
        edit.Secret.Remove.Execute(null);
        edit.Secret.ReadPicture(Write("other.png", Encode(Draw($"otpauth://totp/alice?secret={Secret}"))));
        That(!edit.CanSave, "it can be saved without the code that is being read");
        Wait(world, edit.Secret);
        edit.Save.Execute(null);
        Same((Code(Start), new CodeSettings()), (work.Code!.Current, work.Codes), "the new code");
    }

    private static void Usual()
    {
        void Reads(string what, byte[] file, string text = Link)
        {
            try { Same(text, QrCode.Read(file), what); }
            catch (PictureRefused e) { throw new CheckFailed($"{what}: {e.Why}"); }
        }
        var code = Draw(Link);
        Reads("PNG", Encode(code));
        Reads("JPEG", Encode(code, SKEncodedImageFormat.Jpeg, 40));
        Reads("WebP", Encode(code, SKEncodedImageFormat.Webp, 40));
        Reads("without a margin", Encode(Draw(Link, margin: 0)));
        foreach (var module in new[] { 1, 2, 3, 12, 40 }) Reads($"{module} pixels for each square", Encode(Draw(Link, module)));
        Reads("light on dark", Encode(Draw(Link, dark: SKColors.White, light: new SKColor(32, 32, 32))));
        Reads("dark blue on yellow", Encode(Draw(Link, dark: SKColors.DarkBlue, light: SKColors.LightYellow)));
        Reads("on nothing", Encode(Draw(Link, light: SKColors.Transparent)));
        Reads("a long name in Turkish", Encode(Draw($"otpauth://totp/Örnek%20Şirket:ışık?secret={Secret}&issuer=Örnek Şirket")), $"otpauth://totp/Örnek%20Şirket:ışık?secret={Secret}&issuer=Örnek Şirket");
        foreach (var angle in new[] { 7, 45, 90, 180, 262 })
            Reads($"turned by {angle}°", Encode(Canvas(700, 700, canvas =>
            {
                canvas.RotateDegrees(angle, 350, 350);
                canvas.DrawBitmap(code, 350 - code.Width / 2, 350 - code.Height / 2);
            })));
        // A photo of a screen: from the side, not sharp, large.
        Reads("a photo", Encode(Canvas(4032, 3024, canvas =>
        {
            canvas.Clear(new SKColor(190, 185, 170));
            canvas.SetMatrix(new SKMatrix(7, 0.6f, 900, 0.4f, 6.4f, 500, 0.00025f, 0.0001f, 1));
            using var paint = new SKPaint { ImageFilter = SKImageFilter.CreateBlur(1.2f, 1.2f) };
            canvas.DrawBitmap(code, 0, 0, paint);
        }), SKEncodedImageFormat.Jpeg, 60));
    }

    /// As in the clipboard, from below to above.
    public static byte[] Bitmap(SKBitmap picture, int header, int bits, int compression = 0)
    {
        var masks = header == 40 && compression == 3 ? 12 : 0;
        var palette = bits == 1 ? 8 : 0;
        var row = (picture.Width * bits + 31) / 32 * 4;
        var bitmap = new byte[header + masks + palette + row * picture.Height];
        BinaryPrimitives.WriteInt32LittleEndian(bitmap, header);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(4), picture.Width);
        BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(8), picture.Height);
        bitmap[12] = 1;
        bitmap[14] = (byte)bits;
        bitmap[16] = (byte)compression;
        if (compression == 3) foreach (var (mask, at) in new[] { (0xFF0000, 40), (0xFF00, 44), (0xFF, 48) }) BinaryPrimitives.WriteInt32LittleEndian(bitmap.AsSpan(at), mask);
        if (palette > 0) bitmap.AsSpan(header + 4, 3).Fill(255);
        for (var y = 0; y < picture.Height; y++)
            for (var x = 0; x < picture.Width; x++)
            {
                var color = picture.GetPixel(x, picture.Height - 1 - y);
                var at = header + masks + palette + y * row;
                if (bits == 1) bitmap[at + x / 8] |= (byte)(color.Red > 127 ? 0x80 >> x % 8 : 0);
                else new[] { color.Blue, color.Green, color.Red }.CopyTo(bitmap, at + x * bits / 8);
            }
        return bitmap;
    }

    private static void Bitmaps()
    {
        var code = Draw(Link, 3);
        foreach (var (header, bits, compression) in new[] { (40, 24, 0), (40, 32, 0), (40, 32, 3), (40, 1, 0), (124, 32, 3), (124, 24, 0) })
        {
            var bitmap = Bitmap(code, header, bits, compression);
            if (header == 124) bitmap[55] = 255; // where the opacity would be, which is 0 everywhere
            var file = BitmapFile.From(bitmap) ?? throw new CheckFailed($"no bitmap: {header}, {bits} bits");
            Same(null, Problem(() => QrCode.Read(file)), $"{header}, {bits} bits, {compression}");
        }
        That(BitmapFile.From(null) == null && BitmapFile.From(new byte[39]) == null && BitmapFile.From(new byte[400]) == null, "what is no bitmap");
        var wrong = Bitmap(code, 40, 32);
        BinaryPrimitives.WriteUInt32LittleEndian(wrong.AsSpan(32), uint.MaxValue);
        That(BitmapFile.From(wrong) == null, "one with 4 billion colors");
    }

    private static void Copied()
    {
        var world = new World();
        var review = world.Review();
        void Paste(string? text, Func<CopiedPicture?> picture)
        {
            if (review.Secret.IsAdded) review.Secret.Remove.Execute(null);
            (world.Clipboard.Text, world.Clipboard.Copied) = (text, picture);
            review.Secret.Use.Execute(null);
            Wait(world, review.Secret);
        }
        CopiedPicture With(string text) => new(null, Encode(Draw(text)));

        Paste(null, () => With(Link));
        Same(60, review.Secret.Settings.Period, "a picture");
        var path = Write("copied.png", Encode(Draw(Link)));
        Paste(path, () => new(path, null));
        Same(60, review.Secret.Settings.Period, "a file, whose name some programs also copy");
        Paste(Secret, () => With(Link));
        Same(60, review.Secret.Settings.Period, "a picture and text");
        // Excel has a picture of the cell, too.
        Paste(Secret, () => new(null, Encode(Screen(300, 60))));
        Same((true, 30), (review.Secret.IsAdded, review.Secret.Settings.Period), "text with a picture of it");
        Paste(Secret, () => throw new PictureRefused(PictureProblem.TooLarge));
        That(review.Secret.IsAdded, "text with a large picture of it");

        Paste("https://vpn.example.com/code.png", () => new(null, Encode(Screen(300, 60))));
        Same((true, Texts.NoCodeInImage), (review.Secret.IsWrong, review.Secret.WrongText), "a picture without a code, and other text");
        Paste(null, () => throw new PictureRefused(PictureProblem.TooLarge));
        Same(Texts.ImageTooLarge, review.Secret.WrongText, "a large picture");
        var says = "";
        review.Secret.PropertyChanged += (_, _) => says = review.Secret.WrongText;
        Paste(" \n", () => null);
        Same((Texts.SecretNothing, Texts.SecretNothing), (review.Secret.WrongText, says), "nothing, after another reason");
    }

    private static void OnScreen()
    {
        var world = new World();
        var review = world.Review();
        SecretState Scan(params SKBitmap[] screens)
        {
            if (review.Secret.IsAdded) review.Secret.Remove.Execute(null);
            world.Desktop.Screens = () => Task.FromResult<IReadOnlyList<GrayPicture>>([.. screens.Select(Gray)]);
            review.Secret.ScanScreen.Execute(null);
            return Wait(world, review.Secret);
        }
        var (small, page) = (Draw(Link, 3), Draw(Page, 6));
        Same(60, Scan(Screen(1920, 1080), Screen(3840, 2160, (small, 3300, 1700))).Settings.Period, "on the second screen");
        Same(60, Scan(Screen(2560, 1440, (page, 100, 100), (page, 900, 120), (small, 1800, 900))).Settings.Period, "beside others");
        Same(60, Scan(Screen(1920, 1080, (Draw(Link, 4, dark: SKColors.White, light: SKColors.Black), 700, 300))).Settings.Period, "on a dark page");

        var clock = Stopwatch.StartNew();
        Same(Texts.NoCodeOnScreen, Scan(Screen(3840, 2160), Screen(3840, 2160)).WrongText, "no code");
        Console.WriteLine($"      two large screens without a code: {clock.ElapsedMilliseconds} ms");
        Same(Texts.CodeWithoutLink, Scan(Screen(1920, 1080, (page, 100, 100))).WrongText, "another code");
        world.Desktop.Screens = () => throw new PictureRefused(PictureProblem.NotAllowed);
        review.Secret.ScanScreen.Execute(null);
        Same(Texts.ScreenRefused, Wait(world, review.Secret).WrongText, "no picture of the screen");
        That(review.Secret.IsWrong, "it is not shown");
    }

    private static void Refused()
    {
        var world = new World();
        var secret = world.Review().Secret;
        string Said(byte[] content, string name = "picture.png")
        {
            secret.ReadPicture(Write(name, content));
            Wait(world, secret);
            That(secret.IsWrong && secret.IsNotAdded, $"{name} was taken");
            return secret.WrongText;
        }
        Same(Texts.NoCodeInImage, Said(Encode(Screen(800, 600))), "without a code");
        Same(Texts.NoCodeInImage, Said(Encode(Canvas(5, 5, _ => { }))), "a tiny one");
        Same(Texts.CodeWithoutLink, Said(Encode(Draw(Page))), "a web page");
        Same(Texts.CodeWithoutLink, Said(Encode(Draw(Secret))), "a secret alone, as on the Mac");
        Same(Texts.SecretCounter, Said(Encode(Draw($"otpauth://hotp/Acme:alice?secret={Secret}&counter=1"))), "a counting one");
        Same(Texts.CodeOfExport, Said(Encode(Draw(Export))), "an export");
        Same(Texts.CodeWithWrongLink, Said(Encode(Draw("otpauth://totp/Acme:alice?issuer=Acme"))), "a link without a secret");
        Same(Texts.CodeWithWrongLink, Said(Encode(Draw($"otpauth://totp/a?secret={Secret}&digits=12"))), "a link with 12 digits");
        Same(Texts.ImageUnreadable, Said([]), "an empty file");
        Same(Texts.ImageUnreadable, Said("not an image"u8.ToArray()), "text");
        Same(Texts.ImageUnreadable, Said("<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "code.svg"), "SVG");
        secret.ReadPicture(Path.Combine(Folder, "not-there.png"));
        Same(Texts.ImageUnreadable, Wait(world, secret).WrongText, "no file");
        secret.ReadPicture(Folder);
        Same(Texts.ImageUnreadable, Wait(world, secret).WrongText, "a folder");
        // A good one afterwards.
        secret.ReadPicture(Write("good.png", Encode(Draw(Link))));
        That(Wait(world, secret) is { IsAdded: true, IsWrong: false }, "a good one afterwards");

        That(ImageFiles.Has("C:\\Users\\alice\\Code.PNG") && ImageFiles.Has("photo.heic") && !ImageFiles.Has("work.ovpn") && !ImageFiles.Has("folder"), "what can be dropped");
    }

    /// A PNG that says how large it is, and has next to nothing in it.
    private static byte[] Claims(int width, int height)
    {
        var file = Encode(Canvas(1, 1, _ => { }));
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(20), height);
        var crc = uint.MaxValue;
        foreach (var part in file.AsSpan(12, 17))
        {
            crc ^= part;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(29), ~crc);
        return file;
    }

    private static void TooLarge()
    {
        var before = GC.GetTotalAllocatedBytes(precise: true);
        foreach (var (width, height) in new[] { (QrCode.MaxPixels + 1, 1), (60_000, 60_000), (1_000_000, 1_000_000) })
            That(Problem(() => QrCode.Read(Claims(width, height))) is PictureProblem.TooLarge or PictureProblem.Unreadable, $"{width} x {height}");
        Same(PictureProblem.TooLarge, Problem(() => QrCode.Read(Claims(10_000, 5_001))), "a little more than allowed");
        var path = Path.Combine(Folder, "large.png");
        using (var file = File.Create(path)) file.SetLength(QrCode.MaxFile + 1L);
        Same(PictureProblem.TooLarge, Problem(() => QrCode.ReadFile(path).GetAwaiter().GetResult()), "a large file");
        That(GC.GetTotalAllocatedBytes(precise: true) - before < 5_000_000, "memory was taken for it");
        // The largest one that is opened.
        var clock = Stopwatch.StartNew();
        That(Problem(() => QrCode.Read(Claims(10_000, 5_000))) != null, "it has a code");
        Console.WriteLine($"      50 million pixels: {clock.ElapsedMilliseconds} ms");
        That(clock.Elapsed.TotalSeconds < 20, "it takes too long");
    }

    private static void Hostile()
    {
        // The marks from the corners of codes, as close as they go: 3 of them make a code, and every 3 are to be tried.
        SKBitmap Marks(int width, int height, int module, int count) => Canvas(width, height, canvas =>
        {
            using var black = new SKPaint { Color = SKColors.Black };
            using var white = new SKPaint { Color = SKColors.White };
            var step = 9 * module;
            for (var y = 0; y + step < height; y += step)
                for (var x = 0; x + step < width && count-- > 0; x += step)
                {
                    canvas.DrawRect(x + module, y + module, 7 * module, 7 * module, black);
                    canvas.DrawRect(x + 2 * module, y + 2 * module, 5 * module, 5 * module, white);
                    canvas.DrawRect(x + 3 * module, y + 3 * module, 3 * module, 3 * module, black);
                }
        });
        (string, SKBitmap)[] pictures =
        [
            ("marks everywhere", Marks(3840, 2160, 3, int.MaxValue)), ("as many marks as are tried", Marks(600, 600, 7, 59)),
            ("a few less", Marks(460, 460, 7, 49)), ("small ones", Marks(200, 200, 3, 49)),
            ("stripes", Canvas(3840, 2160, canvas =>
            {
                using var paint = new SKPaint { Color = SKColors.Black };
                for (var x = 0; x < 3840; x += 7) canvas.DrawRect(x, 0, x % 3 + 1, 2160, paint);
            }))
        ];
        var noise = new GrayPicture(3840, 2160);
        new Random(414).NextBytes(noise.Pixels);
        (string, Func<string>)[] all =
        [
            .. pictures.Select(picture => (picture.Item1, (Func<string>)(() => QrCode.Read([Gray(picture.Item2)])))),
            ("noise", () => QrCode.Read([noise])), ("a JPEG that begins again and again", () => QrCode.Read(ManyScans()))
        ];
        foreach (var (name, read) in all)
        {
            var clock = Stopwatch.StartNew();
            That(Problem(read) != null, $"{name}: a link");
            Console.WriteLine($"      {name}: {clock.ElapsedMilliseconds} ms");
            That(clock.Elapsed.TotalSeconds < 15, $"{name}: it takes too long");
        }
    }

    /// 49 million pixels, and a million times a pass over all of them that changes nothing.
    private static byte[] ManyScans()
    {
        byte[] start =
        [
            0xFF, 0xD8, 0xFF, 0xDB, 0, 67, 0, .. Enumerable.Repeat((byte)1, 64), // one table for all
            0xFF, 0xC2, 0, 11, 8, 7000 >> 8, 7000 & 255, 7000 >> 8, 7000 & 255, 1, 1, 0x11, 0, // progressive, only gray
            0xFF, 0xC4, 0, 20, 0, 1, .. new byte[15], 0, // one code, for no difference
            0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 0, 0x01, 0
        ];
        byte[] again = [0xFF, 0xDA, 0, 8, 1, 1, 0, 0, 0, 0x10, 0];
        return [.. start, .. Enumerable.Repeat(again, 1_000_000).SelectMany(part => part), 0xFF, 0xD9];
    }

    private static void Damaged()
    {
        var random = new Random(414);
        var code = Draw(Link, 2);
        foreach (var file in new[] { Encode(code), Encode(code, SKEncodedImageFormat.Jpeg), Encode(code, SKEncodedImageFormat.Webp), BitmapFile.From(Bitmap(code, 40, 24))! })
            for (var i = 0; i < 60; i++)
            {
                var copy = file[..random.Next(file.Length / 2, file.Length + 1)];
                for (var n = random.Next(6); n > 0; n--) copy[random.Next(i % 2 == 0 ? 64 : copy.Length)] = (byte)random.Next(256);
                // A link or a reason, and nothing else.
                try { That(QrCode.Read(copy).StartsWith("otpauth://"), "no link"); }
                catch (PictureRefused) { }
            }
    }

    private static void NothingKept()
    {
        var content = Encode(Draw(Link));
        QrCode.Read(content);
        That(content.All(part => part == 0), "the file was not wiped");
        var (first, second) = (Gray(Draw(Link)), Gray(Draw(Page)));
        QrCode.Read([first, second]);
        That(first.Pixels.Concat(second.Pixels).All(pixel => pixel == 0), "a picture was not wiped");
        var none = Gray(Screen(300, 300));
        Problem(() => QrCode.Read([none]));
        That(none.Pixels.All(pixel => pixel == 0), "a picture without a code was not wiped");

        var world = new World();
        var secret = world.Review().Secret;
        var files = string.Join(' ', world.Files.Contents.Keys);
        var folder = string.Join(' ', Directory.GetFiles(Folder).Order());
        world.Desktop.Screens = () => Task.FromResult<IReadOnlyList<GrayPicture>>([Gray(Draw(Link))]);
        secret.ScanScreen.Execute(null);
        That(Wait(world, secret).IsAdded, "it was not read");
        Same(files, string.Join(' ', world.Files.Contents.Keys), "files of the app");
        Same(folder, string.Join(' ', Directory.GetFiles(Folder).Order()), "other files");
        var key = (CodeKey)secret.Key!;
        ((ReviewState)world.App.Page).Cancel.Execute(null);
        That(key.Hex.All(part => part == 0), "the secret was not wiped");
    }

    private static void InAccount()
    {
        var world = new World();
        AccountState Open(ProfileState? account)
        {
            if (account == null) world.App.StartAccount();
            else account.Edit.Execute(null);
            return (AccountState)world.App.Dialog!;
        }
        string Kept() => string.Join(' ', world.Files.Contents.Keys.Order());
        var form = Open(null);
        form.Name = "Mail";
        form.Secret.ReadPicture(Write("account.png", Encode(Draw(Link))));
        That(form.Secret.IsReading && !form.CanSave, "it can be added without the code that is being read");
        form.Save.Execute(null);
        That(world.App.Dialog == form && world.App.Profiles.Count == 0, "it was added without the code that is being read");
        Wait(world, form.Secret);
        form.Save.Execute(null);
        world.Restart();
        var account = world.Find("Mail");
        Same((true, Code(Start, Link), 60), (account.IsAccount, account.Code!.Current, account.Codes.Period), "the code of the account");

        // From the screen and from the clipboard, in the place of another one.
        form = Open(account);
        form.Secret.Remove.Execute(null);
        world.Desktop.Screens = () => Task.FromResult<IReadOnlyList<GrayPicture>>([Gray(Draw($"otpauth://totp/alice?secret={Secret}"))]);
        form.Secret.ScanScreen.Execute(null);
        Wait(world, form.Secret);
        form.Save.Execute(null);
        Same((Code(Start), new CodeSettings()), (account.Code!.Current, account.Codes), "the code from the screen");
        form = Open(account);
        form.Secret.Remove.Execute(null);
        (world.Clipboard.Text, world.Clipboard.Copied) = (null, () => new(null, Encode(Draw(Link))));
        form.Secret.Use.Execute(null);
        Wait(world, form.Secret);
        form.Save.Execute(null);
        Same(Code(Start, Link), account.Code!.Current, "the code from the clipboard");

        // One that cannot be decrypted any more.
        world.Protector = new FakeProtector("bob");
        world.Restart();
        account = world.Find("Mail");
        var files = Kept();
        var screen = new TaskCompletionSource<IReadOnlyList<GrayPicture>>();
        world.Desktop.Screens = () => screen.Task;
        form = Open(account);
        form.Secret.ScanScreen.Execute(null);
        form.Secret.Remove.Execute(null);
        That(form.Secret is { IsReading: false, IsLost: false, IsRemoved: true } && world.Desktop.Stop.IsCancellationRequested, "the search goes on after Remove");
        form.Close.Execute(null);
        form = Open(account);
        That(form.Secret.IsLost, "it is gone without a save");
        form.Secret.ScanScreen.Execute(null);
        form.Close.Execute(null);
        That(world.Desktop.Stop.IsCancellationRequested, "it goes on for a form that was left");
        Late(world, screen);
        That(form.Secret is { Key: null, IsNotAdded: true, IsReading: false }, "a form that was left has a secret");
        form = Open(account);
        form.Secret.ReadPicture(Write("account.png", Encode(Draw(Link))));
        That(Wait(world, form.Secret) is { IsAdded: true, IsLost: false }, "not taken in the place of a lost one");
        form.Save.Execute(null);
        That(account.HasNoFailure, "it is still said to be unreadable");
        Same((Code(Start, Link), files), (account.Code!.Current, Kept()), "in the place of a lost one");
    }

    /// What was asked for is there when nobody waits any more.
    private static void Late(World world, TaskCompletionSource<IReadOnlyList<GrayPicture>> screen)
    {
        var picture = Gray(Draw(Link));
        screen.SetResult([picture]);
        world.Loop.Until(() => picture.Pixels.All(pixel => pixel == 0), "the picture is wiped");
        Thread.Sleep(50);
        world.Loop.Settle();
    }

    private static void AskedMeanwhile()
    {
        foreach (var isNew in new[] { true, false })
        foreach (var isBack in new[] { true, false })
        {
            var what = $"{(isNew ? "review" : "editor")}, {(isBack ? "changed back" : "asked")}";
            var world = new World();
            ReviewState? review = null;
            EditState? edit = null;
            if (isNew) (review = world.Review()).Password = Password;
            else
            {
                world.Add().Edit.Execute(null);
                (edit = (EditState)world.App.Dialog!).Secret.Remove.Execute(null);
            }
            if (review != null) review.UserName = "alice";
            var secret = review?.Secret ?? edit!.Secret;
            void Ask(bool asks)
            {
                if (review != null) review.AsksCode = asks;
                else edit!.AsksCode = asks;
            }
            bool CanSave() => review?.IsComplete ?? edit!.CanSave;

            var screen = new TaskCompletionSource<IReadOnlyList<GrayPicture>>();
            world.Desktop.Screens = () => screen.Task;
            secret.ScanScreen.Execute(null);
            That(secret.IsReading && !CanSave(), $"{what}: it does not wait for the code");
            Ask(true);
            That(!secret.IsReading && world.Desktop.Stop.IsCancellationRequested, $"{what}: the search goes on");
            That(CanSave(), $"{what}: it waits for a code that is not wanted");
            if (isBack) Ask(false);
            Late(world, screen);
            That(secret is { Key: null, IsNotAdded: true, IsReading: false, IsWrong: false }, $"{what}: a late secret came back");
            (review?.Add ?? edit!.Save).Execute(null);
            world.Restart();
            var work = world.Find("Work");
            Same((!isBack, false), (work.AsksCode, work.HasCode), what);
            That(System.Text.Json.Nodes.JsonNode.Parse(world.Files.Contents["profiles/work.json"])!["code_secret"] == null, $"{what}: a secret is saved");
        }
    }

    private static void Meanwhile()
    {
        var world = new World();
        var review = world.Review();
        TaskCompletionSource<IReadOnlyList<GrayPicture>> Scan(SecretState secret)
        {
            var screen = new TaskCompletionSource<IReadOnlyList<GrayPicture>>();
            world.Desktop.Screens = () => screen.Task;
            secret.ScanScreen.Execute(null);
            That(secret.IsReading, "it does not say that it looks");
            return screen;
        }
        void Answer(TaskCompletionSource<IReadOnlyList<GrayPicture>> screen)
        {
            var picture = Gray(Draw(Link));
            screen.SetResult([picture]);
            // The last thing that happens to it on the other thread.
            world.Loop.Until(() => picture.Pixels.All(pixel => pixel == 0), "the picture is wiped");
            Thread.Sleep(50);
            world.Loop.Settle();
        }

        var screen = Scan(review.Secret);
        var asked = 0;
        world.Desktop.Screens = () => { asked++; return screen.Task; };
        review.Secret.ScanScreen.Execute(null);
        Same(0, asked, "pictures after a second click");
        review.Secret.Text = Secret;
        That(review.Secret is { IsAdded: true, IsReading: false }, "what was pasted meanwhile is not taken");
        Answer(screen);
        Same(new CodeSettings(), review.Secret.Settings, "settings of what was pasted");

        review.Secret.Remove.Execute(null);
        screen = Scan(review.Secret);
        review.Cancel.Execute(null);
        That(world.Desktop.Stop.IsCancellationRequested, "it goes on for a review that was left");
        Answer(screen);
        That(review.Secret is { Key: null, IsNotAdded: true, IsReading: false }, "a review that was left has a secret");

        // One that is removed has not come back.
        review = world.Review();
        review.Secret.Text = "J";
        screen = Scan(review.Secret);
        Answer(screen);
        Same((true, ""), (review.Secret.IsAdded, review.Secret.Text), "the letter that was typed before");
    }

    private static void NeverRead()
    {
        var world = new World();
        var secret = world.Review().Secret;
        world.Desktop.Screens = () => new TaskCompletionSource<IReadOnlyList<GrayPicture>>().Task;
        secret.ScanScreen.Execute(null);
        world.Pass(29);
        That(secret.IsReading && !world.Desktop.Stop.IsCancellationRequested, "it gives up early");
        world.Pass(2);
        That(secret is { IsReading: false, IsWrong: true }, "it still waits");
        That(world.Desktop.Stop.IsCancellationRequested, "the work goes on");
    }

    private static void SlowClipboard()
    {
        var world = new World();
        var secret = world.Review().Secret;
        using var made = new ManualResetEventSlim();
        var here = Environment.CurrentManagedThreadId;
        var asked = new List<bool>();
        world.Clipboard.Rendering = () =>
        {
            asked.Add(Environment.CurrentManagedThreadId == here);
            // On this thread it would never end.
            if (!asked[^1]) made.Wait();
        };
        (world.Clipboard.Text, world.Clipboard.Copied) = (null, () => new(null, Encode(Draw(Link))));
        secret.Use.Execute(null);
        That(secret.IsReading, "it does not say that it looks");
        made.Set();
        Same(60, Wait(world, secret).Settings.Period, "a picture");
        That(asked.Count == 2 && !asked.Contains(true), "the clipboard was read on the thread of the window");

        // Nothing at all within the time limit.
        secret.Remove.Execute(null);
        made.Reset();
        secret.Use.Execute(null);
        world.Pass(31);
        That(secret is { IsReading: false, IsWrong: true }, "it still waits");
        made.Set();
    }

    private static void OneAtATime()
    {
        var world = new World();
        var secret = world.Review().Secret;
        using var made = new ManualResetEventSlim();
        using var asked = new ManualResetEventSlim();
        var content = Encode(Draw(Link));
        var pictures = 0;
        (world.Clipboard.Text, world.Clipboard.Copied) = (null, () =>
        {
            pictures++;
            asked.Set();
            made.Wait();
            return new(null, content);
        });
        secret.Use.Execute(null);
        world.Loop.Until(() => asked.IsSet, "the clipboard");
        world.Pass(31);
        That(secret is { IsReading: false, IsWrong: true }, "it still waits");

        // The first is still at work, and the next ones wait for it, or give up.
        world.Desktop.Screens = () => { pictures++; return Task.FromResult<IReadOnlyList<GrayPicture>>([Gray(Draw(Link))]); };
        secret.ScanScreen.Execute(null);
        world.Pass(31);
        That(secret is { IsReading: false, IsWrong: true }, "the second still waits");
        secret.Use.Execute(null);
        secret.Text = "";
        secret.Refuse();
        secret.ReadPicture(Write("next.png", Encode(Draw(Link))));
        Thread.Sleep(100);
        world.Loop.Settle();
        Same((1, true), (pictures, secret.IsReading), "pictures at a time");
        // Text needs no picture.
        secret.Text = "";
        secret.Refuse();
        (world.Clipboard.HasPicture, world.Clipboard.Text) = (false, Secret);
        secret.Use.Execute(null);
        That(Wait(world, secret).IsAdded, "text has to wait");

        secret.Remove.Execute(null);
        secret.ReadPicture(Write("next.png", Encode(Draw(Link))));
        made.Set();
        That(Wait(world, secret).IsAdded, "the next one is never read");
        That(content.All(part => part == 0), "the late one is kept");
        Same(1, pictures, "pictures that nobody waited for");
    }

    private static void Stopped()
    {
        bool Stops(Func<CancellationToken, string> read, CancellationToken stop)
        {
            try { read(stop); }
            catch (OperationCanceledException) { return true; }
            return false;
        }
        var (picture, content) = (Gray(Draw(Link)), Encode(Draw(Link)));
        That(Stops(stop => QrCode.Read([picture], stop), new(true)) && Stops(stop => QrCode.Read(content, stop), new(true)), "it begins");
        That(picture.Pixels.All(pixel => pixel == 0) && content.All(part => part == 0), "it was not wiped");

        // Without a stop, the attempts for all of these take many seconds.
        var random = new Random(414);
        var noise = Enumerable.Range(0, 12).Select(_ => new GrayPicture(3840, 2160)).ToList();
        foreach (var one in noise) random.NextBytes(one.Pixels);
        using var soon = new CancellationTokenSource(100);
        var clock = Stopwatch.StartNew();
        That(Stops(stop => QrCode.Read(noise, stop), soon.Token), "it goes on");
        Console.WriteLine($"      stopped after 100 ms, over after {clock.ElapsedMilliseconds} ms");
        That(clock.Elapsed.TotalSeconds < 2, "it takes too long to end");
        That(noise.All(one => one.Pixels.All(pixel => pixel == 0)), "the pictures are kept");
    }

    /// Gives half of what it says it has.
    private sealed class HalfFile(Exception? error) : MemoryStream(Enumerable.Repeat((byte)7, 1000).ToArray())
    {
        public byte[]? Given { get; private set; }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken stop)
        {
            Given = buffer;
            if (offset < 500) return base.ReadAsync(buffer, offset, 500 - offset, stop);
            That(buffer[0] == 7, "nothing was read");
            return error == null ? Task.FromResult(0) : Task.FromException<int>(error);
        }
    }

    private static void BreaksOff()
    {
        foreach (var error in new Exception?[] { null, new IOException(), new OperationCanceledException() })
        {
            var file = new HalfFile(error);
            try
            {
                QrCode.Content(file, CancellationToken.None).GetAwaiter().GetResult();
                throw new CheckFailed("it was read");
            }
            catch (Exception e) when (e is IOException or OperationCanceledException) { }
            That(file.Given!.All(part => part == 0), $"the first half is kept: {error}");
        }
    }

    private static void WindowsComeBack()
    {
        var world = new World();
        using var answer = new ManualResetEventSlim();
        using var asked = new ManualResetEventSlim();
        var hidden = new HashSet<nint>();
        var (cloaks, failures) = (0, 0);
        bool Cloak(nint window, bool isOn)
        {
            if (isOn) cloaks++;
            else if (failures-- > 0) return false;
            return isOn ? hidden.Add(window) : hidden.Remove(window);
        }
        Task<IReadOnlyList<GrayPicture>> Take(Func<CancellationToken, IReadOnlyList<GrayPicture>> take, CancellationToken stop = default) =>
            ScreenPictures.Take([1, 2], Cloak, take, world.Time, stop);
        bool IsRefused(Task task) => task.Exception?.InnerException is PictureRefused { Why: PictureProblem.NotAllowed };

        var late = Gray(Draw(Link));
        var taking = Take(_ => { asked.Set(); answer.Wait(); return [late]; });
        Same(2, hidden.Count, "windows out of the way");
        world.Pass(0.6);
        world.Loop.Until(() => asked.IsSet, "the picture");
        Same(2, hidden.Count, "windows out of the way while the picture is taken");
        world.Pass(3.1);
        world.Loop.Until(() => taking.IsCompleted, "the end");
        That(IsRefused(taking), "what it says");
        Same(0, hidden.Count, "windows that are gone while Windows does not answer");
        That(IsRefused(Take(_ => throw new CheckFailed("a second one beside the first"))), "a second one");
        Same(2, cloaks, "windows cloaked for nothing");
        answer.Set();
        world.Loop.Until(() => late.Pixels.All(pixel => pixel == 0), "the late picture is wiped");

        // The user has left the form.
        using var left = new CancellationTokenSource();
        taking = Take(_ => throw new CheckFailed("a picture for nobody"), left.Token);
        left.Cancel();
        world.Loop.Until(() => taking.IsCompleted, "the end");
        That(taking.IsCanceled && hidden.Count == 0, "it does not end");

        // Windows does not show them at once.
        failures = 5;
        taking = Take(_ => []);
        world.Pass(0.6);
        world.Loop.Until(() => taking.IsCompleted, "the picture");
        Same(2, hidden.Count, "windows that did not come back");
        world.Pass(1);
        Same(0, hidden.Count, "windows that never come back");
    }

    private static void OtherScreenFails()
    {
        var first = Gray(Draw(Link));
        foreach (var stop in new[] { false, true })
        {
            first.Pixels.AsSpan().Fill(1);
            using var source = new CancellationTokenSource();
            try
            {
                ScreenPictures.TakeEach([1, 2], screen =>
                {
                    if (screen == 2) throw new OutOfMemoryException();
                    if (stop) source.Cancel();
                    return first;
                }, source.Token);
                throw new CheckFailed("it goes on");
            }
            catch (Exception e) when (e is OutOfMemoryException or OperationCanceledException) { }
            That(first.Pixels.All(pixel => pixel == 0), "the first one is kept");
        }
    }
}
