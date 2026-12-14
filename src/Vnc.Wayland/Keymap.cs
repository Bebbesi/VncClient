using System.Text;

namespace Vnc.Wayland;

/// <summary>
/// The keymap of the virtual keyboard: a US layout on the usual evdev codes, so that shortcuts
/// bound to physical keys keep working, plus spare single-level keys for any other keysym.
/// Since every keysym can be given a key, the remote layout never limits what can be typed.
/// </summary>
public sealed class Keymap
{
    /// <summary>
    /// Codes that carry no symbol in the standard evdev layout (xkb codes are these plus 8, at most
    /// 255). Compositors such as Hyprland match shortcuts against their own layout, not the
    /// keyboard's, so a spare key on any other code can trigger a media or brightness shortcut.
    /// </summary>
    public static readonly IReadOnlyList<int> Spares = [89, 95, 112, 124, 141, 146, 160, 170, 175, 176, 211, 214, 222, 240];

    public const uint Shift = 1, Lock = 2, Control = 4, Alt = 8, NumLock = 16, Super = 64, Level3 = 128;

    private static readonly Dictionary<int, (uint Plain, uint Shifted)> Fixed = BuildFixed();
    private static readonly Dictionary<uint, (int Code, bool Shifted)> Lookup = BuildLookup();

    private readonly Dictionary<uint, int> _spares = [];
    private readonly LinkedList<uint> _recent = [];

    private static Dictionary<int, (uint, uint)> BuildFixed()
    {
        var keys = new Dictionary<int, (uint, uint)>();
        void Row(int first, string plain, string shifted)
        {
            for (int i = 0; i < plain.Length; i++) keys[first + i] = (plain[i], shifted[i]);
        }
        Row(2, "1234567890-=", "!@#$%^&*()_+");
        Row(16, "qwertyuiop[]", "QWERTYUIOP{}");
        Row(30, "asdfghjkl;'`", "ASDFGHJKL:\"~");
        Row(43, "\\zxcvbnm,./", "|ZXCVBNM<>?");
        Row(57, " ", " ");

        void Key(int code, uint sym) => keys[code] = (sym, 0);
        Key(1, 0xFF1B); Key(14, 0xFF08); Key(15, 0xFF09); Key(28, 0xFF0D);
        Key(29, 0xFFE3); Key(97, 0xFFE4); Key(42, 0xFFE1); Key(54, 0xFFE2);
        Key(56, 0xFFE9); Key(100, 0xFFEA); Key(125, 0xFFEB); Key(126, 0xFFEC);
        Key(84, 0xFE03); // AltGr
        Key(58, 0xFFE5); Key(69, 0xFF7F); Key(70, 0xFF14); Key(99, 0xFF61); Key(119, 0xFF13); Key(127, 0xFF67);
        Key(102, 0xFF50); Key(103, 0xFF52); Key(104, 0xFF55); Key(105, 0xFF51);
        Key(106, 0xFF53); Key(107, 0xFF57); Key(108, 0xFF54); Key(109, 0xFF56);
        Key(110, 0xFF63); Key(111, 0xFFFF);
        for (int i = 0; i < 10; i++) Key(59 + i, (uint)(0xFFBE + i)); // F1 to F10
        Key(87, 0xFFC8); Key(88, 0xFFC9);                             // F11, F12
        for (int i = 0; i < 12; i++) Key(183 + i, (uint)(0xFFCA + i)); // F13 to F24
        int[] keypad = [82, 79, 80, 81, 75, 76, 77, 71, 72, 73];
        for (int i = 0; i < 10; i++) Key(keypad[i], (uint)(0xFFB0 + i));
        Key(55, 0xFFAA); Key(74, 0xFFAD); Key(78, 0xFFAB); Key(83, 0xFFAE); Key(96, 0xFF8D); Key(98, 0xFFAF);
        return keys;
    }

    private static Dictionary<uint, (int, bool)> BuildLookup()
    {
        var lookup = new Dictionary<uint, (int, bool)>();
        foreach (var (code, (plain, shifted)) in Fixed.OrderBy(k => k.Key))
        {
            lookup.TryAdd(plain, (code, false));
            if (shifted != 0) lookup.TryAdd(shifted, (code, true));
        }
        return lookup;
    }

    /// <summary>Maps keysyms that are variants of a key on the fixed layout.</summary>
    public static uint Normalize(uint keysym) => keysym switch
    {
        0xFE20 => 0xFF09,         // ISO_Left_Tab, sent for Shift+Tab
        0xFFE7 => 0xFFE9,         // Meta_L
        0xFFE8 => 0xFFEA,         // Meta_R
        _ => keysym,
    };

    public static uint Modifier(uint keysym) => keysym switch
    {
        0xFFE1 or 0xFFE2 => Shift,
        0xFFE3 or 0xFFE4 => Control,
        0xFFE9 or 0xFFEA => Alt,
        0xFFEB or 0xFFEC => Super,
        0xFE03 => Level3,
        _ => 0,
    };

    public static bool TryFixed(uint keysym, out int code, out bool shifted)
    {
        bool found = Lookup.TryGetValue(keysym, out var entry);
        (code, shifted) = entry;
        return found;
    }

    /// <summary>The spare key carrying a keysym, assigning one if needed.</summary>
    /// <param name="inUse">Codes that are held down and must not be reassigned.</param>
    /// <param name="changed">True when the keymap has to be uploaded again.</param>
    /// <returns>The code, or 0 when every spare key is held down.</returns>
    public int Spare(uint keysym, IReadOnlySet<int> inUse, out bool changed)
    {
        changed = false;
        if (_spares.TryGetValue(keysym, out int code))
        {
            _recent.Remove(keysym);
            _recent.AddLast(keysym);
            return code;
        }

        if (_spares.Count < Spares.Count)
        {
            code = Spares[_spares.Count];
        }
        else
        {
            uint oldest = _recent.FirstOrDefault(k => !inUse.Contains(_spares[k]));
            if (oldest == 0) return 0;
            code = _spares[oldest];
            _spares.Remove(oldest);
            _recent.Remove(oldest);
        }
        _spares[keysym] = code;
        _recent.AddLast(keysym);
        changed = true;
        return code;
    }

    /// <summary>The keymap in XKB text form. Key names are limited to four characters for XWayland.</summary>
    public string Render()
    {
        var keys = Fixed.Select(k => (Code: k.Key, k.Value.Plain, k.Value.Shifted))
            .Concat(_spares.Select(s => (Code: s.Value, Plain: s.Key, Shifted: 0u)))
            .OrderBy(k => k.Code)
            .ToArray();

        var text = new StringBuilder();
        text.Append("xkb_keymap {\nxkb_keycodes \"vncsuite\" {\nminimum = 8;\nmaximum = 255;\n");
        foreach (var key in keys) text.Append($"<I{key.Code + 8}> = {key.Code + 8};\n");
        text.Append("};\nxkb_types \"vncsuite\" { include \"complete\" };\n");
        text.Append("xkb_compatibility \"vncsuite\" { include \"complete\" };\n");
        text.Append("xkb_symbols \"vncsuite\" {\n");
        // Without a name, desktop shells announce a change to a layout called "error".
        text.Append("name[group1] = \"English (US)\";\n");
        foreach (var key in keys)
        {
            text.Append($"key <I{key.Code + 8}> {{ [ 0x{key.Plain:X}");
            if (key.Shifted != 0) text.Append($", 0x{key.Shifted:X}");
            text.Append(" ] };\n");
        }
        string Names(params int[] codes) => string.Join(", ", codes.Select(c => $"<I{c + 8}>"));
        text.Append($"modifier_map Shift {{ {Names(42, 54)} }};\n");
        text.Append($"modifier_map Lock {{ {Names(58)} }};\n");
        text.Append($"modifier_map Control {{ {Names(29, 97)} }};\n");
        text.Append($"modifier_map Mod1 {{ {Names(56, 100)} }};\n");
        text.Append($"modifier_map Mod2 {{ {Names(69)} }};\n");
        text.Append($"modifier_map Mod4 {{ {Names(125, 126)} }};\n");
        text.Append($"modifier_map Mod5 {{ {Names(84)} }};\n");
        text.Append("};\n};\n");
        return text.ToString();
    }
}
