using System.Runtime.InteropServices;
using Vnc.Protocol;

namespace Vnc.Host;

/// <summary>Replays one client's keyboard and mouse events through SendInput.</summary>
public sealed class WindowsInput(GdiScreen screen) : IInputSink
{
    /// <summary>Tags injected events so that a viewer on the same machine does not echo them back.</summary>
    public static readonly nint Marker = 0x564E43;

    private const int InputMouse = 0, InputKeyboard = 1;
    private const int KeyExtended = 1, KeyUp = 2, KeyUnicode = 4;

    private readonly record struct Stroke(ushort Vk, ushort Scan, int Flags);

    private readonly Dictionary<uint, Stroke[]> _held = [];
    private int _buttons;

    public void Key(uint keysym, bool down)
    {
        if (!down)
            Release(keysym);
        else if (Keysym.TryGetVirtualKey(keysym, out ushort vk))
            Press(keysym, [VirtualStroke(vk, keysym == Keysym.KeypadEnter)]);
        else if (Keysym.TryGetChar(keysym, out int codePoint))
            TypeCharacter(keysym, codePoint);
    }

    private bool Holding(uint a, uint b) => _held.ContainsKey(a) || _held.ContainsKey(b);

    private void TypeCharacter(uint keysym, int codePoint)
    {
        bool control = Holding(Keysym.ControlL, Keysym.ControlR);
        bool alt = Holding(Keysym.AltL, Keysym.AltR);
        bool command = control || alt || Holding(Keysym.SuperL, Keysym.SuperR);
        bool shift = Holding(Keysym.ShiftL, Keysym.ShiftR);
        short scan = codePoint <= 0xFFFF ? Native.VkKeyScan((char)codePoint) : (short)-1;
        bool mapped = scan != -1;
        bool plain = codePoint < 128 && char.IsAsciiLetterOrDigit((char)codePoint) || codePoint == ' ';

        // Some viewers report AltGr as Ctrl+Alt around the finished character.
        if (control && alt && !plain)
        {
            var modifiers = new[] { Keysym.ControlL, Keysym.ControlR, Keysym.AltL, Keysym.AltR }
                .Where(_held.ContainsKey).SelectMany(k => _held[k]).ToArray();
            foreach (var m in modifiers) Send(m with { Flags = m.Flags | KeyUp });
            var text = Unicode(codePoint);
            foreach (var s in text) Send(s);
            foreach (var s in text) Send(s with { Flags = s.Flags | KeyUp });
            foreach (var m in modifiers) Send(m);
            return;
        }

        // A real key press is preferred when the local layout produces exactly this character.
        bool caps = (Native.GetKeyState(0x14) & 1) != 0;
        bool exact = mapped && (scan >> 8 & 6) == 0 && (scan >> 8 & 1) == (shift ? 1 : 0)
                     && !(caps && codePoint <= 0xFFFF && char.IsLetter((char)codePoint));
        Press(keysym, mapped && (command || exact) ? [VirtualStroke((ushort)(scan & 0xFF), false)] : Unicode(codePoint));
    }

    private static Stroke[] Unicode(int codePoint) =>
        char.ConvertFromUtf32(codePoint).Select(c => new Stroke(0, c, KeyUnicode)).ToArray();

    private static Stroke VirtualStroke(ushort vk, bool forceExtended)
    {
        bool extended = forceExtended || vk is >= 0x21 and <= 0x28 or 0x2C or 0x2D or 0x2E
            or 0x5B or 0x5C or 0x5D or 0x6F or 0x90 or 0xA3 or 0xA5;
        return new Stroke(vk, (ushort)Native.MapVirtualKey(vk, 0), extended ? KeyExtended : 0);
    }

    private void Press(uint keysym, Stroke[] strokes)
    {
        _held[keysym] = strokes;
        foreach (var s in strokes) Send(s);
    }

    private void Release(uint keysym)
    {
        // Viewers may release "a" after pressing "A" when Shift was let go first.
        if (!_held.Remove(keysym, out var strokes))
        {
            if (keysym > 0xFF) return;
            char c = (char)keysym;
            uint other = char.IsUpper(c) ? char.ToLowerInvariant(c) : char.ToUpperInvariant(c);
            if (!_held.Remove(other, out strokes)) return;
        }
        foreach (var s in strokes) Send(s with { Flags = s.Flags | KeyUp });
    }

    private static void Send(Stroke s)
    {
        var input = new Native.INPUT { Type = InputKeyboard };
        input.Data.Keyboard = new Native.KEYBDINPUT { Vk = s.Vk, Scan = s.Scan, Flags = s.Flags, ExtraInfo = Marker };
        Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
    }

    public void Pointer(int x, int y, int buttons)
    {
        int left = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        int top = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        int width = Math.Max(2, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
        int height = Math.Max(2, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));
        int dx = (int)Math.Round((screen.Left + x - left) * 65535.0 / (width - 1));
        int dy = (int)Math.Round((screen.Top + y - top) * 65535.0 / (height - 1));

        Mouse(0x0001 | 0x8000 | 0x4000, dx, dy); // move, absolute, virtual desktop

        int changed = buttons ^ _buttons;
        if ((changed & 1) != 0) Mouse((buttons & 1) != 0 ? 0x0002 : 0x0004);
        if ((changed & 2) != 0) Mouse((buttons & 2) != 0 ? 0x0020 : 0x0040);
        if ((changed & 4) != 0) Mouse((buttons & 4) != 0 ? 0x0008 : 0x0010);

        // Buttons 4-7 are wheel clicks: one notch per press.
        int pressed = changed & buttons;
        if ((pressed & 8) != 0) Mouse(0x0800, data: 120);
        if ((pressed & 16) != 0) Mouse(0x0800, data: -120);
        if ((pressed & 32) != 0) Mouse(0x1000, data: -120);
        if ((pressed & 64) != 0) Mouse(0x1000, data: 120);
        _buttons = buttons;
    }

    private static void Mouse(int flags, int dx = 0, int dy = 0, int data = 0)
    {
        var input = new Native.INPUT { Type = InputMouse };
        input.Data.Mouse = new Native.MOUSEINPUT { Dx = dx, Dy = dy, MouseData = data, Flags = flags, ExtraInfo = Marker };
        Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
    }

    public void ReleaseAll()
    {
        foreach (uint keysym in _held.Keys.ToArray()) Release(keysym);
        if ((_buttons & 1) != 0) Mouse(0x0004);
        if ((_buttons & 2) != 0) Mouse(0x0040);
        if ((_buttons & 4) != 0) Mouse(0x0010);
        _buttons = 0;
    }
}
