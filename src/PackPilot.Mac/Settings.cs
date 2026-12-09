using System.Text.Json;

namespace PackPilot.Mac;

/// <summary>A few remembered values (output folder, Intune tenant), in ~/Library/Application Support/PackPilot/settings.json.</summary>
public static class Settings
{
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "PackPilot");
    static readonly string FilePath = Path.Combine(Folder, "settings.json");

    static Dictionary<string, string> Load()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? new(); }
        catch { return new(); }
    }

    public static string? Get(string key) => Load().TryGetValue(key, out var v) ? v : null;

    public static void Set(string key, string value)
    {
        try
        {
            var s = Load();
            s[key] = value;
            Directory.CreateDirectory(Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(s));
        }
        catch { }
    }

    public static string DefaultOutput => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "PackPilot");
}
