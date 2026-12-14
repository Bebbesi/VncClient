using System.Runtime.InteropServices;
using System.Text;
using Vnc.Host;
using Vnc.Protocol;

namespace Vnc.App;

/// <summary>
/// Turns local key presses into keysyms through a low-level hook, so that combinations Windows
/// would normally take for itself can reach the remote computer.
/// </summary>
public sealed class KeyboardForwarder : IDisposable
{
    private delegate nint HookProc(int code, nint message, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyData
    {
        public int Vk, Scan, Flags, Time;
        public nint ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int id, HookProc proc, nint module, int thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(int vk, int scan, byte[] state, [Out] StringBuilder buffer, int size, int flags, nint layout);
    [DllImport("user32.dll")] private static extern nint GetKeyboardLayout(int thread);
    [DllImport("user32.dll")] private static extern short GetKeyState(int vk);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);

    private const int VkReturn = 0x0D, VkTab = 0x09, VkEscape = 0x1B, VkCapital = 0x14, VkNumLock = 0x90;
    private const int VkLWin = 0x5B, VkRWin = 0x5C, VkLControl = 0xA2, VkRMenu = 0xA5;
    private const int AltGrFakeControlScan = 0x21D;

    private readonly ScreenShortcuts _shortcuts;
    private readonly Action _toggleFullScreen;
    private readonly HookProc _proc; // kept alive for as long as the hook is installed
    private readonly Dictionary<int, uint> _held = [];
    private nint _hook;
    private bool _altGrPending;
    private char _dead;

    public bool SystemKeys { get; set; } = true;

    public KeyboardForwarder(ScreenShortcuts shortcuts, Action toggleFullScreen)
    {
        _shortcuts = shortcuts;
        _toggleFullScreen = toggleFullScreen;
        _proc = Callback;
    }

    public void Start()
    {
        if (_hook == 0) _hook = SetWindowsHookEx(13, _proc, GetModuleHandle(null), 0);
    }

    public void Stop()
    {
        if (_hook != 0) UnhookWindowsHookEx(_hook);
        _hook = 0;
        ReleaseAll();
    }

    public void ReleaseAll()
    {
        _shortcuts.Cancel();
        foreach (uint keysym in _held.Values) _shortcuts.Key(keysym, false);
        _held.Clear();
        _altGrPending = false;
        _dead = '\0';
    }

    private nint Callback(int code, nint message, nint data)
    {
        if (code >= 0)
        {
            var key = Marshal.PtrToStructure<KeyData>(data);
            // Keys injected by our own host come back here when viewing this same PC.
            if (key.ExtraInfo != WindowsInput.Marker && Handle(key))
                return 1;
        }
        return CallNextHookEx(_hook, code, message, data);
    }

    private bool Holds(params uint[] keysyms) => _held.Values.Any(keysyms.Contains);

    /// <returns>True to keep the key from reaching this computer.</returns>
    private bool Handle(KeyData key)
    {
        bool up = (key.Flags & 0x80) != 0;
        bool extended = (key.Flags & 0x01) != 0;
        int id = key.Vk | (extended ? 0x10000 : 0);
        // The number row by position: with other layouts these keys do not type digits unshifted.
        int digit = key.Vk is >= '1' and <= '9' ? key.Vk - '0' : 0;

        // AltGr arrives as a phantom left Ctrl followed by right Alt.
        if (key.Vk == VkLControl && key.Scan == AltGrFakeControlScan)
        {
            _altGrPending = !up;
            return true;
        }

        // Lock keys also act locally so that both ends agree on their state.
        bool local = key.Vk is VkCapital or VkNumLock;
        if (!SystemKeys)
        {
            bool modifier = key.Vk is >= 0xA0 and <= 0xA5;
            bool shell = key.Vk is VkLWin or VkRWin
                         || key.Vk == VkTab && Holds(Keysym.AltL, Keysym.AltR)
                         || key.Vk == VkEscape && Holds(Keysym.AltL, Keysym.AltR, Keysym.ControlL, Keysym.ControlR);
            if (shell) return false;
            local |= modifier;
        }

        if (up)
        {
            if (!_held.Remove(id, out uint released)) return false;
            _shortcuts.Key(released, false, digit);
            return !local;
        }

        if (_held.TryGetValue(id, out uint repeat))
        {
            _shortcuts.Key(repeat, true, digit);
            return !local;
        }

        if (key.Vk == VkReturn && Holds(Keysym.ControlL, Keysym.ControlR) && Holds(Keysym.AltL, Keysym.AltR))
        {
            ReleaseAll();
            _toggleFullScreen();
            return true;
        }

        uint keysym;
        if (key.Vk == VkRMenu && _altGrPending)
            keysym = Keysym.AltGr;
        else if (key.Vk == VkReturn && extended)
            keysym = Keysym.KeypadEnter;
        else if (!Keysym.TryFromVirtualKey((ushort)key.Vk, out keysym))
        {
            string text = Translate(key);
            if (text.Length == 0) return _dead != '\0';
            // Extra characters (a dead key that did not combine) are sent as taps.
            foreach (var rune in text.EnumerateRunes().SkipLast(1))
            {
                uint tap = Keysym.FromChar(rune.Value);
                _shortcuts.Key(tap, true);
                _shortcuts.Key(tap, false);
            }
            keysym = Keysym.FromChar(text.EnumerateRunes().Last().Value);
        }

        _held[id] = keysym;
        _shortcuts.Key(keysym, true, digit);
        return !local;
    }

    private string Translate(KeyData key)
    {
        var state = new byte[256];
        if (Holds(Keysym.ShiftL, Keysym.ShiftR)) state[0x10] = 0x80;
        if (Holds(Keysym.AltGr)) state[0x11] = state[0x12] = state[VkLControl] = state[VkRMenu] = 0x80;
        state[VkCapital] = (byte)(GetKeyState(VkCapital) & 1);

        var buffer = new StringBuilder(8);
        // Flag 4 leaves the system's dead-key state untouched.
        int count = ToUnicodeEx(key.Vk, key.Scan, state, buffer, buffer.Capacity, 4, GetKeyboardLayout(0));
        if (count < 0)
        {
            _dead = buffer.Length > 0 ? buffer[0] : '\0';
            return "";
        }
        if (count == 0) return "";

        string text = buffer.ToString(0, count);
        if (_dead == '\0' || char.IsControl(text[0])) return text;

        char mark = _dead switch
        {
            '´' or '\'' => '́',
            '`' => '̀',
            '^' => '̂',
            '¨' or '"' => '̈',
            '~' => '̃',
            '°' or '˚' => '̊',
            _ => '\0',
        };
        char dead = _dead;
        _dead = '\0';
        if (text == " ") return dead.ToString();
        string composed = mark == '\0' ? "" : (text + mark).Normalize(NormalizationForm.FormC);
        return composed.Length == 1 ? composed : dead + text;
    }

    public void Dispose() => Stop();
}
