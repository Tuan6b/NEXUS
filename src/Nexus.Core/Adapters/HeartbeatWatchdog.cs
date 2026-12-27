using Nexus.Core.Domain;
using DomainTaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.Core.Adapters;

// FR-23: Scans running tasks every 20 s; a task silent for >90 s is reported to onOrphaned.
// The watchdog never writes status itself — the orchestrator owns every transition of a
// task it is running (it must kill the attempt and respawn, UC-06), so a direct status write
// here would race the orchestrator's own result.
// Liveness = heartbeat OR report_progress OR a tool call OR a piece of the model's answer OR the moment the task started running.
public sealed class HeartbeatWatchdog
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan OrphanThreshold = TimeSpan.FromSeconds(90);

    private readonly Func<Task<IEnumerable<TaskItem>>> _loadRunningTasks;
    private readonly Func<string, Task> _onOrphaned;
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<string, DateTimeOffset> _heartbeats = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public HeartbeatWatchdog(Func<Task<IEnumerable<TaskItem>>> loadRunningTasks,
        Func<string, Task> onOrphaned, Func<DateTimeOffset>? now = null)
    {
        _loadRunningTasks = loadRunningTasks;
        _onOrphaned = onOrphaned;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public void RecordHeartbeat(string taskId)
    {
        lock (_lock)
            _heartbeats[taskId] = _now();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(ScanInterval, ct); }
            catch (OperationCanceledException) { break; }

            await ScanOnceAsync();
        }
    }

    internal async Task ScanOnceAsync()
    {
        var cutoff = _now() - OrphanThreshold;
        IEnumerable<TaskItem> tasks;
        try { tasks = await _loadRunningTasks(); }
        catch { return; }

        foreach (var task in tasks)
        {
            if (task.Status != DomainTaskStatus.Running) continue;

            DateTimeOffset? lastBeat;
            lock (_lock)
                lastBeat = _heartbeats.TryGetValue(task.Id, out var t) ? t : null;

            // null = Running in the DB but never seen alive this session (restored after a
            // crash) — no process exists for it, so it is orphaned by definition.
            if (lastBeat is null || lastBeat.Value < cutoff)
            {
                lock (_lock) _heartbeats[task.Id] = _now(); // don't re-report every scan
                try { await _onOrphaned(task.Id); } catch { /* one bad task must not stop the scan */ }
            }
        }
    }
}
