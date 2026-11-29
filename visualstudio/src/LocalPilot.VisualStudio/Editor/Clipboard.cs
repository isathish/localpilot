using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LocalPilot.VisualStudio.Editor;

/// <summary>
/// Puts text on the Windows clipboard. VisualStudio.Extensibility has no clipboard API and the extension runs out of
/// process without WPF, so this is the Win32 call sequence (CF_UNICODETEXT); the clipboard is shared by every process.
/// </summary>
internal static class Clipboard
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;

    public static async Task SetTextAsync(string text)
    {
        // Another app may hold the clipboard for a moment: retry briefly.
        for (int attempt = 0; ; attempt++)
        {
            if (TrySetText(text))
            {
                return;
            }

            if (attempt >= 5)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The clipboard is in use by another application.");
            }

            await Task.Delay(50);
        }
    }

    private static bool TrySetText(string text)
    {
        if (!OpenClipboard(IntPtr.Zero))
        {
            return false;
        }

        try
        {
            EmptyClipboard();
            int bytes = (text.Length + 1) * 2;
            IntPtr mem = GlobalAlloc(GmemMoveable, (UIntPtr)bytes);
            if (mem == IntPtr.Zero)
            {
                return false;
            }

            IntPtr target = GlobalLock(mem);
            if (target == IntPtr.Zero)
            {
                GlobalFree(mem);
                return false;
            }

            try
            {
                Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
                Marshal.WriteInt16(target, text.Length * 2, 0);
            }
            finally
            {
                GlobalUnlock(mem);
            }

            if (SetClipboardData(CfUnicodeText, mem) == IntPtr.Zero)
            {
                GlobalFree(mem);
                return false;
            }

            // The clipboard owns the memory now.
            return true;
        }
        finally
        {
            CloseClipboard();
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
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr memory);
}
