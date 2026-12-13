using System.Diagnostics;
using System.Runtime.Versioning;

namespace PassDpi.Core.Unix;

/// <summary>
/// Runs a system tool by its fixed name. The tool is looked up only in the root-owned system folders (never PATH,
/// never the current folder), and arguments go through ArgumentList, so nothing is parsed by a shell.
/// </summary>
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macos")]
public static class Exec
{
    private static readonly string[] SystemDirs = { "/usr/sbin", "/usr/bin", "/sbin", "/bin" };

    public sealed record Result(int Code, string Out, string Err)
    {
        public bool Ok => Code == 0;
    }

    /// <summary>Full path of a system tool, or null if it isn't installed.</summary>
    public static string? Find(string tool)
    {
        foreach (var dir in SystemDirs)
        {
            var p = Path.Combine(dir, tool);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static Result Run(string tool, IEnumerable<string> args, string? stdin = null, int timeoutMs = 15000)
    {
        var exe = Find(tool) ?? throw new FileNotFoundException($"{tool} is not installed.");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            WorkingDirectory = "/",
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Same output on every system language, so it can be parsed.
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["SYSTEMD_PAGER"] = "";
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {tool}.");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (stdin != null)
        {
            p.StandardInput.Write(stdin);
            p.StandardInput.Close();
        }
        if (!p.WaitForExit(timeoutMs))
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{tool} did not finish in {timeoutMs / 1000} s.");
        }
        p.WaitForExit();
        return new Result(p.ExitCode, stdout.Result, stderr.Result);
    }

    /// <summary>Like <see cref="Run"/> but never throws; null if the tool is missing or failed to run.</summary>
    public static Result? TryRun(string tool, IEnumerable<string> args, string? stdin = null, int timeoutMs = 15000)
    {
        try { return Run(tool, args, stdin, timeoutMs); }
        catch (Exception) { return null; }
    }
}
