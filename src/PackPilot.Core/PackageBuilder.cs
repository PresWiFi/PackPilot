namespace PackPilot.Core;

public static class PackageBuilder
{
    static readonly string[] WrapperNames = { "Install.ps1", "Uninstall.ps1" };

    /// <summary>Problems that would make the package or its detection rule wrong. Empty when ready to build.</summary>
    public static List<string> Validate(AppDefinition a)
    {
        var errors = new List<string>();
        if (!File.Exists(a.SourcePath)) errors.Add($"The installer file is missing: {a.SourcePath}");
        if (string.IsNullOrWhiteSpace(a.Name)) errors.Add(a.IsMacScript ? "Enter a script name." : "Enter an app name.");
        if (a.IsMacScript)
        {
            if (File.Exists(a.SourcePath) && Mac.MacScript.Shebang(File.ReadAllText(a.SourcePath)) == null)
                errors.Add("The script has no #! line (e.g. #!/bin/zsh). Intune needs it to know which shell runs the script.");
            if (a.MacScriptAsApp)
            {
                if (string.IsNullOrWhiteSpace(a.Version)) errors.Add("Enter a version. Raise it when the script changes, so Intune runs the new one.");
                if (!Mac.MacScript.ValidPackageId(a.MacScriptPackageId)) errors.Add("Enter a package ID like com.contoso.script.name (letters, digits, dashes and dots).");
                if (!System.Version.TryParse(a.MacMinimumOs.Contains('.') ? a.MacMinimumOs : a.MacMinimumOs + ".0", out _))
                    errors.Add("Enter the minimum macOS version, e.g. 12.0.");
                return errors;
            }
            if (a.MacScriptRetries is < 0 or > 3) errors.Add("Retries can be 0 to 3.");
            if (!Mac.MacScript.Frequencies.Any(f => f.Iso == a.MacScriptFrequency)) errors.Add("Pick a script frequency from the list.");
            return errors;
        }
        if (string.IsNullOrWhiteSpace(a.Version)) errors.Add("Enter a version.");
        if (a.IsMac)
        {
            if (a.MacApps.Count == 0 || a.MacApps.Any(b => string.IsNullOrWhiteSpace(b.Id)))
                errors.Add("Intune needs at least one app bundle ID (e.g. com.contoso.app) to detect the install.");
            if (!a.MacIgnoreVersion && a.MacApps.Any(b => string.IsNullOrWhiteSpace(b.Version)))
                errors.Add("Enter a version for each app bundle, or turn on \"Ignore app version\".");
            if (!System.Version.TryParse(a.MacMinimumOs.Contains('.') ? a.MacMinimumOs : a.MacMinimumOs + ".0", out _))
                errors.Add("Enter the minimum macOS version, e.g. 12.0.");
            return errors;
        }
        switch (a.Detection)
        {
            case DetectionMethod.MsiProductCode when !IsGuid(a.ProductCode):
                errors.Add("MSI product code detection needs a product code like {12345678-ABCD-...}."); break;
            case DetectionMethod.Registry when string.IsNullOrWhiteSpace(a.DisplayNamePattern):
                errors.Add("Registry detection needs a display name (wildcards * allowed)."); break;
            case DetectionMethod.Registry when a.DisplayNamePattern.Trim() == "*":
                errors.Add("A display name of just * matches every app. Make it more specific."); break;
            case DetectionMethod.File when string.IsNullOrWhiteSpace(a.DetectFilePath):
                errors.Add("File detection needs a file path."); break;
        }
        if (!string.IsNullOrWhiteSpace(a.ProductCode) && !IsGuid(a.ProductCode))
            errors.Add("The product code is not a GUID in braces.");
        return errors;
    }

    static bool IsGuid(string s) => System.Text.RegularExpressions.Regex.IsMatch(s ?? "", @"^\{[0-9A-Fa-f]{8}(-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}\}$");

    public static void Build(Project p, CancellationToken ct = default)
    {
        var a = p.App;
        var errors = Validate(a);
        if (errors.Count > 0) throw new InvalidOperationException(string.Join(Environment.NewLine, errors));

        p.FolderName ??= $"{a.AppId}_{Util.SafeId(a.Version)}";
        p.Note($"Building {a.Name} {a.Version} in {p.Folder}");
        Directory.CreateDirectory(p.Folder);
        if (a.IsMac) { BuildMac(p, ct); return; }
        if (a.IsScriptApp) { BuildScriptApp(p, ct); return; }
        if (a.IsMacScript) { BuildMacScript(p); return; }

        // 1. Stage the source folder.
        if (Directory.Exists(p.SourceDir)) Directory.Delete(p.SourceDir, true);
        Directory.CreateDirectory(p.SourceDir);
        var srcDir = Path.GetDirectoryName(a.SourcePath)!;
        var topNames = a.IncludeSourceFolder
            ? Directory.EnumerateFileSystemEntries(srcDir).Select(Path.GetFileName).ToList()
            : new List<string?> { a.SetupFileName };
        a.PayloadFolder = topNames.Any(n => WrapperNames.Contains(n, StringComparer.OrdinalIgnoreCase)) ? "Files" : "";
        var payloadDir = a.PayloadFolder == "" ? p.SourceDir : Path.Combine(p.SourceDir, a.PayloadFolder);
        Directory.CreateDirectory(payloadDir);
        if (a.PayloadFolder != "")
            p.Note($"A source file is named Install.ps1 or Uninstall.ps1, so the installer files go in a Files subfolder.");

        if (a.IncludeSourceFolder)
        {
            // Never copy our own output into the package if it sits inside the source folder.
            var exclude = Path.GetFullPath(p.OutputRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            int n = 0;
            foreach (var file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                if (Path.GetFullPath(file).StartsWith(exclude, StringComparison.OrdinalIgnoreCase)) continue;
                var dest = Path.Combine(payloadDir, Path.GetRelativePath(srcDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(file, dest, true);
                n++;
            }
            p.Note($"Copied {n} file(s) from {srcDir} into the package source.");
        }
        else
        {
            File.Copy(a.SourcePath, Path.Combine(payloadDir, a.SetupFileName), true);
            p.Note($"Copied {a.SetupFileName} ({Util.FormatSize(a.SourceSize)}) into the package source.");
        }

        // 2. Wrapper scripts.
        Util.WritePs1(Path.Combine(p.SourceDir, "Install.ps1"), Scripts.Install(a));
        Util.WritePs1(Path.Combine(p.SourceDir, "Uninstall.ps1"), Scripts.Uninstall(a));
        p.Note("Wrote Install.ps1 and Uninstall.ps1 (silent run, 64-bit relaunch, logging, exit code passthrough).");

        // 3. The .intunewin.
        Directory.CreateDirectory(p.PackageDir);
        foreach (var old in Directory.GetFiles(p.PackageDir, "*.intunewin")) File.Delete(old);
        p.Package = IntuneWin.Build(p.SourceDir, "Install.ps1", p.PackageFile, a.Name, p.Note, ct);
        p.Note($"Built {Path.GetFileName(p.PackageFile)} ({Util.FormatSize(p.Package.PackageSize)}).");
        p.Note("Verified the package: " + string.Join("; ", p.Package.VerifyChecks) + ".");

        // 4. Deployment kit and report.
        DeploymentKit.Write(p);
        p.Note("Wrote the deployment kit (Detect.ps1, Deploy-ToIntune.ps1, DEPLOYMENT.md, intune-app.json).");
        p.BuiltFingerprint = p.Fingerprint();
        Finish(p);
    }

    /// <summary>
    /// A macOS app goes to Intune as the .pkg or .dmg itself, encrypted the same way as Win32 content. PackPilot keeps it
    /// in its usual package container (Package\&lt;App&gt;.intunewin) so the upload reads it the same way.
    /// </summary>
    static void BuildMac(Project p, CancellationToken ct)
    {
        var a = p.App;
        if (Directory.Exists(p.SourceDir)) Directory.Delete(p.SourceDir, true);
        Directory.CreateDirectory(p.PackageDir);
        foreach (var old in Directory.GetFiles(p.PackageDir, "*.intunewin")) File.Delete(old);
        p.Package = IntuneWin.BuildRaw(a.SourcePath, p.PackageFile, a.Name, p.Note, ct);
        p.Note($"Encrypted {a.SetupFileName} for Intune ({Util.FormatSize(p.Package.UnencryptedContentSize)}).");
        p.Note("Verified the package: " + string.Join("; ", p.Package.VerifyChecks) + ".");
        DeploymentKit.Write(p);
        p.Note("Wrote the deployment kit (DEPLOYMENT.md, intune-app.json).");
        p.BuiltFingerprint = p.Fingerprint();
        Finish(p);
    }

    /// <summary>
    /// A macOS shell script goes to Intune as text. The build writes the copy that gets uploaded: LF line endings and no
    /// byte order mark, either of which makes the script fail on the Mac.
    /// </summary>
    static void BuildMacScript(Project p)
    {
        var a = p.App;
        if (Directory.Exists(p.SourceDir)) Directory.Delete(p.SourceDir, true);
        if (Directory.Exists(p.PackageDir)) Directory.Delete(p.PackageDir, true);
        Directory.CreateDirectory(p.PackageDir);
        var original = File.ReadAllBytes(a.SourcePath);
        var text = Mac.MacScript.Normalize(original);
        File.WriteAllText(p.PackageFile, text, new System.Text.UTF8Encoding(false));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(p.PackageFile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var checks = new List<string> { $"#!{Mac.MacScript.Shebang(text)}", "LF line endings", "no byte order mark" };
        var size = new FileInfo(p.PackageFile).Length;
        p.Package = new IntuneWinInfo
        {
            PackagePath = p.PackageFile, PackageSize = size, PackageSha256 = Util.Sha256File(p.PackageFile),
            UnencryptedContentSize = size, Files = { a.SetupFileName }, Verified = true, VerifyChecks = checks, BuiltAt = DateTime.Now,
        };
        p.Note(original.Length == size && System.Text.Encoding.UTF8.GetString(original) == text
            ? $"Copied {a.SetupFileName} for upload ({Util.FormatSize(size)}); it needed no changes."
            : $"Wrote {a.SetupFileName} for upload with LF line endings and no byte order mark ({Util.FormatSize(size)}).");
        DeploymentKit.Write(p);
        p.Note("Wrote the deployment kit (DEPLOYMENT.md, intune-app.json).");
        p.BuiltFingerprint = p.Fingerprint();
        Finish(p);
    }

    /// <summary>
    /// A script delivered as an app: the .pkg that runs it (built on the Mac with pkgbuild, see MacScript.StagePackage)
    /// is encrypted like any macOS PKG app.
    /// </summary>
    static void BuildScriptApp(Project p, CancellationToken ct)
    {
        var a = p.App;
        if (!File.Exists(p.ScriptPkgFile))
            throw new InvalidOperationException($"{Path.GetFileName(p.ScriptPkgFile)} has not been built. It needs pkgbuild, so build on a Mac.");
        if (Directory.Exists(p.SourceDir)) Directory.Delete(p.SourceDir, true);
        foreach (var old in Directory.GetFiles(p.PackageDir).Where(f => f != p.ScriptPkgFile)) File.Delete(old);
        p.Package = IntuneWin.BuildRaw(p.ScriptPkgFile, p.PackageFile, a.Name, p.Note, ct);
        p.Note($"Encrypted {Path.GetFileName(p.ScriptPkgFile)} for Intune ({Util.FormatSize(p.Package.UnencryptedContentSize)}).");
        p.Note("Verified the package: " + string.Join("; ", p.Package.VerifyChecks) + ".");
        DeploymentKit.Write(p);
        p.Note("Wrote the deployment kit (DEPLOYMENT.md, intune-app.json).");
        p.BuiltFingerprint = p.Fingerprint();
        Finish(p);
    }

    /// <summary>Refreshes the report and saves the project. Call after anything that changes them.</summary>
    public static void Finish(Project p)
    {
        Report.Write(p);
        p.Save();
    }
}
