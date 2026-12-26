using System.Diagnostics;
using System.Text;
using Nexus.Core.Guard;

namespace Nexus.Core.Adapters;

// Shared "spawn a one-shot CLI process, race its exit against the worker's MCP report"
// logic used by every real adapter (Claude, OpenCode, ...). See WorkerReportBridge for why
// the process exit code alone cannot be trusted as the task's outcome — real workers report
// their outcome asynchronously over MCP, after NEXUS runs the quality gate.
internal static class CliWorkerRunner
{
    public static async Task<AgentRunResult> RunAsync(
        ProcessStartInfo psi, AgentTask task, WorkerReportBridge bridge, GuardWatch? watch, CancellationToken ct)
    {
        var openCode = psi.FileName == "opencode";
        var spoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (openCode) bridge.BeginVerify(task.TaskId); // silence while it waits or starts is not a dead agent
        using var turn = await OpenCodeStart.TurnAsync(psi.FileName, ct);
        psi.RedirectStandardInput = true;
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException(
                $"Failed to start '{psi.FileName}' — is it installed and in PATH?");
        process.StandardInput.Close(); // both CLIs read it to the end first, and NEXUS's own may never end
        ChildProcessTracker.Track(process);
        void Kill() { try { process.Kill(entireProcessTree: true); } catch { } }
        using var killReg = ct.Register(Kill);
        using var tooFar = watch?.Stopped.Register(Kill);

        string? refusal = null;
        async Task<string> ReadAsync()
        {
            var all = new StringBuilder();
            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                all.AppendLine(line);
                spoke.TrySetResult();
                if (refusal is null && openCode && ToolGuard.StartedUnguarded(watch, line)) { refusal = ToolGuard.NotLoaded; Kill(); }
            }
            return all.ToString();
        }
        var stdoutTask = ReadAsync();
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        var exitTask = process.WaitForExitAsync(ct);
        var reportTask = bridge.WaitForReportAsync(task.TaskId, ct);
        async Task WaitForStartAsync()
        {
            await OpenCodeStart.EndWhenUpAsync(turn, ct, watch?.Loaded ?? spoke.Task, spoke.Task, exitTask);
            bridge.EndVerify(task.TaskId);
        }
        if (openCode) _ = WaitForStartAsync();

        var winner = await Task.WhenAny(exitTask, reportTask);
        if (ct.IsCancellationRequested)
        {
            // Its files must be free before anyone else uses the worktree.
            await Task.WhenAny(process.WaitForExitAsync(CancellationToken.None), Task.Delay(5000, CancellationToken.None));
            ct.ThrowIfCancellationRequested();
        }

        if (winner == reportTask)
        {
            // Agent already reported its outcome via MCP — give the process a bit to wind
            // down on its own (it may still be doing cleanup), then reclaim it if it lingers.
            await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken.None));
            if (!process.HasExited) Kill();

            return await reportTask;
        }

        // Process exited without ever calling report_done/report_failed — do not trust a
        // silent zero exit code as success (§4.8: don't trust the agent's word).
        var stdout = await stdoutTask;
        var stderr = Parsing.StdoutSanitizer.StripAnsi(await stderrTask);
        if (watch?.Stopped.IsCancellationRequested == true) refusal = ToolGuard.StoppedText(watch);
        if (refusal is not null) return new AgentRunResult(task.TaskId, false, null, stdout, refusal, FailureKind.Guard);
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
