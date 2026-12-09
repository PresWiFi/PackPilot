using System.Runtime.InteropServices;
using System.Text.Json;
using PackPilot.Core;
using PackPilot.Core.Mac;

namespace PackPilot.Mac;

/// <summary>
/// Runs a macOS shell script on this Mac the way the Intune agent would: the built copy, through its #! line, as root
/// (through the macOS password prompt) or as the signed-in user, and checks that it exits with 0.
/// </summary>
public class ScriptTest
{
    readonly Project _p;
    readonly Action<string> _log;
    readonly List<SandboxStep> _steps = new();

    public ScriptTest(Project p, Action<string> log) { _p = p; _log = log; }

    void Step(string name, bool ok, string detail, bool counts = true)
    {
        _steps.Add(new SandboxStep { Step = name, Ok = ok, Detail = detail.Trim(), Warning = !counts && !ok });
        _log($"{(ok ? "ok  " : counts ? "FAIL" : "warn")}  {name}");
    }

    public async Task<SandboxResult> RunAsync(bool forgetAfter, CancellationToken ct)
    {
        var a = _p.App;
        var runId = "mac-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var outDir = Path.Combine(_p.SandboxDir, runId);
        Directory.CreateDirectory(outDir);
        var macVersion = (await Shell.RunAsync("/usr/bin/sw_vers", new[] { "-productVersion" })).Output.Trim();
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x86_64";
        var where = $"This Mac (macOS {macVersion}, {arch})";
        // A script app's package holds the script as postinstall; check the same cleaned-up text.
        var script = _p.PackageFile;
        if (a.IsScriptApp)
        {
            script = Path.Combine(outDir, "postinstall");
            await File.WriteAllTextAsync(script, MacScript.Normalize(await File.ReadAllBytesAsync(a.SourcePath, ct)), ct);
        }
        var text = await File.ReadAllTextAsync(script, ct);
        var shebang = MacScript.Shebang(text) ?? "";
        var started = DateTime.Now;
        string output = "";
        int code = -1;

        // 1. The interpreter is on this Mac.
        var parts = shebang.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool viaEnv = parts.Length > 1 && Path.GetFileName(parts[0]) == "env";
        string? interpreter = viaEnv
            ? (await Shell.RunAsync("/bin/sh", new[] { "-c", "command -v " + Shell.Q(parts[1]) })).Output.Trim() is { Length: > 0 } found ? found : null
            : parts.Length > 0 && File.Exists(parts[0]) ? parts[0] : null;
        Step("Interpreter", interpreter != null, interpreter != null ? $"#!{shebang} ({interpreter})"
            : $"#!{shebang}: not found on this Mac. Intune runs the script with it, so it fails on Macs without it.");

        // 2. Syntax check for the shells that have one.
        var shell = MacScript.ShellName(shebang);
        if (interpreter != null && shell is "sh" or "bash" or "zsh" or "ksh" or "dash")
        {
            var r = await Shell.RunAsync(interpreter, new[] { "-n", script }, null, ct, 60);
            Step("Syntax check", r.Code == 0, r.Code == 0 ? $"{shell} -n found no syntax errors." : r.Output);
        }

        // 3. Run it: install the package (script app), or run the script itself.
        if (_steps.All(s => s.Ok) && a.IsScriptApp)
            (code, output) = await InstallPackageAsync(forgetAfter, started, ct);
        else if (_steps.All(s => s.Ok))
        {
            var dir = Directory.CreateTempSubdirectory("packpilot-script-").FullName;
            try
            {
                var copy = Path.Combine(dir, a.SetupFileName);
                File.Copy(script, copy);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(copy, (UnixFileMode)Convert.ToInt32("755", 8));
                if (a.MacScriptRunAsUser)
                {
                    _log($"Running {a.SetupFileName} as {Environment.UserName}...");
                    var r = await Shell.RunAsync(copy, Array.Empty<string>(), l => _log("  " + l), ct, 1800);
                    (code, output) = (r.Code, r.Output);
                }
                else
                {
                    _log($"Running {a.SetupFileName} as root. Enter your password in the macOS prompt.");
                    var r = await Shell.RunAsAdminAsync($"cd / && {Shell.Q(copy)}", $"PackPilot wants to run {a.SetupFileName} as root to test it.", ct, 1800);
                    (code, output) = (r.Code, r.Output);
                    foreach (var l in output.Split('\n').Take(200)) _log("  " + l);
                }
                var secs = (int)(DateTime.Now - started).TotalSeconds;
                Step($"Run as {(a.MacScriptRunAsUser ? "signed-in user" : "root")}", code == 0,
                    code == 0 ? $"Exit code 0 after {secs} s. Intune reports this as success."
                    : output.Contains("(timed out after") ? "Stopped after 30 minutes without finishing."
                    : $"Exit code {code} after {secs} s. Intune reports a non-zero exit code as failed" +
                      (a.MacScriptRetries > 0 ? $" and retries up to {a.MacScriptRetries} time(s)." : "."));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Step("Run as root", false, "Cancelled at the password prompt; the script did not run.");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        await File.WriteAllTextAsync(Path.Combine(outDir, "output.log"), output, CancellationToken.None);
        if (a.IsScriptApp && File.Exists(_p.ScriptPkgFile))
        {
            var files = await Shell.RunAsync("/usr/sbin/pkgutil", new[] { "--payload-files", _p.ScriptPkgFile });
            await File.WriteAllTextAsync(Path.Combine(outDir, "payload.txt"), files.Output, CancellationToken.None);
        }
        var result = new SandboxResult
        {
            RunId = runId,
            Where = where,
            App = a.Name,
            RunAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Verdict = _steps.Any(s => !s.Ok && !s.Warning) ? "FAIL" : _steps.Any(s => s.Warning) ? "PASS (with warnings)" : "PASS",
            Steps = _steps,
            ResultsFolder = outDir,
            InstallExitCode = code,
            InstallSeconds = (int)(DateTime.Now - started).TotalSeconds,
            InstallOutput = output.Length > 20000 ? output[^20000..] : output,
            PackageSha256 = _p.Package?.PackageSha256 ?? "",
        };
        await File.WriteAllTextAsync(Path.Combine(outDir, "result.json"), JsonSerializer.Serialize(result, Project.JsonOpts), CancellationToken.None);
        return result;
    }

    /// <summary>Installs the script's .pkg as root, then checks the receipt Intune detects. Optionally forgets it again.</summary>
    async Task<(int Code, string Output)> InstallPackageAsync(bool forgetAfter, DateTime started, CancellationToken ct)
    {
        var a = _p.App;
        var pkg = _p.ScriptPkgFile;
        var id = a.MacScriptPackageId;
        int code;
        string output;
        try
        {
            _log($"Installing {Path.GetFileName(pkg)} (runs {a.SetupFileName} as root). Enter your password in the macOS prompt.");
            // The script's output goes to /var/log/install.log; the lines from this install are added after installer's own.
            var r = await Shell.RunAsAdminAsync(
                $"mark=$(/usr/bin/wc -l < /var/log/install.log)\n" +
                $"/usr/sbin/installer -pkg {Shell.Q(pkg)} -target / -verboseR\nrc=$?\n" +
                "echo '--- /var/log/install.log (this install) ---'\n" +
                "/usr/bin/tail -n +$((mark + 1)) /var/log/install.log | /usr/bin/grep -E 'postinstall|package_script_service|Install(er)?:' | /usr/bin/tail -n 300\n" +
                "exit $rc", $"PackPilot wants to install {Path.GetFileName(pkg)} to test it.", ct, 1800);
            (code, output) = (r.Code, r.Output);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Step("Install", false, "Cancelled at the password prompt; nothing was installed.");
            return (-1, "");
        }
        foreach (var l in output.Split('\n').TakeLast(40)) _log("  " + l);
        var secs = (int)(DateTime.Now - started).TotalSeconds;
        Step("Install (runs the script)", code == 0, code == 0
            ? $"installer -pkg finished after {secs} s; the script exited with 0."
            : $"installer -pkg failed (exit {code}) after {secs} s. A script that exits non-zero fails the install; its output is below and in /var/log/install.log.");
        if (code != 0) return (code, output);

        var info = await Shell.RunAsync("/usr/sbin/pkgutil", new[] { "--pkg-info", id });
        var version = info.Output.Split('\n').FirstOrDefault(l => l.StartsWith("version:"))?["version:".Length..].Trim() ?? "";
        Step("Detection (receipt)", info.Code == 0 && version == a.Version, info.Code != 0
            ? $"No receipt {id} after the install, so Intune would report it as not installed."
            : version == a.Version ? $"Receipt {id} version {version}: Intune reports the app installed."
            : $"Receipt {id} has version {version}, expected {a.Version}.");

        if (forgetAfter)
        {
            try
            {
                var marker = Path.Combine(MacScript.MarkerFolder, id + ".txt");
                var r = await Shell.RunAsAdminAsync($"/usr/sbin/pkgutil --forget {Shell.Q(id)}\n/bin/rm -f {Shell.Q(marker)}",
                    "PackPilot wants to remove the test's package receipt.", ct);
                Step("Forget receipt after test", r.Code == 0, $"Forgot {id} and removed {marker}. The script's own changes stay.\n{r.Output}", counts: false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Step("Forget receipt after test", false, "Cancelled at the password prompt; the receipt is still there.", counts: false);
            }
        }
        return (code, output);
    }
}
