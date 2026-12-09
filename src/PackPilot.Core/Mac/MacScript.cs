using System.Text;
using System.Text.RegularExpressions;

namespace PackPilot.Core.Mac;

/// <summary>
/// A macOS shell script for Intune (Devices > Scripts > macOS): reads it, finds what would trip the Intune agent,
/// and makes the copy that gets uploaded (LF line endings, no byte order mark).
/// </summary>
public static class MacScript
{
    public static readonly string[] Extensions = { ".sh", ".zsh", ".bash", ".command" };

    public static bool IsScript(string path) => Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>Intune's script frequency choices. "" = not configured: the script runs once.</summary>
    public static readonly (string Iso, string Label)[] Frequencies =
    {
        ("", "Not configured (runs once)"),
        ("PT15M", "Every 15 minutes"), ("PT30M", "Every 30 minutes"),
        ("PT1H", "Every 1 hour"), ("PT2H", "Every 2 hours"), ("PT3H", "Every 3 hours"),
        ("PT6H", "Every 6 hours"), ("PT12H", "Every 12 hours"),
        ("P1D", "Every 1 day"), ("P1W", "Every 1 week"),
    };

    public static string FrequencyLabel(string iso) => Frequencies.FirstOrDefault(f => f.Iso == iso).Label ?? iso;

    static readonly string[] KnownShells = { "/bin/sh", "/bin/bash", "/bin/zsh", "/bin/ksh", "/bin/csh", "/bin/tcsh", "/bin/dash" };

    /// <summary>The text as Intune should get it: no BOM, LF line endings, ending in a newline.</summary>
    public static string Normalize(byte[] bytes)
    {
        var text = new UTF8Encoding(false).GetString(bytes);
        if (text.StartsWith('﻿')) text = text[1..];
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return text.EndsWith('\n') ? text : text + "\n";
    }

    /// <summary>The #! line without the #!, or null when the script has none.</summary>
    public static string? Shebang(string text)
    {
        var first = text.TrimStart('﻿').Split('\n')[0].TrimEnd('\r');
        return first.StartsWith("#!") ? first[2..].Trim() : null;
    }

    /// <summary>The interpreter's name: "/bin/zsh" gives "zsh", "/usr/bin/env bash" gives "bash".</summary>
    public static string ShellName(string? shebang)
    {
        if (string.IsNullOrWhiteSpace(shebang)) return "";
        var parts = shebang.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var exe = Path.GetFileName(parts[0]) == "env" && parts.Length > 1 ? parts[1] : parts[0];
        return Path.GetFileName(exe);
    }

    /// <summary>The first comment block after the #! line, as a description.</summary>
    public static string Describe(string text)
    {
        var lines = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n').Skip(1))
        {
            var l = raw.Trim();
            if (l.Length == 0) { if (lines.Count > 0) break; continue; }
            if (!l.StartsWith('#')) break;
            l = l.TrimStart('#').Trim();
            if (Regex.IsMatch(l, @"^[-=*#~]{3,}$")) continue;   // divider lines
            l = Regex.Replace(l, @"^(description|synopsis|purpose|summary)\s*:\s*", "", RegexOptions.IgnoreCase);
            if (l.Length > 0) lines.Add(l);
            if (lines.Count == 4) break;
        }
        return string.Join(" ", lines);
    }

    /// <summary>What would fail in Intune or behave differently there. Problems that stop the build come first.</summary>
    public static List<string> Warnings(byte[] bytes)
    {
        var raw = new UTF8Encoding(false).GetString(bytes);
        var text = Normalize(bytes);
        var w = new List<string>();
        var shebang = Shebang(text);
        if (shebang == null) w.Add("No #! line. Intune needs one to know which shell runs the script, e.g. #!/bin/zsh.");
        else
        {
            var exe = shebang.Split(' ')[0];
            if (exe != "/usr/bin/env" && !KnownShells.Contains(exe) && !exe.StartsWith("/usr/bin/"))
                w.Add($"Interpreter {exe} is not part of macOS; it has to be on every Mac before the script runs.");
        }
        if (raw.StartsWith('﻿')) w.Add("UTF-8 byte order mark: removed when PackPilot builds.");
        if (raw.Contains("\r\n")) w.Add("Windows (CRLF) line endings: converted to LF when PackPilot builds (with CRLF the script fails on the Mac).");
        if (Regex.IsMatch(text, @"(^|[;&|`(]\s*|\s)sudo\s", RegexOptions.Multiline))
            w.Add("Uses sudo: not needed when Intune runs the script as root, and it waits for a password that never comes when run as the signed-in user.");
        if (Regex.IsMatch(text, @"(^|[;&|]\s*)read\s", RegexOptions.Multiline))
            w.Add("Uses read: Intune runs the script without a terminal, so there is nobody to type an answer.");
        return w;
    }

    /// <summary>com.packpilot.script.&lt;name&gt;, lower case, letters, digits and dashes.</summary>
    public static string DefaultPackageId(string name)
    {
        var id = Regex.Replace((name ?? "").ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return "com.packpilot.script." + (id.Length == 0 ? "script" : id);
    }

    public static bool ValidPackageId(string id) => Regex.IsMatch(id ?? "", @"^[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$");

    /// <summary>The marker file the package installs, so admins can see which PackPilot scripts ran on a Mac.</summary>
    public const string MarkerFolder = "/Library/Application Support/PackPilot/Scripts";

    /// <summary>
    /// The folders pkgbuild needs for a script delivered as an app: root/ holds a small marker file (an empty payload
    /// would leave no receipt for Intune to detect), scripts/postinstall is the script itself. Returns the pkgbuild arguments.
    /// </summary>
    public static string[] StagePackage(Project p, string staging, string outputPkg)
    {
        var a = p.App;
        var root = Path.Combine(staging, "root");
        var scripts = Path.Combine(staging, "scripts");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(scripts);
        File.WriteAllText(Path.Combine(root, a.MacScriptPackageId + ".txt"),
            $"{a.Name} {a.Version}\nInstalled by PackPilot: ran {a.SetupFileName} (SHA-256 {a.SourceSha256}) as its postinstall script.\n" +
            $"Receipt: pkgutil --pkg-info {a.MacScriptPackageId}\n", new UTF8Encoding(false));
        var post = Path.Combine(scripts, "postinstall");
        File.WriteAllText(post, Normalize(File.ReadAllBytes(a.SourcePath)), new UTF8Encoding(false));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(post, (UnixFileMode)Convert.ToInt32("755", 8));
        return new[]
        {
            "--root", root, "--scripts", scripts, "--identifier", a.MacScriptPackageId, "--version", a.Version,
            "--install-location", MarkerFolder, "--ownership", "recommended", outputPkg,
        };
    }

    public static void Analyze(AppDefinition app)
    {
        var bytes = File.ReadAllBytes(app.SourcePath);
        var text = Normalize(bytes);
        var shebang = Shebang(text);
        app.Kind = InstallerKind.MacScript;
        app.Engine = "mac-script";
        app.MacScriptInterpreter = shebang ?? "";
        app.EngineLabel = shebang == null ? "macOS shell script (no #! line)" : $"macOS shell script ({ShellName(shebang)})";
        app.Confidence = "high";
        app.Signature = "not applicable (script)";
        app.Name = Path.GetFileNameWithoutExtension(app.SourcePath);
        app.Version = "1.0";
        app.MacScriptPackageId = DefaultPackageId(app.Name);
        app.MacMinimumOs = "12.0";
        app.Description = Describe(text);
        var warnings = Warnings(bytes);
        app.AnalyzerNotes = string.Join("\n", warnings.Select(x => "Check: " + x));
    }
}
