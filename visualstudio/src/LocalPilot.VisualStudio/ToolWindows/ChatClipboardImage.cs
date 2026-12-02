using System.Runtime.InteropServices;
using LocalPilot.Acp.Chat;

namespace LocalPilot.VisualStudio.ToolWindows;

/// <summary>
/// Reads an image from the Windows clipboard as PNG, for "Paste image" in the chat. VisualStudio.Extensibility has no
/// clipboard API and the extension runs out of process, so this is the Win32 sequence: the registered "PNG" format
/// (browsers, Office, the Snipping Tool put one), else the bitmap (CF_DIBV5 / CF_DIB) converted to PNG.
/// </summary>
internal static class ClipboardImage
{
    private const uint CfDib = 8;
    private const uint CfDibV5 = 17;

    /// <summary>The clipboard's image as PNG bytes, or null when it holds none (or another app holds the clipboard).</summary>
    public static byte[]? TryReadPng()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    uint png = RegisterClipboardFormat("PNG");
                    if (png != 0 && IsClipboardFormatAvailable(png) && Read(png) is { Length: > 8 } bytes)
                    {
                        return bytes;
                    }

                    foreach (uint format in new[] { CfDibV5, CfDib })
                    {
                        if (IsClipboardFormatAvailable(format) && Read(format) is { } dib && ImageAttachments.DibToPng(dib) is { } converted)
                        {
                            return converted;
                        }
                    }

                    return null;
                }
                finally
                {
                    CloseClipboard();
                }
            }

            Thread.Sleep(50);
        }

        return null;
    }

    private static byte[]? Read(uint format)
    {
        IntPtr handle = GetClipboardData(format);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        IntPtr data = GlobalLock(handle);
        if (data == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            long size = (long)GlobalSize(handle);
            if (size <= 0 || size > ImageAttachments.MaxBytes * 4L)
            {
                return null;
            }

            var bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, (int)size);
            return bytes;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(IntPtr owner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint format);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "RegisterClipboardFormatW")]
    private static extern uint RegisterClipboardFormat(string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr GlobalSize(IntPtr memory);
}
