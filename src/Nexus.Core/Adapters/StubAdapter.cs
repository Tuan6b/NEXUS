using Nexus.Core.Domain;
using Nexus.Core.Pipeline;

namespace Nexus.Core.Adapters;

public sealed class StubAdapter : IAgentAdapter
{
    private readonly IEventSink _sink;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _seen = new();

    public string Type => "stub";
    public AgentSource Source => AgentSource.Cli;

    public StubAdapter(IEventSink sink)
    {
        _sink = sink;
    }

    public Task<bool> DetectInstalledAsync() => Task.FromResult(true);

    public async Task<AgentRunResult> RunAsync(AgentTask task, CancellationToken ct)
    {
        var progresses = new[] { 10, 30, 60, 90, 100 };
        foreach (var pct in progresses)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(400, ct);
            await _sink.PublishProgressAsync(new ProgressEvent(task.TaskId, pct, $"stub: step {pct}%"), ct);
        }

        var fakeDiff = $"--- a/{task.OwnsFiles.FirstOrDefault() ?? "file"}\n+++ b/{task.OwnsFiles.FirstOrDefault() ?? "file"}\n@@ stub diff @@";
        var role = Roles.Get(task.Role);
        if (!role.Reports) return new AgentRunResult(task.TaskId, true, null, fakeDiff, null);
        // The demo's security review finds something the first time, so there is something to send back.
        var problem = task.Role == Roles.Assurance && _seen.TryAdd(task.TaskId, 0);
        return new AgentRunResult(task.TaskId, true, null, "", null, Problems: problem, Report: problem
            ? "**Demo report, no model was used.**\n\n1. `AuthServiceTest.java` accepts any input. Reject empty names and long passwords.\n2. Nothing limits how often a login may fail."
            : $"**Demo report, no model was used.** {role.Name}: nothing to {(role.Early ? "add" : "fix")}.");
    }
}
