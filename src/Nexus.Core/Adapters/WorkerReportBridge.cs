using System.Collections.Concurrent;
using Nexus.Core.Domain;

namespace Nexus.Core.Adapters;

// Per-task execution metadata registered by the orchestrator right before the adapter
// spawns the worker CLI process. NexusTools (Nexus.Mcp) looks this up when report_done/
// report_failed arrives, runs the scope check + quality gate (FR-12/19/20/21), then calls
// Complete(...) — which is what actually resolves RunAsync's result: real workers report
// completion asynchronously over MCP, so the adapter cannot return a value synchronously.
// ProtectedFiles: coordinator-generated files the agent must not modify (FR-21 test file).
// ScopeLimit: the agent profile's scope.owns (FR-09) — empty = no extra limit.
public sealed record TaskExecutionContext(
    string TaskId,
    string WorktreePath,
    string BaselineHash,
    IReadOnlyList<string> OwnsFiles,
    IReadOnlyList<string>? ProtectedFiles = null,
    IReadOnlyList<string>? ScopeLimit = null,
    string Role = Roles.Builder,
    Workspace.WorkEnvironment? Environment = null);

// Bridges the MCP tool call thread (Nexus.Mcp, report_done/report_failed) back to the
// orchestrator's adapter.RunAsync call (Nexus.Core) that is awaiting this task's outcome.
// StubAdapter never touches this class — it keeps returning its result synchronously.
public sealed class WorkerReportBridge
{
    private readonly ConcurrentDictionary<string, TaskExecutionContext> _contexts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentRunResult>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _verifying = new(StringComparer.Ordinal);

    // Called once per attempt. Drops any result left over from a previous attempt of the
    // same task id — otherwise a respawn (UC-06) would instantly "complete" with stale data.
    public void Register(TaskExecutionContext context)
    {
        _pending.TryRemove(context.TaskId, out _);
        _verifying.TryRemove(context.TaskId, out _);
        _contexts[context.TaskId] = context;
    }

    public TaskExecutionContext? GetContext(string taskId) =>
        _contexts.TryGetValue(taskId, out var ctx) ? ctx : null;

    // report_done is running the quality gate (mvn can take >90s): the watchdog must not
    // treat the silence as a dead agent.
    public void BeginVerify(string taskId) => _verifying[taskId] = 0;
    // Also used while a CLI is still starting: its first run can spend minutes installing itself.
    public void EndVerify(string taskId) => _verifying.TryRemove(taskId, out _);
    public bool IsVerifying(string taskId) => _verifying.ContainsKey(taskId);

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
        _verifying.TryRemove(taskId, out _);
    }
}
