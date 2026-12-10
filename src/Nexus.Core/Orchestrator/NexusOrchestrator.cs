using System.Collections.Concurrent;
using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.Pipeline;
using Nexus.Core.Settings;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.Core.Orchestrator;

// What the review/merge side (UC-07/08) needs to know about a task this orchestrator ran.
public sealed record TaskRunInfo(
    string TaskId, string WorktreePath, string? BaselineHash, string[] OwnsFiles,
    string[] ContractFiles, string? ProjectRoot, string? BaseCommitHash, ShadowRepo? Shadow);

public sealed class NexusOrchestrator
{
    // Everything a run was started with — snapshotted at submit so a settings change only
    // affects the next run (UC-09 postcondition).
    private sealed record RunContext(
        string RunId, IAgentAdapter Adapter, ShadowRepo? Shadow, string? ProjectRoot,
        NexusSettings Settings, SemaphoreSlim Slots)
    {
        public string? BaseCommitHash { get; set; }
    }

    private sealed class TaskState(TaskItem item, string instruction, RunContext run)
    {
        public TaskItem Item { get; } = item;
        public string Instruction { get; } = instruction;
        public RunContext Run { get; } = run;
        public string? Baseline { get; set; }
        public string? InterfacePath { get; set; }
        public string? TestPath { get; set; }
        public int Retries { get; set; }
        public int ModelIndex { get; set; }
        public CancellationTokenSource? AttemptCts { get; set; }
        public string? ResumeHint { get; set; } // first attempt after a NEXUS restart
        public bool DepsPulled { get; set; }
    }

    private ICoordinator _coordinator;
    private IAgentAdapter _adapter;
    private ShadowRepo? _shadowRepo;
    private string? _projectRoot;
    private NexusSettings _settings;
    private readonly IEventSink _sink;
    private readonly SemaphoreSlim _gitLock = new(1, 1); // dependency commits/merges touch shared worktrees
    private readonly WorkerReportBridge? _bridge;
    private readonly ConcurrentDictionary<string, TaskState> _tasks = new(StringComparer.Ordinal);

    public NexusOrchestrator(ICoordinator coordinator, IAgentAdapter adapter, IEventSink sink,
        ShadowRepo? shadowRepo = null, string? projectRoot = null, WorkerReportBridge? bridge = null,
        NexusSettings? settings = null)
    {
        _coordinator = coordinator;
        _adapter = adapter;
        _sink = sink;
        _shadowRepo = shadowRepo;
        _projectRoot = projectRoot;
        _bridge = bridge;
        _settings = settings ?? new NexusSettings();
    }

    // UC-09: new settings / adapter / project apply to the next SubmitAsync; tasks already
    // running keep the context they were started with.
    public void Reconfigure(ICoordinator coordinator, IAgentAdapter adapter, ShadowRepo? shadowRepo,
        string? projectRoot, NexusSettings settings)
    {
        _coordinator = coordinator;
        _adapter = adapter;
        _shadowRepo = shadowRepo;
        _projectRoot = projectRoot;
        _settings = settings;
    }

    public TaskRunInfo? GetTaskInfo(string taskId)
    {
        if (!_tasks.TryGetValue(taskId, out var s)) return null;
        string[] contractFiles = new[] { s.InterfacePath, s.TestPath }.OfType<string>().ToArray();
        return new TaskRunInfo(taskId, WorktreePathOf(s), s.Baseline, s.Item.OwnsFiles, contractFiles,
            s.Run.ProjectRoot, s.Run.BaseCommitHash, s.Run.Shadow);
    }

    public async Task SubmitAsync(string instruction, CancellationToken ct)
    {
        var coordinator = _coordinator;
        var run = new RunContext(Guid.NewGuid().ToString("N"), _adapter, _shadowRepo, _projectRoot,
            _settings, new SemaphoreSlim(Math.Max(1, _settings.MaxConcurrent)));

        if (run.Settings.CoordinatorModelWarning() is { } warning)
            await _sink.PublishCriticalAsync(new ActivityEvent($"[Warning] {warning}"), ct);

        var subTasks = await coordinator.DecomposeAsync(instruction, ct);

        var cycle = FindCycle(subTasks);
        if (cycle is not null)
            throw new InvalidOperationException($"Circular dependency detected: {cycle}");

        // FR-29: snapshot project HEAD before anything else — it must be the same commit the
        // worktrees fork from, or a dev commit landing in between would escape the guard.
        if (run.ProjectRoot is not null)
            run.BaseCommitHash = await ShadowRepo.TryGetProjectHeadHashAsync(run.ProjectRoot, ct);

        // FR-27: prepare shadow repo and per-module worktrees before spawning agents.
        if (run.Shadow is not null)
        {
            await run.Shadow.EnsureInitializedAsync(ct);
            var baseRef = run.ProjectRoot is null
                ? ShadowRepo.RootBranch
                : await run.Shadow.ImportProjectHeadAsync(run.ProjectRoot, ct);
            foreach (var s in subTasks)
                await run.Shadow.ResetWorktreeAsync(s.ModuleName, baseRef, ct);
        }

        var agentId = run.Adapter.Type;
        var states = subTasks
            .Select(s => new TaskState(
                new TaskItem(s.ModuleName, agentId, TaskStatus.Pending, 0, s.OwnsFiles, s.DependsOn, 0, run.RunId),
                s.Instruction, run))
            .ToList();

        // FR-03: generate Java interface + JUnit test for each module (UC-01 step 5).
        // Dependencies first, and a dependent's prompt carries their interfaces — generated
        // in isolation, a dependent's test guesses the dependency's types and contradicts it.
        var contracts = new Dictionary<string, ContractGenerationResult>(StringComparer.Ordinal);
        foreach (var (s, state) in DependenciesFirst(subTasks.Zip(states).ToList()))
        {
            var depContracts = s.DependsOn.Where(contracts.ContainsKey).Select(d => contracts[d]).ToList();
            var contract = await coordinator.GenerateContractAsync(
                depContracts.Count == 0 ? s : s with { Instruction = s.Instruction + DependencyContext(depContracts) }, ct);
            contracts[s.ModuleName] = contract;
            state.InterfacePath = contract.InterfacePath;
            state.TestPath = contract.TestPath;
            if (run.Shadow is not null)
            {
                var worktreePath = run.Shadow.GetWorktreePath(s.ModuleName);
                await WriteContractFilesAsync(worktreePath, contract, ct);

                // FR-12 scope-guard baseline: commit contract files now so they never show
                // up as "agent-touched" when we diff the worktree after the agent runs.
                state.Baseline = await WorktreeScopeGuard.CommitBaselineAsync(
                    worktreePath, $"nexus: contract for {s.ModuleName}", ct);
            }
            await _sink.PublishCriticalAsync(
                new ContractPublishedEvent(contract.Module, "interface", contract.InterfacePath), ct);
        }

        foreach (var state in states)
        {
            _tasks[state.Item.Id] = state;
            await _sink.PublishCriticalAsync(new TaskContextSavedEvent(new TaskContextRecord(
                state.Item.Id, run.RunId, state.Instruction, state.Baseline, state.InterfacePath,
                state.TestPath, run.ProjectRoot, run.BaseCommitHash)), ct);
            await _sink.PublishCriticalAsync(new TaskCreatedEvent(state.Item), ct);
        }

        var modules = states.Select(s => s.Item.Id).ToArray();
        await _sink.PublishCriticalAsync(
            new RunStartedEvent(run.RunId, instruction, modules, run.BaseCommitHash), ct);

        _ = Task.Run(() => RunAllAsync(run, states, ct), ct)
              .ContinueWith(
                  t => ReportRunFailure(t.Exception!, run.RunId, states),
                  CancellationToken.None,
                  TaskContinuationOptions.OnlyOnFaulted,
                  TaskScheduler.Default);
    }

    // Dependency-driven scheduler: a task starts as soon as all its dependencies are Done
    // (FR-15) and a slot is free (FR-35, inside RunTaskAsync). A failed dependency fails its
    // dependents instead of leaving the run waiting forever.
    private async Task RunAllAsync(RunContext run, List<TaskState> states, CancellationToken ct,
        IEnumerable<string>? alreadyDone = null, IEnumerable<string>? alreadyFailed = null)
    {
        var done = new HashSet<string>(alreadyDone ?? [], StringComparer.Ordinal);
        var failed = new HashSet<string>(alreadyFailed ?? [], StringComparer.Ordinal);
        var pending = new List<TaskState>(states);
        var running = new Dictionary<Task<bool>, string>();

        while (pending.Count > 0 || running.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            List<TaskState> blocked;
            while ((blocked = pending.Where(s => s.Item.DependsOn.Any(failed.Contains)).ToList()).Count > 0)
                foreach (var s in blocked)
                {
                    pending.Remove(s);
                    failed.Add(s.Item.Id);
                    await FailWithoutRunningAsync(s.Item.Id,
                        $"not started — dependency {string.Join(", ", s.Item.DependsOn.Where(failed.Contains))} failed", ct);
                }

            foreach (var s in pending.Where(s => s.Item.DependsOn.All(done.Contains)).ToList())
            {
                pending.Remove(s);
                running[RunTaskAsync(s, null, ct)] = s.Item.Id;
            }

            if (running.Count == 0)
            {
                // Whatever is left depends on a module that isn't part of this run.
                foreach (var s in pending)
                {
                    failed.Add(s.Item.Id);
                    await FailWithoutRunningAsync(s.Item.Id, "not started — depends on an unknown module", ct);
                }
                break;
            }

            var finished = await Task.WhenAny(running.Keys);
            var id = running[finished];
            running.Remove(finished);
            if (await finished) done.Add(id); else failed.Add(id);
        }

        await _sink.PublishCriticalAsync(
            new RunCompletedEvent(run.RunId, done.ToArray(), failed.ToArray(), DateTimeOffset.UtcNow), ct);
    }

    private async Task FailWithoutRunningAsync(string taskId, string reason, CancellationToken ct)
    {
        await _sink.PublishCriticalAsync(new ActivityEvent($"Task '{taskId}' {reason}"), ct);
        await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(taskId, TaskStatus.Failed), ct);
    }

    // UC-06: attempt → on failure decide retry (with resume_hint), failover, fail or escalate.
    private async Task<bool> RunTaskAsync(TaskState s, string? hint, CancellationToken ct)
    {
        var id = s.Item.Id;
        var settings = s.Run.Settings;
        await s.Run.Slots.WaitAsync(ct);
        hint ??= s.ResumeHint;
        s.ResumeHint = null;
        try
        {
            try
            {
                await PullDependenciesAsync(s, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return await EscalateAsync(s, $"could not bring in dependency code: {Truncate(ex.Message, 300)}", ct);
            }

            while (true)
            {
                var result = await RunAttemptAsync(s, hint, ct);
                await _sink.PublishCriticalAsync(new TaskCompletedEvent(id, result.Success, result.Error), ct);

                if (result.Success)
                {
                    await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(id, TaskStatus.Done), ct);
                    return true;
                }

                var reason = Truncate(result.Error ?? "unknown error", 300);

                if (!result.IsRetryable)
                {
                    // UC-02 E2 / UC-05 E3: a scope or test-tamper violation is a hard reject.
                    await _sink.PublishCriticalAsync(new ActivityEvent($"Task '{id}' rejected ({result.Kind}): {reason}"), ct);
                    await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(id, TaskStatus.Failed), ct);
                    return false;
                }

                if (result.Kind == FailureKind.Quota)
                {
                    // FR-26: retrying the same model on a quota error is pointless — fail over.
                    if (s.ModelIndex >= settings.FallbackModels.Length)
                        return await EscalateAsync(s, $"quota exhausted and no fallback model left: {reason}", ct);
                    s.ModelIndex++;
                    await _sink.PublishCriticalAsync(
                        new ActivityEvent($"Task '{id}' hit quota — failing over to model '{CurrentModel(s)}'"), ct);
                }

                if (s.Retries >= settings.MaxRetries)
                    return await EscalateAsync(s, $"failed after {s.Retries} retries: {reason}", ct);

                if (result.Kind == FailureKind.Orphaned)
                    await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(id, TaskStatus.Orphaned), ct);

                s.Retries++;
                hint = await BuildResumeHintAsync(s, result, ct);
                await _sink.PublishCriticalAsync(new TaskRetryingEvent(id, s.Retries, $"{result.Kind}: {reason}"), ct);
            }
        }
        finally
        {
            s.Run.Slots.Release();
        }
    }

    private async Task<bool> EscalateAsync(TaskState s, string reason, CancellationToken ct)
    {
        await _sink.PublishCriticalAsync(new ActivityEvent($"Task '{s.Item.Id}' ESCALATED — needs you: {reason}"), ct);
        await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(s.Item.Id, TaskStatus.Escalated), ct);
        return false;
    }

    private async Task<AgentRunResult> RunAttemptAsync(TaskState s, string? hint, CancellationToken ct)
    {
        var id = s.Item.Id;
        await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(id, TaskStatus.Running), ct);

        var worktreePath = WorktreePathOf(s);
        if (_bridge is not null && s.Baseline is not null)
            _bridge.Register(new TaskExecutionContext(id, worktreePath, s.Baseline, s.Item.OwnsFiles,
                s.TestPath is null ? null : [s.TestPath], s.Run.Settings.ScopeLimit));

        var agentTask = new AgentTask(id, s.Instruction, s.Item.OwnsFiles, worktreePath, hint, CurrentModel(s),
            s.InterfacePath, s.TestPath);

        var agentId = AgentInfo.ForTask(id);
        await _sink.PublishCriticalAsync(new AgentRegisteredEvent(new AgentInfo(
            agentId, s.Run.Adapter.Type, s.Run.Adapter.Source, AgentLiveStatus.Alive, DateTimeOffset.UtcNow)), ct);

        var result = await RunAdapterAsync(s, agentTask, ct);
        // FR-30: finished cleanly → IDLE; died or failed → DISCONNECTED.
        await _sink.PublishCriticalAsync(new AgentStatusChangedEvent(agentId,
            result.Success ? AgentLiveStatus.Idle : AgentLiveStatus.Disconnected), ct);
        return result;
    }

    private async Task<AgentRunResult> RunAdapterAsync(TaskState s, AgentTask agentTask, CancellationToken ct)
    {
        var id = s.Item.Id;
        using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        s.AttemptCts = attemptCts;
        try
        {
            return await s.Run.Adapter.RunAsync(agentTask, attemptCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Only HandleHeartbeatLostAsync cancels an attempt without cancelling the app.
            return new AgentRunResult(id, false, null, "",
                $"no heartbeat or progress for >{HeartbeatWatchdog.OrphanThreshold.TotalSeconds:0}s — agent presumed dead",
                FailureKind.Orphaned);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AgentRunResult(id, false, null, "", $"adapter error: {ex.Message}", FailureKind.NoReport);
        }
        finally
        {
            s.AttemptCts = null;
        }
    }

    // FR-23 → UC-06: called by the watchdog when a Running task went silent.
    public async Task HandleHeartbeatLostAsync(string taskId)
    {
        if (_tasks.TryGetValue(taskId, out var s))
        {
            // Silence during report_done's compile+test is NEXUS working, not the agent dying.
            if (_bridge?.IsVerifying(taskId) == true) return;
            try { s.AttemptCts?.Cancel(); } catch (ObjectDisposedException) { }
            return;
        }

        // Running in the DB but unknown here: its context was never persisted (a task from
        // before FR-45 persistence existed), so it can't be respawned.
        await EscalateUnresumableAsync(taskId);
    }

    private async Task EscalateUnresumableAsync(string taskId)
    {
        await _sink.PublishCriticalAsync(new ActivityEvent(
            $"Task '{taskId}' was open when NEXUS last exited and has no saved context — resubmit it."));
        await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(taskId, TaskStatus.Escalated));
    }

    // FR-45 / NFR-R2: after a restart, rebuild per-task state from SQLite. Done tasks become
    // reviewable again; Pending/Running/Orphaned ones are rescheduled with the current adapter
    // and settings, continuing from the WIP left in their worktree (NFR-R1).
    public async Task RestoreAsync(IReadOnlyList<TaskItem> allTasks,
        IReadOnlyDictionary<string, TaskContextRecord> contexts, CancellationToken ct)
    {
        static bool Open(TaskStatus s) => s is TaskStatus.Pending or TaskStatus.Running or TaskStatus.Orphaned;

        foreach (var runTasks in allTasks.GroupBy(t => t.RunId))
        {
            RunContext? run = null;
            var resumable = new List<TaskState>();
            foreach (var t in runTasks.Where(t => Open(t.Status) || t.Status == TaskStatus.Done))
            {
                if (!contexts.TryGetValue(t.Id, out var c) || c.RunId != t.RunId)
                {
                    if (Open(t.Status)) await EscalateUnresumableAsync(t.Id);
                    continue;
                }

                run ??= new RunContext(t.RunId, _adapter,
                    c.ProjectRoot is null ? null : new ShadowRepo(Path.Combine(c.ProjectRoot, ".nexus")),
                    c.ProjectRoot, _settings, new SemaphoreSlim(Math.Max(1, _settings.MaxConcurrent)))
                    { BaseCommitHash = c.BaseCommitHash };

                var state = new TaskState(t, c.Instruction, run)
                {
                    Baseline = c.BaselineHash, InterfacePath = c.InterfacePath, TestPath = c.TestPath,
                    Retries = t.RetryCount,
                };
                _tasks[t.Id] = state;
                if (!Open(t.Status)) continue;

                // Worktree gone (deleted, moved project) → nothing to continue from, and every
                // respawn would fail the same way. Hand it to the dev instead of burning retries.
                if (run.Shadow is not null && !Directory.Exists(WorktreePathOf(state)))
                {
                    _tasks.TryRemove(t.Id, out _);
                    await _sink.PublishCriticalAsync(new ActivityEvent(
                        $"Task '{t.Id}' can't resume — its worktree {WorktreePathOf(state)} no longer exists."), ct);
                    await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(t.Id, TaskStatus.Escalated), ct);
                    continue;
                }

                if (t.Status != TaskStatus.Pending)
                {
                    state.ResumeHint = "NEXUS restarted while this task was running. Your previous partial " +
                                       "work is still in the worktree — review it and continue.";
                    await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(t.Id, TaskStatus.Pending), ct);
                }
                resumable.Add(state);
            }

            if (run is null || resumable.Count == 0) continue;

            var settled = runTasks.Where(t => !Open(t.Status)).ToList();
            var done = settled.Where(t => t.Status is TaskStatus.Done or TaskStatus.Merged).Select(t => t.Id);
            var failed = settled.Where(t => t.Status is not (TaskStatus.Done or TaskStatus.Merged)).Select(t => t.Id);
            await _sink.PublishCriticalAsync(new ActivityEvent(
                $"Resuming {resumable.Count} unfinished task(s) of run {run.RunId[..Math.Min(8, run.RunId.Length)]}"), ct);

            var states = resumable;
            _ = Task.Run(() => RunAllAsync(run, states, ct, done, failed), ct)
                  .ContinueWith(t => ReportRunFailure(t.Exception!, run.RunId, states),
                      CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    // UC-07 Alt 3a: respawn a Done task with the developer's review feedback as the hint.
    public async Task RequestFixAsync(string taskId, string feedback, CancellationToken ct)
    {
        if (!_tasks.TryGetValue(taskId, out var s))
            throw new InvalidOperationException($"Task '{taskId}' is not known to this session (NEXUS restarted?) — resubmit it.");

        s.Retries = 0; // a dev-requested fix gets a fresh retry budget
        await _sink.PublishCriticalAsync(new TaskRetryingEvent(taskId, 0, $"request-fix: {feedback}"), ct);
        var hint = $"resume_hint:\n  original_task: {s.Instruction}\n  contract: {s.InterfacePath}\n" +
                   $"  test_file: {s.TestPath}\n  developer_feedback: {feedback}";

        _ = Task.Run(() => RunTaskAsync(s, hint, ct), ct).ContinueWith(
            t => _sink.PublishCriticalAsync(new ActivityEvent(
                $"[Error] request-fix for '{taskId}' crashed: {t.Exception!.GetBaseException().Message}")).AsTask(),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private static IEnumerable<(SubTask Sub, TaskState State)> DependenciesFirst(List<(SubTask Sub, TaskState State)> items)
    {
        var known = items.Select(i => i.Sub.ModuleName).ToHashSet(StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        while (done.Count < items.Count) // acyclic (FindCycle ran), so every pass emits ≥ 1
            foreach (var i in items.Where(i => !done.Contains(i.Sub.ModuleName)
                         && i.Sub.DependsOn.All(d => done.Contains(d) || !known.Contains(d))).ToList())
            {
                done.Add(i.Sub.ModuleName);
                yield return i;
            }
    }

    private static string DependencyContext(IEnumerable<ContractGenerationResult> deps) =>
        "\n\nThis module depends on the modules below. Their interfaces already exist exactly as shown " +
        "(an implementation class will exist too). Use these exact type names and signatures; in the test, " +
        "depend on these interfaces — never assume a type is an interface or a class beyond what is shown:\n" +
        string.Join("\n", deps.Select(d => $"--- {d.InterfacePath} ---\n{d.InterfaceCode}"));

    // FR-15: a dependent task waits for its dependencies, so it must also SEE their code — its
    // worktree was forked from project HEAD at submit time. Commit each finished dependency's
    // work and merge it in, then move the scope baseline past the merge so those files don't
    // count as this agent's changes. Approving the dependent still merges only its own files.
    // ponytail: a dependency approved (worktree + branch removed) before the dependent starts
    // is skipped — its code is in the project, but not in this older fork.
    private async Task PullDependenciesAsync(TaskState s, CancellationToken ct)
    {
        if (s.DepsPulled || s.Item.DependsOn.Length == 0 || s.Run.Shadow is null || s.Baseline is null)
            return;

        var worktree = WorktreePathOf(s);
        await _gitLock.WaitAsync(ct);
        try
        {
            foreach (var dep in s.Item.DependsOn)
            {
                if (!_tasks.TryGetValue(dep, out var d) || !Directory.Exists(WorktreePathOf(d)))
                {
                    await _sink.PublishCriticalAsync(new ActivityEvent(
                        $"Task '{s.Item.Id}': dependency '{dep}' has no worktree any more — not merged in."), ct);
                    continue;
                }
                var depHead = await WorktreeScopeGuard.CommitBaselineAsync(WorktreePathOf(d), $"nexus: {dep} done", ct);
                // The merge commit IS the new baseline. Never `add -A` here: after a restart the
                // worktree may hold the agent's unfinished work, which must stay "changed".
                s.Baseline = await WorktreeScopeGuard.MergeAsync(worktree, depHead, $"nexus: bring in {dep}", ct);
            }
            s.DepsPulled = true;
        }
        finally
        {
            _gitLock.Release();
        }

        await _sink.PublishCriticalAsync(new TaskContextSavedEvent(new TaskContextRecord(
            s.Item.Id, s.Run.RunId, s.Instruction, s.Baseline, s.InterfacePath,
            s.TestPath, s.Run.ProjectRoot, s.Run.BaseCommitHash)), ct);
    }

    // §13 resume_hint: self-contained context for a one-shot respawn. NEXUS computes
    // work_done itself — workers have no shell, so they can't commit WIP checkpoints.
    private static async Task<string> BuildResumeHintAsync(TaskState s, AgentRunResult result, CancellationToken ct)
    {
        string workDone;
        try
        {
            workDone = s.Baseline is null
                ? "(no worktree baseline)"
                : await WorktreeScopeGuard.GetDiffAsync(WorktreePathOf(s), s.Baseline, null, ct);
            if (string.IsNullOrWhiteSpace(workDone)) workDone = "(no changes yet)";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            workDone = "(worktree unreadable — start from scratch)"; // UC-06 E1
        }

        // Prompts go on the command line (≈32K char limit on Windows) — keep the hint bounded.
        return $"resume_hint:\n  original_task: {s.Instruction}\n  contract: {s.InterfacePath}\n" +
               $"  test_file: {s.TestPath}\n  death_reason: {Truncate(result.Error ?? "", 3000)}\n" +
               $"  work_done: |\n{Truncate(workDone, 8000)}";
    }

    private static string? CurrentModel(TaskState s) =>
        s.ModelIndex == 0 ? s.Run.Settings.WorkerModel : s.Run.Settings.FallbackModels[s.ModelIndex - 1];

    private static string WorktreePathOf(TaskState s) =>
        s.Run.Shadow?.GetWorktreePath(s.Item.Id) ?? Path.Combine(".nexus", "worktrees", s.Item.Id);

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "\n…(truncated)";

    private void ReportRunFailure(AggregateException ex, string runId, List<TaskState> states)
    {
        _ = _sink.PublishCriticalAsync(new ActivityEvent(
            $"[Error] run {runId[..8]} crashed: {ex.GetBaseException().Message}")).AsTask();
        foreach (var s in states)
            _ = _sink.PublishCriticalAsync(new TaskStatusChangedEvent(s.Item.Id, TaskStatus.Failed)).AsTask();
        _ = _sink.PublishCriticalAsync(
            new RunCompletedEvent(runId, Array.Empty<string>(), states.Select(s => s.Item.Id).ToArray(), DateTimeOffset.UtcNow))
            .AsTask();
    }

    private static async Task WriteContractFilesAsync(
        string worktreePath, ContractGenerationResult contract, CancellationToken ct)
    {
        await WriteFileAsync(worktreePath, contract.InterfacePath, contract.InterfaceCode, ct);
        await WriteFileAsync(worktreePath, contract.TestPath, contract.TestCode, ct);
    }

    // Writes content to a path that must stay inside worktreePath.
    // Dual guard: cheap string check first, then GetFullPath normalisation.
    // Both are needed — the string check rejects obvious traversal early with a clear message;
    // GetFullPath catches normalisation edge cases (e.g. "src/./../../leak").
    private static async Task WriteFileAsync(
        string worktreePath, string relPath, string content, CancellationToken ct)
    {
        if (Path.IsPathRooted(relPath) || relPath.Split('/', '\\').Any(p => p == ".."))
            throw new InvalidOperationException(
                $"Contract path must be relative and must not traverse upward: {relPath}");

        var fullPath = Path.GetFullPath(Path.Combine(worktreePath, ToOsPath(relPath)));
        var baseDir = Path.GetFullPath(worktreePath) + Path.DirectorySeparatorChar;
        if (!fullPath.StartsWith(baseDir, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Contract path escapes the worktree boundary: {relPath}");

        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        // No BOM: javac rejects U+FEFF at the top of a source file ("illegal character").
        await File.WriteAllTextAsync(fullPath, content, ct);
    }

    private static string ToOsPath(string relativePath) =>
        relativePath.Replace('/', Path.DirectorySeparatorChar);

    // UC-01 Alt 4a: detect circular dependencies before spawning any tasks.
    // Returns a human-readable cycle path (e.g. "auth → booking → auth"), or null if clean.
    internal static string? FindCycle(IReadOnlyList<SubTask> tasks)
    {
        var graph = tasks.ToDictionary(t => t.ModuleName, t => t.DependsOn);
        var white = new HashSet<string>(tasks.Select(t => t.ModuleName));
        var gray = new HashSet<string>();

        foreach (var task in tasks)
        {
            if (!white.Contains(task.ModuleName)) continue;
            var path = new List<string>();
            if (DfsHasCycle(task.ModuleName, graph, white, gray, path))
                return string.Join(" → ", path);
        }
        return null;
    }

    internal static bool DfsHasCycle(string node, Dictionary<string, string[]> graph,
        HashSet<string> white, HashSet<string> gray, List<string> path)
    {
        white.Remove(node);
        gray.Add(node);
        path.Add(node);

        if (graph.TryGetValue(node, out var deps))
        {
            foreach (var dep in deps)
            {
                if (gray.Contains(dep)) { path.Add(dep); return true; }
                if (white.Contains(dep) && DfsHasCycle(dep, graph, white, gray, path)) return true;
            }
        }

        gray.Remove(node);
        path.RemoveAt(path.Count - 1);
        return false;
    }
}
