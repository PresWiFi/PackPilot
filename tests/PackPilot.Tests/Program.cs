// Self-checks that run anywhere (no Windows needed): package round trip, format details,
// script generation and the "learned" logic. Run: dotnet run --project tests/PackPilot.Tests
using System.IO.Compression;
using System.Security.Cryptography;
using PackPilot.Core;
using PackPilot.Core.Intune;
using PackPilot.Core.Mac;
using System.Security.Cryptography.X509Certificates;
using System.Net;
using System.Text.Json.Nodes;

int failures = 0;
void Check(bool ok, string what) { Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) failures++; }

var root = Path.Combine(Path.GetTempPath(), "packpilot-tests-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);
try
{
    // A fake installer with random (incompressible) bytes, big enough to need several cipher blocks.
    var srcDir = Path.Combine(root, "src");
    Directory.CreateDirectory(srcDir);
    var setup = Path.Combine(srcDir, "setup.exe");
    File.WriteAllBytes(setup, RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 7));
    File.WriteAllText(Path.Combine(srcDir, "Install.ps1"), "user's own script with a clashing name");

    // 1. Raw IntuneWin round trip
    var pkgSrc = Path.Combine(root, "pkgsrc");
    Directory.CreateDirectory(Path.Combine(pkgSrc, "sub"));
    File.Copy(setup, Path.Combine(pkgSrc, "setup.exe"));
    File.WriteAllText(Path.Combine(pkgSrc, "sub", "a.txt"), "hello");
    var outFile = Path.Combine(root, "out", "test.intunewin");
    var info = IntuneWin.Build(pkgSrc, "setup.exe", outFile, "Test & <App>");
    Check(info.Verified, "package verifies after build");
    Check(info.Files.Count == 2, $"payload has 2 files ({string.Join(", ", info.Files)})");

    using (var z = ZipFile.OpenRead(outFile))
    {
        Check(z.Entries.Select(e => e.FullName).SequenceEqual(new[] { "IntuneWinPackage/Metadata/Detection.xml", "IntuneWinPackage/Contents/IntunePackage.intunewin" }),
            "outer zip has exactly Detection.xml then Contents");
        var xml = new StreamReader(z.Entries[0].Open()).ReadToEnd();
        Check(xml.Contains("<Name>Test &amp; &lt;App&gt;</Name>"), "app name is XML-escaped");
        Check(xml.Contains("<SetupFile>setup.exe</SetupFile>") && xml.Contains("ProfileVersion1") && xml.Contains("<FileDigestAlgorithm>SHA256"), "Detection.xml fields present");
        Check(z.Entries[1].Length == z.Entries[1].CompressedLength, "encrypted entry stored uncompressed");
    }
    // Compression method bytes in the local header (offset 8): 0 = stored
    var bytes = File.ReadAllBytes(outFile);
    Check(bytes[8] == 0 && bytes[9] == 0, "outer zip uses STORE (method 0)");

    var extract = Path.Combine(root, "extract");
    IntuneWin.Verify(outFile, "setup.exe", extractTo: extract);
    Check(File.ReadAllBytes(Path.Combine(extract, "setup.exe")).SequenceEqual(File.ReadAllBytes(setup)), "decrypted setup.exe is byte-identical");
    Check(File.ReadAllText(Path.Combine(extract, "sub", "a.txt")) == "hello", "subfolder file survives");

    // Tamper: flip one byte of ciphertext inside the Contents entry -> HMAC must fail
    var tampered = Path.Combine(root, "tampered.intunewin");
    File.Copy(outFile, tampered);
    using (var fs = new FileStream(tampered, FileMode.Open))
    {
        fs.Position = fs.Length - 2000; int b = fs.ReadByte(); fs.Position--; fs.WriteByte((byte)(b ^ 0xff));
    }
    bool threw = false;
    try { IntuneWin.Verify(tampered); } catch (InvalidDataException ex) { threw = ex.Message.Contains("HMAC"); }
    Check(threw, "tampered package is rejected by HMAC check");

    // 2. Full project build (PackageBuilder) with a clashing Install.ps1 in the source folder
    var app = new AppDefinition
    {
        SourcePath = setup, Kind = InstallerKind.Exe, Name = "Contoso Tool", Publisher = "Contoso", Version = "2.4.1",
        Description = "test", InstallArgs = "/S", UninstallSilentArgs = "/S", Detection = DetectionMethod.Registry,
        DisplayNamePattern = "Contoso Tool*", IncludeSourceFolder = true, EngineLabel = "NSIS", SourceSize = new FileInfo(setup).Length,
    };
    var proj = new Project { App = app, OutputRoot = Path.Combine(root, "output") };
    PackageBuilder.Build(proj);
    Check(app.PayloadFolder == "Files", "clashing Install.ps1 moves payload to Files\\");
    Check(proj.Package!.Files.Any(f => f.StartsWith("Install.ps1")) && proj.Package.Files.Any(f => f.StartsWith("Files/setup.exe")), "package holds wrapper + Files/setup.exe");
    foreach (var f in new[] { "Deploy/Detect.ps1", "Deploy/Deploy-ToIntune.ps1", "Deploy/DEPLOYMENT.md", "Deploy/intune-app.json", "Report.html", "project.json" })
        Check(File.Exists(Path.Combine(proj.Folder, f)), $"wrote {f}");
    var installPs1 = File.ReadAllText(Path.Combine(proj.SourceDir, "Install.ps1"));
    Check(installPs1.Contains("$PayloadFolder = 'Files'") && installPs1.Contains("$InstallArgs = '/S'"), "Install.ps1 settings block");
    Check(File.ReadAllBytes(Path.Combine(proj.SourceDir, "Install.ps1")).Take(3).SequenceEqual(new byte[] { 0xEF, 0xBB, 0xBF }), "scripts have a UTF-8 BOM for PowerShell 5.1");
    Check(!proj.PackageStale, "package not stale right after build");
    app.InstallArgs = "/S /D=C:\\x";
    Check(proj.PackageStale, "package stale after a settings change");

    Check(app.RawInstallCommand.StartsWith("\"Files\\setup.exe\""), $"raw command points into Files\\ ({app.RawInstallCommand})");
    var deploy = File.ReadAllText(Path.Combine(proj.DeployDir, "Deploy-ToIntune.ps1"));
    Check(deploy.Contains("-Architecture 'x64x86'"), "Deploy script uses a valid IntuneWin32App architecture value");

    // Reload
    var re = Project.Load(Path.Combine(proj.Folder, "project.json"));
    Check(re.App.Name == "Contoso Tool" && re.Package?.Verified == true && re.Log.Count > 3, "project.json round trip");

    // Sandbox kit
    var runId = Sandbox.Prepare(proj);
    var wsb = File.ReadAllText(Sandbox.WsbPath(runId));
    Check(wsb.Contains("<ReadOnly>true</ReadOnly>") && wsb.Contains("Test-InSandbox.ps1"), ".wsb maps the package read-only and runs the test");
    Check(wsb.Contains("<vGPU>Disable</vGPU>") && !wsb.Contains("MemoryInMB"), ".wsb turns vGPU off and leaves memory at the default");
    Check(wsb.Contains(Sandbox.StageDir(runId)) && !wsb.Contains(proj.Folder), ".wsb maps the local stage, not the project folder");
    var stageTest = Path.Combine(Sandbox.StageDir(runId), "Test");
    Check(File.Exists(Path.Combine(stageTest, "Detect.ps1")) && File.Exists(Path.Combine(stageTest, "test-config.json")) && File.Exists(Path.Combine(stageTest, "Test-InSandbox.ps1")), "test kit staged");
    Check(File.Exists(Path.Combine(Sandbox.StageDir(runId), "Package", Path.GetFileName(proj.PackageFile))), "package staged");
    Directory.Delete(Sandbox.StageDir(runId), true);

    // Session mode: a queued job has the same kit layout plus job.ready, and the agent script parses.
    var jobId = Sandbox.QueueJob(proj);
    var jobDir = Path.Combine(Sandbox.SessionRoot, "Jobs", jobId);
    Check(File.Exists(Path.Combine(jobDir, "job.ready")) && File.Exists(Path.Combine(jobDir, "Test", "Test-InSandbox.ps1"))
          && File.Exists(Path.Combine(jobDir, "Package", Path.GetFileName(proj.PackageFile))), "session job queued with package, kit and job.ready");
    var jobId2 = Sandbox.QueueJob(proj);
    Check(jobId2 != jobId, $"run ids stay unique within the same second ({jobId}, {jobId2})");
    Directory.Delete(Path.Combine(Sandbox.SessionRoot, "Jobs", jobId2), true);
    Sandbox.SessionDirty = true; Check(Sandbox.SessionDirty, "session dirty flag set");
    Sandbox.SessionDirty = false; Check(!Sandbox.SessionDirty, "session dirty flag cleared");
    Check(!Sandbox.LeftClean(new SandboxResult { Steps = { new SandboxStep { Step = "Uninstall", Ok = true, Detail = "skipped" } } }), "a skipped uninstall leaves the session dirty");
    Check(Sandbox.LeftClean(new SandboxResult { Steps = { new SandboxStep { Step = "Detect after uninstall", Ok = true } } }), "a clean uninstall leaves the session clean");
    Directory.Delete(jobDir, true);

    // 3. Learned values
    var a2 = new AppDefinition { Name = "7-Zip", Version = "1.0.0", Publisher = "Unknown publisher", Detection = DetectionMethod.Registry, DisplayNamePattern = "7-Zip*" };
    var ch = Sandbox.ApplyLearned(a2, new LearnedValues { DisplayName = "7-Zip 24.08 (x64)", DisplayVersion = "24.08", Publisher = "Igor Pavlov" });
    Check(a2.DisplayNamePattern == "7-Zip*" && a2.DetectMinVersion == "24.08" && a2.Version == "24.08" && a2.Publisher == "Igor Pavlov", $"learned registry values ({string.Join("; ", ch)})");
    var a3 = new AppDefinition { Name = "X", Version = "3.0", Detection = DetectionMethod.Registry, DisplayNamePattern = "X*" };
    Sandbox.ApplyLearned(a3, new LearnedValues { DisplayName = "X App", DisplayVersion = "3.0.1", ProductCode = "{11111111-2222-3333-4444-555555555555}" });
    Check(a3.Detection == DetectionMethod.MsiProductCode && a3.ProductCode.StartsWith("{1111"), "learned MSI product code switches detection");

    // Failure hints for the 7-Zip case: quick exit code 1 from a custom-7z installer
    var zapp = new AppDefinition { Kind = InstallerKind.Exe, Engine = "custom-7z", InstallArgs = "/S" };
    var zr = new SandboxResult { Verdict = "FAIL", InstallExitCode = 1, InstallSeconds = 6, InstallOutput = "2026-10-29 20:42:50  Exit code 1 (failure)",
        Steps = { new SandboxStep { Step = "Install", Ok = false, Detail = "exit code 1 (failure) after 6 s" }, new SandboxStep { Step = "Detect after install", Ok = false } } };
    var zh = Sandbox.FailureHints(zapp, zr);
    Check(zh.Any(h => h.Contains("silent switch is wrong")) && zh.Any(h => h.Contains("Others to try") && h.Contains("/VERYSILENT") && !h.Contains("type: /S   ")), $"failure hints suggest other switches ({zh.Count} hints)");
    var html = Report.Build(new Project { App = zapp, Tests = { zr } });
    Check(html.Contains("What went wrong") && html.Contains("Install.ps1 output"), "report shows hints and install output for a failed test");
    Check(Sandbox.FailureHints(zapp, new SandboxResult { Verdict = "PASS", Steps = { new SandboxStep { Step = "Install", Ok = true } } }).Count == 0, "no hints for a pass");

    var blocked = new SandboxResult { Verdict = "FAIL", InstallExitCode = 1, InstallSeconds = 1,
        InstallOutput = "Could not run the installer: This command cannot be run due to the error: An Application Control policy has blocked this file.",
        Steps = { new SandboxStep { Step = "Install", Ok = false, Detail = "exit code 1 (failure) after 1 s" } } };
    var bh = Sandbox.FailureHints(zapp, blocked);
    Check(bh.Count == 2 && bh[0].Contains("App Control blocked") && !bh.Any(h => h.Contains("Others to try")), "App Control block explained, no pointless switch suggestions");

    // 5. Intune upload against a fake Graph + blob server
    await FakeGraphUploadTest(proj, Check);
    MacPkgTest(root, Check);
    await MacFlowTest(root, Check);
    await MacScriptTest(root, Check);
    await WindowsRunnerFakeTest(root, Check);
    if (Environment.GetEnvironmentVariable("PACKPILOT_WIN_SAMPLES") is { Length: > 0 } winDir && Directory.Exists(winDir))
        WindowsReadersTest(winDir, root, Check);
    if (Environment.GetEnvironmentVariable("PACKPILOT_WIN_RUNNER_REPO") is { Length: > 0 } winRepo)
        foreach (var f in (Environment.GetEnvironmentVariable("PACKPILOT_WIN_RUNNER_FILES") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
            await RealWindowsRunnerTest(winRepo, f, root, Check);

    // 4. Validation
    var bad = new AppDefinition { SourcePath = setup, Name = "A", Version = "1", Detection = DetectionMethod.Registry, DisplayNamePattern = "*" };
    Check(PackageBuilder.Validate(bad).Count == 1, "rejects a * display name");
    Check(Util.NamePattern("Notepad++ (64-bit x64)", "8.6.9") == "Notepad++ (64-bit x64)", "NamePattern leaves names without the version alone");
    Check(Util.CleanVersion("v1.2.3-beta") == "1.2.3", "CleanVersion");

    // Dump generated scripts for a PowerShell syntax check
    var dump = Environment.GetEnvironmentVariable("PACKPILOT_DUMP");
    if (!string.IsNullOrEmpty(dump))
    {
        Directory.CreateDirectory(dump);
        foreach (var kind in new[] { DetectionMethod.MsiProductCode, DetectionMethod.Registry, DetectionMethod.File, DetectionMethod.Marker })
        {
            var d = new AppDefinition { Name = "It's \"quoted\"", Version = "1.0", Detection = kind, ProductCode = "{11111111-2222-3333-4444-555555555555}", DisplayNamePattern = "A*", DetectFilePath = "%ProgramFiles%\\A\\a.exe", SourcePath = "x.msi", Kind = InstallerKind.Msi };
            Util.WritePs1(Path.Combine(dump, $"Detect-{kind}.ps1"), Scripts.Detect(d));
            Util.WritePs1(Path.Combine(dump, $"Install-{kind}.ps1"), Scripts.Install(d));
            Util.WritePs1(Path.Combine(dump, $"Uninstall-{kind}.ps1"), Scripts.Uninstall(d));
        }
        Util.WritePs1(Path.Combine(dump, "Test-InSandbox.ps1"), Scripts.SandboxTest);
        Util.WritePs1(Path.Combine(dump, "PackPilot-Agent.ps1"), Scripts.SandboxAgent);
        Util.WritePs1(Path.Combine(dump, "Deploy-ToIntune.ps1"), DeploymentKit.DeployScript(proj));
        File.Copy(proj.ReportPath, Path.Combine(dump, "Report.html"), true);
        File.Copy(Path.Combine(proj.DeployDir, "DEPLOYMENT.md"), Path.Combine(dump, "DEPLOYMENT.md"), true);
    }
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}
Console.WriteLine(failures == 0 ? "\nAll checks passed." : $"\n{failures} check(s) FAILED.");
return failures == 0 ? 0 : 1;


static async Task FakeGraphUploadTest(Project proj, Action<bool, string> Check)
{
    int port = Random.Shared.Next(20000, 40000);
    var prefix = $"http://localhost:{port}/";
    using var listener = new HttpListener();
    listener.Prefixes.Add(prefix);
    listener.Start();
    var calls = new List<string>();
    var blocks = new Dictionary<string, byte[]>();
    byte[]? blob = null;
    JsonNode? appBody = null, commitBody = null, fileBody = null;
    var assignBodies = new List<(string Path, JsonNode Body)>();
    string state = "azureStorageUriRequestPending";
    int polls = 0;

    var server = Task.Run(async () =>
    {
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); } catch { break; }
            var req = ctx.Request; var path = req.Url!.AbsolutePath; var q = req.Url.Query;
            bool isBlock = req.HttpMethod == "PUT" && q.Contains("comp=block&");
            string body = isBlock ? "" : await new StreamReader(req.InputStream).ReadToEndAsync();
            calls.Add($"{req.HttpMethod} {path}{(q.Contains("comp=") ? "?" + q.Split("comp=")[1].Split('&')[0] : "")}");
            string reply = "{}"; int code = 200;
            if (req.HttpMethod == "PUT" && q.Contains("comp=block&"))
            {
                var id = Uri.UnescapeDataString(q.Split("blockid=")[1]);
                using var ms = new MemoryStream(); await req.InputStream.CopyToAsync(ms); blocks[id] = ms.ToArray(); code = 201; reply = "";
            }
            else if (req.HttpMethod == "PUT" && q.Contains("comp=blocklist"))
            {
                var ids = System.Text.RegularExpressions.Regex.Matches(body, "<Latest>(.*?)</Latest>").Select(m => m.Groups[1].Value);
                blob = ids.SelectMany(i => blocks[i]).ToArray(); code = 201; reply = "";
            }
            else if (req.HttpMethod == "GET" && path.EndsWith("/mobileApps")) reply = """{"value":[{"@odata.type":"#microsoft.graph.win32LobApp","id":"old1","displayName":"Contoso Tool","displayVersion":"2.4.0"},{"@odata.type":"#microsoft.graph.webApp","id":"web1","displayName":"Contoso Tool"}]}""";
            else if (req.HttpMethod == "POST" && path.EndsWith("/mobileApps")) { appBody = JsonNode.Parse(body); reply = """{"id":"app1"}"""; code = 201; }
            else if (req.HttpMethod == "POST" && path.EndsWith("/contentVersions")) { reply = """{"id":"1"}"""; code = 201; }
            else if (req.HttpMethod == "POST" && path.EndsWith("/files")) { fileBody = JsonNode.Parse(body); state = "azureStorageUriRequestPending"; polls = 0; reply = """{"id":"f1"}"""; code = 201; }
            else if (req.HttpMethod == "GET" && path.EndsWith("/files/f1"))
            {
                if (++polls == 2 && state.EndsWith("Pending")) state = state.Replace("Pending", "Success");
                reply = $$"""{"uploadState":"{{state}}","azureStorageUri":"{{prefix}}blob?sig=abc"}""";
            }
            else if (req.HttpMethod == "POST" && path.EndsWith("/commit")) { commitBody = JsonNode.Parse(body); state = "commitFilePending"; polls = 0; }
            else if (req.HttpMethod == "PATCH") reply = "";
            else if (req.HttpMethod == "GET" && path.EndsWith("/old1/assignments"))
                reply = """{"value":[{"intent":"available","target":{"@odata.type":"#microsoft.graph.groupAssignmentTarget","groupId":"g1"}}]}""";
            else if (req.HttpMethod == "POST" && path.EndsWith("/assignments"))
            {
                var b = JsonNode.Parse(body)!;
                assignBodies.Add((path, b));
                if (b["target"]?["groupId"]?.GetValue<string>() == "bad") { code = 400; reply = """{"error":{"message":"Group not found"}}"""; }
                else code = 201;
            }
            else { code = 404; reply = """{"error":{"message":"unexpected"}}"""; }
            ctx.Response.StatusCode = code;
            var bytes = System.Text.Encoding.UTF8.GetBytes(reply);
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    });

    var cloud = new Cloud("Test", "Test cloud", "http://login", prefix.TrimEnd('/'), "https://portal.test", "");
    var up = new IntuneUploader(cloud, _ => Task.FromResult("token"));
    var found = await up.FindAppsAsync("Contoso Tool", CancellationToken.None);
    Check(found.Count == 1 && found[0].Id == "old1", "existing-app lookup keeps only Win32 apps");

    var logs = new List<string>();
    var logo = new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 1, 2, 3 };
    proj.Logo = logo;
    IntuneUploader.ChunkSize = 1024 * 1024;   // several blocks for a 3 MB package
    var result = await up.UploadAsync(proj, new UploadOptions { Intent = AssignIntent.Required, Target = AssignTarget.Group,
        Groups = [new GroupInfo("g1", "Pilot", null), new GroupInfo("g2", "IT", null)] },
        logs.Add, _ => { }, CancellationToken.None);
    var firstCalls = calls.ToList();
    var firstAssigns = assignBodies.ToList();

    // Update an existing app: g1 is already assigned there (left alone), "bad" fails, g3 still goes through.
    assignBodies.Clear();
    var update = await up.UploadAsync(proj, new UploadOptions { ExistingAppId = "old1", Intent = AssignIntent.Required, Target = AssignTarget.Group,
        Groups = [new GroupInfo("g1", "Pilot", null), new GroupInfo("bad", "Gone", null), new GroupInfo("g3", "Ring 2", null)] },
        logs.Add, _ => { }, CancellationToken.None);
    listener.Stop();

    Check(result.AppId == "app1", "upload returns the new app id");
    Check(result.Assignment == "required for groups Pilot, IT" && result.AssignFailures.Count == 0, $"two-group assignment summary ({result.Assignment})");
    Check(update.AppId == "old1" && update.AssignFailures.SequenceEqual(["Gone"]), "a failed group is reported and does not abort the upload");
    Check(assignBodies.Select(a => a.Body["target"]!["groupId"]!.GetValue<string>()).SequenceEqual(["bad", "g3"]), "already-assigned group is skipped on update");
    Check(update.Assignment == "required for group Ring 2; already assigned to group Pilot; assignment FAILED for group Gone", $"update assignment summary ({update.Assignment})");
    var pkg = IntuneUploader.ReadPackage(proj.PackageFile);
    byte[] expected;
    using (var z = System.IO.Compression.ZipFile.OpenRead(proj.PackageFile))
    using (var ms = new MemoryStream()) { z.GetEntry("IntuneWinPackage/Contents/IntunePackage.intunewin")!.Open().CopyTo(ms); expected = ms.ToArray(); }
    Check(blob != null && blob.SequenceEqual(expected), $"uploaded blob is byte-identical to the encrypted content ({blob?.Length} bytes, {blocks.Count} block(s))");
    Check(blocks.Count == 4, "a 3 MB package goes up in 4 blocks of 1 MB");
    Check(fileBody?["size"]?.GetValue<long>() == pkg.UnencryptedSize && fileBody?["sizeEncrypted"]?.GetValue<long>() == expected.Length, "file entry sizes match Detection.xml and the encrypted content");
    Check(commitBody?["fileEncryptionInfo"]?["mac"]?.GetValue<string>() == pkg.EncryptionInfo["mac"]!.GetValue<string>() &&
          commitBody?["fileEncryptionInfo"]?["profileIdentifier"]?.GetValue<string>() == "ProfileVersion1", "commit sends the package's encryption info");
    Check(appBody?["@odata.type"]?.GetValue<string>() == "#microsoft.graph.win32LobApp" && appBody?["setupFilePath"]?.GetValue<string>() == "Install.ps1"
          && appBody?["installExperience"]?["runAsAccount"]?.GetValue<string>() == "system", "app body: win32LobApp, Install.ps1, runs as system");
    Check(appBody?["largeIcon"]?["type"]?.GetValue<string>() == "image/png" && appBody?["largeIcon"]?["value"]?.GetValue<string>() == Convert.ToBase64String(logo),
          "logo sent as largeIcon");
    proj.Logo = null;
    Check(!IntuneUploader.BuildAppBody(proj).ContainsKey("largeIcon"), "no largeIcon without a logo (an update keeps the existing one)");
    proj.Logo = logo;
    DeploymentKit.Write(proj);
    Check(File.Exists(proj.LogoFile) && File.ReadAllBytes(proj.LogoFile).SequenceEqual(logo) && DeploymentKit.Guide(proj).Contains("Deploy\\Logo.png"),
          "deployment kit writes Logo.png and lists it");
    Check(DeploymentKit.DeployScript(proj).Contains("New-IntuneWin32AppIcon -FilePath $logo"), "Deploy-ToIntune.ps1 uploads Logo.png when present");
    proj.Logo = null;
    DeploymentKit.WriteLogo(proj);
    Check(!File.Exists(proj.LogoFile), "removing the logo removes Logo.png");
    var rule = appBody?["detectionRules"]?[0];
    Check(rule?["@odata.type"]?.GetValue<string>() == "#microsoft.graph.win32LobAppPowerShellScriptDetection" && (rule?["scriptContent"]?.GetValue<string>().Length ?? 0) > 100,
          "registry-name detection is uploaded as the tested Detect.ps1");
    Check(firstAssigns.Count == 2 && firstAssigns.All(a => a.Body["intent"]?.GetValue<string>() == "required")
          && firstAssigns.Select(a => a.Body["target"]!["groupId"]!.GetValue<string>()).SequenceEqual(["g1", "g2"]), "one assignment sent per group");
    var order = string.Join(" > ", firstCalls.Where(c => !c.StartsWith("GET")).Select(c => c.Split('/').Last()));
    Check(order == $"mobileApps > contentVersions > files > {string.Join(" > ", Enumerable.Repeat("blob?block", blocks.Count))} > blob?blocklist > commit > app1 > assignments > assignments", $"request order ({order})");

    // Each detection method maps to the right Graph rule type.
    var a = proj.App; var keep = (a.Detection, a.ProductCode, a.DetectFilePath, a.DetectMinVersion);
    string RuleType() => IntuneUploader.BuildAppBody(proj)["detectionRules"]![0]!["@odata.type"]!.GetValue<string>();
    a.Detection = DetectionMethod.MsiProductCode; a.ProductCode = "{11111111-2222-3333-4444-555555555555}"; a.DetectMinVersion = "2.0";
    var msi = IntuneUploader.BuildAppBody(proj)["detectionRules"]![0]!;
    Check(RuleType().EndsWith("ProductCodeDetection") && msi["productVersionOperator"]!.GetValue<string>() == "greaterThanOrEqual", "MSI rule with version check");
    a.Detection = DetectionMethod.File; a.DetectFilePath = @"%ProgramFiles%\Contoso\tool.exe"; a.DetectMinVersion = "";
    var file = IntuneUploader.BuildAppBody(proj)["detectionRules"]![0]!;
    Check(RuleType().EndsWith("FileSystemDetection") && file["path"]!.GetValue<string>() == @"%ProgramFiles%\Contoso" && file["detectionType"]!.GetValue<string>() == "exists", "file rule");
    a.Detection = DetectionMethod.Marker;
    Check(RuleType().EndsWith("RegistryDetection"), "marker rule is a registry rule");
    (a.Detection, a.ProductCode, a.DetectFilePath, a.DetectMinVersion) = keep;
    Check(Cloud.ById("USGovHigh").Scopes[0] == "https://graph.microsoft.us/DeviceManagementApps.ReadWrite.All" && Cloud.ById("USGovDoD").GraphHost == "https://dod-graph.microsoft.us", "GCC High and DoD endpoints");
}


// A product archive like productbuild makes: Distribution + two components (one off by default), signed with a
// self-made certificate and with a stapled-ticket trailer. PACKPILOT_MAC_PKG=<real .pkg> also reads a real package.
static void MacPkgTest(string root, Action<bool, string> Check)
{
    const string dist = """
        <?xml version="1.0" encoding="utf-8"?>
        <installer-gui-script minSpecVersion="1">
          <title>Contoso Notes</title>
          <options hostArchitectures="arm64,x86_64"/>
          <allowed-os-versions><os-version min="12.0"/></allowed-os-versions>
          <choice id="main" selected="true"><pkg-ref id="com.contoso.notes.pkg"/></choice>
          <choice id="extra" start_selected="false"><pkg-ref id="com.contoso.extra.pkg"/></choice>
          <pkg-ref id="com.contoso.notes.pkg">#Notes.pkg</pkg-ref>
          <pkg-ref id="com.contoso.extra.pkg">#Extra.pkg</pkg-ref>
          <pkg-ref id="com.contoso.notes.pkg"><bundle-version>
            <bundle id="com.contoso.notes" CFBundleShortVersionString="4.2.1" path="Contoso Notes.app"/>
            <bundle id="com.contoso.notes.helper" CFBundleShortVersionString="4.2.1" path="Contoso Notes.app/Contents/Helpers/Helper.app"/>
          </bundle-version></pkg-ref>
          <pkg-ref id="com.contoso.extra.pkg"><bundle-version>
            <bundle id="com.contoso.extra" CFBundleShortVersionString="1.0" path="Extra.app"/>
          </bundle-version></pkg-ref>
        </installer-gui-script>
        """;
    const string notesInfo = """<pkg-info identifier="com.contoso.notes.pkg" install-location="/Applications" version="4.2.1"><scripts><postinstall file="./postinstall"/></scripts></pkg-info>""";
    const string extraInfo = """<pkg-info identifier="com.contoso.extra.pkg" install-location="/Applications" version="1.0"/>""";

    using var key = RSA.Create(2048);
    var req = new CertificateRequest("CN=Developer ID Installer: Contoso (TEAM123456), OU=TEAM123456, O=Contoso", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

    byte[] Z(string text)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, true)) z.Write(System.Text.Encoding.UTF8.GetBytes(text));
        return ms.ToArray();
    }
    var files = new (string Dir, string Name, string Text)[] { ("", "Distribution", dist), ("Notes.pkg", "PackageInfo", notesInfo), ("Extra.pkg", "PackageInfo", extraInfo) };
    var heap = new MemoryStream();
    heap.Write(new byte[20 + 256]);   // checksum + signature, filled in below
    string FileXml(string name, byte[] data, string text, int id)
    {
        var off = heap.Position; heap.Write(data);
        return $"<file id=\"{id}\"><name>{name}</name><type>file</type><data><offset>{off}</offset><length>{data.Length}</length><size>{text.Length}</size>" +
               "<encoding style=\"application/x-gzip\"/></data></file>";
    }
    var tocFiles = new System.Text.StringBuilder();
    int n = 1;
    foreach (var f in files)
    {
        var x = FileXml(f.Name, Z(f.Text), f.Text, n++);
        tocFiles.Append(f.Dir == "" ? x : $"<file id=\"{n++}\"><name>{f.Dir}</name><type>directory</type>{x}</file>");
    }
    var toc = "<?xml version=\"1.0\" encoding=\"UTF-8\"?><xar><toc><checksum style=\"sha1\"><offset>0</offset><size>20</size></checksum>" +
              "<signature style=\"RSA\"><offset>20</offset><size>256</size><KeyInfo xmlns=\"http://www.w3.org/2000/09/xmldsig#\"><X509Data><X509Certificate>" +
              Convert.ToBase64String(cert.RawData) + "</X509Certificate></X509Data></KeyInfo></signature>" + tocFiles + "</toc></xar>";
    var ztoc = Z(toc);
    var checksum = SHA1.HashData(ztoc);
    var heapBytes = heap.ToArray();
    checksum.CopyTo(heapBytes, 0);
    key.SignHash(checksum, HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1).CopyTo(heapBytes, 20);

    var pkgPath = Path.Combine(root, "contoso.pkg");
    using (var fs = File.Create(pkgPath))
    {
        var h = new byte[28];
        "xar!"u8.CopyTo(h);
        h[5] = 28; h[7] = 1;
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(h.AsSpan(8), (ulong)ztoc.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(h.AsSpan(16), (ulong)toc.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(h.AsSpan(24), 1);
        fs.Write(h); fs.Write(ztoc); fs.Write(heapBytes); fs.Write("t8lr"u8);
    }

    var info = MacPackage.ReadPkg(pkgPath);
    Check(info.Title == "Contoso Notes" && info.MinimumOs == "12.0" && info.Architectures == "arm64,x86_64", "pkg: title, minimum macOS and architectures from Distribution");
    Check(info.Apps.Count == 1 && info.Apps[0] == new MacBundle("com.contoso.notes", "4.2.1", "/Applications/Contoso Notes.app"),
          $"pkg: only the default-selected top-level app is detected ({string.Join(", ", info.Apps)})");
    Check(info.Scripts.SequenceEqual(["postinstall (com.contoso.notes.pkg)"]), "pkg: install scripts listed");
    Check(info.Signature.Signed && info.Signature.Intact && info.Signature.TeamId == "TEAM123456", "pkg: RSA signature over the TOC checksum verifies");
    Check(!info.Signature.ChainsToApple && info.Warnings.Any(w => w.Contains("Apple Root CA")), "pkg: a self-made certificate does not pass as Apple's");
    Check(info.NotarizationStapled, "pkg: stapled notarization ticket found");

    var bytes = File.ReadAllBytes(pkgPath);
    bytes[28 + ztoc.Length + 300] ^= 0xFF;   // change a byte inside the heap's first file... the TOC still matches,
    bytes[30] ^= 0xFF;                        // so also corrupt the compressed TOC
    var tampered = Path.Combine(root, "tampered.pkg");
    File.WriteAllBytes(tampered, bytes);
    bool rejected;
    try { rejected = !MacPackage.ReadPkg(tampered).Signature.Intact; } catch (InvalidDataException) { rejected = true; }
    Check(rejected, "pkg: a changed table of contents is rejected");

    var real = Environment.GetEnvironmentVariable("PACKPILOT_MAC_PKG");
    if (!string.IsNullOrEmpty(real))
    {
        var r = MacPackage.ReadPkg(real);
        Console.WriteLine($"      {Path.GetFileName(real)}: '{r.Title}' {r.Version}, apps: {string.Join("; ", r.Apps)}");
        Console.WriteLine($"      signature: {r.Signature.Summary}; {r.Signature.DeveloperIdKind}; stapled {r.NotarizationStapled}");
        Console.WriteLine($"      components: {string.Join("; ", r.Components)}");
        foreach (var w in r.Warnings) Console.WriteLine($"      warning: {w}");
        Check(r.Signature.Intact && r.Signature.ChainsToApple, $"real pkg {Path.GetFileName(real)} verifies");
    }

    // PACKPILOT_MAC_DMG=<a.dmg>;<b.dmg> reads real disk images.
    foreach (var dmg in (Environment.GetEnvironmentVariable("PACKPILOT_MAC_DMG") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
    {
        var r = MacPackage.ReadDmg(dmg);
        Console.WriteLine($"      {Path.GetFileName(dmg)}: '{r.Title}' {r.Version}, min macOS {r.MinimumOs}, {r.Architectures}, apps: {string.Join("; ", r.Apps)}");
        Console.WriteLine($"      signature: {r.Signature.Summary}; {r.Signature.DeveloperIdKind}; stapled {r.NotarizationStapled}");
        if (r.ReadError.Length > 0) Console.WriteLine($"      read error: {r.ReadError}");
        foreach (var w in r.Warnings) Console.WriteLine($"      warning: {w}");
        Check(r.ReadError.Length > 0 || (r.Apps.Count > 0 && r.Apps.All(a => a.Id.Length > 0 && a.Version.Length > 0)), $"real dmg {Path.GetFileName(dmg)} read");
        var icon = MacPackage.ReadDmgIcon(dmg);
        Console.WriteLine($"      icon: {(icon == null ? "none" : $"{icon.Length} byte PNG")}");
    }
}


// A .pkg project end to end without a Mac: analyze, build (raw encrypted payload), Intune body, kit, and the
// GitHub runner round trip against a fake GitHub API.
static async Task MacFlowTest(string root, Action<bool, string> Check)
{
    var app = InstallerAnalyzer.Analyze(Path.Combine(root, "contoso.pkg"));
    Check(app.Kind == InstallerKind.MacPkg && app.Name == "Contoso Notes" && app.Version == "4.2.1" && app.Publisher == "Contoso"
          && app.MacApps.Count == 1 && app.MacMinimumOs == "12.0", $"mac: analyzer fills name, version, publisher, apps ({app.Name} {app.Version} {app.Publisher})");
    var proj = new Project { App = app, OutputRoot = Path.Combine(root, "macout") };
    PackageBuilder.Build(proj);
    var pkg = IntuneUploader.ReadPackage(proj.PackageFile);
    Check(proj.Package!.Verified && pkg.UnencryptedSize == new FileInfo(app.SourcePath).Length && proj.Package.Files.Single().StartsWith("contoso.pkg"),
          "mac: the .pkg itself is the encrypted payload (no zip), verified");
    var body = IntuneUploader.BuildAppBody(proj);
    Check(body["@odata.type"]!.GetValue<string>() == "#microsoft.graph.macOSPkgApp" && body["fileName"]!.GetValue<string>() == "contoso.pkg"
          && body["primaryBundleId"]!.GetValue<string>() == "com.contoso.notes" && body["includedApps"]![0]!["bundleVersion"]!.GetValue<string>() == "4.2.1"
          && body["minimumSupportedOperatingSystem"]!["v12_0"]!.GetValue<bool>(), "mac: macOSPkgApp body with included apps and minimum OS");
    Check(IntuneUploader.MacOsFlag("10.15") == "v10_15" && IntuneUploader.MacOsFlag("11") == "v11_0" && IntuneUploader.MacOsFlag("15.2") == "v14_0",
          "mac: minimum OS flags (capped at v14_0)");
    proj.App.Kind = InstallerKind.MacDmg;
    Check(IntuneUploader.BuildAppBody(proj)["@odata.type"]!.GetValue<string>() == "#microsoft.graph.macOSDmgApp", "mac: DMG uses macOSDmgApp");
    proj.App.Kind = InstallerKind.MacPkg;
    var guide = File.ReadAllText(Path.Combine(proj.DeployDir, "DEPLOYMENT.md"));
    Check(guide.Contains("macOS app (PKG)") && guide.Contains("`com.contoso.notes`") && !File.Exists(Path.Combine(proj.DeployDir, "Deploy-ToIntune.ps1")),
          "mac: deployment kit has portal steps, no Win32 PowerShell");
    Check(File.ReadAllText(proj.ReportPath).Contains("Mac test"), "mac: report has a Mac test section");
    proj.App.MacApps = [];
    Check(PackageBuilder.Validate(proj.App).Any(e => e.Contains("bundle ID")), "mac: building without a bundle ID is refused");
    proj.App.MacApps = app.Mac!.Apps.ToList();
}


// A macOS shell script: analysis, the cleaned-up copy, the Graph body, and create/update with assignments.
static async Task MacScriptTest(string root, Action<bool, string> Check)
{
    var path = Path.Combine(root, "set-timezone.sh");
    var bom = new byte[] { 0xEF, 0xBB, 0xBF };
    File.WriteAllBytes(path, bom.Concat(System.Text.Encoding.UTF8.GetBytes(
        "#!/bin/zsh\r\n# ------\r\n# Description: Sets the time zone\r\n# to Chicago.\r\n\r\nsudo systemsetup -settimezone America/Chicago\r\nexit 0")).ToArray());
    var app = InstallerAnalyzer.Analyze(path);
    Check(app.Kind == InstallerKind.MacScript && app.IsMacScript && app.ForMac && !app.IsMac && app.Name == "set-timezone"
          && app.MacScriptInterpreter == "/bin/zsh" && app.Description == "Sets the time zone to Chicago.", $"script: analyzer ({app.Name}; {app.Description})");
    var warnings = PackPilot.Core.Mac.MacScript.Warnings(File.ReadAllBytes(path));
    Check(warnings.Any(w => w.Contains("CRLF")) && warnings.Any(w => w.Contains("byte order mark")) && warnings.Any(w => w.Contains("sudo")) && !warnings.Any(w => w.Contains("#!")),
          $"script: warns about CRLF, BOM and sudo ({warnings.Count})");
    Check(PackPilot.Core.Mac.MacScript.ShellName("/usr/bin/env bash") == "bash" && PackPilot.Core.Mac.MacScript.ShellName("/bin/sh -e") == "sh", "script: shell name from #!");

    var proj = new Project { App = app, OutputRoot = Path.Combine(root, "scriptout") };
    PackageBuilder.Build(proj);
    var built = File.ReadAllBytes(proj.PackageFile);
    Check(proj.PackageFile.EndsWith("set-timezone.sh") && built[0] == (byte)'#' && !built.Contains((byte)'\r') && built[^1] == (byte)'\n' && proj.Package!.Verified,
          "script: build writes an LF copy without BOM");
    if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(proj.PackageFile).HasFlag(UnixFileMode.UserExecute), "script: the copy is executable");
    var body = IntuneUploader.BuildScriptBody(proj);
    Check(body["@odata.type"]!.GetValue<string>() == "#microsoft.graph.deviceShellScript" && body["runAsAccount"]!.GetValue<string>() == "system"
          && body["executionFrequency"]!.GetValue<string>() == "PT0S" && body["retryCount"]!.GetValue<int>() == 0 && body["fileName"]!.GetValue<string>() == "set-timezone.sh"
          && Convert.FromBase64String(body["scriptContent"]!.GetValue<string>()).SequenceEqual(built), "script: deviceShellScript body (root, once, the built copy)");
    proj.App.MacScriptRunAsUser = true; proj.App.MacScriptFrequency = "PT1H"; proj.App.MacScriptRetries = 2; proj.App.MacScriptHideNotifications = true;
    body = IntuneUploader.BuildScriptBody(proj);
    Check(body["runAsAccount"]!.GetValue<string>() == "user" && body["executionFrequency"]!.GetValue<string>() == "PT1H" && body["retryCount"]!.GetValue<int>() == 2
          && body["blockExecutionNotifications"]!.GetValue<bool>(), "script: user, hourly, 2 retries, hidden notifications");
    Check(proj.PackageStale, "script: changing a setting makes the build stale");
    PackageBuilder.Build(proj);
    var guide = File.ReadAllText(Path.Combine(proj.DeployDir, "DEPLOYMENT.md"));
    Check(guide.Contains("Platform scripts") && guide.Contains("Every 1 hour") && guide.Contains("IntuneMDMAgent") && guide.Contains("sudo"), "script: deployment guide");
    var html = File.ReadAllText(proj.ReportPath);
    Check(html.Contains("macOS shell script") && html.Contains("Mac test") && !html.Contains("Detection rule"), "script: report");
    Check(DeploymentKit.ScriptSettings(proj) != null && File.Exists(Path.Combine(proj.DeployDir, "intune-app.json")), "script: intune-app.json");

    var noShebang = Path.Combine(root, "plain.sh");
    File.WriteAllText(noShebang, "echo hi\n");
    var plain = InstallerAnalyzer.Analyze(noShebang);
    Check(PackageBuilder.Validate(plain).Any(e => e.Contains("#!")), "script: building without a #! line is refused");

    // Fake Graph: create + assign, then update an existing script that already has group g1.
    int port = Random.Shared.Next(40001, 60000);
    var prefix = $"http://localhost:{port}/";
    using var listener = new HttpListener();
    listener.Prefixes.Add(prefix);
    listener.Start();
    var calls = new List<(string Call, JsonNode? Body)>();
    var server = Task.Run(async () =>
    {
        while (listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); } catch { break; }
            var req = ctx.Request; var pth = req.Url!.AbsolutePath;
            var text = await new StreamReader(req.InputStream).ReadToEndAsync();
            calls.Add(($"{req.HttpMethod} {pth}", text.Length > 0 ? JsonNode.Parse(text) : null));
            string reply = "{}"; int code = 200;
            if (req.HttpMethod == "GET" && pth.EndsWith("/deviceShellScripts"))
                reply = req.Url.Query.Contains("skiptoken")
                    ? """{"value":[{"id":"s2","displayName":"SET-TIMEZONE"}]}"""
                    : $$"""{"value":[{"id":"s1","displayName":"set-timezone","lastModifiedDateTime":"2026-12-01T10:00:00Z"},{"id":"x","displayName":"other"}],"@odata.nextLink":"{{prefix}}beta/deviceManagement/deviceShellScripts?$skiptoken=2"}""";
            else if (req.HttpMethod == "POST" && pth.EndsWith("/deviceShellScripts")) { reply = """{"id":"new1"}"""; code = 201; }
            else if (req.HttpMethod == "GET" && pth.EndsWith("/s1/assignments"))
                reply = """{"value":[{"id":"a1","target":{"@odata.type":"#microsoft.graph.groupAssignmentTarget","groupId":"g1"}}]}""";
            else if (req.HttpMethod == "POST" && pth.EndsWith("/assign")) code = 204;
            else if (req.HttpMethod == "PATCH") code = 204;
            else { code = 404; reply = """{"error":{"message":"unexpected"}}"""; }
            ctx.Response.StatusCode = code;
            if (code != 204) await ctx.Response.OutputStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(reply));
            ctx.Response.Close();
        }
    });
    var cloud = new Cloud("Test", "Test cloud", "http://login", prefix.TrimEnd('/'), "https://portal.test", "");
    var up = new IntuneUploader(cloud, _ => Task.FromResult("token"));
    var found = await up.FindScriptsAsync("set-timezone", CancellationToken.None);
    Check(found.Select(f => f.Id).SequenceEqual(["s1", "s2"]), "script: existing-script lookup matches the name across pages");

    calls.Clear();
    var created = await up.UploadAsync(proj, new UploadOptions { Intent = AssignIntent.Required, Target = AssignTarget.Group,
        Groups = [new GroupInfo("g1", "Pilot", null), new GroupInfo("g2", "IT", null)] }, _ => { }, _ => { }, CancellationToken.None);
    var assign1 = calls.Single(c => c.Call.EndsWith("/new1/assign")).Body!["deviceManagementScriptAssignments"]!.AsArray();
    Check(created.AppId == "new1" && created.Assignment == "assigned to groups Pilot, IT" && calls[0].Call.EndsWith("/deviceShellScripts")
          && calls[0].Body!["roleScopeTagIds"] != null && assign1.Count == 2
          && assign1.Select(x => x!["target"]!["groupId"]!.GetValue<string>()).SequenceEqual(["g1", "g2"])
          && assign1.All(x => x!["@odata.type"]!.GetValue<string>() == "#microsoft.graph.deviceManagementScriptAssignment"),
          $"script: create, then one assign call with both groups ({created.Assignment})");

    calls.Clear();
    var updated = await up.UploadAsync(proj, new UploadOptions { ExistingAppId = "s1", Intent = AssignIntent.Required, Target = AssignTarget.Group,
        Groups = [new GroupInfo("g1", "Pilot", null), new GroupInfo("g3", "Ring 2", null)] }, _ => { }, _ => { }, CancellationToken.None);
    var patch = calls.Single(c => c.Call.StartsWith("PATCH")).Body!;
    var assign2 = calls.Single(c => c.Call.EndsWith("/s1/assign")).Body!["deviceManagementScriptAssignments"]!.AsArray();
    Check(patch["roleScopeTagIds"] == null && patch["scriptContent"] != null, "script: update patches the script and keeps its scope tags");
    Check(assign2.Select(x => x!["target"]!["groupId"]!.GetValue<string>()).SequenceEqual(["g1", "g3"])
          && updated.Assignment == "assigned to group Ring 2; already assigned to group Pilot",
          $"script: update keeps the existing assignment and adds the new group ({updated.Assignment})");
    listener.Stop();
    // The same script delivered as an app for Company Portal: a .pkg that runs it and leaves a receipt.
    var ap = new Project { App = InstallerAnalyzer.Analyze(path), OutputRoot = Path.Combine(root, "scriptapp") };
    ap.App.MacScriptAsApp = true;
    Check(ap.App.IsScriptApp && ap.App.UploadsAsMacApp && !ap.App.IsShellScriptUpload && ap.App.MacScriptPackageId == "com.packpilot.script.set-timezone"
          && PackageBuilder.Validate(ap.App).Count == 0, $"script app: defaults validate ({ap.App.MacScriptPackageId})");
    ap.App.MacScriptPackageId = "bad id";
    Check(PackageBuilder.Validate(ap.App).Any(e => e.Contains("package ID")), "script app: a bad package ID is refused");
    ap.App.MacScriptPackageId = "com.contoso.script.tz"; ap.App.Version = "2.1"; ap.App.Publisher = "Contoso IT";
    ap.FolderName = $"{ap.App.AppId}_{Util.SafeId(ap.App.Version)}";
    Check(Throws(() => PackageBuilder.Build(ap)), "script app: build without the .pkg says to build on a Mac");
    var staging = Path.Combine(root, "staging");
    var pkgArgs = PackPilot.Core.Mac.MacScript.StagePackage(ap, staging, ap.ScriptPkgFile);
    var post = File.ReadAllBytes(Path.Combine(staging, "scripts", "postinstall"));
    Check(string.Join(' ', pkgArgs).Contains("--identifier com.contoso.script.tz --version 2.1 --install-location /Library/Application Support/PackPilot/Scripts")
          && post[0] == (byte)'#' && !post.Contains((byte)'\r') && File.Exists(Path.Combine(staging, "root", "com.contoso.script.tz.txt"))
          && (OperatingSystem.IsWindows() || File.GetUnixFileMode(Path.Combine(staging, "scripts", "postinstall")).HasFlag(UnixFileMode.UserExecute)),
          "script app: pkgbuild staging (identifier, version, marker file, executable LF postinstall)");
    Directory.CreateDirectory(ap.PackageDir);
    File.WriteAllBytes(ap.ScriptPkgFile, System.Security.Cryptography.RandomNumberGenerator.GetBytes(5000));   // stands in for pkgbuild's output
    PackageBuilder.Build(ap);
    var apBody = IntuneUploader.BuildAppBody(ap);
    Check(ap.Package!.Verified && IntuneUploader.ReadPackage(ap.PackageFile).UnencryptedSize == 5000 && File.Exists(ap.ScriptPkgFile),
          "script app: the .pkg is encrypted for Intune and kept");
    Check(apBody["@odata.type"]!.GetValue<string>() == "#microsoft.graph.macOSPkgApp" && apBody["fileName"]!.GetValue<string>() == "set-timezone.pkg"
          && apBody["primaryBundleId"]!.GetValue<string>() == "com.contoso.script.tz" && apBody["includedApps"]![0]!["bundleVersion"]!.GetValue<string>() == "2.1"
          && apBody["publisher"]!.GetValue<string>() == "Contoso IT" && apBody["minimumSupportedOperatingSystem"]!["v12_0"]!.GetValue<bool>(),
          "script app: macOSPkgApp body detects the package receipt");
    var apGuide = File.ReadAllText(Path.Combine(ap.DeployDir, "DEPLOYMENT.md"));
    Check(apGuide.Contains("Available") && apGuide.Contains("pkgutil --forget com.contoso.script.tz") && apGuide.Contains("macOS app (PKG)")
          && File.ReadAllText(ap.ReportPath).Contains("package receipt com.contoso.script.tz 2.1"), "script app: guide and report");
    Check(IntuneUploader.AppType(ap.App) == "macOSPkgApp" && IntuneUploader.AppTypeLabel(ap.App) == "macOS app (PKG)", "script app: uploads as macOS app (PKG)");

    Check(Cloud.ById("Public").MacScopes.Last() == "https://graph.microsoft.com/DeviceManagementConfiguration.ReadWrite.All", "script: Mac sign-in asks for the configuration permission");
}

static bool Throws(Action a) { try { a(); return false; } catch { return true; } }


// Real Windows installers read with the cross-platform readers (the path the Mac app takes).
static void WindowsReadersTest(string dir, string root, Action<bool, string> Check)
{
    foreach (var f in Directory.GetFiles(dir).Where(f => f.EndsWith(".msi") || f.EndsWith(".exe")).OrderBy(f => f))
    {
        var a = InstallerAnalyzer.Analyze(f);
        Console.WriteLine($"      {Path.GetFileName(f)}: {a.EngineLabel} | '{a.Name}' {a.Version} | {a.Publisher} | {a.Architecture} | code {a.ProductCode}");
        Console.WriteLine($"        signature: {a.Signature}");
        var icon = f.EndsWith(".msi") ? InstallerAnalyzer.ReadMsiIcon(f) : InstallerAnalyzer.ReadExeIcon(f);
        Console.WriteLine($"        icon: {(icon == null ? "none" : $"{icon.Length} bytes")}");
        Check(a.Name.Length > 0 && a.Version != "1.0.0" && a.Publisher != "Unknown publisher", $"windows reader: {Path.GetFileName(f)} name, version, publisher");
        if (a.Kind == InstallerKind.Msi) Check(a.ProductCode.StartsWith("{") && a.Architecture is "x64" or "x86" or "arm64", $"windows reader: {Path.GetFileName(f)} product code and platform");
        var p = new Project { App = a, OutputRoot = Path.Combine(root, "win-" + Path.GetFileNameWithoutExtension(f)) };
        PackageBuilder.Build(p);
        Check(p.Package!.Verified && File.Exists(Path.Combine(p.DeployDir, "Deploy-ToIntune.ps1")), $"windows reader: {Path.GetFileName(f)} builds a verified .intunewin off Windows");
        // A signed file with one byte changed must fail the hash check.
        if (a.Signature.StartsWith("Valid") || a.Signature.Contains("signature is intact"))
        {
            var bad = Path.Combine(root, "tampered-" + Path.GetFileName(f));
            var bytes = File.ReadAllBytes(f);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(bad, bytes);
            var sig = PackPilot.Core.Windows.Authenticode.Check(bad);
            Check(sig.StartsWith("HashMismatch"), $"windows reader: tampered {Path.GetFileName(f)} reported as {sig.Split(':')[0]}");
        }
    }
}


// Real GitHub Windows runner (costs Actions minutes): PACKPILOT_WIN_RUNNER_REPO=owner/name, PACKPILOT_WIN_RUNNER_TOKEN,
// PACKPILOT_WIN_RUNNER_FILES=a.msi;b.exe, optional PACKPILOT_WIN_RUNNER_IMAGE.
static async Task RealWindowsRunnerTest(string repo, string file, string root, Action<bool, string> Check)
{
    var app = InstallerAnalyzer.Analyze(file);
    var proj = new Project { App = app, OutputRoot = Path.Combine(root, "winrunner-" + Path.GetFileNameWithoutExtension(file)) };
    PackageBuilder.Build(proj);
    var image = Environment.GetEnvironmentVariable("PACKPILOT_WIN_RUNNER_IMAGE") is { Length: > 0 } i ? i : PackPilot.Core.Windows.WindowsRunner.DefaultRunner;
    var runner = new PackPilot.Core.Windows.WindowsRunner(repo, Environment.GetEnvironmentVariable("PACKPILOT_WIN_RUNNER_TOKEN") ?? "");
    var r = await runner.RunAsync(proj, image, l => Console.WriteLine("      [win] " + l), CancellationToken.None);
    foreach (var s in r.Steps) Console.WriteLine($"      {(s.Ok ? "ok  " : "FAIL")} {s.Step}: {s.Detail.Split('\n')[0]}");
    if (r.Learned != null) Console.WriteLine($"      learned: '{r.Learned.DisplayName}' {r.Learned.DisplayVersion} code {r.Learned.ProductCode} file {r.Learned.DetectFile}");
    Check(r.Verdict.StartsWith("PASS"), $"real windows runner {Path.GetFileName(file)}: {r.Verdict} on {r.Where}");
}


// The GitHub Windows runner round trip against a fake GitHub API, with a 7-Zip-like PowerShell app.
static async Task WindowsRunnerFakeTest(string root, Action<bool, string> Check)
{
    var dir = Path.Combine(root, "winrunner-src");
    Directory.CreateDirectory(dir);
    var script = Path.Combine(dir, "Install-Contoso.ps1");
    File.WriteAllText(script, "Write-Output 'installed'\n");
    var proj = new Project { App = InstallerAnalyzer.Analyze(script), OutputRoot = Path.Combine(root, "winrunner-out") };
    PackageBuilder.Build(proj);

    int port = Random.Shared.Next(40001, 60000);
    var prefix = $"http://localhost:{port}/";
    using var listener = new System.Net.HttpListener();
    listener.Prefixes.Add(prefix);
    listener.Start();
    JsonNode? dispatch = null;
    var kitEntries = new List<string>();
    bool released = false, blobGotToken = false, putWorkflow = false;
    int dispatchCalls = 0, runPolls = 0;
    var server = Task.Run(async () =>
    {
        while (listener.IsListening)
        {
            System.Net.HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync(); } catch { break; }
            var req = ctx.Request; var path = req.Url!.AbsolutePath; var m = req.HttpMethod;
            string body = "";
            if (path.Contains("/assets"))
            {
                using var ms = new MemoryStream(); await req.InputStream.CopyToAsync(ms);
                using var kit = new ZipArchive(new MemoryStream(ms.ToArray()));
                kitEntries.AddRange(kit.Entries.Select(e => e.FullName.Replace('\\', '/')));
            }
            else body = await new StreamReader(req.InputStream).ReadToEndAsync();
            string reply = "{}"; int code = 200;
            var testId = dispatch?["inputs"]?["test_id"]?.GetValue<string>() ?? "";
            if (m == "GET" && path == "/repos/me/wintest") reply = """{"private":true,"default_branch":"main"}""";
            else if (m == "GET" && path.Contains("/contents/")) { code = 404; reply = """{"message":"Not Found"}"""; }
            else if (m == "PUT" && path.EndsWith("/contents/.github/workflows/packpilot-windows-test.yml")) { putWorkflow = true; code = 201; }
            else if (m == "POST" && path == "/repos/me/wintest/releases") { reply = """{"id":7}"""; code = 201; }
            else if (m == "POST" && path == "/up/repos/me/wintest/releases/7/assets") { reply = """{"id":99}"""; code = 201; }
            else if (m == "POST" && path.EndsWith("/dispatches"))
            {
                // The first call fails like a freshly added workflow does.
                if (++dispatchCalls == 1) { code = 404; reply = """{"message":"Not Found"}"""; }
                else { dispatch = JsonNode.Parse(body); code = 204; reply = ""; }
            }
            else if (m == "GET" && path.EndsWith("/workflows/packpilot-windows-test.yml/runs"))
                reply = $$"""{"workflow_runs":[{"id":55,"display_title":"PackPilot Windows test {{testId}}","html_url":"https://github.example/run/55"}]}""";
            else if (m == "GET" && path == "/repos/me/wintest/actions/runs/55")
                reply = ++runPolls < 2 ? """{"status":"in_progress"}""" : """{"status":"completed","conclusion":"success"}""";
            else if (m == "GET" && path == "/repos/me/wintest/actions/runs/55/artifacts")
                reply = $$"""{"artifacts":[{"name":"packpilot-windows-test-{{testId}}","archive_download_url":"{{prefix}}dl/art"}]}""";
            else if (m == "GET" && path == "/dl/art") { code = 302; ctx.Response.RedirectLocation = prefix + "blob/art"; reply = ""; }
            else if (m == "GET" && path == "/blob/art")
            {
                blobGotToken = req.Headers["Authorization"] != null;
                using var ms = new MemoryStream();
                using (var z = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    // PowerShell's ConvertTo-Json output, with a BOM, as Set-Content -Encoding UTF8 writes it.
                    using (var w = new StreamWriter(z.CreateEntry($"{testId}/result.json").Open(), new System.Text.UTF8Encoding(true)))
                        w.Write($$"""{"runId":"{{testId}}","app":"Contoso 1.0","verdict":"PASS","where":"","steps":[{"step":"Install","ok":true,"detail":"exit code 0"},{"step":"Detect after install","ok":true,"detail":"detected"}],"learned":{"displayName":"Contoso Notes","displayVersion":"1.2.0"},"installExitCode":0}""");
                    using (var w = new StreamWriter(z.CreateEntry($"{testId}/progress.log").Open())) w.Write("done");
                }
                var zb = ms.ToArray();
                ctx.Response.ContentType = "application/zip";
                await ctx.Response.OutputStream.WriteAsync(zb);
                ctx.Response.Close();
                continue;
            }
            else if (m == "DELETE" && path == "/repos/me/wintest/releases/7") { released = true; code = 204; reply = ""; }
            else { code = 404; reply = $$"""{"message":"unexpected {{m}} {{path}}"}"""; }
            ctx.Response.StatusCode = code;
            var bytes = System.Text.Encoding.UTF8.GetBytes(reply);
            if (bytes.Length > 0) await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
    });
    var runner = new PackPilot.Core.Windows.WindowsRunner("me/wintest", "tok", prefix.TrimEnd('/'), prefix + "up") { PollInterval = TimeSpan.FromMilliseconds(50) };
    var r = await runner.RunAsync(proj, "windows-2025", _ => { }, CancellationToken.None);
    listener.Stop();
    Check(putWorkflow, "windows runner: workflow added to the repo");
    Check(kitEntries.Any(e => e.StartsWith("Package/") && e.EndsWith(".intunewin")) && kitEntries.Contains("Test/Test-InSandbox.ps1") && kitEntries.Contains("Test/test-config.json"),
          "windows runner: kit has the .intunewin and the Sandbox test script");
    Check(dispatchCalls == 2 && dispatch?["inputs"]?["asset_id"]?.GetValue<string>() == "99", "windows runner: dispatch retried after 404, with the asset");
    Check(r.Verdict == "PASS" && r.Where == "GitHub windows-2025 runner" && r.Learned?.DisplayName == "Contoso Notes" && File.Exists(Path.Combine(r.ResultsFolder, "progress.log")),
          $"windows runner: results read, learned values kept ({r.Verdict})");
    Check(!blobGotToken && released, "windows runner: token not sent to artifact storage; draft release deleted");
}
