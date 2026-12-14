namespace Vnc.Protocol;

/// <summary>X11 keysyms used on the wire, and their Windows virtual-key equivalents.</summary>
public static class Keysym
{
    public const uint BackSpace = 0xFF08, Tab = 0xFF09, Return = 0xFF0D, Escape = 0xFF1B, Delete = 0xFFFF;
    public const uint ShiftL = 0xFFE1, ShiftR = 0xFFE2, ControlL = 0xFFE3, ControlR = 0xFFE4;
    public const uint AltL = 0xFFE9, AltR = 0xFFEA, SuperL = 0xFFEB, SuperR = 0xFFEC, AltGr = 0xFE03;
    public const uint KeypadEnter = 0xFF8D, EuroSign = 0x20AC;

    private static readonly (uint Sym, ushort Vk)[] Pairs =
    [
        (BackSpace, 0x08), (Tab, 0x09), (Return, 0x0D), (0xFF13, 0x13), (0xFF14, 0x91), (Escape, 0x1B),
        (Delete, 0x2E), (0xFF50, 0x24), (0xFF51, 0x25), (0xFF52, 0x26), (0xFF53, 0x27), (0xFF54, 0x28),
        (0xFF55, 0x21), (0xFF56, 0x22), (0xFF57, 0x23), (0xFF61, 0x2C), (0xFF63, 0x2D), (0xFF67, 0x5D),
        (0xFF7F, 0x90), (0xFFAA, 0x6A), (0xFFAB, 0x6B), (0xFFAD, 0x6D), (0xFFAE, 0x6E), (0xFFAF, 0x6F),
        (ShiftL, 0xA0), (ShiftR, 0xA1), (ControlL, 0xA2), (ControlR, 0xA3), (0xFFE5, 0x14),
        (AltL, 0xA4), (AltR, 0xA5), (SuperL, 0x5B), (SuperR, 0x5C),
    ];

    private static readonly Dictionary<uint, ushort> ToVk = BuildToVk();
    private static readonly Dictionary<ushort, uint> ToSym = BuildToSym();

    private static Dictionary<uint, ushort> BuildToVk()
    {
        var map = Pairs.ToDictionary(p => p.Sym, p => p.Vk);
        for (ushort i = 0; i < 24; i++) map[0xFFBEu + i] = (ushort)(0x70 + i);
        for (ushort i = 0; i < 10; i++) map[0xFFB0u + i] = (ushort)(0x60 + i);
        map[KeypadEnter] = 0x0D;
        map[0xFFE7] = 0xA4; // Meta_L
        map[0xFFE8] = 0xA5; // Meta_R
        map[0xFE20] = 0x09; // ISO_Left_Tab
        return map;
    }

    private static Dictionary<ushort, uint> BuildToSym()
    {
        var map = Pairs.ToDictionary(p => p.Vk, p => p.Sym);
        for (ushort i = 0; i < 24; i++) map[(ushort)(0x70 + i)] = 0xFFBEu + i;
        for (ushort i = 0; i < 10; i++) map[(ushort)(0x60 + i)] = 0xFFB0u + i;
        map[0x10] = ShiftL;
        map[0x11] = ControlL;
        map[0x12] = AltL;
        return map;
    }

    public static bool TryGetVirtualKey(uint keysym, out ushort vk) => ToVk.TryGetValue(keysym, out vk);

    public static bool TryFromVirtualKey(ushort vk, out uint keysym) => ToSym.TryGetValue(vk, out keysym);

    public static uint FromChar(int codePoint) =>
        codePoint is >= 0x20 and <= 0x7E or >= 0xA0 and <= 0xFF ? (uint)codePoint : 0x01000000u | (uint)codePoint;

    public static bool TryGetChar(uint keysym, out int codePoint)
    {
        if (keysym is >= 0x20 and <= 0x7E or >= 0xA0 and <= 0xFF or EuroSign)
            codePoint = (int)keysym;
        else if (keysym is >= 0x01000100 and <= 0x0110FFFF && (keysym & 0x00FFF800) != 0x0000D800)
            codePoint = (int)(keysym & 0x00FFFFFF);
        else
            codePoint = 0;
        return codePoint != 0;
    }
}
