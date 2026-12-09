using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.Core.Tests.Adapters;

public sealed class HeartbeatWatchdogTests
{
    private static TaskItem Running(string id) => new(id, "x", TaskStatus.Running, 0, [], [], 0);

    [Fact]
    public async Task ReportsOnlySilentOrUnseenRunningTasks()
    {
        var now = DateTimeOffset.UtcNow;
        var orphaned = new List<string>();
        var tasks = new[] { Running("fresh"), Running("stale"), Running("never-seen"),
            new TaskItem("pending", "x", TaskStatus.Pending, 0, [], [], 0) };
        var watchdog = new HeartbeatWatchdog(
            () => Task.FromResult<IEnumerable<TaskItem>>(tasks),
            id => { orphaned.Add(id); return Task.CompletedTask; },
            () => now);

        watchdog.RecordHeartbeat("stale");
        now += TimeSpan.FromSeconds(100);
        watchdog.RecordHeartbeat("fresh");

        await watchdog.ScanOnceAsync();
        Assert.Equal(["never-seen", "stale"], orphaned.Order().ToArray());

        // Reported once, not on every scan while the orchestrator respawns.
        orphaned.Clear();
        await watchdog.ScanOnceAsync();
        Assert.Empty(orphaned);
    }

    [Fact]
    public async Task Bridge_Register_DropsStaleResultFromPreviousAttempt()
    {
        var bridge = new WorkerReportBridge();
        bridge.Register(new TaskExecutionContext("auth", "/wt", "base", ["src/**"]));
        bridge.Complete("auth", new AgentRunResult("auth", false, null, "", "attempt 1"));

        bridge.Register(new TaskExecutionContext("auth", "/wt", "base", ["src/**"])); // attempt 2
        var wait = bridge.WaitForReportAsync("auth", CancellationToken.None);
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);

        bridge.Complete("auth", new AgentRunResult("auth", true, null, "", null));
        Assert.True((await wait).Success);
    }
}
