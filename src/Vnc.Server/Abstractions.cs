namespace Vnc.Host;

/// <summary>A surface to share. Implementations are only called under the server's capture lock.</summary>
public interface IScreenSource
{
    int Width { get; }
    int Height { get; }

    /// <summary>0x00RRGGBB pixels, Width * Height long, refreshed by <see cref="Capture"/>.</summary>
    uint[] Pixels { get; }

    void Capture();
}

/// <summary>A source that can show one of several screens. Called under the capture lock.</summary>
public interface IScreenSelector : IScreenSource
{
    /// <summary>Names of the screens, in the order viewers number them.</summary>
    IReadOnlyList<string> Screens { get; }

    /// <summary>Index of the screen being shown, or -1 for all of them.</summary>
    int Current { get; }

    bool CanShowAll { get; }

    void Select(int index);
}

/// <summary>Input from one client. Coordinates are relative to the shared surface.</summary>
public interface IInputSink
{
    void Key(uint keysym, bool down);
    void Pointer(int x, int y, int buttons);
    void ReleaseAll();
}

public interface IClipboard
{
    /// <summary>Changes whenever the clipboard content does.</summary>
    uint Version { get; }

    string? Read();
    void Write(string text);
}
