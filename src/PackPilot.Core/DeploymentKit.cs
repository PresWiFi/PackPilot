using System.Text;
using System.Text.Json;

namespace PackPilot.Core;

/// <summary>Everything an admin needs to put the package into Intune, by hand or by script.</summary>
public static class DeploymentKit
{
    public static void Write(Project p)
    {
        var a = p.App;
        Directory.CreateDirectory(p.DeployDir);
        if (a.IsMac || a.IsMacScript) { WriteMac(p); return; }
        Util.WritePs1(Path.Combine(p.DeployDir, "Detect.ps1"), Scripts.Detect(a));
        Util.WritePs1(Path.Combine(p.DeployDir, "Deploy-ToIntune.ps1"), DeployScript(p));
        Util.WriteText(Path.Combine(p.DeployDir, "DEPLOYMENT.md"), Guide(p));
        File.WriteAllText(Path.Combine(p.DeployDir, "intune-app.json"), JsonSerializer.Serialize(Settings(p), Project.JsonOpts));
        WriteLogo(p);
    }

    // ── macOS ─────────────────────────────────────────────────────────────────
    /// <summary>A macOS app's kit: portal steps and settings. No PowerShell: the IntuneWin32App module only handles Win32 apps.</summary>
    static void WriteMac(Project p)
    {
        foreach (var f in new[] { "Detect.ps1", "Deploy-ToIntune.ps1" })
            if (File.Exists(Path.Combine(p.DeployDir, f))) File.Delete(Path.Combine(p.DeployDir, f));
        var a = p.App;
        Util.WriteText(Path.Combine(p.DeployDir, "DEPLOYMENT.md"), a.IsScriptApp ? ScriptAppGuide(p) : a.IsMacScript ? ScriptGuide(p) : MacGuide(p));
        File.WriteAllText(Path.Combine(p.DeployDir, "intune-app.json"),
            JsonSerializer.Serialize(a.IsScriptApp ? ScriptAppSettings(p) : a.IsMacScript ? ScriptSettings(p) : MacSettings(p), Project.JsonOpts));
        WriteLogo(p);
    }

    public static object MacSettings(Project p)
    {
        var a = p.App;
        return new
        {
            appType = a.Kind == InstallerKind.MacPkg ? "macOS app (PKG)" : "macOS app (DMG)",
            appInformation = new { name = a.Name, description = a.Description, publisher = a.Publisher, appVersion = a.Version, file = a.SetupFileName },
            requirements = new { minimumMacOs = a.MacMinimumOs, graphFlag = Intune.IntuneUploader.MacOsFlag(a.MacMinimumOs) },
            detection = new
            {
                ignoreAppVersion = a.MacIgnoreVersion,
                includedApps = a.MacApps.Select(b => new { bundleId = b.Id, bundleVersion = b.Version, path = b.Path }),
            },
            checks = a.Mac == null ? null : new
            {
                signature = a.Mac.Signature.Summary,
                teamId = a.Mac.Signature.TeamId,
                notarizationStapled = a.Mac.NotarizationStapled,
                architectures = a.Mac.Architectures,
                scripts = a.Mac.Scripts,
                warnings = a.Mac.Warnings,
            },
            package = p.Package == null ? null : new { file = Path.GetFileName(p.PackageFile), sha256 = p.Package.PackageSha256 },
            source = new { file = a.SetupFileName, sha256 = a.SourceSha256, size = a.SourceSize },
        };
    }

    public static object ScriptSettings(Project p)
    {
        var a = p.App;
        return new
        {
            type = "macOS shell script",
            basics = new { name = a.Name, description = a.Description },
            scriptSettings = new
            {
                file = a.SetupFileName,
                interpreter = a.MacScriptInterpreter,
                runAsSignedInUser = a.MacScriptRunAsUser,
                hideNotifications = a.MacScriptHideNotifications,
                frequency = Mac.MacScript.FrequencyLabel(a.MacScriptFrequency),
                executionFrequency = a.MacScriptFrequency.Length > 0 ? a.MacScriptFrequency : "PT0S",
                retries = a.MacScriptRetries,
            },
            package = p.Package == null ? null : new { file = Path.Combine("Package", a.SetupFileName), sha256 = p.Package.PackageSha256 },
            source = new { file = a.SetupFileName, sha256 = a.SourceSha256, size = a.SourceSize },
        };
    }

    public static object ScriptAppSettings(Project p)
    {
        var a = p.App;
        return new
        {
            appType = "macOS app (PKG)",
            deliveredAs = "package that runs the script as its postinstall step",
            appInformation = new { name = a.Name, description = a.Description, publisher = a.Publisher, appVersion = a.Version, file = Path.GetFileName(p.ScriptPkgFile) },
            requirements = new { minimumMacOs = a.MacMinimumOs, graphFlag = Intune.IntuneUploader.MacOsFlag(a.MacMinimumOs) },
            detection = new
            {
                ignoreAppVersion = a.MacIgnoreVersion,
                includedApps = new[] { new { bundleId = a.MacScriptPackageId, bundleVersion = a.Version, receipt = true } },
            },
            script = new { file = a.SetupFileName, interpreter = a.MacScriptInterpreter, runsAs = "root (postinstall)" },
            package = p.Package == null ? null : new { file = Path.GetFileName(p.PackageFile), sha256 = p.Package.PackageSha256 },
            source = new { file = a.SetupFileName, sha256 = a.SourceSha256, size = a.SourceSize },
        };
    }

    public static string ScriptAppGuide(Project p)
    {
        var a = p.App;
        var pkg = Path.GetFileName(p.ScriptPkgFile);
        var sb = new StringBuilder();
        void L(string s = "") => sb.Append(s).Append('\n');
        L($"# Deploy the script {a.Name} {a.Version} as a Company Portal app");
        L();
        L($"Prepared by PackPilot on {DateTime.Now:yyyy-MM-dd HH:mm}. Script: `{a.SetupFileName}` (SHA-256 `{a.SourceSha256}`).");
        L();
        L($"PackPilot wrapped the script in `Package/{pkg}`. Installing it runs the script as root (its postinstall step), puts a small");
        L($"marker file in `{Mac.MacScript.MarkerFolder}` and leaves the package receipt `{a.MacScriptPackageId}`. Intune checks that receipt");
        L("the way it checks an app's bundle ID, so the script shows as installed once it has run.");
        L();
        L("## Quickest: Upload to Intune from PackPilot");
        L();
        L("Click **Upload to Intune** and assign it as **Available** to put it in Company Portal.");
        L();
        L("## Intune admin center");
        L();
        L("Apps > macOS > Add > App type **macOS app (PKG)** > Select.");
        L();
        L($"1. **App package file**: `Package/{pkg}` (not the PackPilot .intunewin file).");
        L("2. **App information**");
        L($"   - Name: `{a.Name}`");
        L($"   - Description: `{(a.Description.Length > 0 ? a.Description : a.Name)}`");
        L($"   - Publisher: `{(a.Publisher.Length > 0 ? a.Publisher : "Unknown publisher")}`");
        if (p.Logo != null) L($"   - Logo: `{Path.Combine("Deploy", "Logo.png")}`");
        L($"3. **Requirements**: minimum operating system macOS {a.MacMinimumOs}");
        L("4. **Detection rules**");
        L($"   - Ignore app version: `{(a.MacIgnoreVersion ? "Yes" : "No")}`");
        L($"   - Included apps: bundle ID `{a.MacScriptPackageId}`, version `{a.Version}`");
        L("5. **Assignments**: **Available for enrolled devices** puts it in Company Portal. Required runs it on every targeted Mac.");
        L();
        L("## Things to know");
        L();
        L("- The script runs once per Mac. Once the receipt is there, Intune reports it installed, and Reinstall in Company Portal doesn't run it again.");
        L("- To roll out a changed script, raise the version and upload again. Macs with the older receipt run the new one (with Ignore app version off).");
        L($"- To run it again on one Mac, remove the receipt there: `sudo pkgutil --forget {a.MacScriptPackageId}`.");
        L("- The script runs as root. Commands for the signed-in user need `launchctl asuser` or `sudo -u`.");
        L();
        L("## On a test Mac");
        L();
        L("```sh");
        L($"pkgutil --pkg-info {a.MacScriptPackageId}   # expect version: {a.Version}");
        L("grep postinstall /var/log/install.log | tail   # the script's output");
        L("```");
        L();
        L("Intune agent logs: `/Library/Logs/Microsoft/Intune/` (IntuneMDMDaemon logs).");
        return sb.ToString();
    }

    public static string ScriptGuide(Project p)
    {
        var a = p.App;
        var sb = new StringBuilder();
        void L(string s = "") => sb.Append(s).Append('\n');
        L($"# Deploy the script {a.Name} to Macs with Intune");
        L();
        L($"Prepared by PackPilot on {DateTime.Now:yyyy-MM-dd HH:mm}. Source: `{a.SetupFileName}` (SHA-256 `{a.SourceSha256}`).");
        L();
        L("## Quickest: Upload to Intune from PackPilot");
        L();
        L("Click **Upload to Intune**. PackPilot creates the script with the settings below and can assign it.");
        L();
        L("## Intune admin center");
        L();
        L("Devices > macOS > Scripts (or Devices > Scripts and remediations > Platform scripts) > Add > macOS.");
        L();
        L("1. **Basics**");
        L($"   - Name: `{a.Name}`");
        if (a.Description.Length > 0) L($"   - Description: `{a.Description}`");
        L("2. **Script settings**");
        L($"   - Upload script: `{Path.Combine("Package", a.SetupFileName)}` (the copy PackPilot wrote with LF line endings, not the original)");
        L($"   - Run script as signed-in user: `{(a.MacScriptRunAsUser ? "Yes" : "No")}`");
        L($"   - Hide script notifications on devices: `{(a.MacScriptHideNotifications ? "Yes" : "No")}`");
        L($"   - Script frequency: `{Mac.MacScript.FrequencyLabel(a.MacScriptFrequency)}`");
        L($"   - Max number of times to retry if script fails: `{(a.MacScriptRetries == 0 ? "Not configured" : a.MacScriptRetries.ToString())}`");
        L("3. **Assignments**: assign to a small pilot group of Macs first.");
        L();
        var warnings = Mac.MacScript.Warnings(File.Exists(a.SourcePath) ? File.ReadAllBytes(a.SourcePath) : Array.Empty<byte>());
        L("## What PackPilot checked");
        L();
        L($"- Interpreter: `#!{a.MacScriptInterpreter}`");
        foreach (var w in warnings) L($"- **Check:** {w}");
        L();
        L("## On a test Mac");
        L();
        L("Intune installs its management agent on the Mac the first time a script is assigned, then runs the script at the next check-in.");
        L("Its result shows in the admin center on the script's **Device status** page.");
        L();
        L(a.MacScriptRunAsUser
            ? "Agent log for scripts that run as the signed-in user: `~/Library/Logs/Microsoft/Intune/IntuneMDMAgent*.log`."
            : "Agent log for scripts that run as root: `/Library/Logs/Microsoft/Intune/IntuneMDMDaemon*.log`.");
        return sb.ToString();
    }

    public static string MacGuide(Project p)
    {
        var a = p.App;
        var sb = new StringBuilder();
        void L(string s = "") => sb.Append(s).Append('\n');
        bool pkg = a.Kind == InstallerKind.MacPkg;
        L($"# Deploy {a.Name} {a.Version} to Macs with Intune");
        L();
        L($"Prepared by PackPilot on {DateTime.Now:yyyy-MM-dd HH:mm}. Source: `{a.SetupFileName}` (SHA-256 `{a.SourceSha256}`).");
        L();
        L("## Quickest: Upload to Intune from PackPilot");
        L();
        L("Click **Upload to Intune**. PackPilot creates the app with the settings below, uploads the file and can assign it.");
        L();
        L("## Intune admin center");
        L();
        L($"Apps > macOS > Add > App type **macOS app ({(pkg ? "PKG" : "DMG")})** > Select.");
        L();
        L($"1. **App package file**: select the original `{a.SetupFileName}` (not the PackPilot package file).");
        L("2. **App information**");
        L($"   - Name: `{a.Name}`");
        L($"   - Description: `{(a.Description.Length > 0 ? a.Description : a.Name)}`");
        L($"   - Publisher: `{a.Publisher}`");
        if (p.Logo != null) L($"   - Logo: `{Path.Combine("Deploy", "Logo.png")}`");
        L("3. **Requirements**");
        L($"   - Minimum operating system: macOS {a.MacMinimumOs}");
        L("4. **Detection rules**");
        L($"   - Ignore app version: `{(a.MacIgnoreVersion ? "Yes" : "No")}`");
        L("   - Included apps (the first one is the primary app):");
        L();
        L("     | App bundle ID (CFBundleIdentifier) | App version (CFBundleShortVersionString) |");
        L("     |---|---|");
        foreach (var b in a.MacApps) L($"     | `{b.Id}` | `{b.Version}` |");
        L();
        L("5. **Assignments**: assign to a small pilot group of Macs first.");
        L();
        if (a.Mac != null)
        {
            L("## What PackPilot checked");
            L();
            L($"- Signature: {a.Mac.Signature.Summary}");
            L($"- Notarization ticket stapled: {(a.Mac.NotarizationStapled ? "yes" : "no")}");
            if (a.Mac.Architectures.Length > 0) L($"- Architectures: {a.Mac.Architectures}");
            if (a.Mac.Scripts.Count > 0) L($"- Install scripts: {string.Join(", ", a.Mac.Scripts)}");
            foreach (var w in a.Mac.Warnings) L($"- **Check:** {w}");
            L();
        }
        L("## On a test Mac");
        L();
        L("After Intune reports the app installed, confirm on the Mac:");
        L();
        L("```sh");
        foreach (var b in a.MacApps)
            L($"defaults read \"{b.Path}/Contents/Info\" CFBundleShortVersionString   # expect {b.Version}");
        L("```");
        L();
        L("Intune agent logs: `/Library/Logs/Microsoft/Intune/` (IntuneMDMDaemon logs).");
        return sb.ToString();
    }

    /// <summary>Requirement architecture for the IntuneWin32App module (1.5.0: x64, x86, arm64, x64x86, AllWithARM64).</summary>
    static string ModuleArch(AppDefinition a) => a.Architecture switch { "x64" => "x64", "arm64" => "arm64", _ => "x64x86" };

    public static string ArchText(AppDefinition a) => a.Architecture switch
    {
        "x64" => "x64 only",
        "arm64" => "ARM64 only",
        _ => "x64 and x86 (add ARM64 if the app supports it)",
    };

    public static object Settings(Project p)
    {
        var a = p.App;
        return new
        {
            appInformation = new { name = a.Name, description = a.Description, publisher = a.Publisher, appVersion = a.Version },
            program = new
            {
                installCommand = AppDefinition.InstallCommand,
                uninstallCommand = AppDefinition.UninstallCommand,
                installBehavior = "System",
                deviceRestartBehavior = "Determine behavior based on return codes",
                installTimeMinutes = 60,
                allowAvailableUninstall = true,
                returnCodes = ReturnCodes.Select(r => new { code = r.Code, type = r.Type }),
                rawInstallCommand = a.RawInstallCommand,
                rawUninstallCommand = a.RawUninstallCommand,
            },
            requirements = new { architecture = ArchText(a), minimumOs = "Windows 10 1809" },
            detection = new
            {
                method = a.Detection.ToString(),
                summary = a.DetectionSummary,
                productCode = a.ProductCode,
                displayNamePattern = a.DisplayNamePattern,
                minimumVersion = a.DetectMinVersion,
                filePath = a.DetectFilePath,
                script = "Detect.ps1",
            },
            package = p.Package == null ? null : new
            {
                file = Path.GetFileName(p.PackageFile),
                size = p.Package.PackageSize,
                sha256 = p.Package.PackageSha256,
                setupFile = "Install.ps1",
                contents = p.Package.Files,
            },
            source = new { file = a.SetupFileName, sha256 = a.SourceSha256, size = a.SourceSize, signature = a.Signature, engine = a.EngineLabel },
        };
    }

    public static readonly (int Code, string Type)[] ReturnCodes =
    {
        (0, "Success"), (1707, "Success"), (3010, "Soft reboot"), (1641, "Hard reboot"), (1618, "Retry"),
    };

    public static string DeployScript(Project p)
    {
        var a = p.App;
        string Q(string s) => Util.PsQuote(s);
        var detection = a.Detection == DetectionMethod.MsiProductCode
            ? $"New-IntuneWin32AppDetectionRuleMSI -ProductCode {Q(a.ProductCode)}" +
              (string.IsNullOrWhiteSpace(a.DetectMinVersion) ? "" : $" -ProductVersionOperator 'greaterThanOrEqual' -ProductVersion {Q(a.DetectMinVersion)}")
            : "New-IntuneWin32AppDetectionRuleScript -ScriptFile (Join-Path $PSScriptRoot 'Detect.ps1') -EnforceSignatureCheck $false -RunAs32Bit $false";

        return $$"""
            <#
                Deploy-ToIntune.ps1 - written by PackPilot for {{a.Name}} {{a.Version}}.
                Uploads the .intunewin to Intune as a Win32 app with the tested settings, and can assign it.
                Uses the community IntuneWin32App module (github.com/MSEndpointMgr/IntuneWin32App).

                You need an Entra app registration with the delegated Microsoft Graph permission
                DeviceManagementApps.ReadWrite.All (admin consented) and "Allow public client flows" on,
                with redirect URI http://localhost. Pass its Application (client) ID as -ClientId.

                Examples:
                  .\Deploy-ToIntune.ps1 -TenantId contoso.onmicrosoft.com -ClientId <app id>
                  .\Deploy-ToIntune.ps1 -TenantId contoso.onmicrosoft.com -ClientId <app id> -GroupId <group object id>,<another group object id> -Intent required
            #>
            param(
                [Parameter(Mandatory)][string]$TenantId,
                [Parameter(Mandatory)][string]$ClientId,
                [string[]]$GroupId,
                [ValidateSet('required', 'available', 'uninstall')][string]$Intent = 'available',
                [string]$PackagePath = (Join-Path $PSScriptRoot '..\Package\{{Path.GetFileName(p.PackageFile)}}')
            )
            $ErrorActionPreference = 'Stop'

            if (-not (Get-Module -ListAvailable -Name IntuneWin32App)) {
                Write-Host 'Installing the IntuneWin32App module for the current user...'
                Install-Module -Name IntuneWin32App -Scope CurrentUser -Force -AllowClobber
            }
            Import-Module IntuneWin32App
            Connect-MSIntuneGraph -TenantID $TenantId -ClientID $ClientId -Interactive | Out-Null

            $detection   = {{detection}}
            $iconArgs = @{}
            $logo = Join-Path $PSScriptRoot 'Logo.png'
            if (Test-Path $logo) { $iconArgs.Icon = New-IntuneWin32AppIcon -FilePath $logo }
            $requirement = New-IntuneWin32AppRequirementRule -Architecture {{Q(ModuleArch(a))}} -MinimumSupportedWindowsRelease 'W10_1809'

            $app = Add-IntuneWin32App -FilePath (Resolve-Path $PackagePath).Path `
                -DisplayName {{Q(a.Name)}} `
                -Description {{Q(a.Description)}} `
                -Publisher {{Q(a.Publisher)}} `
                -AppVersion {{Q(a.Version)}} `
                -InstallExperience 'system' `
                -RestartBehavior 'basedOnReturnCode' `
                -InstallCommandLine {{Q(AppDefinition.InstallCommand)}} `
                -UninstallCommandLine {{Q(AppDefinition.UninstallCommand)}} `
                -DetectionRule $detection `
                -RequirementRule $requirement `
                @iconArgs `
                -Verbose
            Write-Host "Created Win32 app '$($app.displayName)' with id $($app.id)" -ForegroundColor Green

            if ($GroupId) {
                foreach ($g in $GroupId) {
                    Add-IntuneWin32AppAssignmentGroup -Include -ID $app.id -GroupID $g -Intent $Intent -Notification 'showAll' -Verbose
                    Write-Host "Assigned as $Intent to group $g" -ForegroundColor Green
                }
            } else {
                Write-Host 'Not assigned. Assign it in the Intune admin center, or run again with -GroupId.'
            }

            """;
    }

    /// <summary>Deploy\Logo.png, for the portal and Deploy-ToIntune.ps1. Removed when the app has no logo.</summary>
    public static void WriteLogo(Project p)
    {
        if (p.Logo is { Length: > 0 }) { Directory.CreateDirectory(p.DeployDir); File.WriteAllBytes(p.LogoFile, p.Logo); }
        else if (File.Exists(p.LogoFile)) File.Delete(p.LogoFile);
    }

    public static string Guide(Project p)
    {
        var a = p.App;
        var sb = new StringBuilder();
        void L(string s = "") => sb.Append(s).Append('\n');
        var pkg = Path.GetFileName(p.PackageFile);
        var test = p.LastTest;

        L($"# Deploy {a.Name} {a.Version} with Intune");
        L();
        L($"Packaged by PackPilot on {DateTime.Now:yyyy-MM-dd HH:mm}. " +
          (test == null ? "**Not tested in Windows Sandbox yet.**" : $"Last Sandbox test: **{test.Verdict}** ({test.RunAt})."));
        L();
        L("## Files");
        L();
        L("| File | What it is |");
        L("|---|---|");
        L($"| `Package\\{pkg}` | The package to upload to Intune |");
        L("| `Deploy\\Detect.ps1` | Custom detection script (if you use script detection) |");
        L("| `Deploy\\Deploy-ToIntune.ps1` | Uploads and assigns the app with PowerShell |");
        L("| `Deploy\\intune-app.json` | Every setting below, machine-readable |");
        if (p.Logo != null) L("| `Deploy\\Logo.png` | The app logo |");
        L("| `Source\\` | What is inside the package (installer, Install.ps1, Uninstall.ps1) |");
        L("| `Report.html` | What PackPilot did, and the Sandbox results |");
        L();
        L("## Quickest: Upload to Intune from PackPilot");
        L();
        L("Click **4 Upload to Intune**, pick the cloud (Commercial/GCC, GCC High, DoD, China) and sign in. PackPilot creates the app with every setting below, " +
          "uploads the package, and can assign it. Run it again later to update the same app with a new build.");
        L();
        L("## Option A: Intune admin center");
        L();
        L("Apps > Windows > Add > App type **Windows app (Win32)** > Select.");
        L();
        L($"1. **App package file**: select `{pkg}`.");
        L("2. **App information**");
        L($"   - Name: `{a.Name}`");
        L($"   - Description: `{a.Description}`");
        L($"   - Publisher: `{a.Publisher}`");
        L($"   - App version: `{a.Version}`");
        if (p.Logo != null) L($"   - Logo: `{Path.Combine("Deploy", "Logo.png")}`");
        L("3. **Program**");
        L($"   - Install command: `{AppDefinition.InstallCommand}`");
        L($"   - Uninstall command: `{AppDefinition.UninstallCommand}`");
        L("   - Installation time required (mins): `60`");
        L("   - Allow available uninstall: `Yes`");
        L("   - Install behavior: `System`");
        L("   - Device restart behavior: `Determine behavior based on return codes`");
        L("   - Return codes: keep the defaults (" + string.Join(", ", ReturnCodes.Select(r => $"{r.Code} {r.Type}")) + ")");
        L("4. **Requirements**");
        L($"   - Operating system architecture: {ArchText(a)}");
        L("   - Minimum operating system: Windows 10 1809 (or your baseline)");
        L("5. **Detection rules**");
        foreach (var line in DetectionSteps(a)) L("   " + line);
        L("6. **Dependencies** and **Supersedence**: none needed. To replace an older version, add it under Supersedence.");
        L("7. **Assignments**: assign to a small pilot group first (Required, or Available for enrolled devices).");
        L("8. **Review + create**. The upload takes a minute or two after you click Create.");
        L();
        L("## Option B: PowerShell");
        L();
        L("Needs an Entra app registration with delegated `DeviceManagementApps.ReadWrite.All` (see the top of the script).");
        L();
        L("```powershell");
        L("cd \"" + p.DeployDir + "\"");
        L(".\\Deploy-ToIntune.ps1 -TenantId <tenant>.onmicrosoft.com -ClientId <app id>");
        L("# and assign it to one or more groups in one go:");
        L(".\\Deploy-ToIntune.ps1 -TenantId <tenant>.onmicrosoft.com -ClientId <app id> -GroupId <group object id>,<another group object id> -Intent required");
        L("```");
        L();
        L("## Check it on a pilot device");
        L();
        L("```powershell");
        L("# Ask the Intune agent to check for new apps now");
        L("Restart-Service IntuneManagementExtension");
        L();
        L("# Watch the agent and this app's own logs");
        L("Get-Content \"$env:ProgramData\\Microsoft\\IntuneManagementExtension\\Logs\\AppWorkload.log\" -Tail 50 -Wait");
        L($"Get-Content \"$env:ProgramData\\Microsoft\\IntuneManagementExtension\\Logs\\PackPilot-{a.AppId}-Install.log\"");
        L();
        L("# Run the detection script by hand (exit 0 + output = installed)");
        L($"powershell.exe -ExecutionPolicy Bypass -File \"{Path.Combine(p.DeployDir, "Detect.ps1")}\"; $LASTEXITCODE");
        L("```");
        L();
        L("To run the install by hand as SYSTEM (the way Intune does), from an elevated prompt with Sysinternals PsExec:");
        L();
        L("```powershell");
        L("psexec.exe -s -i powershell.exe");
        L("# then, in the new window:");
        L($"cd \"{p.SourceDir}\"");
        L(".\\Install.ps1; $LASTEXITCODE");
        L(".\\Uninstall.ps1; $LASTEXITCODE");
        L("```");
        L();
        L("## Command reference");
        L();
        L("| | Command |");
        L("|---|---|");
        L($"| Intune install | `{AppDefinition.InstallCommand}` |");
        L($"| Intune uninstall | `{AppDefinition.UninstallCommand}` |");
        L($"| Installer's own silent install | `{a.RawInstallCommand}` |");
        L($"| Installer's own silent uninstall | `{a.RawUninstallCommand}` |");
        L($"| Detection | {a.DetectionSummary} |");
        L();
        L("## Logs on the device");
        L();
        L("- `C:\\ProgramData\\Microsoft\\IntuneManagementExtension\\Logs\\PackPilot-" + a.AppId + "-Install.log` and `-Uninstall.log`: what Install.ps1/Uninstall.ps1 did");
        if (a.Kind == InstallerKind.Msi || !string.IsNullOrEmpty(a.ProductCode))
            L("- `...\\Logs\\PackPilot-" + a.AppId + "-MSI-Install.log`: the verbose MSI log");
        L("- `...\\Logs\\AppWorkload.log` and `IntuneManagementExtension.log`: the Intune agent's view (download, install, detection)");
        L("- These are in the Logs folder that **Collect diagnostics** in the Intune admin center uploads.");
        L();
        L("## To update the app later");
        L();
        L("Import the new installer in PackPilot, build, test, then in Intune either edit this app and upload the new `.intunewin` " +
          "(bump App version), or add a new app that supersedes this one.");
        return sb.ToString();
    }

    public static List<string> DetectionSteps(AppDefinition a)
    {
        var s = new List<string>();
        switch (a.Detection)
        {
            case DetectionMethod.MsiProductCode:
                s.Add("- Rules format: `Manually configure detection rules` > Add > Rule type `MSI`");
                s.Add($"- MSI product code: `{a.ProductCode}`");
                s.Add(string.IsNullOrWhiteSpace(a.DetectMinVersion)
                    ? "- MSI product version check: `No`"
                    : $"- MSI product version check: `Yes`, operator `Greater than or equal to`, value `{a.DetectMinVersion}`");
                s.Add("- (Or use `Deploy\\Detect.ps1` as a custom script: it checks the same thing.)");
                break;
            case DetectionMethod.Registry:
                s.Add("- Rules format: `Use a custom detection script`");
                s.Add("- Script file: `Deploy\\Detect.ps1`");
                s.Add("- Run script as 32-bit process on 64-bit clients: `No`");
                s.Add("- Enforce script signature check and run script silently: `No`");
                s.Add($"- It looks in Programs and Features for `{a.DisplayNamePattern}`" + (string.IsNullOrWhiteSpace(a.DetectMinVersion) ? "" : $" with version {a.DetectMinVersion} or later") + ". A script is used because the built-in registry rule cannot match a display name with wildcards.");
                break;
            case DetectionMethod.File:
                var (dir, fileName) = Util.SplitWindowsPath(a.DetectFilePath);
                s.Add("- Rules format: `Manually configure detection rules` > Add > Rule type `File`");
                s.Add($"- Path: `{dir}`");
                s.Add($"- File or folder: `{fileName}`");
                s.Add(string.IsNullOrWhiteSpace(a.DetectMinVersion)
                    ? "- Detection method: `File or folder exists`"
                    : $"- Detection method: `Version`, operator `Greater than or equal to`, value `{a.DetectMinVersion}`");
                s.Add("- Associated with a 32-bit app on 64-bit clients: `No`");
                break;
            default:
                s.Add("- Rules format: `Manually configure detection rules` > Add > Rule type `Registry`");
                s.Add($"- Key path: `HKEY_LOCAL_MACHINE\\SOFTWARE\\PackPilot\\Apps\\{a.AppId}`");
                s.Add("- Value name: `Version`");
                s.Add($"- Detection method: `String comparison`, operator `Equals`, value `{a.Version}`");
                s.Add("- Associated with a 32-bit app on 64-bit clients: `No`");
                s.Add("- (Or use `Deploy\\Detect.ps1` as a custom script.) Install.ps1 writes this key after the script exits 0.");
                break;
        }
        return s;
    }
}
