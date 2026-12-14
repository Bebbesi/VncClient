using System.Runtime.InteropServices;

namespace Vnc.Host;

public sealed class WindowsClipboard : IClipboard
{
    private const uint UnicodeText = 13;

    public uint Version => Native.GetClipboardSequenceNumber();

    public string? Read()
    {
        if (!Open()) return null;
        try
        {
            nint handle = Native.GetClipboardData(UnicodeText);
            if (handle == 0) return null;
            nint data = Native.GlobalLock(handle);
            if (data == 0) return null;
            try
            {
                int limit = (int)Math.Min(Native.GlobalSize(handle) / 2, 1u << 20);
                string text = Marshal.PtrToStringUni(data, limit);
                int end = text.IndexOf('\0');
                return end < 0 ? text : text[..end];
            }
            finally
            {
                Native.GlobalUnlock(handle);
            }
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    public void Write(string text)
    {
        text = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        if (!Open()) return;
        try
        {
            Native.EmptyClipboard();
            nint handle = Native.GlobalAlloc(2 /* movable */, (nuint)((text.Length + 1) * 2));
            if (handle == 0) return;
            nint data = Native.GlobalLock(handle);
            Marshal.Copy(text.ToCharArray(), 0, data, text.Length);
            Marshal.WriteInt16(data, text.Length * 2, 0);
            Native.GlobalUnlock(handle);
            if (Native.SetClipboardData(UnicodeText, handle) == 0) Native.GlobalFree(handle);
        }
        finally
        {
            Native.CloseClipboard();
        }
    }

    private static bool Open()
    {
        // Another process may briefly hold the clipboard.
        for (int i = 0; i < 5; i++)
        {
            if (Native.OpenClipboard(0)) return true;
            Thread.Sleep(20);
        }
        return false;
    }
}
