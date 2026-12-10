using System.Diagnostics;

namespace Nexus.Core.Quality;

// FR-19/FR-20: report_done must trigger compile + test in the worktree, and a task only
// passes when both are green — "tin compiler + test, không tin lời agent" (§4.8).
// Uses `mvn compile` then `mvn test` (two steps, matching the doc's fail-fast ordering)
// rather than raw `javac`, so classpath resolution for a real multi-module Maven project
// is correct.
public sealed record QualityGateResult(bool Passed, string Log);

public sealed class QualityGate
{
    // (workDir, mvn args) -> (exit code, combined stdout+stderr). Injectable so the gate is
    // offline-testable without a real Maven install — mirrors the processRunner seam already
    // used by ClaudeCliCoordinator.
    public delegate Task<(int ExitCode, string Output)> ProcessRunner(
        string workDir, string[] args, CancellationToken ct);

    private readonly ProcessRunner _runner;

    public QualityGate(ProcessRunner? runner = null) =>
        _runner = runner ?? RunMvnAsync;

    public async Task<QualityGateResult> RunAsync(string worktreePath, CancellationToken ct)
    {
        var (compileExit, compileOut) = await _runner(worktreePath, ["compile"], ct);
        if (compileExit != 0)
            return new QualityGateResult(false, $"mvn compile failed (exit {compileExit}):\n{compileOut}");

        var (testExit, testOut) = await _runner(worktreePath, ["test"], ct);
        if (testExit != 0)
            return new QualityGateResult(false, $"mvn test failed (exit {testExit}):\n{testOut}");

        return new QualityGateResult(true, testOut);
    }

    private static async Task<(int, string)> RunMvnAsync(string workDir, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (OperatingSystem.IsWindows())
        {
            // `mvn` on Windows is a .cmd shim — Process.Start with UseShellExecute=false
            // cannot resolve/execute .cmd/.bat files directly (throws Win32Exception:
            // "cannot find the file specified"), unlike a real .exe. Route through cmd.exe,
            // same as a normal shell invocation would.
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mvn");
        }
        else
        {
            psi.FileName = "mvn";
        }
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start 'mvn' — is Maven installed and in PATH?");
        Adapters.ChildProcessTracker.Track(process);
        using var kill = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        return (process.ExitCode, stdout + stderr);
    }
}
