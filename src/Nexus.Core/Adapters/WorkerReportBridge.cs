using System.Collections.Concurrent;

namespace Nexus.Core.Adapters;

// Per-task execution metadata registered by a real adapter right before it spawns the
// worker CLI process. NexusTools (Nexus.Mcp) looks this up when report_done/report_failed
// arrives, runs the quality gate (FR-19/20) using WorktreePath/OwnsFiles/BaselineHash, then
// calls Complete(...) — which is what actually resolves RunAsync's result (see
// WorkerReportBridge below): real workers report completion asynchronously over MCP, so the
// adapter cannot just return a value synchronously like StubAdapter does.
public sealed record TaskExecutionContext(
    string TaskId,
    string WorktreePath,
    string BaselineHash,
    IReadOnlyList<string> OwnsFiles);

// Bridges the MCP tool call thread (Nexus.Mcp, report_done/report_failed) back to the
// orchestrator's adapter.RunAsync call (Nexus.Core) that is awaiting this task's outcome.
// StubAdapter never touches this class — it keeps returning its result synchronously.
public sealed class WorkerReportBridge
{
    private readonly ConcurrentDictionary<string, TaskExecutionContext> _contexts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentRunResult>> _pending = new(StringComparer.Ordinal);

    public void Register(TaskExecutionContext context) =>
        _contexts[context.TaskId] = context;

    public TaskExecutionContext? GetContext(string taskId) =>
        _contexts.TryGetValue(taskId, out var ctx) ? ctx : null;

    // Awaited by a real adapter right after spawning the worker process.
    public async Task<AgentRunResult> WaitForReportAsync(string taskId, CancellationToken ct)
    {
        var tcs = _pending.GetOrAdd(taskId,
            _ => new TaskCompletionSource<AgentRunResult>(TaskCreationOptions.RunContinuationsAsynchronously));

        await using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        return await tcs.Task;
    }

    // Called by NexusTools once the quality gate has decided the final outcome.
    public void Complete(string taskId, AgentRunResult result)
    {
        var tcs = _pending.GetOrAdd(taskId,
            _ => new TaskCompletionSource<AgentRunResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        tcs.TrySetResult(result);
        _contexts.TryRemove(taskId, out _);
    }
}
