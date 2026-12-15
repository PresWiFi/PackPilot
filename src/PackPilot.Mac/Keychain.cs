namespace PackPilot.Mac;

/// <summary>The GitHub token for Windows runner tests, kept in the login Keychain (security add/find/delete-generic-password).</summary>
public static class Keychain
{
    const string Service = "PackPilot GitHub token", Account = "PackPilot";

    public static async Task<string?> GetAsync()
    {
        if (!Shell.IsMac) return null;
        try
        {
            var r = await Shell.RunAsync("/usr/bin/security", new[] { "find-generic-password", "-s", Service, "-a", Account, "-w" }, null, default, 30);
            return r.Code == 0 && r.Output.Trim().Length > 0 ? r.Output.Trim() : null;
        }
        catch { return null; }
    }

    public static async Task<bool> SetAsync(string token)
    {
        if (!Shell.IsMac) return false;
        var r = await Shell.RunAsync("/usr/bin/security", new[] { "add-generic-password", "-U", "-s", Service, "-a", Account, "-w", token }, null, default, 30);
        return r.Code == 0;
    }

    public static async Task DeleteAsync()
    {
        if (!Shell.IsMac) return;
        try { await Shell.RunAsync("/usr/bin/security", new[] { "delete-generic-password", "-s", Service, "-a", Account }, null, default, 30); } catch { }
    }
}
