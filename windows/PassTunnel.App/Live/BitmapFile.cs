using System.Buffers.Binary;

namespace PassTunnel.App.Live;

/// A bitmap in the clipboard is a BMP file without its first 14 bytes, which say where the pixels begin.
public static class BitmapFile
{
    private const int FileHeader = 14, InfoHeader = 40, AlphaMask = 52, AlphaMaskEnd = 56, BitFields = 3, AlphaBitFields = 6;
    public const int MaxLength = QrCode.MaxPixels * 4 + 4096;

    /// Wipes `bitmap`. Null when it is none.
    public static byte[]? From(byte[]? bitmap)
    {
        if (bitmap == null) return null;
        try
        {
            if (bitmap.Length < InfoHeader) return null;
            var header = BinaryPrimitives.ReadUInt32LittleEndian(bitmap);
            var bits = BinaryPrimitives.ReadUInt16LittleEndian(bitmap.AsSpan(14));
            var compression = BinaryPrimitives.ReadUInt32LittleEndian(bitmap.AsSpan(16));
            var colors = BinaryPrimitives.ReadUInt32LittleEndian(bitmap.AsSpan(32));
            if (colors == 0 && bits <= 8) colors = 1u << bits;
            // Later headers have the masks in them.
            var masks = header != InfoHeader ? 0 : compression switch { BitFields => 12, AlphaBitFields => 16, _ => 0 };
            var pixels = FileHeader + (long)header + masks + 4L * colors;
            if (header < InfoHeader || pixels > FileHeader + bitmap.Length) return null;

            var file = SecretBytes.New(FileHeader + bitmap.Length);
            file[0] = (byte)'B';
            file[1] = (byte)'M';
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(2), file.Length);
            BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(10), (int)pixels);
            bitmap.CopyTo(file, FileHeader);
            // Many programs name a place for the opacity and leave it at 0, which would be a picture of nothing.
            if (header >= AlphaMaskEnd) file.AsSpan(FileHeader + AlphaMask, AlphaMaskEnd - AlphaMask).Clear();
            return file;
        }
        finally { SecretBytes.Wipe(bitmap); }
    }
}
