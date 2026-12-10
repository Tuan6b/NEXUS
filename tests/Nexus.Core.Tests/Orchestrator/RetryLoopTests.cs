using System.Collections.Concurrent;
using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Orchestrator;
using Nexus.Core.Pipeline;
using Nexus.Core.Settings;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.Core.Tests.Orchestrator;

// UC-06 / FR-25/26/35 / FR-15: retry loop, escalation, failover, scheduling.
// StubCoordinator yields auth (no deps) and booking (depends on auth).
public sealed class RetryLoopTests
{
    private sealed class RecordingSink : IEventSink
    {
        public ConcurrentQueue<StateEvent> Events { get; } = new();
        public TaskCompletionSource<RunCompletedEvent> RunCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask PublishCriticalAsync(StateEvent evt, CancellationToken ct = default)
        {
            Events.Enqueue(evt);
            if (evt is RunCompletedEvent rc) RunCompleted.TrySetResult(rc);
            return ValueTask.CompletedTask;
        }

        public ValueTask PublishProgressAsync(ProgressEvent evt, CancellationToken ct = default) =>
            PublishCriticalAsync(evt, ct);

        public List<TaskStatus> StatusesOf(string id) =>
            Events.OfType<TaskStatusChangedEvent>().Where(e => e.TaskId == id).Select(e => e.NewStatus).ToList();
    }

    private sealed class FakeAdapter(Func<AgentTask, int, CancellationToken, Task<AgentRunResult>> run) : IAgentAdapter
    {
        private readonly ConcurrentDictionary<string, int> _attempts = new();
        public ConcurrentQueue<AgentTask> Calls { get; } = new();
        public string Type => "fake";
        public AgentSource Source => AgentSource.Cli;
        public Task<bool> DetectInstalledAsync() => Task.FromResult(true);

        public Task<AgentRunResult> RunAsync(AgentTask task, CancellationToken ct)
        {
            Calls.Enqueue(task);
            var attempt = _attempts.AddOrUpdate(task.TaskId, 1, (_, n) => n + 1);
            return run(task, attempt, ct);
        }
    }

    private static AgentRunResult Ok(AgentTask t) => new(t.TaskId, true, null, "", null);
    private static AgentRunResult Fail(AgentTask t, FailureKind kind) => new(t.TaskId, false, null, "", $"boom {kind}", kind);

    private static async Task<RunCompletedEvent> RunAsync(RecordingSink sink, IAgentAdapter adapter, NexusSettings? settings = null)
    {
        var orchestrator = new NexusOrchestrator(new StubCoordinator(), adapter, sink, settings: settings);
        await orchestrator.SubmitAsync("x", CancellationToken.None);
        return await sink.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task QualityGateFailure_RetriesWithResumeHint_ThenDone()
    {
        var sink = new RecordingSink();
        var adapter = new FakeAdapter((t, attempt, _) =>
            Task.FromResult(t.TaskId == "auth" && attempt == 1 ? Fail(t, FailureKind.QualityGate) : Ok(t)));

        var run = await RunAsync(sink, adapter);

        Assert.Contains("auth", run.DoneModules);
        Assert.Contains("booking", run.DoneModules);
        Assert.Single(sink.Events.OfType<TaskRetryingEvent>(), e => e.TaskId == "auth" && e.RetryCount == 1);
        var authCalls = adapter.Calls.Where(c => c.TaskId == "auth").ToList();
        Assert.Null(authCalls[0].ResumeHint);
        Assert.Contains("death_reason: boom QualityGate", authCalls[1].ResumeHint);
    }

    [Fact]
    public async Task ScopeViolation_FailsWithoutRetry_AndFailsDependents()
    {
        var sink = new RecordingSink();
        var adapter = new FakeAdapter((t, _, _) => Task.FromResult(Fail(t, FailureKind.ScopeViolation)));

        var run = await RunAsync(sink, adapter);

        Assert.Equal(["auth", "booking"], run.FailedModules.Order().ToArray());
        Assert.Single(adapter.Calls); // booking never spawned, auth never retried
        Assert.Empty(sink.Events.OfType<TaskRetryingEvent>());
        Assert.Equal(TaskStatus.Failed, sink.StatusesOf("booking").Last());
    }

    [Fact]
    public async Task RetriesExhausted_Escalates()
    {
        var sink = new RecordingSink();
        var adapter = new FakeAdapter((t, _, _) => Task.FromResult(Fail(t, FailureKind.AgentReported)));

        await RunAsync(sink, adapter, new NexusSettings { MaxRetries = 2 });

        Assert.Equal(3, adapter.Calls.Count(c => c.TaskId == "auth")); // 1 + 2 retries
        Assert.Equal(TaskStatus.Escalated, sink.StatusesOf("auth").Last());
    }

    [Fact]
    public async Task Quota_FailsOverToFallbackModel()
    {
        var sink = new RecordingSink();
        var adapter = new FakeAdapter((t, attempt, _) =>
            Task.FromResult(attempt == 1 ? Fail(t, FailureKind.Quota) : Ok(t)));

        await RunAsync(sink, adapter, new NexusSettings { WorkerModel = "big", FallbackModels = ["small"] });

        var auth = adapter.Calls.Where(c => c.TaskId == "auth").ToList();
        Assert.Equal("big", auth[0].Model);
        Assert.Equal("small", auth[1].Model);
    }

    [Fact]
    public async Task Quota_NoFallbackLeft_EscalatesImmediately()
    {
        var sink = new RecordingSink();
        var adapter = new FakeAdapter((t, _, _) => Task.FromResult(Fail(t, FailureKind.Quota)));

        await RunAsync(sink, adapter);

        Assert.Single(adapter.Calls);
        Assert.Equal(TaskStatus.Escalated, sink.StatusesOf("auth").Last());
    }

    [Fact]
    public async Task HeartbeatLost_KillsAttempt_MarksOrphaned_AndRespawns()
    {
        var sink = new RecordingSink();
        var firstAttemptStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new FakeAdapter(async (t, attempt, ct) =>
        {
            if (t.TaskId == "auth" && attempt == 1)
            {
                firstAttemptStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct); // a hung agent
            }
            return Ok(t);
        });
        var orchestrator = new NexusOrchestrator(new StubCoordinator(), adapter, sink);

        await orchestrator.SubmitAsync("x", CancellationToken.None);
        await firstAttemptStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await orchestrator.HandleHeartbeatLostAsync("auth");
        var run = await sink.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Contains("auth", run.DoneModules);
        Assert.Contains(TaskStatus.Orphaned, sink.StatusesOf("auth"));
        Assert.Contains(sink.Events.OfType<TaskRetryingEvent>(), e => e.TaskId == "auth" && e.Reason.StartsWith("Orphaned"));
    }

    [Fact]
    public async Task HeartbeatLost_UnknownTask_Escalates()
    {
        var sink = new RecordingSink();
        var orchestrator = new NexusOrchestrator(new StubCoordinator(), new FakeAdapter((t, _, _) => Task.FromResult(Ok(t))), sink);

        await orchestrator.HandleHeartbeatLostAsync("restored-from-crash");

        Assert.Equal([TaskStatus.Escalated], sink.StatusesOf("restored-from-crash"));
    }

    [Fact]
    public async Task MaxConcurrent_LimitsParallelAttempts()
    {
        var sink = new RecordingSink();
        var coordinator = new IndependentCoordinator(4);
        int current = 0, peak = 0;
        var adapter = new FakeAdapter(async (t, _, _) =>
        {
            var now = Interlocked.Increment(ref current);
            InterlockedMax(ref peak, now);
            await Task.Delay(50);
            Interlocked.Decrement(ref current);
            return Ok(t);
        });
        var orchestrator = new NexusOrchestrator(coordinator, adapter, sink, settings: new NexusSettings { MaxConcurrent = 2 });

        await orchestrator.SubmitAsync("x", CancellationToken.None);
        var run = await sink.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(4, run.DoneModules.Length);
        Assert.Equal(2, peak);
    }

    // ── FR-45 / NFR-R2: resume after a NEXUS restart ──

    private static TaskItem Item(string id, TaskStatus status, params string[] deps) =>
        new(id, "old-adapter", status, 40, [$"src/{id}/**"], deps, 1, "run1");

    private static TaskContextRecord Ctx(string id) =>
        new(id, "run1", $"implement {id}", null, $"I{id}.java", $"{id}Test.java", null, null);

    [Fact]
    public async Task Restore_ResumesInterruptedTask_KeepsDoneReviewable_EscalatesContextless()
    {
        var sink = new RecordingSink();
        var adapter = new FakeAdapter((t, _, _) => Task.FromResult(Ok(t)));
        var orchestrator = new NexusOrchestrator(new StubCoordinator(), adapter, sink);
        var all = new[] { Item("auth", TaskStatus.Done), Item("booking", TaskStatus.Running, "auth"), Item("legacy", TaskStatus.Pending) };
        var contexts = new Dictionary<string, TaskContextRecord> { ["auth"] = Ctx("auth"), ["booking"] = Ctx("booking") };

        await orchestrator.RestoreAsync(all, contexts, CancellationToken.None);
        var run = await sink.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["auth", "booking"], run.DoneModules.Order()); // auth was already done before the restart
        var call = Assert.Single(adapter.Calls);
        Assert.Equal("implement booking", call.Instruction);
        Assert.Contains("NEXUS restarted", call.ResumeHint);
        Assert.Equal([TaskStatus.Pending, TaskStatus.Running, TaskStatus.Done], sink.StatusesOf("booking"));
        Assert.NotNull(orchestrator.GetTaskInfo("auth"));               // reviewable again
        Assert.Equal([TaskStatus.Escalated], sink.StatusesOf("legacy")); // no saved context
    }

    [Fact]
    public async Task Restore_DependencyFailedBeforeRestart_FailsDependent()
    {
        var sink = new RecordingSink();
        var adapter = new FakeAdapter((t, _, _) => Task.FromResult(Ok(t)));
        var orchestrator = new NexusOrchestrator(new StubCoordinator(), adapter, sink);
        var all = new[] { Item("auth", TaskStatus.Escalated), Item("booking", TaskStatus.Pending, "auth") };
        var contexts = new Dictionary<string, TaskContextRecord> { ["auth"] = Ctx("auth"), ["booking"] = Ctx("booking") };

        await orchestrator.RestoreAsync(all, contexts, CancellationToken.None);
        var run = await sink.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Empty(adapter.Calls);
        Assert.Contains("booking", run.FailedModules);
    }

    [Fact]
    public async Task Attempt_RegistersTaskAgent_ThenIdleOnSuccess()
    {
        var sink = new RecordingSink();
        await RunAsync(sink, new FakeAdapter((t, _, _) => Task.FromResult(Ok(t))));

        Assert.Contains(sink.Events.OfType<AgentRegisteredEvent>(), e => e.Agent.Id == "auth-agent" && e.Agent.Live == AgentLiveStatus.Alive);
        Assert.Contains(sink.Events.OfType<AgentStatusChangedEvent>(), e => e.AgentId == "auth-agent" && e.NewStatus == AgentLiveStatus.Idle);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    private sealed class IndependentCoordinator(int count) : ICoordinator
    {
        private readonly StubCoordinator _stub = new();
        public Task<IReadOnlyList<SubTask>> DecomposeAsync(string instruction, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SubTask>>(Enumerable.Range(1, count)
                .Select(i => new SubTask($"m{i}", "i", [$"src/m{i}/**"], [])).ToList());
        public Task<ContractGenerationResult> GenerateContractAsync(SubTask subTask, CancellationToken ct) =>
            _stub.GenerateContractAsync(subTask, ct);
    }
}
