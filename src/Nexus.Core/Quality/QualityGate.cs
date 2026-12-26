using System.Diagnostics;
using Nexus.Core.Workspace;

namespace Nexus.Core.Quality;

// FR-19/FR-20: report_done must trigger compile + test in the worktree, and a task only
// passes when both are green — "tin compiler + test, không tin lời agent" (§4.8).
// Uses `mvn compile` then `mvn test` (two steps, matching the doc's fail-fast ordering)
// rather than raw `javac`, so classpath resolution for a real multi-module Maven project
// is correct.
public sealed record QualityGateResult(bool Passed, string Log, bool Ran = true);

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
            return new QualityGateResult(false, $"mvn compile failed (exit {compileExit}):\n{KeyLines(compileOut)}");

        var (testExit, testOut) = await _runner(worktreePath, ["test"], ct);
        if (testExit != 0)
            return new QualityGateResult(false, $"mvn test failed (exit {testExit}):\n{KeyLines(testOut)}");

        return new QualityGateResult(true, testOut);
    }

    public static bool IsMaven(string dir) => File.Exists(Path.Combine(dir, "pom.xml"));

    // Any other project: the commands the user gave the session's environment. Never a script that
    // is only found in the project (package.json and the like), because an agent may have written it.
    public static async Task<QualityGateResult> RunCommandsAsync(string worktreePath, WorkEnvironment? env, CancellationToken ct, TimeSpan? limit = null)
    {
        if (!HasCommands(env)) return new(true, "", Ran: false);
        var log = new System.Text.StringBuilder();
        foreach (var (name, script) in new[] { ("Setup", env!.Setup), ("Build", env.Build), ("Test", env.Test) })
        {
            if (string.IsNullOrWhiteSpace(script)) continue;
            // The watchdog leaves a check alone, so a command that never ends has to be stopped here.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(limit ?? TimeSpan.FromMinutes(10));
            try
            {
                var (exit, o, e) = await Shell.ScriptAsync(script, worktreePath, stop.Token, env.Variables);
                var said = (o + e).Trim();
                if (exit != 0) return new(false, $"{name} failed (exit {exit}): {script}\n{(said.Length <= 3000 ? said : "…" + said[^3000..])}");
                log.AppendLine(said);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new(false, $"{name} did not end in time and was stopped: {script}"); }
        }
        return new(true, log.ToString());
    }

    public static bool HasCommands(WorkEnvironment? env) => env is not null && (env.Build + env.Test).Trim().Length > 0;

    // The useful part of a failed build is its [ERROR] lines (file:[line,col] message, failing
    // test + assertion), not Maven's help-link tail — logs and resume hints get truncated, so
    // keep only those. Full output is returned when nothing matched.
    internal static string KeyLines(string output)
    {
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r'))
            .Where(l => (l.StartsWith("[ERROR]", StringComparison.Ordinal)
                         || (l.Contains("Tests run:", StringComparison.Ordinal) && l.Contains("Fail", StringComparison.Ordinal)))
                        && l.Trim() != "[ERROR]"
                        && !Boilerplate.Any(b => l.Contains(b, StringComparison.Ordinal)))
            .Distinct().ToList();
        return lines.Count == 0 ? output : string.Join('\n', lines);
    }

    private static readonly string[] Boilerplate =
    [
        "-> [Help", "[Help 1]", "To see the full stack trace", "Re-run Maven", "For more information about the errors",
        "After correcting the problems", "mvn <args> -rf", "Please refer to", "Failed to execute goal",
    ];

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
