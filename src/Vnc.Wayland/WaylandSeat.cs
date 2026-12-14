using System.Text;
using Vnc.Host;

namespace Vnc.Wayland;

/// <summary>One virtual keyboard and pointer, shared by all viewers.</summary>
public sealed class WaylandSeat : IDisposable
{
    private const int ButtonLeft = 0x110, ButtonRight = 0x111, ButtonMiddle = 0x112;

    private readonly WaylandSession _session;
    private readonly WaylandScreen _screen;
    private readonly uint _keyboard, _pointerManager;
    private readonly Keymap _keymap = new();
    private readonly object _lock = new();
    private readonly Dictionary<int, int> _down = []; // code to the number of viewers holding it
    private uint _pointer, _pointerOutput, _locked;

    public WaylandSeat(WaylandSession session, WaylandScreen screen)
    {
        _session = session;
        _screen = screen;
        uint manager = session.Bind("zwp_virtual_keyboard_manager_v1", 1, null);
        _keyboard = session.Connection.Create("zwp_virtual_keyboard_v1", null, manager, 0, session.Seat, Connection.NewId);
        _pointerManager = session.Bind("zwlr_virtual_pointer_manager_v1", 2, null);
        Upload();
        session.Connection.Roundtrip(); // surfaces a refusal now rather than at the first key press
    }

    public IInputSink CreateInput() => new Input(this);

    private static uint Now => (uint)Environment.TickCount64;

    private void Upload()
    {
        var text = Encoding.ASCII.GetBytes(_keymap.Render());
        using var memory = _session.Platform.CreateSharedMemory(text.Length + 1);
        text.CopyTo(memory.Bytes);
        memory.Bytes[text.Length] = 0;
        _session.Connection.Send(_keyboard, 0, 1u /* xkb text */, new Descriptor(memory.Fd), (uint)(text.Length + 1));
    }

    private void SendModifiers(uint masked = 0)
    {
        uint depressed = 0;
        foreach (int code in _down.Keys) depressed |= CodeModifier(code);
        _session.Connection.Send(_keyboard, 2, depressed & ~masked, 0u, _locked, 0u);
    }

    private static uint CodeModifier(int code) => code switch
    {
        42 or 54 => Keymap.Shift,
        29 or 97 => Keymap.Control,
        56 or 100 => Keymap.Alt,
        125 or 126 => Keymap.Super,
        84 => Keymap.Level3,
        _ => 0,
    };

    private void Press(int code)
    {
        _down.TryGetValue(code, out int holders);
        _down[code] = holders + 1;
        if (holders > 0) return;

        _session.Connection.Send(_keyboard, 1, Now, (uint)code, 1u);
        if (code == 58) _locked ^= Keymap.Lock;
        if (code == 69) _locked ^= Keymap.NumLock;
        if (CodeModifier(code) != 0 || code is 58 or 69) SendModifiers();
    }

    private void Release(int code)
    {
        if (!_down.TryGetValue(code, out int holders)) return;
        if (holders > 1)
        {
            _down[code] = holders - 1;
            return;
        }
        _down.Remove(code);
        _session.Connection.Send(_keyboard, 1, Now, (uint)code, 0u);
        if (CodeModifier(code) != 0) SendModifiers();
    }

    private uint Pointer()
    {
        // Bound to the captured output so that coordinates land on the screen being shown.
        var output = _screen.Output.Id;
        if (_pointer != 0 && output == _pointerOutput) return _pointer;

        var connection = _session.Connection;
        if (_pointer != 0) connection.Send(_pointer, 8);
        _pointerOutput = output;
        _pointer = _session.Version("zwlr_virtual_pointer_manager_v1") >= 2
            ? connection.Create("zwlr_virtual_pointer_v1", null, _pointerManager, 2, _session.Seat, output, Connection.NewId)
            : connection.Create("zwlr_virtual_pointer_v1", null, _pointerManager, 0, _session.Seat, Connection.NewId);
        return _pointer;
    }

    private void Move(int x, int y)
    {
        uint width = (uint)Math.Max(1, _screen.Width), height = (uint)Math.Max(1, _screen.Height);
        _session.Connection.Send(Pointer(), 1, Now, (uint)Math.Clamp(x, 0, (int)width - 1),
            (uint)Math.Clamp(y, 0, (int)height - 1), width, height);
    }

    private void Button(int button, bool down) =>
        _session.Connection.Send(Pointer(), 2, Now, (uint)button, down ? 1u : 0u);

    private void Wheel(uint axis, int direction)
    {
        var connection = _session.Connection;
        uint pointer = Pointer();
        connection.Send(pointer, 5, 0u /* wheel */);
        connection.Send(pointer, 7, Now, axis, 15 * 256 * direction /* 24.8 fixed */, direction);
    }

    private void EndFrame() => _session.Connection.Send(Pointer(), 4);

    public void Dispose()
    {
        if (_session.Connection.Failure is not null) return;
        lock (_lock)
        {
            _session.Connection.Send(_keyboard, 3);
            if (_pointer != 0) _session.Connection.Send(_pointer, 8);
        }
    }

    private sealed class Input(WaylandSeat seat) : IInputSink
    {
        private readonly Dictionary<uint, int> _held = [];
        private int _buttons;

        public void Key(uint keysym, bool down)
        {
            keysym = Keymap.Normalize(keysym);
            lock (seat._lock)
            {
                if (!down)
                {
                    Release(keysym);
                    return;
                }
                // Holding a key repeats inside the applications; a second press is not needed.
                if (keysym == 0 || _held.ContainsKey(keysym)) return;

                if (IsAltGrCharacter(keysym))
                {
                    TapWithoutControlAlt(keysym);
                    return;
                }

                int code = Resolve(keysym);
                if (code == 0) return;
                _held[keysym] = code;
                seat.Press(code);
            }
        }

        private uint HeldModifiers()
        {
            uint held = 0;
            foreach (uint sym in _held.Keys) held |= Keymap.Modifier(sym);
            return held;
        }

        /// <summary>Some viewers report AltGr as Ctrl+Alt around the finished character.</summary>
        private bool IsAltGrCharacter(uint keysym)
        {
            const uint both = Keymap.Control | Keymap.Alt;
            if ((HeldModifiers() & both) != both) return false;
            bool character = keysym is > 0x20 and < 0xFE00 or >= 0x01000000;
            return character && !(keysym < 0x7F && char.IsAsciiLetterOrDigit((char)keysym));
        }

        private void TapWithoutControlAlt(uint keysym)
        {
            int code = Spare(keysym);
            if (code == 0) return;
            seat.SendModifiers(Keymap.Control | Keymap.Alt);
            seat.Press(code);
            seat.Release(code);
            seat.SendModifiers();
        }

        private int Spare(uint keysym)
        {
            var busy = seat._down.Keys.ToHashSet();
            int code = seat._keymap.Spare(keysym, busy, out bool changed);
            if (changed)
            {
                seat.Upload();
                seat.SendModifiers();
            }
            return code;
        }

        private int Resolve(uint keysym)
        {
            uint held = HeldModifiers();
            bool command = (held & (Keymap.Control | Keymap.Alt | Keymap.Super)) != 0;
            bool shift = (held & Keymap.Shift) != 0;

            if (Keymap.TryFixed(keysym, out int code, out bool shifted))
            {
                bool printable = keysym is > 0x20 and < 0x7F;
                bool capsAffects = (seat._locked & Keymap.Lock) != 0 && keysym < 0x7F && char.IsAsciiLetter((char)keysym);
                // Shortcuts need the physical key; plain typing needs the exact character.
                if (!printable || command || shifted == shift && !capsAffects) return code;
            }

            return Spare(keysym);
        }

        private void Release(uint keysym)
        {
            // Viewers may release "a" after pressing "A" when Shift was let go first.
            if (!_held.Remove(keysym, out int code))
            {
                if (keysym > 0x7F || !char.IsAsciiLetter((char)keysym) || !_held.Remove(keysym ^ 0x20u, out code))
                    return;
            }
            seat.Release(code);
        }

        public void Pointer(int x, int y, int buttons)
        {
            lock (seat._lock)
            {
                seat.Move(x, y);
                int changed = buttons ^ _buttons;
                if ((changed & 1) != 0) seat.Button(ButtonLeft, (buttons & 1) != 0);
                if ((changed & 2) != 0) seat.Button(ButtonMiddle, (buttons & 2) != 0);
                if ((changed & 4) != 0) seat.Button(ButtonRight, (buttons & 4) != 0);

                int pressed = changed & buttons;
                if ((pressed & 8) != 0) seat.Wheel(0, -1);
                if ((pressed & 16) != 0) seat.Wheel(0, 1);
                if ((pressed & 32) != 0) seat.Wheel(1, -1);
                if ((pressed & 64) != 0) seat.Wheel(1, 1);
                seat.EndFrame();
                _buttons = buttons;
            }
        }

        public void ReleaseAll()
        {
            if (seat._session.Connection.Failure is not null) return;
            lock (seat._lock)
            {
                foreach (int code in _held.Values) seat.Release(code);
                _held.Clear();
                if (_buttons == 0) return;
                if ((_buttons & 1) != 0) seat.Button(ButtonLeft, false);
                if ((_buttons & 2) != 0) seat.Button(ButtonMiddle, false);
                if ((_buttons & 4) != 0) seat.Button(ButtonRight, false);
                seat.EndFrame();
                _buttons = 0;
            }
        }
    }
}
