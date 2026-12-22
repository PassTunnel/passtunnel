using System.Diagnostics;
using System.Runtime.InteropServices;
using PassTunnel.ServiceClient;
using SkiaSharp;
using ZXing;
using ZXing.Common;
using ZXing.Multi.QrCode;
using ZXing.QrCode;

namespace PassTunnel.App.Live;

public enum PictureProblem { Unreadable, TooLarge, NoCode, NoLink, Export, NotAllowed, Nothing }

/// There is no code secret to be had from a picture.
public sealed class PictureRefused(PictureProblem why) : Exception(why.ToString())
{
    public PictureProblem Why => why;
}

/// A picture without its colors, one byte for each pixel. It may show a secret, so it is wiped.
public sealed class GrayPicture(int width, int height) : IDisposable
{
    public int Width => width;
    public int Height => height;
    public byte[] Pixels { get; } = SecretBytes.New(width * height);

    /// <param name="bgra">4 bytes for each pixel, row by row, with the colors already multiplied by the opacity.</param>
    /// <param name="isOpaque">The fourth byte means nothing.</param>
    public static GrayPicture From(ReadOnlySpan<byte> bgra, int width, int height, bool isOpaque)
    {
        var picture = new GrayPicture(width, height);
        var pixels = picture.Pixels;
        for (var i = 0; i < pixels.Length; i++)
        {
            var pixel = bgra.Slice(i * 4, 4);
            var gray = (pixel[0] * 29 + pixel[1] * 150 + pixel[2] * 77) >> 8;
            // What is transparent is white, like the page it was probably on.
            pixels[i] = (byte)Math.Min(255, isOpaque ? gray : gray + 255 - pixel[3]);
        }
        return picture;
    }

    public void Invert()
    {
        foreach (ref var pixel in Pixels.AsSpan()) pixel ^= 255;
    }

    /// Each pixel is the mean of four.
    public GrayPicture Half()
    {
        var half = new GrayPicture(width / 2, height / 2);
        for (var y = 0; y < half.Height; y++)
            for (int x = 0, from = 2 * y * width; x < half.Width; x++, from += 2)
                half.Pixels[y * half.Width + x] = (byte)((Pixels[from] + Pixels[from + 1] + Pixels[from + width] + Pixels[from + width + 1]) / 4);
        return half;
    }

    /// Each pixel becomes four.
    public GrayPicture Double()
    {
        var twice = new GrayPicture(width * 2, height * 2);
        for (var y = 0; y < twice.Height; y++)
            for (var x = 0; x < twice.Width; x++)
                twice.Pixels[y * twice.Width + x] = Pixels[y / 2 * width + x / 2];
        return twice;
    }

    public void Dispose() => SecretBytes.Wipe(Pixels);
}

/// Finds the link for an authenticator app in a picture. Pictures come from anybody, so size, formats and time are limited, and nothing is
/// written anywhere. What the link means is for the library to say.
public static class QrCode
{
    public const int MaxFile = 32 * 1024 * 1024;

    /// The cameras of most phones make 12 to 50 million, and a screen has up to 33 million.
    public const int MaxPixels = 50_000_000;

    private const int SmallPixels = 4_000_000, SmallestSide = 40;

    /// A code has three marks in its corners. The time to try all combinations grows with the third power of their number.
    private const int MaxMarks = 60;

    /// No new attempt begins after that.
    private static readonly TimeSpan MaxSearch = TimeSpan.FromSeconds(8);

    /// As in `ImageFiles`.
    private static readonly HashSet<SKEncodedImageFormat> Formats =
        [SKEncodedImageFormat.Png, SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Gif, SKEncodedImageFormat.Bmp, SKEncodedImageFormat.Webp];

    public static async Task<string> ReadFile(string path, CancellationToken stop = default)
    {
        byte[] content;
        try
        {
            // So that Windows also stops waiting for a network drive.
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.Asynchronous);
            content = await Content(file, stop);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new PictureRefused(PictureProblem.Unreadable); }
        return Read(content, stop);
    }

    public static async Task<byte[]> Content(Stream file, CancellationToken stop)
    {
        if (file.Length > MaxFile) throw new PictureRefused(PictureProblem.TooLarge);
        var content = SecretBytes.New((int)file.Length);
        try
        {
            for (var length = 0; length < content.Length;)
            {
                var count = await file.ReadAsync(content, length, content.Length - length, stop);
                length += count > 0 ? count : throw new EndOfStreamException();
            }
            return content;
        }
        catch
        {
            SecretBytes.Wipe(content);
            throw;
        }
    }

    /// Wipes `content`.
    public static string Read(byte[] content, CancellationToken stop = default)
    {
        GrayPicture picture;
        try
        {
            stop.ThrowIfCancellationRequested();
            picture = Open(content);
        }
        finally { SecretBytes.Wipe(content); }
        return Read([picture], stop);
    }

    /// The first link in any of the pictures. Wipes them, also when it is stopped, which takes as long as one attempt.
    public static string Read(IReadOnlyList<GrayPicture> pictures, CancellationToken stop = default)
    {
        try
        {
            var texts = Texts(pictures, stop);
            if (texts.Find(text => Is("otpauth", text)) is { } link) return link;
            throw new PictureRefused(
                texts.Count == 0 ? PictureProblem.NoCode : texts.Exists(text => Is("otpauth-migration", text)) ? PictureProblem.Export : PictureProblem.NoLink);
        }
        finally { foreach (var picture in pictures) picture.Dispose(); }
    }

    private static bool Is(string scheme, string text) => text.StartsWith(scheme + "://", StringComparison.OrdinalIgnoreCase);

    // MARK: opening

    /// Decided by what is in it, and by the size it says before anything is unpacked.
    private static unsafe GrayPicture Open(byte[] content)
    {
        fixed (byte* start = content)
        {
            using var data = SKData.Create((nint)start, content.Length);
            using var codec = SKCodec.Create(data);
            if (codec == null || !Formats.Contains(codec.EncodedFormat)) throw new PictureRefused(PictureProblem.Unreadable);
            var (width, height) = (codec.Info.Width, codec.Info.Height);
            if (width <= 0 || height <= 0) throw new PictureRefused(PictureProblem.Unreadable);
            if ((long)width * height > MaxPixels) throw new PictureRefused(PictureProblem.TooLarge);
            // Not from the garbage collector, which would keep it for a while.
            var length = width * height * 4;
            var pixels = (byte*)NativeMemory.AllocZeroed((nuint)length);
            try
            {
                var result = codec.GetPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul), (nint)pixels);
                // A file that is cut off can still have the code.
                if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput or SKCodecResult.ErrorInInput)) throw new PictureRefused(PictureProblem.Unreadable);
                return GrayPicture.From(new ReadOnlySpan<byte>(pixels, length), width, height, isOpaque: false);
            }
            finally
            {
                NativeMemory.Clear(pixels, (nuint)length);
                NativeMemory.Free(pixels);
            }
        }
    }

    // MARK: finding

    private enum Size { Same, Half, Double }

    /// What all codes say, until one is a link for an authenticator app. The most likely attempts come first, for all pictures.
    private static List<string> Texts(IReadOnlyList<GrayPicture> pictures, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        var found = new List<string>();
        foreach (var size in Enum.GetValues<Size>())
            foreach (var isInverted in new[] { false, true })
                foreach (var picture in pictures)
                {
                    stop.ThrowIfCancellationRequested();
                    if (clock.Elapsed > MaxSearch) return found;
                    if (size == Size.Double && picture.Width * picture.Height > SmallPixels) continue;
                    var sized = size switch { Size.Half => picture.Half(), Size.Double => picture.Double(), _ => picture };
                    try
                    {
                        // Light on dark, as on a dark page.
                        if (isInverted) sized.Invert();
                        found.AddRange(Texts(sized, stop));
                    }
                    finally
                    {
                        if (sized != picture) sized.Dispose();
                        else if (isInverted) sized.Invert();
                    }
                    if (found.Exists(text => Is("otpauth", text))) return found;
                }
        return found;
    }

    private static IEnumerable<string> Texts(GrayPicture picture, CancellationToken stop)
    {
        if (Math.Min(picture.Width, picture.Height) < SmallestSide) return [];
        var source = new Source(picture);
        // The first is for uneven light, the second for a small and clean picture.
        foreach (var binarizer in new Binarizer[] { new HybridBinarizer(source), new GlobalHistogramBinarizer(source) })
        {
            var bitmap = new BinaryBitmap(binarizer);
            // The first knows several codes, the second also one that is not seen from straight ahead.
            var results = Try(hints => new QRCodeMultiReader().decodeMultiple(bitmap, hints), stop) ?? [];
            if (results.Length == 0 && Try(hints => new QRCodeReader().decode(bitmap, hints), stop) is { } single) results = [single];
            var texts = results.Select(result => result.Text?.Trim() ?? "").Where(text => text.Length > 0).ToList();
            if (texts.Count > 0) return texts;
        }
        return [];
    }

    private static T? Try<T>(Func<Dictionary<DecodeHintType, object>, T> decode, CancellationToken stop) where T : class
    {
        stop.ThrowIfCancellationRequested();
        var marks = 0;
        var hints = new Dictionary<DecodeHintType, object>
        {
            [DecodeHintType.TRY_HARDER] = true,
            [DecodeHintType.CHARACTER_SET] = "UTF-8",
            [DecodeHintType.NEED_RESULT_POINT_CALLBACK] = new ResultPointCallback(_ => { if (++marks > MaxMarks || stop.IsCancellationRequested) throw new InvalidDataException(); })
        };
        // Whatever a made-up code does to the decoder, it is no code.
        try { return decode(hints); }
        catch (Exception) { return null; }
    }

    /// Without the copy that those of the decoder make.
    private sealed class Source(GrayPicture picture) : LuminanceSource(picture.Width, picture.Height)
    {
        public override byte[] Matrix => picture.Pixels;

        public override byte[] getRow(int y, byte[] row)
        {
            if (row == null || row.Length < Width) row = new byte[Width];
            Array.Copy(picture.Pixels, y * Width, row, 0, Width);
            return row;
        }
    }
}
