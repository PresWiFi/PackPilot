using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PackPilot.Core.Mac;

public class GitHubException(string message, HttpStatusCode status) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// Tests a macOS .pkg/.dmg on a GitHub Actions macOS runner, from Windows:
///   1. makes sure the repo has PackPilot's workflow and test script (Contents API),
///   2. uploads the file as an asset of a draft release,
///   3. starts the workflow and waits for it,
///   4. downloads the result artifact into the project, and deletes the draft release.
/// The token needs, for that one repo: Contents (read/write), Actions (read/write), Workflows (read/write), Metadata (read).
/// </summary>
public class MacRunner
{
    public const string WorkflowFile = "packpilot-mac-test.yml";
    public const string WorkflowPath = ".github/workflows/" + WorkflowFile;
    public const string ScriptPath = ".github/packpilot/test_mac_package.py";
    public const string DefaultRunner = "macos-15";

    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(60) };
    readonly string _api, _uploads, _repo, _token;

    /// <summary>Poll interval; the self-checks shorten it.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <param name="repo">"owner/name"</param>
    public MacRunner(string repo, string token, string apiBase = "https://api.github.com", string uploadsBase = "https://uploads.github.com")
    {
        _repo = repo.Trim().Trim('/');
        if (_repo.Count(c => c == '/') != 1) throw new ArgumentException("Enter the repository as owner/name.");
        _token = token.Trim();
        _api = apiBase.TrimEnd('/');
        _uploads = uploadsBase.TrimEnd('/');
    }

    public static string Resource(string name)
    {
        var asm = typeof(MacRunner).Assembly;
        var res = asm.GetManifestResourceNames().First(n => n.EndsWith(name, StringComparison.Ordinal));
        using var s = asm.GetManifestResourceStream(res)!;
        return new StreamReader(s).ReadToEnd().Replace("\r\n", "\n");
    }

    // ── HTTP ──────────────────────────────────────────────────────────────────
    async Task<JsonNode?> CallAsync(HttpMethod method, string url, JsonNode? body, CancellationToken ct, HttpContent? content = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, url.StartsWith("http") ? url : $"{_api}/{url.TrimStart('/')}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            req.Headers.UserAgent.ParseAdd("PackPilot");
            if (content != null) req.Content = content;
            else if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var res = await Http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode) return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
            if (((int)res.StatusCode >= 500 || res.StatusCode == (HttpStatusCode)429) && attempt < 4 && content == null)
            {
                await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
                continue;
            }
            string msg = text;
            try { msg = JsonNode.Parse(text)?["message"]?.GetValue<string>() ?? text; } catch { }
            var hint = res.StatusCode switch
            {
                HttpStatusCode.Unauthorized => " The token is wrong or expired.",
                HttpStatusCode.Forbidden or HttpStatusCode.NotFound =>
                    $" Check that the token can access {_repo} with Contents, Actions and Workflows set to read and write.",
                _ => "",
            };
            throw new GitHubException($"GitHub {method} {url.Split('?')[0]} failed ({(int)res.StatusCode}): {msg}.{hint}", res.StatusCode);
        }
    }

    // ── Setup ─────────────────────────────────────────────────────────────────
    /// <summary>Checks the repo and writes the workflow and script if they're missing or out of date. Returns warnings.</summary>
    public async Task<List<string>> EnsureSetupAsync(Action<string> log, CancellationToken ct)
    {
        var notes = new List<string>();
        var repo = await CallAsync(HttpMethod.Get, $"repos/{_repo}", null, ct);
        if (repo?["private"]?.GetValue<bool>() != true)
            notes.Add($"{_repo} is public: anyone can read the test logs. Use a private repo for work packages.");
        var branch = repo?["default_branch"]?.GetValue<string>() ?? "main";
        foreach (var (path, name) in new[] { (WorkflowPath, WorkflowFile), (ScriptPath, "test_mac_package.py") })
        {
            var want = Resource(name);
            string? sha = null, have = null;
            try
            {
                var cur = await CallAsync(HttpMethod.Get, $"repos/{_repo}/contents/{path}?ref={branch}", null, ct);
                sha = cur?["sha"]?.GetValue<string>();
                have = Encoding.UTF8.GetString(Convert.FromBase64String((cur?["content"]?.GetValue<string>() ?? "").Replace("\n", "")));
            }
            catch (GitHubException ex) when (ex.Status == HttpStatusCode.NotFound) { }
            if (have == want) continue;
            log(sha == null ? $"Adding {path} to {_repo}..." : $"Updating {path} in {_repo}...");
            var put = new JsonObject
            {
                ["message"] = $"PackPilot: {(sha == null ? "add" : "update")} {Path.GetFileName(path)}",
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(want)),
                ["branch"] = branch,
            };
            if (sha != null) put["sha"] = sha;
            await CallAsync(HttpMethod.Put, $"repos/{_repo}/contents/{path}", put, ct);
        }
        return notes;
    }

    // ── Test ──────────────────────────────────────────────────────────────────
    public async Task<SandboxResult> RunAsync(Project p, string runnerImage, Action<string> log, CancellationToken ct)
    {
        var a = p.App;
        if (!a.IsMac) throw new InvalidOperationException("Only macOS packages are tested on a Mac runner.");
        var testId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var resultsDir = Path.Combine(p.SandboxDir, "MacRunner", testId);
        Directory.CreateDirectory(resultsDir);

        var notes = await EnsureSetupAsync(log, ct);
        foreach (var n in notes) log("Note: " + n);

        // 1. Draft release with the file.
        log("Creating a draft release to carry the file...");
        var release = await CallAsync(HttpMethod.Post, $"repos/{_repo}/releases", new JsonObject
        {
            ["tag_name"] = $"packpilot-test-{testId}",
            ["name"] = $"PackPilot Mac test {testId} (deleted after the test)",
            ["draft"] = true,
        }, ct);
        var releaseId = release!["id"]!.GetValue<long>();
        try
        {
            log($"Uploading {a.SetupFileName} ({Util.FormatSize(a.SourceSize)})...");
            await using var fs = File.OpenRead(a.SourcePath);
            var content = new StreamContent(fs, 1 << 20);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            var asset = await CallAsync(HttpMethod.Post,
                $"{_uploads}/repos/{_repo}/releases/{releaseId}/assets?name={Uri.EscapeDataString(a.SetupFileName)}", null, ct, content);
            var assetId = asset!["id"]!.GetValue<long>();

            // 2. Start the workflow.
            var expected = new JsonObject
            {
                ["kind"] = a.Kind == InstallerKind.MacPkg ? "pkg" : "dmg",
                ["apps"] = new JsonArray(a.MacApps.Select(b => (JsonNode)new JsonObject { ["id"] = b.Id, ["version"] = b.Version, ["path"] = b.Path }).ToArray()),
                ["ignoreVersion"] = a.MacIgnoreVersion,
                ["minimumOs"] = a.MacMinimumOs,
            };
            var repo = await CallAsync(HttpMethod.Get, $"repos/{_repo}", null, ct);
            var branch = repo?["default_branch"]?.GetValue<string>() ?? "main";
            var started = DateTime.UtcNow.AddMinutes(-1);
            log($"Starting the test on {runnerImage}...");
            await CallAsync(HttpMethod.Post, $"repos/{_repo}/actions/workflows/{WorkflowFile}/dispatches", new JsonObject
            {
                ["ref"] = branch,
                ["inputs"] = new JsonObject
                {
                    ["test_id"] = testId,
                    ["asset_id"] = assetId.ToString(),
                    ["file_name"] = a.SetupFileName,
                    ["expected"] = expected.ToJsonString(),
                    ["runner"] = runnerImage,
                },
            }, ct);

            // 3. Find the run (its name carries the test ID) and wait for it.
            JsonNode? run = null;
            for (int i = 0; i < 40 && run == null; i++)
            {
                await Task.Delay(i == 0 ? TimeSpan.FromSeconds(3) : PollInterval, ct);
                var runs = await CallAsync(HttpMethod.Get,
                    $"repos/{_repo}/actions/workflows/{WorkflowFile}/runs?event=workflow_dispatch&per_page=30&created=>={started:yyyy-MM-ddTHH:mm:ssZ}", null, ct);
                run = runs?["workflow_runs"]?.AsArray().FirstOrDefault(r => (r?["display_title"]?.GetValue<string>() ?? "").Contains(testId));
            }
            if (run == null) throw new TimeoutException("The workflow run did not appear on GitHub. Check the repository's Actions tab.");
            var runId = run["id"]!.GetValue<long>();
            var runUrl = run["html_url"]?.GetValue<string>() ?? "";
            log($"Test running: {runUrl}");
            string status = "", conclusion = "";
            var until = DateTime.UtcNow.AddMinutes(60);
            while (true)
            {
                run = await CallAsync(HttpMethod.Get, $"repos/{_repo}/actions/runs/{runId}", null, ct);
                var s = run?["status"]?.GetValue<string>() ?? "";
                if (s != status) { status = s; log($"Runner: {s.Replace('_', ' ')}."); }
                if (s == "completed") { conclusion = run?["conclusion"]?.GetValue<string>() ?? ""; break; }
                if (DateTime.UtcNow > until) throw new TimeoutException($"The test did not finish within an hour: {runUrl}");
                await Task.Delay(PollInterval, ct);
            }

            // 4. Results.
            var result = new SandboxResult { RunId = testId, App = $"{a.Name} {a.Version}", ResultsFolder = resultsDir, PackageSha256 = p.Package?.PackageSha256 ?? "" };
            var arts = await CallAsync(HttpMethod.Get, $"repos/{_repo}/actions/runs/{runId}/artifacts", null, ct);
            var art = arts?["artifacts"]?.AsArray().FirstOrDefault(x => x?["name"]?.GetValue<string>() == $"packpilot-mac-test-{testId}");
            if (art != null)
            {
                log("Downloading the results...");
                var zip = await DownloadAsync(art["archive_download_url"]!.GetValue<string>(), ct);
                using (var z = new ZipArchive(new MemoryStream(zip)))
                    foreach (var e in z.Entries.Where(e => e.Name.Length > 0))
                    {
                        var dest = Path.GetFullPath(Path.Combine(resultsDir, e.FullName));
                        if (!dest.StartsWith(Path.GetFullPath(resultsDir), StringComparison.OrdinalIgnoreCase)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                        e.ExtractToFile(dest, true);
                    }
            }
            var resultFile = Path.Combine(resultsDir, "result.json");
            if (File.Exists(resultFile))
            {
                var r = JsonSerializer.Deserialize<SandboxResult>(File.ReadAllText(resultFile), Project.JsonOpts)!;
                result.Verdict = r.Verdict; result.Where = r.Where; result.RunAt = r.RunAt; result.Steps = r.Steps; result.InstallOutput = r.InstallOutput;
            }
            else
            {
                result.Verdict = "ERROR";
                result.Where = $"GitHub {runnerImage} runner";
                result.RunAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                result.Steps.Add(new SandboxStep { Step = "Runner", Ok = false, Detail = $"The workflow ended {conclusion} without results. Logs: {runUrl}" });
            }
            result.Steps.Add(new SandboxStep { Step = "Run on GitHub", Ok = conclusion == "success", Detail = runUrl });
            File.WriteAllText(resultFile, JsonSerializer.Serialize(result, Project.JsonOpts));
            return result;
        }
        finally
        {
            try
            {
                await CallAsync(HttpMethod.Delete, $"repos/{_repo}/releases/{releaseId}", null, CancellationToken.None);
                log("Deleted the draft release and its copy of the file.");
            }
            catch (Exception ex) { log($"Could not delete the draft release {releaseId} in {_repo}: {ex.Message}. Delete it on GitHub."); }
        }
    }

    /// <summary>Artifact downloads redirect to storage that must not get the GitHub token.</summary>
    async Task<byte[]> DownloadAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        req.Headers.UserAgent.ParseAdd("PackPilot");
        using var res = await Http.SendAsync(req, ct);
        if (res.StatusCode is HttpStatusCode.Found or HttpStatusCode.TemporaryRedirect && res.Headers.Location != null)
        {
            using var res2 = await Http.GetAsync(res.Headers.Location, ct);
            res2.EnsureSuccessStatusCode();
            return await res2.Content.ReadAsByteArrayAsync(ct);
        }
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsByteArrayAsync(ct);
    }
}
