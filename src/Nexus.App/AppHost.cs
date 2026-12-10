using Microsoft.Data.Sqlite;
using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.History;
using Nexus.Core.Orchestrator;
using Nexus.Core.Pipeline;
using Nexus.Mcp;
using Nexus.State;
using Nexus.State.Repositories;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App;

// Wires the pipeline, repositories, orchestrator, and UI notification callbacks.
// The single consumer loop here is the ONLY writer to SQLite.
public sealed class AppHost : IAsyncDisposable
{
    private readonly EventPipeline _pipeline;
    private readonly SqliteConnection _db;
    private readonly TaskRepository _taskRepo;
    private readonly AgentRepository _agentRepo;
    private readonly ContractRepository _contractRepo;
    private readonly RunMetaRepository _runMetaRepo;
    private readonly string _nexusDir;
    private readonly WorkerReportBridge _bridge = new();
    private NexusMcpServer? _mcpServer;
    private HeartbeatWatchdog? _watchdog;
    // Coordinator and orchestrator are initialised in StartAsync (CLI detection is async).
    private ICoordinator _coordinator = null!;
    private NexusOrchestrator _orchestrator = null!;
    private string _projectRoot = null!;
    private ShadowRepo _shadowRepo = null!;
    private readonly CancellationTokenSource _cts = new();
    private Task? _consumerTask;
    private Task? _watchdogTask;

    public event Action<TaskItem>? TaskCreated;
    public event Action<string, TaskStatus>? TaskStatusChanged;
    public event Action<string, int, string>? TaskProgressUpdated;
    public event Action<AgentInfo>? AgentRegistered;
    public event Action<IEnumerable<TaskItem>>? TasksRestored;
    // (runId, instruction, startedAt) — live runs and runs restored at startup
    public event Action<string, string, DateTimeOffset>? RunStarted;
    // (module, method, signature) — module is the task id
    public event Action<string, string, string>? ContractPublished;

    public AppHost()
    {
        var dbPath = DatabaseInitializer.GetDbPath();
        _nexusDir = Path.GetDirectoryName(dbPath)!;
        _db = DatabaseInitializer.CreateConnection(dbPath);
        DatabaseInitializer.EnsureSchema(_db);

        _taskRepo = new TaskRepository(_db);
        _agentRepo = new AgentRepository(_db);
        _contractRepo = new ContractRepository(_db);
        _runMetaRepo = new RunMetaRepository(_db);
        _pipeline = new EventPipeline();
        _pipeline.RegisterHandler(HandleEventAsync);
    }

    public async Task StartAsync()
    {
        // Start MCP server before spawning any workers — workers need the port.
        _mcpServer = new NexusMcpServer();
        await _mcpServer.StartAsync(_pipeline, _contractRepo, _bridge, _cts.Token);

        // Detect coordinator CLI before anything else so the check is off the
        // constructor path (async-safe) and the result can be logged to the UI.
        _coordinator = await ClaudeCliCoordinator.IsCliInstalledAsync()
            ? new ClaudeCliCoordinator()
            : new StubCoordinator();

        // NEXUS_PROJECT_ROOT: the Java project NEXUS is orchestrating.
        // Defaults to CWD so launching NEXUS from within the project root just works.
        // Override via the env var until UC-09 (settings UI) is implemented.
        _projectRoot = Environment.GetEnvironmentVariable("NEXUS_PROJECT_ROOT")
            ?? Environment.CurrentDirectory;
        _shadowRepo = new ShadowRepo(Path.Combine(_projectRoot, ".nexus"));

        // UC-02: pick the first real worker CLI that's actually installed, falling back to
        // StubAdapter so the app still runs on a machine with none of them present.
        var adapter = await SelectAdapterAsync(_bridge, _mcpServer, _pipeline);
        _orchestrator = new NexusOrchestrator(_coordinator, adapter, _pipeline, _shadowRepo, _projectRoot, _bridge);

        // Crash recovery: reload open tasks from SQLite.
        // Read run titles and contracts here, before the consumer loop owns the connection.
        var openTasks = (await _taskRepo.LoadOpenTasksAsync()).ToList();
        foreach (var runId in openTasks.Select(t => t.RunId).Where(id => id.Length > 0).Distinct())
        {
            var meta = await _runMetaRepo.GetByIdAsync(runId);
            if (meta is not null) RunStarted?.Invoke(meta.RunId, meta.Instruction, meta.StartedAt);
        }
        foreach (var t in openTasks)
            foreach (var c in await _contractRepo.GetByModuleAsync(t.Id))
                ContractPublished?.Invoke(c.Module, c.Method, c.Signature);
        if (openTasks.Count > 0)
            TasksRestored?.Invoke(openTasks);

        _consumerTask = _pipeline.RunConsumerLoopAsync(_cts.Token);

        // FR-23: heartbeat watchdog — start after consumer loop so orphan events can be processed.
        _watchdog = new HeartbeatWatchdog(_pipeline, () => _taskRepo.LoadOpenTasksAsync());
        _watchdogTask = _watchdog.RunAsync(_cts.Token);
    }

    public Task SubmitTaskAsync(string instruction) =>
        _orchestrator.SubmitAsync(instruction, _cts.Token);

    // UC-07 Approve: copy the worktree's owned files into the real project repo (FR-28) after
    // running the dev-edit guard (FR-29/UC-08). Minimal pass — no diff-review UI yet, just the
    // backend action a future review panel will call.
    public async Task ApproveTaskAsync(string taskId)
    {
        var task = await _taskRepo.GetByIdAsync(taskId)
            ?? throw new InvalidOperationException($"No such task: {taskId}");
        if (task.Status != TaskStatus.Done)
            throw new InvalidOperationException($"Task '{taskId}' is not Done (status: {task.Status}) — nothing to approve.");

        var runMeta = task.RunId.Length > 0 ? await _runMetaRepo.GetByIdAsync(task.RunId) : null;
        var worktreePath = _shadowRepo.GetWorktreePath(taskId);

        await WorktreeMerger.MergeAsync(
            _projectRoot, worktreePath, task.OwnsFiles, runMeta?.BaseCommitHash,
            $"nexus: merge {taskId}", _cts.Token);
    }

    // UC-07 Reject: discard the worktree, do not merge. Reuses the existing Failed status
    // rather than adding a new enum value for this minimal pass.
    public async Task RejectTaskAsync(string taskId)
    {
        var task = await _taskRepo.GetByIdAsync(taskId)
            ?? throw new InvalidOperationException($"No such task: {taskId}");
        if (task.Status != TaskStatus.Done)
            throw new InvalidOperationException($"Task '{taskId}' is not Done (status: {task.Status}) — nothing to reject.");

        await _pipeline.PublishCriticalAsync(new TaskStatusChangedEvent(taskId, TaskStatus.Failed), _cts.Token);

        try { Directory.Delete(_shadowRepo.GetWorktreePath(taskId), recursive: true); }
        catch { /* best-effort discard — a locked/missing worktree isn't fatal here */ }
    }

    // Try OpenCode → Claude Code (worker role) → StubAdapter. AgyAdapter (Google Antigravity
    // CLI) is a deliberate follow-up — see plan scope note.
    private static async Task<IAgentAdapter> SelectAdapterAsync(
        WorkerReportBridge bridge, NexusMcpServer mcpServer, IEventSink sink)
    {
        var openCode = new OpenCodeAdapter(bridge, mcpServer.Port);
        if (await openCode.DetectInstalledAsync())
            return openCode;

        var claudeWorker = new ClaudeCliWorkerAdapter(bridge, mcpServer.McpConfigJson);
        if (await claudeWorker.DetectInstalledAsync())
            return claudeWorker;

        return new StubAdapter(sink);
    }

    private async Task HandleEventAsync(StateEvent evt)
    {
        // This is the ONLY place that writes to SQLite
        switch (evt)
        {
            case TaskCreatedEvent e:
                await _taskRepo.UpsertAsync(e.Task);
                TaskCreated?.Invoke(e.Task);
                break;

            case TaskStatusChangedEvent e:
                var existing = await _taskRepo.GetByIdAsync(e.TaskId);
                if (existing is not null)
                {
                    await _taskRepo.UpsertAsync(existing with { Status = e.NewStatus });
                    TaskStatusChanged?.Invoke(e.TaskId, e.NewStatus);
                }
                break;

            case ProgressEvent e:
                var task = await _taskRepo.GetByIdAsync(e.TaskId);
                if (task is not null)
                {
                    await _taskRepo.UpsertAsync(task with { ProgressPercent = e.Percent });
                    TaskProgressUpdated?.Invoke(e.TaskId, e.Percent, e.Note);
                }
                break;

            case AgentRegisteredEvent e:
                await _agentRepo.UpsertAsync(e.Agent);
                AgentRegistered?.Invoke(e.Agent);
                break;

            case ContractPublishedEvent e:
                await _contractRepo.UpsertAsync(new Nexus.Core.Domain.Contract(
                    e.Module, e.Method, e.Signature, "Stub"));
                ContractPublished?.Invoke(e.Module, e.Method, e.Signature);
                break;

            case RunStartedEvent e:
                var startedAt = DateTimeOffset.UtcNow;
                await _runMetaRepo.InsertAsync(new Nexus.State.Repositories.RunMeta(
                    e.RunId, e.Instruction, e.Modules, startedAt, e.BaseCommitHash, null));
                RunStarted?.Invoke(e.RunId, e.Instruction, startedAt);
                break;

            case RunCompletedEvent e:
                await _runMetaRepo.SetCompletedAsync(e.RunId, e.CompletedAt);
                var runMeta = await _runMetaRepo.GetByIdAsync(e.RunId);
                if (runMeta is not null)
                {
                    var statuses = e.DoneModules.ToDictionary(m => m, _ => "Done");
                    foreach (var m in e.FailedModules) statuses[m] = "Failed";
                    var record = new RunHistoryRecord(
                        e.RunId, runMeta.Instruction, runMeta.Modules,
                        runMeta.StartedAt, e.CompletedAt, runMeta.BaseCommitHash, statuses);
                    await RunHistoryExporter.WriteAsync(_nexusDir, record, CancellationToken.None);
                }
                break;

            case TaskCompletedEvent:
                // Status is updated via TaskStatusChangedEvent emitted alongside
                break;

            case HeartbeatEvent e:
                // FR-23: feed the watchdog so RUNNING tasks aren't falsely marked ORPHANED.
                _watchdog?.RecordHeartbeat(e.TaskId);
                break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _pipeline.Complete();
        if (_consumerTask is not null)
        {
            try { await _consumerTask; }
            catch (OperationCanceledException) { }
        }
        await _pipeline.DisposeAsync();
        if (_coordinator is IDisposable d) d.Dispose();
        if (_mcpServer is not null) await _mcpServer.DisposeAsync();
        _db.Dispose();
        _cts.Dispose();
    }
}
