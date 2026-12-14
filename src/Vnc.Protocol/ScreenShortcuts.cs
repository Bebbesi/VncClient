namespace Vnc.Protocol;

/// <summary>
/// Turns Super+1 to Super+9 into screen switching. While the host has several screens, the Super key
/// is held back until it is clear what it is for, so that the remote computer never sees it as part
/// of a switch and does not open its start menu or launcher afterwards.
/// </summary>
/// <param name="send">Forwards a key to the host.</param>
/// <param name="screens">How many screens the host has.</param>
/// <param name="select">Shows a screen, counted from zero.</param>
public sealed class ScreenShortcuts(Action<uint, bool> send, Func<int> screens, Action<int> select)
{
    private readonly Dictionary<uint, bool> _held = []; // Super keys not forwarded yet; true once used
    private readonly HashSet<uint> _forwarded = [];     // modifiers the host currently sees as down
    private readonly HashSet<uint> _dropped = [];       // Super keys whose release must not be sent
    private readonly HashSet<int> _digits = [];         // digits whose release must not be sent

    private static bool IsSuper(uint keysym) => keysym is Keysym.SuperL or Keysym.SuperR;

    private static bool IsModifier(uint keysym) => keysym is >= Keysym.ShiftL and <= Keysym.SuperR or Keysym.AltGr;

    /// <param name="digit">1 to 9 for the keys of the number row, whatever they type; otherwise 0.</param>
    public void Key(uint keysym, bool down, int digit = 0)
    {
        if (down) Press(keysym, digit);
        else Release(keysym, digit);
    }

    private void Press(uint keysym, int digit)
    {
        _dropped.Remove(keysym);
        if (IsSuper(keysym) && !_forwarded.Contains(keysym) && screens() > 1)
        {
            _held.TryAdd(keysym, false); // a repeat changes nothing
            return;
        }
        if (digit > 0 && _digits.Contains(digit)) return;

        bool alone = _forwarded.All(IsSuper); // Super+Shift+1 and the like belong to the host
        if (digit > 0 && _held.Count > 0 && alone && digit <= screens())
        {
            foreach (uint key in _held.Keys.ToArray()) _held[key] = true;
            _digits.Add(digit);
            select(digit - 1);
            return;
        }

        Flush();
        Forward(keysym, true);
    }

    private void Release(uint keysym, int digit)
    {
        if (digit > 0 && _digits.Remove(digit)) return;
        if (_dropped.Remove(keysym)) return;
        if (_held.Remove(keysym, out bool used))
        {
            if (used) return;
            Forward(keysym, true); // Super on its own
        }
        Forward(keysym, false);
    }

    private void Forward(uint keysym, bool down)
    {
        if (IsModifier(keysym))
        {
            if (down) _forwarded.Add(keysym);
            else _forwarded.Remove(keysym);
        }
        send(keysym, down);
    }

    /// <summary>Forwards a held Super key now, for a click, a drag or the wheel.</summary>
    public void Flush()
    {
        foreach (uint key in _held.Keys) Forward(key, true);
        _held.Clear();
    }

    /// <summary>Forgets a held Super key, when the window loses the keyboard.</summary>
    public void Cancel()
    {
        _dropped.UnionWith(_held.Keys);
        _held.Clear();
        _digits.Clear();
    }
}
