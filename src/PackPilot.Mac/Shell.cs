using System.Diagnostics;
using System.Text;

namespace PackPilot.Mac;

/// <summary>Runs macOS command-line tools, as the user or (through the system password prompt) as root.</summary>
public static class Shell
{
    public record Result(int Code, string Output);

    /// <summary>Runs a program and returns its exit code and combined output. Each output line also goes to <paramref name="line"/>.</summary>
    public static async Task<Result> RunAsync(string file, IEnumerable<string> args, Action<string>? line = null,
        CancellationToken ct = default, int timeoutSeconds = 1800)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        var output = new StringBuilder();
        using var p = new Process { StartInfo = psi };
        void Got(string? s)
        {
            if (s == null) return;
            lock (output) output.AppendLine(s);
            line?.Invoke(s);
        }
        p.OutputDataReceived += (_, e) => Got(e.Data);
        p.ErrorDataReceived += (_, e) => Got(e.Data);
        p.Start();
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            if (ct.IsCancellationRequested) throw;
            lock (output) output.AppendLine($"(timed out after {timeoutSeconds} s)");
            return new Result(124, output.ToString().Trim());
        }
        p.WaitForExit();   // flushes the async readers
        lock (output) return new Result(p.ExitCode, output.ToString().Trim());
    }

    /// <summary>Single-quotes a value for /bin/bash.</summary>
    public static string Q(string s) => "'" + s.Replace("'", "'\\''") + "'";

    static string AppleScriptString(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// Runs a bash script as root. macOS shows its own password (or Touch ID) prompt with <paramref name="prompt"/>.
    /// Throws OperationCanceledException when the user cancels the prompt.
    /// </summary>
    public static async Task<Result> RunAsAdminAsync(string script, string prompt, CancellationToken ct = default, int timeoutSeconds = 3600)
    {
        var dir = Directory.CreateTempSubdirectory("packpilot-admin-").FullName;
        try
        {
            var sh = Path.Combine(dir, "run.sh");
            var log = Path.Combine(dir, "output.log");
            var code = Path.Combine(dir, "exit-code");
            await File.WriteAllTextAsync(sh, "#!/bin/bash\n" + script.Replace("\r\n", "\n") + "\n", ct);
            // The exit code goes to a file: do shell script turns a non-zero exit into an AppleScript error without the code.
            var cmd = $"/bin/bash {Q(sh)} > {Q(log)} 2>&1; echo $? > {Q(code)}";
            var apple = $"do shell script {AppleScriptString(cmd)} with prompt {AppleScriptString(prompt)} with administrator privileges";
            var r = await RunAsync("/usr/bin/osascript", new[] { "-e", apple }, null, ct, timeoutSeconds);
            if (!File.Exists(code))
            {
                if (r.Output.Contains("-128")) throw new OperationCanceledException("Cancelled at the password prompt.");
                throw new InvalidOperationException("Could not get administrator rights: " + r.Output);
            }
            var output = File.Exists(log) ? (await File.ReadAllTextAsync(log, ct)).Trim() : "";
            return new Result(int.TryParse((await File.ReadAllTextAsync(code, ct)).Trim(), out var c) ? c : 1, output);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>Opens a file, folder or URL the way Finder would.</summary>
    public static void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList = { target }, UseShellExecute = false }); } catch { }
    }

    /// <summary>Shows a file selected in Finder.</summary>
    public static void Reveal(string path)
    {
        try { Process.Start(new ProcessStartInfo("/usr/bin/open") { ArgumentList = { "-R", path }, UseShellExecute = false }); } catch { }
    }

    public static bool IsMac => OperatingSystem.IsMacOS();
}
