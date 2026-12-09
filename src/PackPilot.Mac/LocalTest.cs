using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using PackPilot.Core;
using PackPilot.Core.Mac;

namespace PackPilot.Mac;

/// <summary>
/// Tests a .pkg or .dmg on this Mac the way Intune would install it: signature and Gatekeeper checks, a real install
/// as root (installer -pkg, or copying the .app bundles to /Applications for a DMG), then whether each expected
/// bundle ID is installed at the expected version, which is how Intune decides the app is installed.
/// Optionally removes what it installed afterwards.
/// </summary>
public class LocalTest
{
    readonly Project _p;
    readonly Action<string> _log;
    readonly List<SandboxStep> _steps = new();
    readonly StringBuilder _commands = new();

    public LocalTest(Project p, Action<string> log) { _p = p; _log = log; }

    void Step(string name, bool ok, string detail, bool counts = true)
    {
        _steps.Add(new SandboxStep { Step = name, Ok = ok, Detail = Short(detail, 12), Warning = !counts && !ok });
        _log($"{(ok ? "ok  " : counts ? "FAIL" : "warn")}  {name}");
    }

    static string Short(string text, int lines) => string.Join("\n", text.Trim().Split('\n').Take(lines)).Trim();

    async Task<Shell.Result> Run(string file, params string[] args)
    {
        var r = await Shell.RunAsync(file, args, null, CancellationToken.None, 600);
        _commands.Append("$ ").Append(file).Append(' ').AppendJoin(' ', args).Append('\n').Append(r.Output).Append($"\n(exit {r.Code})\n\n");
        return r;
    }

    async Task<string> BundleValue(string app, string key)
    {
        var r = await Shell.RunAsync("/usr/libexec/PlistBuddy", new[] { "-c", $"Print :{key}", Path.Combine(app, "Contents", "Info.plist") });
        return r.Code == 0 ? r.Output.Trim() : "";
    }

    async Task<(string Id, string Version)> BundleInfo(string app)
    {
        var id = await BundleValue(app, "CFBundleIdentifier");
        var v = await BundleValue(app, "CFBundleShortVersionString");
        if (v.Length == 0) v = await BundleValue(app, "CFBundleVersion");
        return (id, v);
    }

    /// <summary>The expected path first, then Spotlight, then the usual app folders.</summary>
    async Task<string?> FindApp(string bundleId, string hint)
    {
        if (hint.Length > 0 && Directory.Exists(hint) && await BundleValue(hint, "CFBundleIdentifier") == bundleId) return hint;
        var md = await Shell.RunAsync("/usr/bin/mdfind", new[] { $"kMDItemCFBundleIdentifier == '{bundleId.Replace("'", "")}'" }, null, CancellationToken.None, 60);
        foreach (var line in md.Output.Split('\n').Select(l => l.Trim()).Where(l => l.EndsWith(".app")))
            if (await BundleValue(line, "CFBundleIdentifier") == bundleId) return line;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var root in new[] { "/Applications", Path.Combine(home, "Applications") })
            foreach (var app in AppBundles(root, 3))
                if (await BundleValue(app, "CFBundleIdentifier") == bundleId) return app;
        return null;
    }

    static IEnumerable<string> AppBundles(string dir, int depth)
    {
        if (depth < 0 || !Directory.Exists(dir)) yield break;
        string[] subs;
        try { subs = Directory.GetDirectories(dir); } catch { yield break; }
        foreach (var d in subs)
        {
            if (d.EndsWith(".app")) yield return d;
            else if (!new FileInfo(d).Attributes.HasFlag(FileAttributes.ReparsePoint))
                foreach (var a in AppBundles(d, depth - 1)) yield return a;
        }
    }

    static int[] VersionParts(string v) => v.Replace('-', '.').Split('.')
        .Select(p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out var n) ? n : 0).ToArray();

    static int CompareVersions(string a, string b)
    {
        var x = VersionParts(a); var y = VersionParts(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            int c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    async Task<HashSet<string>> Receipts() =>
        (await Shell.RunAsync("/usr/sbin/pkgutil", new[] { "--pkgs" })).Output.Split('\n').Select(s => s.Trim()).Where(s => s.Length > 0).ToHashSet();

    async Task<bool> HaveDeveloperTools() => (await Shell.RunAsync("/usr/bin/xcode-select", new[] { "-p" })).Code == 0;

    public async Task<SandboxResult> RunAsync(bool removeAfter, CancellationToken ct)
    {
        var a = _p.App;
        var file = a.SourcePath;
        bool pkg = a.Kind == InstallerKind.MacPkg;
        var runId = "mac-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var outDir = Path.Combine(_p.SandboxDir, runId);
        Directory.CreateDirectory(outDir);
        var started = DateTime.Now;

        var macVersion = (await Run("/usr/bin/sw_vers", "-productVersion")).Output.Trim();
        var arch = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x86_64";
        var where = $"This Mac (macOS {macVersion}, {arch})";
        if (a.MacMinimumOs.Length > 0)
        {
            bool ok = CompareVersions(macVersion, a.MacMinimumOs) >= 0;
            Step("macOS version", ok, $"This Mac has macOS {macVersion}; the app needs {a.MacMinimumOs} or later." +
                (ok ? "" : " This result can't say whether the app works on supported Macs."), counts: false);
        }

        // An app that is already installed makes detection meaningless, and macOS skips installing an older bundle over a newer one.
        var before = new Dictionary<string, (string Path, string Version)>();
        foreach (var b in a.MacApps)
        {
            ct.ThrowIfCancellationRequested();
            if (await FindApp(b.Id, b.Path) is { } found)
            {
                var v = (await BundleInfo(found)).Version;
                before[b.Id] = (found, v);
                Step($"Already on this Mac: {b.Id}", false,
                    $"{found} (version {v}) was installed before the test, so detection may see that copy, and macOS skips installing an older version over a newer one. " +
                    "Remove it first, or test on another Mac.", counts: false);
            }
        }
        var receiptsBefore = await Receipts();
        bool devTools = await HaveDeveloperTools();
        string installOutput = "";

        if (pkg)
        {
            var sig = await Run("/usr/sbin/pkgutil", "--check-signature", file);
            Step("Package signature", sig.Code == 0, sig.Output, counts: false);
            var gk = await Run("/usr/sbin/spctl", "--assess", "--type", "install", "-vv", file);
            Step("Gatekeeper (installer)", gk.Code == 0, gk.Output, counts: false);
            if (devTools)
            {
                var st = await Run("/usr/bin/xcrun", "stapler", "validate", file);
                Step("Notarization ticket stapled", st.Code == 0, st.Output, counts: false);
            }
            ct.ThrowIfCancellationRequested();
            _log("Installing. Enter your password in the macOS prompt.");
            var t0 = DateTime.Now;
            var r = await Shell.RunAsAdminAsync($"/usr/sbin/installer -pkg {Shell.Q(file)} -target / -verboseR",
                $"PackPilot wants to install {a.Name} {a.Version} to test it.", ct);
            installOutput = r.Output;
            Step("Install (installer -pkg)", r.Code == 0, $"exit {r.Code} after {(int)(DateTime.Now - t0).TotalSeconds} s\n{r.Output}");
        }
        else
        {
            var mount = Directory.CreateTempSubdirectory("packpilot-dmg-").FullName;
            var gk = await Run("/usr/sbin/spctl", "--assess", "--type", "open", "--context", "context:primary-signature", "-vv", file);
            Step("Disk image Gatekeeper", gk.Code == 0, gk.Output, counts: false);
            var m = await Run("/usr/bin/hdiutil", "attach", "-nobrowse", "-readonly", "-noautoopen", "-mountpoint", mount, file);
            Step("Mount disk image", m.Code == 0, m.Output);
            try
            {
                var apps = m.Code == 0 ? Directory.GetDirectories(mount, "*.app").OrderBy(x => x).ToList() : new List<string>();
                if (m.Code == 0 && apps.Count == 0)
                    Step("Apps in disk image", false, "No .app bundles at the top of the disk image; Intune's DMG app type needs one.");
                foreach (var app in apps)
                {
                    var name = Path.GetFileName(app);
                    var cs = await Run("/usr/bin/codesign", "--verify", "--deep", "--strict", "--verbose=2", app);
                    Step($"Code signature: {name}", cs.Code == 0, cs.Output);
                    var sp = await Run("/usr/sbin/spctl", "--assess", "--type", "execute", "-vv", app);
                    Step($"Gatekeeper: {name}", sp.Code == 0, sp.Output, counts: false);
                    if (devTools)
                    {
                        var st = await Run("/usr/bin/xcrun", "stapler", "validate", app);
                        Step($"Notarization ticket stapled: {name}", st.Code == 0, st.Output, counts: false);
                    }
                }
                if (apps.Count > 0)
                {
                    // What Intune does with a DMG: copy each .app to /Applications.
                    var script = string.Join("\n", apps.Select(x =>
                        $"/usr/bin/ditto {Shell.Q(x)} {Shell.Q(Path.Combine("/Applications", Path.GetFileName(x)))} || exit $?"));
                    _log("Copying the apps to /Applications. Enter your password in the macOS prompt.");
                    var t0 = DateTime.Now;
                    var r = await Shell.RunAsAdminAsync(script, $"PackPilot wants to copy {a.Name} to /Applications to test it.", ct);
                    installOutput = r.Output;
                    Step("Install (copy apps to /Applications)", r.Code == 0,
                        $"exit {r.Code} after {(int)(DateTime.Now - t0).TotalSeconds} s: {string.Join(", ", apps.Select(Path.GetFileName))}\n{r.Output}");
                }
            }
            finally
            {
                if (m.Code == 0) await Run("/usr/bin/hdiutil", "detach", mount, "-force");
                try { Directory.Delete(mount); } catch { }
            }
        }

        // Detection: each expected bundle ID installed, at the expected version unless versions are ignored.
        var installed = new List<string>();
        foreach (var b in a.MacApps)
        {
            var found = await FindApp(b.Id, b.Path);
            if (found == null)
            {
                Step($"Detection: {b.Id}", false, $"Not installed. Expected at {(b.Path.Length > 0 ? b.Path : "(no path)")}. Intune would report the install as failed.");
                continue;
            }
            var have = (await BundleInfo(found)).Version;
            if (before.TryGetValue(b.Id, out var old) && old == (found, have))
            {
                Step($"Detection: {b.Id}", false, $"Only the copy that was already on this Mac was found ({found}, version {have}); this test can't show whether the package installs it.", counts: false);
                continue;
            }
            installed.Add(found);
            if (a.MacIgnoreVersion || b.Version.Length == 0)
                Step($"Detection: {b.Id}", true, $"Installed at {found} (version {have}; version not checked).");
            else
            {
                bool ok = CompareVersions(have, b.Version) >= 0;
                Step($"Detection: {b.Id}", ok, $"Installed at {found}, version {have} (expected {b.Version})." +
                    (ok ? "" : " Intune would not see the expected version: fix the version, or turn on Ignore app version."));
            }
            var cs = await Run("/usr/bin/codesign", "--verify", "--deep", "--strict", found);
            // An unsigned app stays unsigned (the DMG converter adds no signature): a warning, not a failure.
            Step($"Installed app signature: {Path.GetFileName(found)}", cs.Code == 0, cs.Output.Length > 0 ? cs.Output : "valid on disk",
                counts: !cs.Output.Contains("not signed at all"));
        }

        // The installer's log for the time of the test.
        var seconds = (int)(DateTime.Now - started).TotalSeconds + 60;
        var syslog = await Shell.RunAsync("/usr/bin/log", new[] { "show", "--style", "compact", "--last", $"{seconds}s", "--predicate",
            "process == \"installd\" OR process == \"installer\" OR process == \"package_script_service\"" }, null, CancellationToken.None, 120);

        if (removeAfter) await RemoveAsync(installed, before, receiptsBefore);

        await File.WriteAllTextAsync(Path.Combine(outDir, "install.log"), installOutput + "\n\n" + syslog.Output);
        await File.WriteAllTextAsync(Path.Combine(outDir, "commands.log"), _commands.ToString());

        bool anyFail = _steps.Any(s => !s.Ok && !s.Warning);
        bool anyWarn = _steps.Any(s => s.Warning);
        var result = new SandboxResult
        {
            RunId = runId,
            Where = where,
            App = $"{a.Name} {a.Version}",
            RunAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            Verdict = anyFail || _steps.All(s => s.Warning) ? "FAIL" : anyWarn ? "PASS (with warnings)" : "PASS",
            Steps = _steps,
            ResultsFolder = outDir,
            InstallExitCode = _steps.FirstOrDefault(s => s.Step.StartsWith("Install"))?.Ok == true ? 0 : 1,
            InstallSeconds = (int)(DateTime.Now - started).TotalSeconds,
            InstallOutput = installOutput.Length > 20000 ? installOutput[^20000..] : installOutput,
            PackageSha256 = _p.Package?.PackageSha256 ?? "",
        };
        await File.WriteAllTextAsync(Path.Combine(outDir, "result.json"), JsonSerializer.Serialize(result, Project.JsonOpts));
        return result;
    }

    /// <summary>Deletes the app bundles the test installed and forgets the package receipts it added. Leaves apps that were there before.</summary>
    async Task RemoveAsync(List<string> installed, Dictionary<string, (string Path, string Version)> before, HashSet<string> receiptsBefore)
    {
        var keep = before.Values.Select(v => v.Path).ToHashSet();
        var remove = installed.Where(x => !keep.Contains(x) && x.EndsWith(".app") && x.Count(c => c == '/') >= 2).Distinct().ToList();
        var receipts = (await Receipts()).Except(receiptsBefore).ToList();
        if (remove.Count == 0 && receipts.Count == 0)
        {
            Step("Remove after test", true, keep.Count > 0 ? "Nothing removed: the apps were already on this Mac before the test." : "Nothing to remove.", counts: false);
            return;
        }
        var script = string.Join("\n", remove.Select(x => $"/bin/rm -rf {Shell.Q(x)}").Concat(receipts.Select(r => $"/usr/sbin/pkgutil --forget {Shell.Q(r)}")));
        try
        {
            _log("Removing what the test installed. Enter your password in the macOS prompt.");
            var r = await Shell.RunAsAdminAsync(script, "PackPilot wants to remove the app it installed for the test.");
            Step("Remove after test", r.Code == 0,
                $"Removed {(remove.Count > 0 ? string.Join(", ", remove) : "no app bundles")}; forgot receipts {(receipts.Count > 0 ? string.Join(", ", receipts) : "(none)")}. " +
                "Files that install scripts put elsewhere are not removed.\n" + r.Output, counts: false);
        }
        catch (OperationCanceledException)
        {
            Step("Remove after test", false, "Cancelled at the password prompt; the app is still installed.", counts: false);
        }
    }
}
