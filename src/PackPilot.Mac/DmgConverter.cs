namespace PackPilot.Mac;

/// <summary>
/// Turns a drag-and-drop .dmg into an unsigned component .pkg with the bundled Bash scripts
/// (Bash/Convert-DmgToIntunePkg.sh for one file, Bash/Convert-DmgDirectoryToIntunePkg.sh for a folder).
/// </summary>
public static class DmgConverter
{
    public static string ScriptsFolder => Path.Combine(AppContext.BaseDirectory, "Bash");
    public static string SingleScript => Path.Combine(ScriptsFolder, "Convert-DmgToIntunePkg.sh");
    public static string FolderScript => Path.Combine(ScriptsFolder, "Convert-DmgDirectoryToIntunePkg.sh");

    public record Outcome(bool Ok, string Pkg, string Output, IReadOnlyList<string> Apps);

    /// <summary>
    /// Converts <paramref name="dmg"/> to <paramref name="pkg"/>. <paramref name="appName"/> picks one app when the
    /// image holds several; on failure for that reason, <see cref="Outcome.Apps"/> lists them.
    /// </summary>
    public static async Task<Outcome> ConvertAsync(string dmg, string pkg, string? appName, Action<string> line, CancellationToken ct)
    {
        var args = new List<string> { SingleScript, dmg, pkg };
        if (!string.IsNullOrEmpty(appName)) args.Add(appName);
        var r = await Shell.RunAsync("/bin/bash", args, line, ct, 3600);
        // On "Found N matching apps", the script prints each app's path in the mounted image.
        var apps = r.Output.Split('\n').Select(l => l.Trim())
            .Where(l => l.EndsWith(".app") && l.StartsWith("/"))
            .Select(Path.GetFileName).OfType<string>().Distinct().ToList();
        return new Outcome(r.Code == 0 && File.Exists(pkg), pkg, r.Output, apps);
    }

    /// <summary>Converts every .dmg under <paramref name="folder"/> to a .pkg beside it. Returns the script's exit code.</summary>
    public static async Task<int> ConvertFolderAsync(string folder, Action<string> line, CancellationToken ct) =>
        (await Shell.RunAsync("/bin/bash", new[] { FolderScript, folder }, line, ct, 6 * 3600)).Code;
}
