using System.IO.Compression;

namespace LocalPilot.Acp.Chat;

/// <summary>
/// Images attached to a prompt (picked files, a pasted screenshot): the formats models take, the size limit, and the
/// conversion of a clipboard bitmap (a Windows DIB) to PNG. Pure, so it is unit-tested on any OS.
/// </summary>
public static class ImageAttachments
{
    /// <summary>The largest image sent with a message (vision APIs refuse much larger ones).</summary>
    public const int MaxBytes = 8 * 1024 * 1024;

    /// <summary>The file dialog's patterns for the formats below.</summary>
    public static readonly string[] Patterns = { "*.png", "*.jpg", "*.jpeg", "*.gif", "*.webp" };

    /// <summary>The MIME type of an image file models accept (PNG, JPEG, GIF, WebP); null for anything else.</summary>
    public static string? MimeFor(string path) => (Path.GetExtension(path) ?? string.Empty).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        _ => null,
    };

    /// <summary>Why an image cannot be attached, or null when it can.</summary>
    public static string? Problem(string name, string? mime, long bytes) =>
        mime is null ? $"{name} is not a PNG, JPEG, GIF or WebP image."
        : bytes > MaxBytes ? $"{name} is {bytes / (1024 * 1024)} MB; images up to {MaxBytes / (1024 * 1024)} MB can be attached."
        : bytes == 0 ? $"{name} is empty."
        : null;

    /// <summary>
    /// A packed DIB (BITMAPINFOHEADER or a V4/V5 header, then the pixels) as PNG: 24- and 32-bit, uncompressed or with
    /// bit fields, bottom-up or top-down. Null for formats a screenshot never uses (palettes, RLE, JPEG inside).
    /// </summary>
    public static byte[]? DibToPng(byte[] dib)
    {
        if (dib.Length < 40)
        {
            return null;
        }

        int headerSize = BitConverter.ToInt32(dib, 0);
        int width = BitConverter.ToInt32(dib, 4);
        int rawHeight = BitConverter.ToInt32(dib, 8);
        int bpp = BitConverter.ToInt16(dib, 14);
        int compression = BitConverter.ToInt32(dib, 16);
        int colorsUsed = BitConverter.ToInt32(dib, 32);
        if (headerSize < 40 || width <= 0 || rawHeight == 0 || (bpp != 24 && bpp != 32) || (compression != 0 && compression != 3))
        {
            return null;
        }

        bool bottomUp = rawHeight > 0;
        int height = Math.Abs(rawHeight);
        // BI_BITFIELDS with a plain 40-byte header: three DWORD masks follow it.
        int offset = headerSize + (compression == 3 && headerSize == 40 ? 12 : 0) + (colorsUsed * 4);
        int stride = ((width * bpp) + 31) / 32 * 4;
        if ((long)offset + ((long)stride * height) > dib.Length || (long)width * height > 50_000_000)
        {
            return null;
        }

        var rgba = new byte[width * height * 4];
        bool anyAlpha = false;
        for (int y = 0; y < height; y++)
        {
            int src = offset + ((bottomUp ? height - 1 - y : y) * stride);
            for (int x = 0; x < width; x++)
            {
                int s = src + (x * (bpp / 8));
                int d = ((y * width) + x) * 4;
                rgba[d] = dib[s + 2];
                rgba[d + 1] = dib[s + 1];
                rgba[d + 2] = dib[s];
                byte a = bpp == 32 ? dib[s + 3] : (byte)255;
                rgba[d + 3] = a;
                anyAlpha |= a != 0;
            }
        }

        // Most 32-bit clipboard bitmaps leave the alpha byte at 0: that means opaque, not invisible.
        if (bpp == 32 && !anyAlpha)
        {
            for (int i = 3; i < rgba.Length; i += 4)
            {
                rgba[i] = 255;
            }
        }

        return EncodePng(width, height, rgba);
    }

    /// <summary>An RGBA image (8 bits per channel, rows top-down) as a PNG file.</summary>
    public static byte[] EncodePng(int width, int height, byte[] rgba)
    {
        using var raw = new MemoryStream();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            raw.Write(rgba, y * width * 4, width * 4);
        }

        byte[] scanlines = raw.ToArray();
        using var z = new MemoryStream();
        // zlib: header, deflate data, Adler-32 (DeflateStream writes raw deflate on every runtime).
        z.WriteByte(0x78);
        z.WriteByte(0x9C);
        using (var deflate = new DeflateStream(z, CompressionLevel.Optimal, leaveOpen: true))
        {
            deflate.Write(scanlines, 0, scanlines.Length);
        }

        WriteBigEndian(z, Adler32(scanlines));

        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, 0, 8);
        var ihdr = new byte[13];
        BigEndian(ihdr, 0, (uint)width);
        BigEndian(ihdr, 4, (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", z.ToArray());
        Chunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        WriteBigEndian(s, (uint)data.Length);
        byte[] t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t, 0, 4);
        s.Write(data, 0, data.Length);
        uint crc = Crc32(t, 0xFFFFFFFFu);
        crc = Crc32(data, crc);
        WriteBigEndian(s, crc ^ 0xFFFFFFFFu);
    }

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }

    /// <summary>CRC-32 (PNG's) of <paramref name="data"/>, continuing from <paramref name="crc"/>.</summary>
    internal static uint Crc32(byte[] data, uint crc)
    {
        foreach (byte b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    internal static uint Adler32(byte[] data)
    {
        uint a = 1, b = 0;
        foreach (byte x in data)
        {
            a = (a + x) % 65521;
            b = (b + a) % 65521;
        }

        return (b << 16) | a;
    }

    private static void BigEndian(byte[] buffer, int at, uint v)
    {
        buffer[at] = (byte)(v >> 24);
        buffer[at + 1] = (byte)(v >> 16);
        buffer[at + 2] = (byte)(v >> 8);
        buffer[at + 3] = (byte)v;
    }

    private static void WriteBigEndian(Stream s, uint v)
    {
        var b = new byte[4];
        BigEndian(b, 0, v);
        s.Write(b, 0, 4);
    }
}
