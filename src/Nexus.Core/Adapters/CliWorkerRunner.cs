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
    private static readonly System.Text.RegularExpressions.Regex Talk = new(@"^\{""type"":""(stream_event|assistant|user)""");

    public static async Task<AgentRunResult> RunAsync(
        ProcessStartInfo psi, AgentTask task, WorkerReportBridge bridge, GuardWatch? watch, CancellationToken ct, IEnumerable<string>? secrets = null)
    {
        var context = bridge.GetContext(task.TaskId);
        try
        {
            var result = await RunOnceAsync(psi, task, bridge, watch, ct);
            // It ends up in the log and the conversation, and a provider may quote the key it refused.
            return result with { Error = WithoutKeys(result.Error, secrets ?? []) };
        }
        finally { bridge.End(context); }
    }

    // The known ones first and whole, the longest before a shorter one inside it: Redact goes by the
    // usual shapes and could leave the rest of a key standing.
    internal static string? WithoutKeys(string? text, IEnumerable<string> secrets) => text is null ? null :
        Guard.GuardRules.Redact(secrets.Where(s => s.Length >= 8).OrderByDescending(s => s.Length).Aggregate(text, (t, s) => t.Replace(s, "[key removed]")));

    // The prompt goes in through standard input: Windows allows only 32,000 characters of arguments,
    // and what the team remembers can be more. Both CLIs read it to the end first.
    internal static void TakesPrompt(ProcessStartInfo psi) =>
        (psi.RedirectStandardInput, psi.StandardInputEncoding) = (true, new UTF8Encoding(false));

    // Call it when the output is being read already, or a full pipe stops both sides.
    internal static async Task SendPromptAsync(Process process, string prompt, CancellationToken ct)
    {
        try
        {
            await process.StandardInput.WriteAsync(prompt.AsMemory(), ct);
            process.StandardInput.Close();
        }
        catch (IOException) { } // it ended already; its exit code and error say why
    }

    // OpenCode prints what the provider answered as a line of JSON.
    private static string ErrorIn(string stdout) => stdout.Split('\n').LastOrDefault(l => l.StartsWith("{\"type\":\"error\"", StringComparison.Ordinal)) is { } line
        && System.Text.RegularExpressions.Regex.Matches(line, @"""message"":(""(?:[^""\\]|\\.)*"")") is [.., var m] ? System.Text.Json.JsonSerializer.Deserialize<string>(m.Groups[1].Value)! : "";

    private static async Task<AgentRunResult> RunOnceAsync(
        ProcessStartInfo psi, AgentTask task, WorkerReportBridge bridge, GuardWatch? watch, CancellationToken ct)
    {
        var openCode = psi.FileName == "opencode";
        var spoke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (openCode) bridge.BeginVerify(task.TaskId); // silence while it waits or starts is not a dead agent
        using var turn = await OpenCodeStart.TurnAsync(psi.FileName, ct);
        TakesPrompt(psi);
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException(
                $"Failed to start '{psi.FileName}' — is it installed and in PATH?");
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
                // Claude Code prints every piece of an answer: a sign of life while it writes a long file.
                // What it says is not kept, or a file about rate limits would read as one. Waiting for
                // a provider that is down is no sign of life.
                if (!Talk.IsMatch(line)) all.AppendLine(line);
                if (!line.Contains("\"api_retry\"", StringComparison.Ordinal)) bridge.Spoke(task.TaskId);
                spoke.TrySetResult();
                if (refusal is null && openCode && ToolGuard.StartedUnguarded(watch, line)) { refusal = ToolGuard.NotLoaded; Kill(); }
            }
            return all.ToString();
        }
        var stdoutTask = ReadAsync();
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        var exitTask = process.WaitForExitAsync(ct);
        await SendPromptAsync(process, WorkerPrompt.Build(task), ct);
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
            watch?.Close(); // what it changes from here on would be work nobody checked
            // Agent already reported its outcome via MCP — give the process a bit to wind
            // down on its own (it may still be doing cleanup), then reclaim it if it lingers.
            await Task.WhenAny(exitTask, Task.Delay(TimeSpan.FromSeconds(15), CancellationToken.None));
            if (!process.HasExited)
            {
                Kill();
                await Task.WhenAny(exitTask, Task.Delay(5000, CancellationToken.None)); // the next agent may start right away
            }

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
                   $"stderr: {(stderr.Trim() is { Length: > 0 } said ? said : ErrorIn(stdout))}",
            Kind: Quality.WorkerVerifier.IsQuota("", stdout + stderr) ? FailureKind.Quota : FailureKind.NoReport);
    }
}
