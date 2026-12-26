using Microsoft.Data.Sqlite;
using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.History;
using Nexus.Core.Orchestrator;
using Nexus.Core.Pipeline;
using Nexus.Core.Settings;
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
    private readonly TaskContextRepository _contextRepo;
    // FR-30: live agent rows, refreshed by heartbeat/progress. Written only by the consumer
    // loop; concurrent because the UI's task-detail view reads it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AgentInfo> _agents = new(StringComparer.Ordinal);
    private readonly string _nexusDir;
    private readonly WorkerReportBridge _bridge = new();
    private NexusMcpServer? _mcpServer;
    private HeartbeatWatchdog? _watchdog;
    private NexusOrchestrator _orchestrator = null!;
    private NexusSettings _settings = new();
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
    public event Action<string>? ActivityLogged;

    private string SettingsPath => Path.Combine(_nexusDir, "settings.json");
    public NexusSettings Settings => _settings;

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
        _contextRepo = new TaskContextRepository(_db);
        _pipeline = new EventPipeline();
        _pipeline.RegisterHandler(HandleEventAsync);
    }

    public async Task StartAsync()
    {
        // Start MCP server before spawning any workers — workers need the port.
        _mcpServer = new NexusMcpServer();
        await _mcpServer.StartAsync(_pipeline, _contractRepo, _bridge, _cts.Token);

        _settings = NexusSettings.Load(SettingsPath);
        _orchestrator = new NexusOrchestrator(new StubCoordinator(), new StubAdapter(_pipeline), _pipeline, bridge: _bridge);
        await ApplySettingsAsync(_settings);

        // FR-45 / NFR-R2 crash recovery: show unfinished and awaiting-review tasks, then let
        // the orchestrator resume the unfinished ones from their saved context.
        var allTasks = (await _taskRepo.LoadAllAsync()).ToList();
        var shown = allTasks.Where(t => t.Status is TaskStatus.Pending or TaskStatus.Running
            or TaskStatus.Orphaned or TaskStatus.Done).ToList();
        // Run titles and contracts are read here, before the consumer loop owns the connection.
        foreach (var runId in shown.Select(t => t.RunId).Where(id => id.Length > 0).Distinct())
            if (await _runMetaRepo.GetByIdAsync(runId) is { } meta)
                RunStarted?.Invoke(meta.RunId, meta.Instruction, meta.StartedAt);
        foreach (var t in shown)
            foreach (var c in await _contractRepo.GetByModuleAsync(t.Id))
                ContractPublished?.Invoke(c.Module, c.Method, c.Signature);
        if (shown.Count > 0)
            TasksRestored?.Invoke(shown);

        _consumerTask = _pipeline.RunConsumerLoopAsync(_cts.Token);

        var contexts = (await _contextRepo.LoadAllAsync()).ToDictionary(c => c.TaskId, StringComparer.Ordinal);
        await _orchestrator.RestoreAsync(allTasks, contexts, _cts.Token);

        // FR-23: heartbeat watchdog — reports silent tasks to the orchestrator (UC-06).
        _watchdog = new HeartbeatWatchdog(() => _taskRepo.LoadOpenTasksAsync(), _orchestrator.HandleHeartbeatLostAsync);
        _watchdogTask = _watchdog.RunAsync(_cts.Token);
    }

    public Task SubmitTaskAsync(string instruction) =>
        _orchestrator.SubmitAsync(instruction, _cts.Token);

    // ── UC-09 Configure settings ───────────────────────────────────────────────

    // Returns validation errors; empty = saved and applied to the next run.
    public async Task<IReadOnlyList<string>> SaveSettingsAsync(NexusSettings settings)
    {
        var errors = settings.Validate().ToList();
        if (errors.Count == 0 && settings.WorkerAdapter is not ("auto" or "stub")
            && await SelectAdapterAsync(settings.WorkerAdapter, settings) is null)
            errors.Add($"Worker adapter '{settings.WorkerAdapter}' is not installed — install it under Agents first.");
        if (errors.Count == 0)
            errors.AddRange(AgentCatalog.Entries
                .Select(e => AgentProfile.Load(AgentProfile.PathFor(_nexusDir, e.Id)).Error)
                .OfType<string>());
        if (errors.Count == 0 && settings.CoordinatorAdapter is not ("auto" or "stub")
            && await SelectCoordinatorAsync(settings.CoordinatorAdapter, settings, null) is null)
            errors.Add($"Coordinator '{settings.CoordinatorAdapter}' is not installed — install it under Agents first.");
        if (errors.Count > 0) return errors;

        await settings.SaveAsync(SettingsPath);
        _settings = settings;
        await ApplySettingsAsync(settings);
        return errors;
    }

    private async Task ApplySettingsAsync(NexusSettings s)
    {
        var projectRoot = s.ResolveProjectRoot();
        var coordinator = await SelectCoordinatorAsync(s.CoordinatorAdapter, s, projectRoot)
            ?? await SelectCoordinatorAsync("auto", s, projectRoot) ?? new StubCoordinator();
        var adapter = await SelectAdapterAsync(s.WorkerAdapter, s) ?? await SelectAdapterAsync("auto", s) ?? new StubAdapter(_pipeline);
        var shadow = new ShadowRepo(Path.Combine(projectRoot, ".nexus"));

        // FR-09: the chosen worker's profile overrides model/fallbacks and limits scope.
        var agentId = adapter switch { OpenCodeAdapter => "opencode", ClaudeCliWorkerAdapter => "claude", _ => null };
        if (agentId is not null)
        {
            var path = AgentProfile.PathFor(_nexusDir, agentId);
            var (profile, error) = AgentProfile.Load(path);
            if (error is not null) Log($"Profile ignored — {error}");
            else if (profile is not null) Log($"Profile loaded: {path}");
            s = s.WithProfile(profile);
        }

        _orchestrator.Reconfigure(coordinator, adapter, shadow, projectRoot, s);
        Log($"Config: coordinator={(coordinator is ClaudeCliCoordinator c ? c.Cli : "stub")}, " +
            $"worker={adapter.Type}, max concurrent={s.MaxConcurrent}, max retries={s.MaxRetries}, project={projectRoot}");
    }

    // FR-42: a disabled agent is never picked, explicitly or by "auto".
    private static async Task<bool> UsableAsync(string id, NexusSettings s) =>
        !s.DisabledAgents.Contains(id) && await AgentCatalog.IsInstalledAsync(AgentCatalog.Get(id));

    // Worker. "auto": first usable of OpenCode → Claude Code → stub. A named adapter returns
    // null when unusable. Model comes per attempt from settings (AgentTask.Model).
    private async Task<IAgentAdapter?> SelectAdapterAsync(string choice, NexusSettings s)
    {
        IAgentAdapter OpenCode() => new OpenCodeAdapter(_bridge, _mcpServer!.Port);
        IAgentAdapter Claude() => new ClaudeCliWorkerAdapter(_bridge, _mcpServer!.McpConfigJson);
        return choice switch
        {
            "opencode" => await UsableAsync("opencode", s) ? OpenCode() : null,
            "claude" => await UsableAsync("claude", s) ? Claude() : null,
            "stub" => new StubAdapter(_pipeline),
            _ => await UsableAsync("opencode", s) ? OpenCode()
               : await UsableAsync("claude", s) ? Claude()
               : new StubAdapter(_pipeline),
        };
    }

    // FR-36 coordinator. "auto": Claude Code (best decomposition, §4.1) → OpenCode → stub.
    private static async Task<ICoordinator?> SelectCoordinatorAsync(string choice, NexusSettings s, string? projectRoot)
    {
        ICoordinator Cli(string cli) => new ClaudeCliCoordinator(s.CoordinatorModel, cli: cli, workingDirectory: projectRoot);
        return choice switch
        {
            "claude" => await UsableAsync("claude", s) ? Cli("claude") : null,
            "opencode" => await UsableAsync("opencode", s) ? Cli("opencode") : null,
            "stub" => new StubCoordinator(),
            _ => await UsableAsync("claude", s) ? Cli("claude")
               : await UsableAsync("opencode", s) ? Cli("opencode")
               : new StubCoordinator(),
        };
    }

    // ── UC-10 Add & install agent ──────────────────────────────────────────────

    // Called only after the developer confirmed source + size in the UI (FR-40).
    public async Task<bool> InstallAgentAsync(AgentCatalogEntry entry)
    {
        Log($"Installing {entry.DisplayName}: {entry.InstallCommandLine} …");
        try
        {
            var (exit, output) = await AgentCatalog.InstallAsync(entry, _cts.Token);
            if (exit != 0 || !await AgentCatalog.IsInstalledAsync(entry))
            {
                // UC-10 E1: report and point to the manual route.
                Log($"[Error] Install of {entry.DisplayName} failed (exit {exit}). Install manually in a terminal: " +
                    $"{entry.InstallCommandLine}\n{Tail(output, 600)}");
                return false;
            }
            Log($"{entry.DisplayName} installed.");
            await ApplySettingsAsync(_settings); // "auto" may now pick it up
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log($"[Error] Install of {entry.DisplayName} failed: {ex.Message}. Install manually: {entry.InstallCommandLine}");
            return false;
        }
    }

    // ── UC-07 Review & approve / UC-08 dev-edit conflict ──────────────────────

    private TaskRunInfo RequireInfo(string taskId) =>
        _orchestrator.GetTaskInfo(taskId)
        ?? throw new InvalidOperationException($"Task '{taskId}' is not known to this session (NEXUS restarted?).");

    private async Task RequireStatusAsync(string taskId, TaskStatus expected)
    {
        var task = await _taskRepo.GetByIdAsync(taskId)
            ?? throw new InvalidOperationException($"No such task: {taskId}");
        if (task.Status != expected)
            throw new InvalidOperationException($"Task '{taskId}' is {task.Status}, expected {expected}.");
    }

    // UC-03 Alt 1a: everything known about one task (the UI appends its activity-log lines).
    public async Task<string> GetTaskDetailsAsync(string taskId)
    {
        var task = await _taskRepo.GetByIdAsync(taskId)
            ?? throw new InvalidOperationException($"No such task: {taskId}");
        var info = _orchestrator.GetTaskInfo(taskId);
        var instruction = (await _contextRepo.LoadAllAsync()).FirstOrDefault(c => c.TaskId == taskId)?.Instruction;
        var agent = _agents.TryGetValue(AgentInfo.ForTask(taskId), out var a)
            ? $"{a.Id} ({a.AdapterType}) {a.Live}, last seen {a.LastSeen.ToLocalTime():HH:mm:ss}"
            : "(none this session)";
        return $"""
            Task:        {task.Id}
            Status:      {task.Status}   progress {task.ProgressPercent}%   retries {task.RetryCount}
            Agent:       {agent}
            Run:         {task.RunId}
            Owns:        {string.Join(", ", task.OwnsFiles)}
            Depends on:  {(task.DependsOn.Length == 0 ? "-" : string.Join(", ", task.DependsOn))}
            Contract:    {(info is null ? "-" : string.Join(", ", info.ContractFiles))}
            Worktree:    {info?.WorktreePath ?? "-"}

            Instruction:
            {instruction ?? "(not saved)"}
            """;
    }

    // UC-07 steps 1-2: summary (changed files) + unified diff of the agent's work.
    public async Task<string> GetTaskDiffAsync(string taskId)
    {
        var info = RequireInfo(taskId);
        if (info.BaselineHash is null) return "(no worktree for this task)";
        var files = await WorktreeScopeGuard.GetChangedFilesAsync(info.WorktreePath, info.BaselineHash, _cts.Token);
        var diff = await WorktreeScopeGuard.GetDiffAsync(info.WorktreePath, info.BaselineHash, null, _cts.Token);
        return $"{files.Count} file(s) changed:\n  {string.Join("\n  ", files)}\n\n{diff}";
    }

    // UC-08 [Xem diff cả 2]
    public async Task<string> GetConflictDiffAsync(string taskId, IReadOnlyList<string> files)
    {
        var info = RequireInfo(taskId);
        var dev = info.ProjectRoot is not null && info.BaseCommitHash is not null
            ? await WorktreeMerger.GetDevDiffAsync(info.ProjectRoot, info.BaseCommitHash, files, _cts.Token)
            : "(unavailable)";
        var agent = info.BaselineHash is not null
            ? await WorktreeScopeGuard.GetDiffAsync(info.WorktreePath, info.BaselineHash, files, _cts.Token)
            : "(unavailable)";
        return $"===== YOUR changes since the run started =====\n{dev}\n\n===== AGENT's changes =====\n{agent}";
    }

    // UC-07 Approve → FR-29 guard → FR-28 copy + 1 commit. Throws DevEditConflictException
    // under MergeResolution.Guard so the UI can offer the UC-08 choices.
    public async Task<MergeOutcome> ApproveTaskAsync(string taskId, MergeResolution resolution = MergeResolution.Guard)
    {
        await RequireStatusAsync(taskId, TaskStatus.Done);
        var info = RequireInfo(taskId);
        if (info.ProjectRoot is null) throw new InvalidOperationException("No project root configured.");

        var outcome = await WorktreeMerger.MergeAsync(
            info.ProjectRoot, info.WorktreePath, info.OwnsFiles, info.BaseCommitHash,
            $"nexus: merge {taskId}", _cts.Token, info.ContractFiles, resolution);

        await _pipeline.PublishCriticalAsync(new TaskStatusChangedEvent(taskId, TaskStatus.Merged), _cts.Token);
        if (info.Shadow is not null) await info.Shadow.RemoveWorktreeAsync(taskId, _cts.Token);
        return outcome;
    }

    // UC-07 Alt 3b: discard the worktree, do not merge.
    public async Task RejectTaskAsync(string taskId)
    {
        await RequireStatusAsync(taskId, TaskStatus.Done);
        var info = RequireInfo(taskId);
        await _pipeline.PublishCriticalAsync(new TaskStatusChangedEvent(taskId, TaskStatus.Rejected), _cts.Token);
        if (info.Shadow is not null) await info.Shadow.RemoveWorktreeAsync(taskId, _cts.Token);
    }

    // UC-07 Alt 3a: respawn the agent with the developer's feedback.
    public async Task RequestFixAsync(string taskId, string feedback)
    {
        await RequireStatusAsync(taskId, TaskStatus.Done);
        await _orchestrator.RequestFixAsync(taskId, feedback, _cts.Token);
    }

    private void Log(string message) => ActivityLogged?.Invoke(message);

    private static string Tail(string text, int max) =>
        text.Length <= max ? text.Trim() : "…" + text[^max..].Trim();

    private async Task HandleEventAsync(StateEvent evt)
    {
        // This is the ONLY place that writes to SQLite
        switch (evt)
        {
            case TaskContextSavedEvent e:
                await _contextRepo.UpsertAsync(e.Context);
                break;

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
                    // Starting the liveness clock at spawn — otherwise a task that started just
                    // before a scan has no heartbeat yet and would be falsely orphaned.
                    if (e.NewStatus == TaskStatus.Running) _watchdog?.RecordHeartbeat(e.TaskId);
                    // UC-07 step 6: the dev's decision goes into the run's JSON history.
                    if (e.NewStatus is TaskStatus.Merged or TaskStatus.Rejected)
                        await ExportRunHistoryAsync(existing.RunId);
                }
                break;

            case TaskRetryingEvent e:
                var retrying = await _taskRepo.GetByIdAsync(e.TaskId);
                if (retrying is not null)
                {
                    await _taskRepo.UpsertAsync(retrying with { Status = TaskStatus.Pending, RetryCount = e.RetryCount, ProgressPercent = 0 });
                    TaskStatusChanged?.Invoke(e.TaskId, TaskStatus.Pending);
                    TaskProgressUpdated?.Invoke(e.TaskId, 0, $"retry {e.RetryCount}");
                    Log($"Task '{e.TaskId}' → respawn #{e.RetryCount} ({e.Reason})");
                }
                break;

            case ProgressEvent e:
                var task = await _taskRepo.GetByIdAsync(e.TaskId);
                if (task is not null)
                {
                    await _taskRepo.UpsertAsync(task with { ProgressPercent = e.Percent });
                    TaskProgressUpdated?.Invoke(e.TaskId, e.Percent, e.Note);
                }
                _watchdog?.RecordHeartbeat(e.TaskId); // progress proves liveness too
                await TouchAgentAsync(e.TaskId);
                break;

            case AgentRegisteredEvent e:
                _agents[e.Agent.Id] = e.Agent;
                await _agentRepo.UpsertAsync(e.Agent);
                AgentRegistered?.Invoke(e.Agent);
                break;

            case AgentStatusChangedEvent e:
                if (_agents.TryGetValue(e.AgentId, out var agent))
                {
                    agent = agent with { Live = e.NewStatus, LastSeen = DateTimeOffset.UtcNow };
                    _agents[e.AgentId] = agent;
                    await _agentRepo.UpsertAsync(agent);
                    AgentRegistered?.Invoke(agent);
                }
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
                await ExportRunHistoryAsync(e.RunId);
                break;

            case TaskCompletedEvent e:
                // Status itself arrives via TaskStatusChangedEvent / TaskRetryingEvent.
                if (!e.Success)
                    Log($"Task '{e.TaskId}' attempt failed: {Tail(e.Error ?? "unknown error", 400)}");
                break;

            case ActivityEvent e:
                Log(e.Message);
                break;

            case HeartbeatEvent e:
                // FR-23: feed the watchdog so RUNNING tasks aren't falsely marked ORPHANED.
                _watchdog?.RecordHeartbeat(e.TaskId);
                await TouchAgentAsync(e.TaskId);
                break;
        }
    }

    // FR-30: a heartbeat or progress report refreshes the task's agent last_seen (ALIVE).
    private async Task TouchAgentAsync(string taskId)
    {
        var id = AgentInfo.ForTask(taskId);
        if (!_agents.TryGetValue(id, out var agent)) return;
        agent = agent with { Live = AgentLiveStatus.Alive, LastSeen = DateTimeOffset.UtcNow };
        _agents[id] = agent;
        await _agentRepo.UpsertAsync(agent);
        AgentRegistered?.Invoke(agent);
    }

    // FR-46: one JSON file per run, rewritten as task statuses settle (approve/reject).
    private async Task ExportRunHistoryAsync(string runId)
    {
        if (runId.Length == 0) return;
        var runMeta = await _runMetaRepo.GetByIdAsync(runId);
        if (runMeta?.CompletedAt is null) return;

        var statuses = (await _taskRepo.LoadAllAsync())
            .Where(t => t.RunId == runId)
            .ToDictionary(t => t.Id, t => t.Status.ToString());
        var record = new RunHistoryRecord(
            runId, runMeta.Instruction, runMeta.Modules,
            runMeta.StartedAt, runMeta.CompletedAt.Value, runMeta.BaseCommitHash, statuses);
        await RunHistoryExporter.WriteAsync(_nexusDir, record, CancellationToken.None);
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
        if (_watchdogTask is not null)
        {
            try { await _watchdogTask; }
            catch (OperationCanceledException) { }
        }
        await _pipeline.DisposeAsync();
        if (_mcpServer is not null) await _mcpServer.DisposeAsync();
        _db.Dispose();
        _cts.Dispose();
    }
}
