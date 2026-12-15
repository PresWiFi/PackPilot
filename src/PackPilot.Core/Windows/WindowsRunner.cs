using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PackPilot.Core.Windows;

public class GitHubException(string message, HttpStatusCode status) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// Tests a Win32 app package on a GitHub Actions Windows runner, for when there's no Windows Sandbox (PackPilot for Mac):
///   1. makes sure the repo has PackPilot's workflow (Contents API),
///   2. stages the same test kit Windows Sandbox gets (the .intunewin, Test-InSandbox.ps1, Detect.ps1) and uploads it
///      as an asset of a draft release,
///   3. starts the workflow and waits for it,
///   4. downloads the results into the project, and deletes the draft release.
/// The token needs, for that one repo: Contents, Actions and Workflows (read and write).
/// </summary>
public class WindowsRunner
{
    public const string WorkflowFile = "packpilot-windows-test.yml";
    public const string WorkflowPath = ".github/workflows/" + WorkflowFile;
    public const string DefaultRunner = "windows-2025";
    public static readonly string[] Runners = { "windows-2025", "windows-2022", "windows-11-arm" };

    static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(60) };
    readonly string _api, _uploads, _repo, _token;

    /// <summary>Poll interval; the self-checks shorten it.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <param name="repo">"owner/name"</param>
    public WindowsRunner(string repo, string token, string apiBase = "https://api.github.com", string uploadsBase = "https://uploads.github.com")
    {
        _repo = repo.Trim().Trim('/');
        if (_repo.Count(c => c == '/') != 1) throw new ArgumentException("Enter the repository as owner/name.");
        _token = token.Trim();
        _api = apiBase.TrimEnd('/');
        _uploads = uploadsBase.TrimEnd('/');
    }

    public static string Workflow()
    {
        var asm = typeof(WindowsRunner).Assembly;
        var res = asm.GetManifestResourceNames().First(n => n.EndsWith(WorkflowFile, StringComparison.Ordinal));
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
    /// <summary>Checks the repo and writes the workflow if it's missing or out of date. Returns notes for the user.</summary>
    public async Task<(string Branch, List<string> Notes)> EnsureSetupAsync(Action<string> log, CancellationToken ct)
    {
        var notes = new List<string>();
        var repo = await CallAsync(HttpMethod.Get, $"repos/{_repo}", null, ct);
        if (repo?["private"]?.GetValue<bool>() != true)
            notes.Add($"{_repo} is public: anyone can read the test logs and results. Use a private repository for work packages.");
        var branch = repo?["default_branch"]?.GetValue<string>() ?? "main";
        var want = Workflow();
        string? sha = null, have = null;
        try
        {
            var cur = await CallAsync(HttpMethod.Get, $"repos/{_repo}/contents/{WorkflowPath}?ref={branch}", null, ct);
            sha = cur?["sha"]?.GetValue<string>();
            have = Encoding.UTF8.GetString(Convert.FromBase64String((cur?["content"]?.GetValue<string>() ?? "").Replace("\n", "")));
        }
        catch (GitHubException ex) when (ex.Status == HttpStatusCode.NotFound) { }
        if (have != want)
        {
            log(sha == null ? $"Adding {WorkflowPath} to {_repo}..." : $"Updating {WorkflowPath} in {_repo}...");
            var put = new JsonObject
            {
                ["message"] = $"PackPilot: {(sha == null ? "add" : "update")} {WorkflowFile}",
                ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(want)),
                ["branch"] = branch,
            };
            if (sha != null) put["sha"] = sha;
            await CallAsync(HttpMethod.Put, $"repos/{_repo}/contents/{WorkflowPath}", put, ct);
        }
        return (branch, notes);
    }

    // ── Test ──────────────────────────────────────────────────────────────────
    public async Task<SandboxResult> RunAsync(Project p, string runnerImage, Action<string> log, CancellationToken ct)
    {
        var a = p.App;
        if (a.ForMac) throw new InvalidOperationException("Only Windows apps are tested on a Windows runner.");
        if (p.Package == null || !File.Exists(p.PackageFile)) throw new InvalidOperationException("Build the package first.");
        var testId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var where = $"GitHub {runnerImage} runner";
        var resultsDir = Path.Combine(p.SandboxDir, "GitHubRunner", testId);
        Directory.CreateDirectory(resultsDir);

        var (branch, notes) = await EnsureSetupAsync(log, ct);
        foreach (var n in notes) log("Note: " + n);

        // The same kit Windows Sandbox gets, zipped.
        var stage = Directory.CreateTempSubdirectory("packpilot-kit-").FullName;
        var kitZip = Path.Combine(Path.GetTempPath(), $"packpilot-test-{testId}.zip");
        try
        {
            Sandbox.WriteKit(p, stage, testId, where);
            ZipFile.CreateFromDirectory(stage, kitZip);
        }
        finally { try { Directory.Delete(stage, true); } catch { } }

        log("Creating a draft release to carry the package...");
        var release = await CallAsync(HttpMethod.Post, $"repos/{_repo}/releases", new JsonObject
        {
            ["tag_name"] = $"packpilot-test-{testId}",
            ["name"] = $"PackPilot Windows test {testId} (deleted after the test)",
            ["draft"] = true,
        }, ct);
        var releaseId = release!["id"]!.GetValue<long>();
        try
        {
            log($"Uploading the package and test script ({Util.FormatSize(new FileInfo(kitZip).Length)})...");
            long assetId;
            await using (var fs = File.OpenRead(kitZip))
            {
                var content = new StreamContent(fs, 1 << 20);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
                var asset = await CallAsync(HttpMethod.Post,
                    $"{_uploads}/repos/{_repo}/releases/{releaseId}/assets?name={Uri.EscapeDataString(Path.GetFileName(kitZip))}", null, ct, content);
                assetId = asset!["id"]!.GetValue<long>();
            }

            int timeout = Math.Clamp(a.SandboxTimeoutMinutes, 5, 240) * 2 + 20;
            var started = DateTime.UtcNow.AddMinutes(-1);
            log($"Starting the test on {runnerImage}...");
            var dispatch = new JsonObject
            {
                ["ref"] = branch,
                ["inputs"] = new JsonObject
                {
                    ["test_id"] = testId,
                    ["asset_id"] = assetId.ToString(),
                    ["runner"] = runnerImage,
                    ["timeout_minutes"] = timeout.ToString(),
                },
            };
            // A workflow file that was just added takes GitHub a few seconds to register (404 until then).
            for (int attempt = 1; ; attempt++)
            {
                try { await CallAsync(HttpMethod.Post, $"repos/{_repo}/actions/workflows/{WorkflowFile}/dispatches", dispatch.DeepClone(), ct); break; }
                catch (GitHubException ex) when (ex.Status == HttpStatusCode.NotFound && attempt < 12) { await Task.Delay(PollInterval < TimeSpan.FromSeconds(5) ? PollInterval : TimeSpan.FromSeconds(5), ct); }
            }

            // Find the run (its name carries the test ID) and wait for it.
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
            var until = DateTime.UtcNow.AddMinutes(timeout + 30);
            while (true)
            {
                run = await CallAsync(HttpMethod.Get, $"repos/{_repo}/actions/runs/{runId}", null, ct);
                var s = run?["status"]?.GetValue<string>() ?? "";
                if (s != status) { status = s; log($"Runner: {s.Replace('_', ' ')}."); }
                if (s == "completed") { conclusion = run?["conclusion"]?.GetValue<string>() ?? ""; break; }
                if (DateTime.UtcNow > until) throw new TimeoutException($"The test did not finish in time: {runUrl}");
                await Task.Delay(PollInterval, ct);
            }

            // Results: the artifact holds Results\<test id>\result.json, progress.log and the logs.
            var arts = await CallAsync(HttpMethod.Get, $"repos/{_repo}/actions/runs/{runId}/artifacts", null, ct);
            var art = arts?["artifacts"]?.AsArray().FirstOrDefault(x => x?["name"]?.GetValue<string>() == $"packpilot-windows-test-{testId}");
            if (art != null)
            {
                log("Downloading the results...");
                var zip = await DownloadAsync(art["archive_download_url"]!.GetValue<string>(), ct);
                using var z = new ZipArchive(new MemoryStream(zip));
                var root = Path.GetFullPath(resultsDir) + Path.DirectorySeparatorChar;
                foreach (var e in z.Entries.Where(e => e.Name.Length > 0))
                {
                    var rel = e.FullName.Replace('\\', '/');
                    if (rel.StartsWith(testId + "/")) rel = rel[(testId.Length + 1)..];
                    var dest = Path.GetFullPath(Path.Combine(resultsDir, rel));
                    if (!dest.StartsWith(root, StringComparison.Ordinal)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    e.ExtractToFile(dest, true);
                }
            }
            SandboxResult result;
            var resultFile = Path.Combine(resultsDir, "result.json");
            if (File.Exists(resultFile))
                result = JsonSerializer.Deserialize<SandboxResult>(File.ReadAllText(resultFile).TrimStart('﻿'), Project.JsonOpts) ?? new SandboxResult();
            else
            {
                result = new SandboxResult { Verdict = "ERROR", RunAt = DateTime.Now.ToString("s") };
                result.Steps.Add(new SandboxStep { Step = "Runner", Ok = false, Detail = $"The workflow ended {conclusion} without results. Logs: {runUrl}" });
            }
            result.RunId = testId;
            result.Where = where;
            result.ResultsFolder = resultsDir;
            result.PackageSha256 = p.Package.PackageSha256;
            if (result.App.Length == 0) result.App = $"{a.Name} {a.Version}";
            result.Steps.Add(new SandboxStep { Step = "Run on GitHub", Ok = conclusion == "success", Detail = runUrl });
            File.WriteAllText(Path.Combine(resultsDir, "packpilot-result.json"), JsonSerializer.Serialize(result, Project.JsonOpts));
            return result;
        }
        finally
        {
            try { File.Delete(kitZip); } catch { }
            try
            {
                await CallAsync(HttpMethod.Delete, $"repos/{_repo}/releases/{releaseId}", null, CancellationToken.None);
                log("Deleted the draft release and its copy of the package.");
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
