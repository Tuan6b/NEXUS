using System.Diagnostics;

namespace Nexus.Core.Adapters;

// Shared "spawn a one-shot CLI process, race its exit against the worker's MCP report"
// logic used by every real adapter (Claude, OpenCode, ...). See WorkerReportBridge for why
// the process exit code alone cannot be trusted as the task's outcome — real workers report
// their outcome asynchronously over MCP, after NEXUS runs the quality gate.
internal static class CliWorkerRunner
{
    public static async Task<AgentRunResult> RunAsync(
        ProcessStartInfo psi, AgentTask task, WorkerReportBridge bridge, CancellationToken ct)
    {
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException(
                $"Failed to start '{psi.FileName}' — is it installed and in PATH?");
        ChildProcessTracker.Track(process);
        using var killReg = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });

        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        var exitTask = process.WaitForExitAsync(ct);
        var reportTask = bridge.WaitForReportAsync(task.TaskId, ct);

        var winner = await Task.WhenAny(exitTask, reportTask);

        if (winner == reportTask)
        {
            // Agent already reported its outcome via MCP — give the process a bit to wind
            // down on its own (it may still be doing cleanup), then reclaim it if it lingers.
            await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken.None));
            if (!process.HasExited)
                try { process.Kill(entireProcessTree: true); } catch { }

            return await reportTask;
        }

        // Process exited without ever calling report_done/report_failed — do not trust a
        // silent zero exit code as success (§4.8: don't trust the agent's word).
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        return new AgentRunResult(
            task.TaskId,
            Success: false,
            DiffPath: null,
            RawStdout: stdout,
            Error: $"Agent exited (code {process.ExitCode}) without reporting completion via MCP. " +
                   $"stderr: {stderr.Trim()}",
            Kind: Quality.WorkerVerifier.IsQuota("", stdout + stderr) ? FailureKind.Quota : FailureKind.NoReport);
    }
}
