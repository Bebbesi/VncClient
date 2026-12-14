namespace Vnc.Protocol;

/// <summary>
/// The screens a host can show: VncSuite's own extension of RFB. A viewer asks for it by listing
/// <see cref="Encodings.ScreenList"/>; only then does the host describe its screens, and only a
/// viewer that has been told about them sends <see cref="SelectMessage"/>. Other software sees
/// plain RFB.
/// </summary>
/// <param name="Current">Index of the screen being shown, or -1 for all of them at once.</param>
/// <param name="HasAll">Whether all screens can be shown together.</param>
public sealed record ScreenList(IReadOnlyList<string> Names, int Current, bool HasAll)
{
    /// <summary>Client message type: this byte, the screen (255 for all), two bytes of padding.</summary>
    public const int SelectMessage = 200;

    private const int All = 255, MaxScreens = 32;

    public bool Contains(int index) => index == -1 ? HasAll : index >= 0 && index < Names.Count;

    public bool SameAs(ScreenList? other) =>
        other is not null && Current == other.Current && HasAll == other.HasAll && Names.SequenceEqual(other.Names);

    /// <summary>Writes the pseudo-rectangle and its payload.</summary>
    public void Write(RfbWriter w)
    {
        int count = Math.Min(Names.Count, MaxScreens);
        w.Rect(new RfbRect(Current + 1, count, HasAll ? 1 : 0, 0), Encodings.ScreenList);
        for (int i = 0; i < count; i++) w.Text(Names[i]);
    }

    /// <summary>Reads the payload that follows the rectangle header.</summary>
    public static ScreenList Read(RfbReader reader, RfbRect header)
    {
        if (header.Y > MaxScreens) throw new VncException("The server described an impossible number of screens.");
        var names = new string[header.Y];
        for (int i = 0; i < names.Length; i++) names[i] = reader.Text(200);
        return new ScreenList(names, header.X - 1, header.Width != 0);
    }

    public static byte[] Select(int index) =>
        new RfbWriter(4).U8(SelectMessage).U8(index < 0 ? All : index).U16(0).ToArray();

    public static int ReadSelection(int value) => value == All ? -1 : value;
}
