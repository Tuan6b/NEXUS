using Microsoft.Data.Sqlite;
using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.Guard;
using Nexus.Core.History;
using Nexus.Core.Orchestrator;
using Nexus.Core.Pipeline;
using Nexus.Core.Providers;
using Nexus.Core.Settings;
using Nexus.Core.Workspace;
using Nexus.Mcp;
using Nexus.State;
using Nexus.State.Repositories;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App;

// Approving now would skip a check that found something or has not finished.
public sealed class ChecksOpenException(string message) : Exception(message);

// Wires the pipeline, repositories, orchestrator, and UI notification callbacks.
// The single consumer loop here is the ONLY writer to SQLite.
public sealed partial class AppHost : IAsyncDisposable
{
    private readonly EventPipeline _pipeline;
    private readonly SqliteConnection _db;
    private readonly TaskRepository _taskRepo;
    private readonly AgentRepository _agentRepo;
    private readonly ContractRepository _contractRepo;
    private readonly RunMetaRepository _runMetaRepo;
    private readonly TaskContextRepository _contextRepo;
    private readonly GuardRepository _guardRepo;
    // FR-30: live agent rows, refreshed by heartbeat/progress. Written only by the consumer
    // loop; concurrent because the UI's task-detail view reads it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AgentInfo> _agents = new(StringComparer.Ordinal);
    private readonly string _nexusDir;
    private readonly WorkerReportBridge _bridge = new();
    private readonly ToolGuard _guard;
    private NexusMcpServer? _mcpServer;
    private HeartbeatWatchdog? _watchdog;
    private NexusOrchestrator _orchestrator = null!;
    private NexusSettings _current = new();
    private NexusSettings _settings { get => _current; set { _current = value; s_connected = value.Providers; _guard.Enabled = value.Guard; } }
    private readonly CancellationTokenSource _cts = new();
    private Task? _consumerTask;
    private Task? _watchdogTask;

    public event Action<TaskItem>? TaskCreated;
    public event Action<string, TaskStatus>? TaskStatusChanged;
    public event Action<string, int, string>? TaskProgressUpdated;
    public event Action<string, string, string?>? TaskMoved; // task, its new agent and model
    public event Action<string, string>? TaskReported;
    public event Action<AgentInfo>? AgentRegistered;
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
        _workspace = new WorkspaceRepository(_db);
        _guardRepo = new GuardRepository(_db);
        _pipeline = new EventPipeline();
        _guard = new ToolGuard(Permissions, Path.Combine(_nexusDir, "guard"));
        _guard.Noticed += n => _ = _pipeline.PublishCriticalAsync(new GuardNoticeEvent(n)).AsTask();
        _guard.Alive += owner => _watchdog?.RecordHeartbeat(owner);
        _bridge.Alive += task => _watchdog?.RecordHeartbeat(task);
        _pipeline.RegisterHandler(HandleEventAsync);
    }

    public async Task StartAsync()
    {
        // Start MCP server before spawning any workers — workers need the port.
        _mcpServer = new NexusMcpServer();
        await _mcpServer.StartAsync(_pipeline, _contractRepo, _bridge, _cts.Token, Permissions, _guard);
        Permissions.IsAllowed = IsAlwaysAllowed;

        _settings = NexusSettings.Load(SettingsPath);
        _orchestrator = new NexusOrchestrator(new StubCoordinator(), new StubAdapter(_pipeline), _pipeline, bridge: _bridge);
        await ApplySettingsAsync(_settings);

        // FR-45 / NFR-R2 crash recovery: hand the UI everything that was saved, then let the
        // orchestrator resume unfinished tasks from their saved context. Read here, before the
        // consumer loop owns the connection.
        var allTasks = (await _taskRepo.LoadAllAsync()).ToList();
        await LoadWorkspaceAsync(allTasks);

        _consumerTask = _pipeline.RunConsumerLoopAsync(_cts.Token);

        var contexts = (await _contextRepo.LoadAllAsync()).ToDictionary(c => c.TaskId, StringComparer.Ordinal);
        IReadOnlyList<RankedModel>? ranked = null;
        await _orchestrator.RestoreAsync(allTasks, contexts, _cts.Token, async t => await WorkerAsync(t.AgentId, t.Model, "", _settings) is { } w
                ? w with { Next = await NextAsync(w.Adapter, w.Model, ranked ??= await RankedModelsAsync(_settings), _settings) } : null,
            root => _saved.FirstOrDefault(s => s.WorkDir == root) is { } s ? EnvironmentOf(s) : null);

        // FR-23: heartbeat watchdog — reports silent tasks to the orchestrator (UC-06).
        _watchdog = new HeartbeatWatchdog(() => ReadAsync(db => new TaskRepository(db).LoadOpenTasksAsync()), _orchestrator.HandleHeartbeatLostAsync);
        _watchdogTask = _watchdog.RunAsync(_cts.Token);
    }

    // ── UC-09 Configure settings ───────────────────────────────────────────────

    // Returns validation errors; empty = saved and applied to the next run.
    public async Task<IReadOnlyList<string>> SaveSettingsAsync(NexusSettings settings)
    {
        var errors = settings.Validate().ToList();
        if (errors.Count == 0 && settings.WorkerAdapter is not ("auto" or "stub")
            && await SelectAdapterAsync(settings.WorkerAdapter, settings) is null)
            errors.Add(AgentRef.ProviderOf(settings.WorkerAdapter) is null
                ? $"Worker '{settings.WorkerAdapter}' is not installed. Install it under Coding agents first."
                : "API workers run through OpenCode. Install it under Coding agents first.");
        if (errors.Count == 0)
            errors.AddRange(AgentCatalog.Entries
                .Select(e => AgentProfile.Load(AgentProfile.PathFor(_nexusDir, e.Id)).Error)
                .OfType<string>());
        if (errors.Count == 0 && settings.CoordinatorAdapter is not ("auto" or "stub")
            && await SelectCoordinatorAsync(settings.CoordinatorAdapter, settings, null) is null)
            errors.Add($"Coordinator '{settings.CoordinatorAdapter}' is not installed — install it under Coding agents first.");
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
    private static async Task<bool> UsableAsync(string id, NexusSettings s)
    {
        if (s.DisabledAgents.Contains(id)) return false;
        // Starting a run asks this for every agent and everyone who may take over; each look starts a process.
        if (s_seen.TryGetValue(id, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(30)) return true;
        if (!await AgentCatalog.IsInstalledAsync(AgentCatalog.Get(id))) return false;
        s_seen[id] = DateTime.UtcNow;
        return true;
    }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> s_seen = new();

    // Worker. "auto": first usable of OpenCode → Claude Code → stub. A named adapter returns
    // null when unusable. Model comes per attempt from settings (AgentTask.Model).
    private async Task<IAgentAdapter?> SelectAdapterAsync(string choice, NexusSettings s)
    {
        IAgentAdapter OpenCode() => new OpenCodeAdapter(_bridge, _mcpServer!.Port, guard: _guard);
        IAgentAdapter Claude() => new ClaudeCliWorkerAdapter(_bridge, _mcpServer!.McpConfigJson, guard: _guard);
        return choice switch
        {
            "opencode" => await UsableAsync("opencode", s) ? OpenCode() : null,
            "claude" => await UsableAsync("claude", s) ? Claude() : null,
            "stub" => new StubAdapter(_pipeline),
            _ when AgentRef.ProviderOf(choice) is { } id => ProviderOf(s, id) is { } p && await UsableAsync("opencode", s)
                ? new OpenCodeAdapter(_bridge, _mcpServer!.Port, null, p, p.Secrets(Secrets), _guard) : null,
            _ => await UsableAsync("opencode", s) ? OpenCode()
               : await UsableAsync("claude", s) ? Claude()
               : new StubAdapter(_pipeline),
        };
    }

    // One agent with one model, with the fallbacks and limits of its profile. null = not usable now.
    private async Task<Worker?> WorkerAsync(string agent, string? model, string goodFor, NexusSettings s)
    {
        if (await SelectAdapterAsync(agent, s) is not { } adapter) return null;
        var p = AgentRef.ProviderOf(agent) is null ? AgentProfile.Load(AgentProfile.PathFor(_nexusDir, agent)).Profile : null;
        return new Worker(adapter, model ?? p?.Model, goodFor, p?.FallbackModels, p?.Scope?.Owns);
    }

    public Func<Task<bool>> ClaudeSignedIn { get; set; } = AgentCatalog.IsClaudeSignedInAsync;

    // The models that can be used now, strongest first. Empty = NEXUS knows none of them.
    public async Task<IReadOnlyList<RankedModel>> RankedModelsAsync(NexusSettings s) => BestModel.Ranked(
        await UsableAsync("claude", s) && await ClaudeSignedIn(),
        await UsableAsync("opencode", s) ? s.Providers : []);

    // Those that decide most about the result choose first.
    private static readonly string[] ChoosesFirst = [Roles.Designer, Roles.Assurance, Roles.Tester, Roles.Lawyer, Roles.Researcher];

    // What each role set to Auto gets. A role with a model of its own keeps it, and counts. Nothing known = no entry.
    public static IReadOnlyDictionary<string, RankedModel> AutoModels(NexusSettings s, string agent, string? model, IReadOnlyList<RankedModel> ranked)
    {
        var on = ChoosesFirst.Select(s.RoleOf).Where(r => r.Enabled).ToLookup(r => r.Agent == RoleChoice.Auto);
        var taken = on[false].Select(r => (r.Agent ?? agent, r.Agent is null ? r.Model ?? model : r.Model));
        return on[true].Zip(BestModel.Share(ranked, taken, on[true].Count(), s.RolesPerModel)).ToDictionary(x => x.First.Role, x => x.Second);
    }

    // Whoever chose a model on their own computer may not want the code to leave it: then only such a model takes over.
    public static IReadOnlyList<RankedModel> StayLocal(IReadOnlyList<RankedModel> ranked, string agent, NexusSettings s)
    {
        // In doubt the code stays: the first model counts as local then, and those that could follow do not.
        bool Local(string a, bool unknown) => s.Providers.Any(p => AgentRef.ApiPrefix + p.Id == a && p.IsLocal(unknown));
        return Local(agent, true) ? ranked.Where(r => Local(r.Agent, false)).ToList() : ranked;
    }

    private async Task<IReadOnlyList<Worker>> NextAsync(IAgentAdapter adapter, string? model, IReadOnlyList<RankedModel> ranked, NexusSettings s)
    {
        var next = new List<Worker>();
        if (adapter is StubAdapter) return next;
        ranked = await Task.Run(() => StayLocal(ranked, adapter.Type, s)); // may ask the name server
        foreach (var r in BestModel.Next(ranked, adapter.Type, model))
            if (await WorkerAsync(r.Agent, r.Model, "", s) is { } w) next.Add(w);
        return next;
    }

    // FR-36 coordinator, with the ones that step in when it fails: with "auto" OpenCode, and last Claude's next model.
    private async Task<ICoordinator?> SelectCoordinatorAsync(string choice, NexusSettings s, string? projectRoot, Action<string> moved)
    {
        var first = await SelectCoordinatorAsync(choice, s, projectRoot);
        if (first is not ClaudeCliCoordinator { Cli: "claude" }) return first;
        var all = new List<(string, ICoordinator)> { ("Claude Code", first) };
        // Its own default model: CoordinatorModel is a name for Claude Code here.
        if (choice == "auto" && await UsableAsync("opencode", s)) all.Add(("OpenCode", new ClaudeCliCoordinator(null, cli: "opencode", workingDirectory: projectRoot, guard: _guard)));
        if (BestModel.NameOf("claude", s.CoordinatorModel) != BestModel.NameOf("claude", "sonnet"))
            all.Add(("Claude Code, sonnet", new ClaudeCliCoordinator("sonnet", workingDirectory: projectRoot, guard: _guard)));
        return new BackupCoordinator(all, moved);
    }

    // "auto": Claude Code (best decomposition, §4.1) → OpenCode → stub.
    private async Task<ICoordinator?> SelectCoordinatorAsync(string choice, NexusSettings s, string? projectRoot)
    {
        ICoordinator Cli(string cli) => new ClaudeCliCoordinator(s.CoordinatorModel, cli: cli, workingDirectory: projectRoot, guard: _guard);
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

    // The consumer loop owns _db. Everyone else reads on a connection of their own: one
    // SqliteConnection is not safe to use from two threads. WAL lets them run side by side.
    private static async Task<T> ReadAsync<T>(Func<SqliteConnection, Task<T>> query)
    {
        using var db = DatabaseInitializer.CreateConnection(DatabaseInitializer.GetDbPath());
        return await query(db);
    }

    private async Task RequireStatusAsync(string taskId, TaskStatus expected)
    {
        var task = await ReadAsync(db => new TaskRepository(db).GetByIdAsync(taskId))
            ?? throw new InvalidOperationException($"No such task: {taskId}");
        if (task.Status != expected)
            throw new InvalidOperationException($"Task '{taskId}' is {task.Status}, expected {expected}.");
    }

    // UC-03 Alt 1a: what the Plan tab shows about one task.
    public async Task<TaskDetails> GetTaskDetailsAsync(string taskId)
    {
        var info = _orchestrator.GetTaskInfo(taskId);
        var instruction = (await ReadAsync(db => new TaskContextRepository(db).LoadAllAsync())).FirstOrDefault(c => c.TaskId == taskId)?.Instruction ?? "";
        var contract = "";
        foreach (var f in info?.ContractFiles ?? [])
        {
            var path = Path.Combine(info!.WorktreePath, f);
            if (File.Exists(path)) contract += $"// {f}\n{(await File.ReadAllTextAsync(path)).Trim()}\n\n";
        }
        return new TaskDetails(instruction, info?.WorktreePath ?? "", contract.Trim());
    }

    // UC-07 steps 1-2: the files an agent changed, without the diffs themselves.
    public async Task<IReadOnlyList<ChangedFile>> GetTaskFilesAsync(string taskId)
    {
        var info = RequireInfo(taskId);
        if (info.BaselineHash is null) return [];
        var files = await SessionGit.ChangesAsync(info.WorktreePath, info.BaselineHash, _cts.Token);
        // Contract files are committed before the agent starts, so they are not in this list.
        return files.Where(f => f.Path != "opencode.json").ToList();
    }

    public Task<IReadOnlyList<DiffLine>> GetTaskFileDiffAsync(string taskId, string file)
    {
        var info = RequireInfo(taskId);
        return SessionGit.DiffAsync(info.WorktreePath, info.BaselineHash, file, _cts.Token);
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
    // Throws ChecksOpenException while a check of the run has not passed, unless the user insists.
    public async Task<MergeOutcome> ApproveTaskAsync(string taskId, MergeResolution resolution = MergeResolution.Guard, bool despiteChecks = false)
    {
        await RequireStatusAsync(taskId, TaskStatus.Done);
        await RequireChecksAsync(taskId, despiteChecks);
        var info = RequireInfo(taskId);
        if (info.ProjectRoot is null) throw new InvalidOperationException("No project root configured.");

        var outcome = await WorktreeMerger.MergeAsync(
            info.ProjectRoot, info.WorktreePath, info.OwnsFiles, info.BaseCommitHash,
            $"nexus: merge {taskId}", _cts.Token, info.ContractFiles, resolution);

        _orchestrator.Close(taskId, approved: true);
        await _pipeline.PublishCriticalAsync(new TaskStatusChangedEvent(taskId, TaskStatus.Merged), _cts.Token);
        if (info.Shadow is not null) await info.Shadow.RemoveWorktreeAsync(taskId, _cts.Token);
        return outcome;
    }

    // UC-07 Alt 3b: discard the worktree, do not merge.
    public async Task RejectTaskAsync(string taskId)
    {
        await RequireStatusAsync(taskId, TaskStatus.Done);
        var info = RequireInfo(taskId);
        _orchestrator.Close(taskId, approved: false);
        await _pipeline.PublishCriticalAsync(new TaskStatusChangedEvent(taskId, TaskStatus.Rejected), _cts.Token);
        if (info.Shadow is not null) await info.Shadow.RemoveWorktreeAsync(taskId, _cts.Token);
    }

    // UC-07 Alt 3a: respawn the agent with the developer's feedback.
    public async Task RequestFixAsync(string taskId, string feedback)
    {
        await RequireStatusAsync(taskId, TaskStatus.Done);
        await _orchestrator.RequestFixAsync(taskId, feedback, _cts.Token);
    }

    private async Task RequireChecksAsync(string taskId, bool despiteChecks)
    {
        var all = (await ReadAsync(db => new TaskRepository(db).LoadAllAsync())).ToList();
        var task = all.First(t => t.Id == taskId);
        var run = all.Where(t => t.RunId == task.RunId && t.Id != taskId).ToList();
        if (task.Role == Roles.Tester)
        {
            // Its tests use the agents' code; alone they would not even compile.
            if (run.Any(t => t is { Role: Roles.Builder, Status: TaskStatus.Done }))
                throw new InvalidOperationException("Approve the subtasks first. These tests need their code.");
            return;
        }
        if (despiteChecks) return;
        var open = run.Where(t => Roles.Get(t.Role).Checks && t.Status is not (TaskStatus.Passed or TaskStatus.Done or TaskStatus.Merged or TaskStatus.Rejected)).ToList();
        if (open.Count > 0)
            throw new ChecksOpenException(string.Join("\n", open.Select(t => Roles.Get(t.Role).Name + t.Status switch
            {
                TaskStatus.Flagged => " found problems.", TaskStatus.Failed or TaskStatus.Escalated => " could not finish.", _ => " is not finished yet.",
            })));
    }

    // A check found problems: hand them to the agents whose files it names.
    public Task<IReadOnlyList<string>> SendFindingsAsync(string checkId) => _orchestrator.SendFindingsAsync(checkId, _cts.Token);
    public Task RerunCheckAsync(string checkId) => _orchestrator.RerunCheckAsync(checkId, _cts.Token);

    public Task<IReadOnlyList<GuardNotice>> GuardLogAsync() => ReadAsync(db => new GuardRepository(db).LatestAsync(100));

    private void Log(string message) => ActivityLogged?.Invoke(message);

    private static string Tail(string text, int max) =>
        text.Length <= max ? text.Trim() : "…" + text[^max..].Trim();

    private async Task HandleEventAsync(StateEvent evt)
    {
        // This is the ONLY place that writes to SQLite
        switch (evt)
        {
            case ProjectSavedEvent e: await _workspace.SaveProjectAsync(e.Project); break;
            case ProjectRemovedEvent e: await _workspace.RemoveProjectAsync(e.Path); break;
            case SessionSavedEvent e: await _workspace.SaveSessionAsync(e.Session); break;
            case MessageSavedEvent e: await _workspace.SaveMessageAsync(e.Message); break;
            case TurnEndedEvent e:
                await RememberAsync(e.SessionId, async (memory, s) => memory.SaveChat(s, await _workspace.LoadMessagesAsync(s.Id)));
                break;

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
                    if (e.NewStatus is not (TaskStatus.Pending or TaskStatus.Running or TaskStatus.Orphaned)) await RememberRunAsync(existing.RunId);
                    // UC-07 step 6: the dev's decision goes into the run's JSON history.
                    if (e.NewStatus is TaskStatus.Merged or TaskStatus.Rejected)
                        await ExportRunHistoryAsync(existing.RunId);
                }
                break;

            case TaskReportEvent e:
                if (await _taskRepo.GetByIdAsync(e.TaskId) is { } reported)
                {
                    await _taskRepo.UpsertAsync(reported with { Report = e.Report });
                    TaskReported?.Invoke(e.TaskId, e.Report);
                    if (Roles.Get(reported.Role).Early && await _guardRepo.SessionOfAsync(e.TaskId) is { } where)
                    {
                        var request = (await _contextRepo.LoadAllAsync()).FirstOrDefault(c => c.TaskId == e.TaskId)?.Instruction ?? "";
                        await RememberAsync(where, (memory, _) => { memory.SaveReport(reported.Role, request, e.Report); return Task.CompletedTask; });
                    }
                }
                break;

            case GuardNoticeEvent e:
                await _guardRepo.SaveAsync(e.Notice);
                await NoteGuardAsync(e.Notice);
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

            case TaskMovedEvent e:
                if (await _taskRepo.GetByIdAsync(e.TaskId) is { } moved)
                {
                    await _taskRepo.UpsertAsync(moved with { AgentId = e.AgentId, Model = e.Model });
                    TaskMoved?.Invoke(e.TaskId, e.AgentId, e.Model);
                    static string Who(string agent, string? model) => model is null ? AgentName(agent) : $"{AgentName(agent)}, {model}";
                    var name = moved.Role == Roles.Builder ? moved.Id : $"the {Roles.Get(moved.Role).Name.ToLowerInvariant()}'s work";
                    var text = $"{Who(moved.AgentId, moved.Model)} {e.Why}. {Who(e.AgentId, e.Model)} takes over {name}.";
                    Log(text);
                    if (await _guardRepo.SessionOfAsync(e.TaskId) is { } home) _ = PostAsync(ChatMessage.New(home, "note", "", text));
                }
                break;

            case TaskNoteEvent e:
                if (await _taskRepo.GetByIdAsync(e.TaskId) is { } noted)
                {
                    var text = $"{(noted.Role == Roles.Builder ? noted.Id : Roles.Get(noted.Role).Name)}: {AgentName(noted.AgentId)} {e.Text}";
                    Log(text);
                    if (await _guardRepo.SessionOfAsync(e.TaskId) is { } home) _ = PostAsync(ChatMessage.New(home, "note", "", text));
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
                break;

            case RunStartedEvent e:
                await _runMetaRepo.InsertAsync(new Nexus.State.Repositories.RunMeta(
                    e.RunId, e.Instruction, e.Modules, DateTimeOffset.UtcNow, e.BaseCommitHash, null));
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

    // The log has everything. The conversation gets one line per agent and reason, or a stubborn
    // agent would fill it; what the user answered themself needs no line.
    private readonly HashSet<string> _noted = new(StringComparer.Ordinal);
    private async Task NoteGuardAsync(GuardNotice n)
    {
        Log($"[Guard] '{n.Owner}' {n.Outcome}: it {n.Reason}. {n.Tool} {Tail(n.Detail, 300)}");
        if (n.Outcome != "blocked" || !_noted.Add($"{n.Owner}|{n.Reason}") || await _guardRepo.SessionOfAsync(n.Owner) is not { } session) return;
        var who = n.Owner == session ? AgentName(n.Agent) : $"{AgentName(n.Agent)} ({n.Owner})";
        var m = ChatMessage.New(session, "note", "Guard", $"The guard stopped {who}: it {n.Reason}.\n{n.Tool} {Tail(n.Detail, 300)}");
        await _workspace.SaveMessageAsync(m); // written here, not through the pipeline: this is its consumer
        MessageChanged?.Invoke(m);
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

    // The project's .nexus folder. If it can't be written, the work still goes on.
    private async Task RememberAsync(string sessionId, Func<TeamMemory, Session, Task> write)
    {
        if ((await _workspace.LoadSessionsAsync()).FirstOrDefault(s => s.Id == sessionId) is not { ProjectPath.Length: > 0 } session) return;
        try { await write(new TeamMemory(session.ProjectPath), session); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Log($"Could not write the team's memory in {session.ProjectPath}: {ex.Message}"); }
    }

    // Whenever everyone in a run has settled, and again when the user approves or rejects.
    private async Task RememberRunAsync(string runId)
    {
        if (runId.Length == 0 || await _runMetaRepo.GetByIdAsync(runId) is not { } meta) return;
        var tasks = (await _taskRepo.LoadAllAsync()).Where(t => t.RunId == runId).ToList();
        if (tasks.Any(t => t.Status is TaskStatus.Pending or TaskStatus.Running or TaskStatus.Orphaned)
            || await _guardRepo.SessionOfAsync(tasks[0].Id) is not { } session) return;
        var asked = (await _contextRepo.LoadAllAsync()).ToDictionary(c => c.TaskId, c => c.Instruction);
        await RememberAsync(session, (memory, s) =>
        {
            memory.SaveRun(runId, meta.StartedAt, s, meta.Instruction, tasks.Select(t => (t, asked.GetValueOrDefault(t.Id, ""))).ToList());
            return Task.CompletedTask;
        });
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
