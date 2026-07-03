using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.Pipeline;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.Core.Orchestrator;

public sealed class NexusOrchestrator
{
    private readonly ICoordinator _coordinator;
    private readonly IAgentAdapter _adapter;
    private readonly IEventSink _sink;
    private readonly ShadowRepo? _shadowRepo;
    private readonly string? _projectRoot;
    private readonly WorkerReportBridge? _bridge;
    // taskId → instruction text; populated per SubmitAsync call, consumed in RunOneAsync
    private readonly Dictionary<string, string> _instructions = new(StringComparer.Ordinal);
    // taskId (module) → worktree HEAD hash right after contract files were committed;
    // the FR-12 scope-guard baseline for that task (see WorktreeScopeGuard).
    private readonly Dictionary<string, string> _baselineHashes = new(StringComparer.Ordinal);

    public NexusOrchestrator(ICoordinator coordinator, IAgentAdapter adapter, IEventSink sink,
        ShadowRepo? shadowRepo = null, string? projectRoot = null, WorkerReportBridge? bridge = null)
    {
        _coordinator = coordinator;
        _adapter = adapter;
        _sink = sink;
        _shadowRepo = shadowRepo;
        _projectRoot = projectRoot;
        _bridge = bridge;
    }

    public async Task SubmitAsync(string instruction, CancellationToken ct)
    {
        var subTasks = await _coordinator.DecomposeAsync(instruction, ct);

        var cycle = FindCycle(subTasks);
        if (cycle is not null)
            throw new InvalidOperationException($"Circular dependency detected: {cycle}");

        var runId = Guid.NewGuid().ToString("N");

        // FR-27: prepare shadow repo and per-module worktrees before spawning agents.
        if (_shadowRepo is not null)
        {
            await _shadowRepo.EnsureInitializedAsync(ct);
            foreach (var s in subTasks)
                await _shadowRepo.EnsureWorktreeAsync(s.ModuleName, ct);
        }

        // FR-03: generate Java interface + JUnit test for each module (UC-01 step 5).
        foreach (var s in subTasks)
        {
            var contract = await _coordinator.GenerateContractAsync(s, ct);
            if (_shadowRepo is not null)
            {
                var worktreePath = _shadowRepo.GetWorktreePath(s.ModuleName);
                await WriteContractFilesAsync(worktreePath, contract, ct);

                // FR-12 scope-guard baseline: commit contract files now so they never show
                // up as "agent-touched" when we diff the worktree after the agent runs.
                _baselineHashes[s.ModuleName] = await WorktreeScopeGuard.CommitBaselineAsync(
                    worktreePath, $"nexus: contract for {s.ModuleName}", ct);
            }
            await _sink.PublishCriticalAsync(
                new ContractPublishedEvent(contract.Module, "interface", contract.InterfacePath), ct);
        }

        var agentId = _adapter.Type;
        var modules = subTasks.Select(s => s.ModuleName).ToArray();
        var items = subTasks
            .Select(s => new TaskItem(s.ModuleName, agentId, TaskStatus.Pending, 0, s.OwnsFiles, s.DependsOn, 0, runId))
            .ToList();

        foreach (var s in subTasks)
            _instructions[s.ModuleName] = s.Instruction;

        foreach (var item in items)
            await _sink.PublishCriticalAsync(new TaskCreatedEvent(item), ct);

        // Instance ID is distinct from adapter type ("stub" → "stub-agent-1")
        var agentInfo = new AgentInfo(
            $"{agentId}-agent-1", _adapter.Type, _adapter.Source, AgentLiveStatus.Alive, DateTimeOffset.UtcNow);
        await _sink.PublishCriticalAsync(new AgentRegisteredEvent(agentInfo), ct);

        // FR-29: snapshot project HEAD before agents touch anything (dev-edit guard).
        string? baseCommitHash = null;
        if (_projectRoot is not null)
            baseCommitHash = await ShadowRepo.TryGetProjectHeadHashAsync(_projectRoot, ct);

        await _sink.PublishCriticalAsync(
            new RunStartedEvent(runId, instruction, modules, baseCommitHash), ct);

        _ = Task.Run(() => RunAllAsync(runId, items, ct), ct)
              .ContinueWith(
                  t => ReportRunFailure(t.Exception!, runId, items),
                  CancellationToken.None,
                  TaskContinuationOptions.OnlyOnFaulted,
                  TaskScheduler.Default);
    }

    private async Task RunAllAsync(string runId, List<TaskItem> items, CancellationToken ct)
    {
        var completed = new HashSet<string>();
        var failed = new HashSet<string>();
        var remaining = new List<TaskItem>(items);

        while (remaining.Count > 0 && !ct.IsCancellationRequested)
        {
            var eligible = remaining
                .Where(t => t.DependsOn.All(dep => completed.Contains(dep)))
                .ToList();

            if (eligible.Count == 0)
            {
                await Task.Delay(200, ct);
                continue;
            }

            var runTasks = eligible.Select(t => RunOneAsync(t, ct)).ToList();
            var results = await Task.WhenAll(runTasks);

            foreach (var result in results)
            {
                if (result.Success) completed.Add(result.TaskId);
                else failed.Add(result.TaskId);
                remaining.RemoveAll(t => t.Id == result.TaskId);
            }
        }

        await _sink.PublishCriticalAsync(
            new RunCompletedEvent(runId, completed.ToArray(), failed.ToArray(), DateTimeOffset.UtcNow), ct);
    }

    private async Task<AgentRunResult> RunOneAsync(TaskItem item, CancellationToken ct)
    {
        await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(item.Id, TaskStatus.Running), ct);

        var instruction = _instructions.TryGetValue(item.Id, out var text) ? text : item.Id;
        var worktreePath = _shadowRepo?.GetWorktreePath(item.Id) ?? Path.Combine(".nexus", "worktrees", item.Id);
        var agentTask = new AgentTask(item.Id, instruction, item.OwnsFiles, worktreePath);

        if (_bridge is not null && _baselineHashes.TryGetValue(item.Id, out var baseline))
            _bridge.Register(new TaskExecutionContext(item.Id, worktreePath, baseline, item.OwnsFiles));

        var result = await _adapter.RunAsync(agentTask, ct);

        var finalStatus = result.Success ? TaskStatus.Done : TaskStatus.Failed;
        await _sink.PublishCriticalAsync(new TaskCompletedEvent(item.Id, result.Success, result.Error), ct);
        await _sink.PublishCriticalAsync(new TaskStatusChangedEvent(item.Id, finalStatus), ct);

        return result;
    }

    private void ReportRunFailure(AggregateException ex, string runId, List<TaskItem> items)
    {
        System.Diagnostics.Debug.WriteLine(
            $"[NexusOrchestrator] RunAllAsync faulted: {ex.GetBaseException().Message}");
        foreach (var item in items)
            _ = _sink.PublishCriticalAsync(new TaskStatusChangedEvent(item.Id, TaskStatus.Failed)).AsTask();
        _ = _sink.PublishCriticalAsync(
            new RunCompletedEvent(runId, Array.Empty<string>(), items.Select(i => i.Id).ToArray(), DateTimeOffset.UtcNow))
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
        await File.WriteAllTextAsync(fullPath, content, System.Text.Encoding.UTF8, ct);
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
