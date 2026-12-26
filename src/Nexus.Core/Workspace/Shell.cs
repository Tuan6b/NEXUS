using System.Diagnostics;

namespace Nexus.Core.Workspace;

public static class Shell
{
    public static async Task<(int Exit, string Out, string Err)> RunAsync(
        string file, IEnumerable<string> args, string workDir, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = file, WorkingDirectory = workDir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env ?? new Dictionary<string, string>()) psi.Environment[k] = v;
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"'{file}' did not start");
        Adapters.ChildProcessTracker.Track(p);
        using var kill = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { } });
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await o, await e);
    }

    // A user-written command line or script, run by the platform's shell.
    public static async Task<(int Exit, string Out, string Err)> ScriptAsync(string script, string workDir, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null)
    {
        if (!OperatingSystem.IsWindows()) return await RunAsync("/bin/sh", ["-e", "-c", script], workDir, ct, env);
        // cmd /c takes one line, and quoting a script through it is unreliable: run it from a file.
        // `call` keeps going after mvn.cmd/npm.cmd; without it cmd stops at the first shim.
        var file = Path.Combine(Path.GetTempPath(), $"nexus-{Guid.NewGuid():N}.cmd");
        var lines = script.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        await File.WriteAllLinesAsync(file, lines.Select(l => $"call {l} || exit /b 1").Prepend("@chcp 65001 >nul").Prepend("@echo off"), ct);
        try { return await RunAsync("cmd.exe", ["/d", "/c", file], workDir, ct, env); }
        finally { File.Delete(file); }
    }
}
