using Nexus.Core.Domain;
using Nexus.Core.Pipeline;
using DomainTaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.Core.Adapters;

// FR-23: Scans running tasks every 60 s; marks ORPHANED if no heartbeat received in >90 s.
// Must run on a background task started after the event consumer loop begins.
public sealed class HeartbeatWatchdog
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan OrphanThreshold = TimeSpan.FromSeconds(90);

    private readonly IEventSink _sink;
    private readonly Func<Task<IEnumerable<TaskItem>>> _loadRunningTasks;
    private readonly Dictionary<string, DateTimeOffset> _heartbeats = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    public HeartbeatWatchdog(IEventSink sink, Func<Task<IEnumerable<TaskItem>>> loadRunningTasks)
    {
        _sink = sink;
        _loadRunningTasks = loadRunningTasks;
    }

    public void RecordHeartbeat(string taskId)
    {
        lock (_lock)
            _heartbeats[taskId] = DateTimeOffset.UtcNow;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(ScanInterval, ct); }
            catch (OperationCanceledException) { break; }

            await ScanOnceAsync(ct);
        }
    }

    internal async Task ScanOnceAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow - OrphanThreshold;
        IEnumerable<TaskItem> tasks;
        try { tasks = await _loadRunningTasks(); }
        catch { return; }

        foreach (var task in tasks)
        {
            if (task.Status != DomainTaskStatus.Running) continue;

            DateTimeOffset? lastBeat;
            lock (_lock)
                lastBeat = _heartbeats.TryGetValue(task.Id, out var t) ? t : null;

            if (lastBeat is null || lastBeat.Value < cutoff)
                await _sink.PublishCriticalAsync(
                    new TaskStatusChangedEvent(task.Id, DomainTaskStatus.Orphaned), ct);
        }
    }
}
