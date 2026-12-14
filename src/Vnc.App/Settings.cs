using System.IO;
using System.Text.Json;

namespace Vnc.App;

/// <summary>User preferences. Passwords are never stored.</summary>
public sealed class Settings
{
    public List<string> Recent { get; set; } = [];
    public int ColorMode { get; set; }
    public bool ViewerViewOnly { get; set; }
    public bool FitToWindow { get; set; } = true;
    public bool SystemKeys { get; set; } = true;
    public int Port { get; set; } = 5900;
    public int Screen { get; set; }
    public bool HostViewOnly { get; set; }
    public bool LocalOnly { get; set; }

    public static string Folder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VncSuite");

    private static string FilePath => Path.Combine(Folder, "settings.json");

    public static Settings Current { get; } = Load();

    public void Remember(string address)
    {
        Recent.RemoveAll(a => a.Equals(address, StringComparison.OrdinalIgnoreCase));
        Recent.Insert(0, address);
        if (Recent.Count > 10) Recent.RemoveRange(10, Recent.Count - 10);
        Save();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static Settings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Settings();
        }
    }
}
