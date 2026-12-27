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

    private sealed class FakeAdapter(Func<AgentTask, int, CancellationToken, Task<AgentRunResult>> run, string type = "fake") : IAgentAdapter
    {
        private readonly ConcurrentDictionary<string, int> _attempts = new();
        public ConcurrentQueue<AgentTask> Calls { get; } = new();
        public string Type => type;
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
    public async Task Claude_Code_is_the_last_to_take_over_also_after_its_own_model()
    {
        var sink = new RecordingSink();
        var claude = new FakeAdapter((t, _, _) => Task.FromResult(Fail(t, FailureKind.NoReport)), "claude");
        var other = new FakeAdapter((t, _, _) => Task.FromResult(Fail(t, FailureKind.NoReport)));
        var stub = new StubCoordinator();
        await new NexusOrchestrator(stub, claude, sink).SubmitAsync("x", default, new(stub, claude, null, null,
            new NexusSettings { WorkerModel = "opus", FallbackModels = ["sonnet"], MaxRetries = 0 }, Next: [new(other, "a"), new(other, "b")]));
        await sink.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["a", "b", "sonnet"], sink.Events.OfType<TaskMovedEvent>().Where(e => e.TaskId == "auth").Select(e => e.Model));
    }

    // A model that gives no answer hands over to the next one, which may be another agent. Even with no retries left.
    [Theory]
    [InlineData(FailureKind.NoReport)]
    [InlineData(FailureKind.Quota)]
    [InlineData(FailureKind.Orphaned)]
    public async Task A_silent_model_hands_over_to_the_next_agent(FailureKind kind)
    {
        var sink = new RecordingSink();
        var silent = new FakeAdapter((t, _, _) => Task.FromResult(Fail(t, kind)));
        var other = new FakeAdapter((t, _, _) => Task.FromResult(Ok(t)));
        var settings = new NexusSettings { WorkerModel = "big", FallbackModels = ["small"], MaxRetries = 0 };
        var stub = new StubCoordinator();
        await new NexusOrchestrator(stub, silent, sink).SubmitAsync("x", default, new(stub, silent, null, null, settings, Next: [new(other, "third")]));
        var run = await sink.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2, run.DoneModules.Length);
        Assert.Equal(["big", "small"], silent.Calls.Where(c => c.TaskId == "auth").Select(c => c.Model));
        Assert.Equal("third", other.Calls.First(c => c.TaskId == "auth").Model);
        Assert.Contains("resume_hint", other.Calls.First().ResumeHint);
        Assert.Equal(["small", "third"], sink.Events.OfType<TaskMovedEvent>().Where(e => e.TaskId == "auth").Select(e => e.Model));
    }

    [Fact]
    public async Task Bad_work_stays_with_its_model_and_silence_ends_when_everyone_had_a_turn()
    {
        var sink = new RecordingSink();
        var adapter = new FakeAdapter((t, n, _) => Task.FromResult(Fail(t, n == 1 ? FailureKind.QualityGate : FailureKind.NoReport)));
        await RunAsync(sink, adapter, new NexusSettings { WorkerModel = "big", FallbackModels = ["small"], MaxRetries = 1 });
        Assert.Equal(["big", "big", "small"], adapter.Calls.Select(c => c.Model));
        Assert.Equal(TaskStatus.Escalated, sink.StatusesOf("auth").Last());
    }

    private sealed class Coordinator(Func<CancellationToken, Task> first) : ICoordinator
    {
        public int Asked;
        public async Task<TeamPlan> DecomposeAsync(string instruction, CancellationToken ct) { Asked++; await first(ct); return new([]); }
        public Task<ContractGenerationResult?> GenerateContractAsync(SubTask s, CancellationToken ct) => Task.FromResult<ContractGenerationResult?>(null);
    }

    [Fact]
    public async Task Another_coordinator_plans_when_one_hangs_or_fails()
    {
        var hangs = new Coordinator(ct => Task.Delay(Timeout.Infinite, ct));
        var fails = new Coordinator(_ => throw new InvalidOperationException("exit 1"));
        var works = new Coordinator(_ => Task.CompletedTask);
        var notes = new List<string>();
        var all = new BackupCoordinator([("A", hangs), ("B", fails), ("C", works)], notes.Add, TimeSpan.FromMilliseconds(100));
        await all.DecomposeAsync("x", default);
        await all.DecomposeAsync("x", default);
        Assert.Equal(["A did not respond, so B plans it now.", "B could not plan this, so C plans it now."], notes);
        Assert.Equal((1, 1, 2), (hangs.Asked, fails.Asked, works.Asked));

        // Two questions that fail at the same moment move on by one, not by two
        var both = new Coordinator(async ct => { await Task.Delay(50, ct); throw new InvalidOperationException("down"); });
        var second = new Coordinator(_ => Task.CompletedTask);
        var pair = new BackupCoordinator([("A", both), ("B", second), ("C", fails)], _ => { });
        await Task.WhenAll(pair.DecomposeAsync("x", default), pair.DecomposeAsync("y", default));
        Assert.Equal((2, 2), (both.Asked, second.Asked));

        // Stop means stop, not "try the next one"; and the last one doesn't hang for ever either
        using var stop = new CancellationTokenSource(50);
        var last = new BackupCoordinator([("A", hangs), ("C", works)], notes.Add);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => last.DecomposeAsync("x", stop.Token));
        await Assert.ThrowsAsync<TimeoutException>(() => new BackupCoordinator([("A", hangs)], notes.Add, TimeSpan.FromMilliseconds(50)).DecomposeAsync("x", default));
        Assert.Equal(2, notes.Count);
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

    private sealed class RecordingCoordinator : ICoordinator
    {
        private readonly StubCoordinator _stub = new();
        public List<SubTask> ContractCalls { get; } = [];

        public Task<TeamPlan> DecomposeAsync(string instruction, CancellationToken ct) =>
            Task.FromResult(new TeamPlan(
            [
                new("booking", "do booking", ["src/booking/**"], ["auth"]), // dependent listed first
                new("auth", "do auth", ["src/auth/**"], []),
            ]));

        public Task<ContractGenerationResult?> GenerateContractAsync(SubTask subTask, CancellationToken ct)
        {
            ContractCalls.Add(subTask);
            return _stub.GenerateContractAsync(subTask, ct);
        }
    }

    [Fact]
    public async Task Contracts_GeneratedDependenciesFirst_WithDependencyInterfaceInPrompt()
    {
        var coordinator = new RecordingCoordinator();
        var sink = new RecordingSink();
        var orchestrator = new NexusOrchestrator(coordinator, new FakeAdapter((t, _, _) => Task.FromResult(Ok(t))), sink);

        await orchestrator.SubmitAsync("x", CancellationToken.None);
        await sink.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(["auth", "booking"], coordinator.ContractCalls.Select(c => c.ModuleName));
        Assert.Equal("do auth", coordinator.ContractCalls[0].Instruction);
        Assert.Contains("IAuthService.java", coordinator.ContractCalls[1].Instruction);
        Assert.Contains("interface IAuthService", coordinator.ContractCalls[1].Instruction);
    }

    // ── FR-15: a dependent task's worktree gets its dependencies' finished code ──

    [Fact]
    public async Task DependentTask_SeesDependencyCode_ButOnlyOwnChangesCount()
    {
        var project = Directory.CreateTempSubdirectory("nexus-deps-").FullName;
        try
        {
            static void Git(string dir, params string[] a)
            {
                var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var x in a) psi.ArgumentList.Add(x);
                using var p = System.Diagnostics.Process.Start(psi)!;
                p.WaitForExit();
            }
            Git(project, "init");
            File.WriteAllText(Path.Combine(project, "pom.xml"), "<project/>");
            Git(project, "add", ".");
            Git(project, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "init");

            bool bookingSawAuth = false;
            var adapter = new FakeAdapter((t, _, _) =>
            {
                if (t.TaskId == "booking")
                    bookingSawAuth = File.Exists(Path.Combine(t.WorktreePath, "src", "auth", "Auth.java"));
                var dir = Path.Combine(t.WorktreePath, "src", t.TaskId);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, t.TaskId == "auth" ? "Auth.java" : "Booking.java"), "class X {}");
                return Task.FromResult(Ok(t));
            });
            var sink = new RecordingSink();
            var orchestrator = new NexusOrchestrator(new StubCoordinator(), adapter, sink,
                new Nexus.Core.Git.ShadowRepo(Path.Combine(project, ".nexus")), project);

            await orchestrator.SubmitAsync("x", CancellationToken.None);
            var run = await sink.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Empty(run.FailedModules);
            Assert.True(bookingSawAuth);
            var booking = orchestrator.GetTaskInfo("booking")!;
            var changed = await Nexus.Core.Git.WorktreeScopeGuard.GetChangedFilesAsync(booking.WorktreePath, booking.BaselineHash!, CancellationToken.None);
            Assert.Equal(["src/booking/Booking.java"], changed);
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal); // git object files are read-only
            Directory.Delete(project, recursive: true);
        }
    }

    [Fact]
    public async Task Restore_AfterDependencyMerge_KeepsUnfinishedWorkAsChanged()
    {
        var project = Directory.CreateTempSubdirectory("nexus-deps-restore-").FullName;
        try
        {
            static void Git(string dir, params string[] a)
            {
                var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardError = true, RedirectStandardOutput = true };
                foreach (var x in a) psi.ArgumentList.Add(x);
                using var p = System.Diagnostics.Process.Start(psi)!;
                p.WaitForExit();
            }
            Git(project, "init");
            File.WriteAllText(Path.Combine(project, "pom.xml"), "<project/>");
            Git(project, "add", ".");
            Git(project, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "init");

            // Run 1: auth finishes; booking writes half its work, then NEXUS "dies" (task stays Running).
            var adapter1 = new FakeAdapter((t, _, _) =>
            {
                var dir = Path.Combine(t.WorktreePath, "src", t.TaskId);
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, t.TaskId == "auth" ? "Auth.java" : "Booking.java"), "class X {}");
                return Task.FromResult(Ok(t));
            });
            var sink1 = new RecordingSink();
            var o1 = new NexusOrchestrator(new StubCoordinator(), adapter1, sink1,
                new Nexus.Core.Git.ShadowRepo(Path.Combine(project, ".nexus")), project);
            await o1.SubmitAsync("x", CancellationToken.None);
            await sink1.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var contexts = sink1.Events.OfType<TaskContextSavedEvent>()
                .GroupBy(e => e.Context.TaskId).ToDictionary(g => g.Key, g => g.Last().Context);
            var runId = contexts["auth"].RunId;

            // Run 2 (after restart): booking resumes; its unfinished file must still be "its change".
            IReadOnlyList<string>? changedAtResume = null;
            NexusOrchestrator o2 = null!;
            var adapter2 = new FakeAdapter(async (t, _, ct) =>
            {
                var info = o2.GetTaskInfo(t.TaskId)!;
                changedAtResume = await Nexus.Core.Git.WorktreeScopeGuard.GetChangedFilesAsync(info.WorktreePath, info.BaselineHash!, ct);
                return Ok(t);
            });
            var sink2 = new RecordingSink();
            o2 = new NexusOrchestrator(new StubCoordinator(), adapter2, sink2, settings: new NexusSettings { ProjectRoot = project });
            var all = new[]
            {
                new TaskItem("auth", "a", TaskStatus.Done, 100, ["src/auth/**"], [], 0, runId),
                new TaskItem("booking", "a", TaskStatus.Running, 40, ["src/booking/**"], ["auth"], 0, runId),
            };
            await o2.RestoreAsync(all, contexts, CancellationToken.None);
            await sink2.RunCompleted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(["src/booking/Booking.java"], changedAtResume);
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(project, recursive: true);
        }
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    private sealed class IndependentCoordinator(int count) : ICoordinator
    {
        private readonly StubCoordinator _stub = new();
        public Task<TeamPlan> DecomposeAsync(string instruction, CancellationToken ct) =>
            Task.FromResult(new TeamPlan(Enumerable.Range(1, count)
                .Select(i => new SubTask($"m{i}", "i", [$"src/m{i}/**"], [])).ToList()));
        public Task<ContractGenerationResult?> GenerateContractAsync(SubTask subTask, CancellationToken ct) =>
            _stub.GenerateContractAsync(subTask, ct);
    }

    [Fact]
    public async Task SecondRun_WithTheSameModuleNames_KeepsTheFirstRunsTasksReviewable()
    {
        var sink = new RecordingSink();
        var adapter = new FakeAdapter((t, _, _) => Task.FromResult(Ok(t)));
        var orchestrator = new NexusOrchestrator(new StubCoordinator(), adapter, sink);
        RunTarget For(string root) => new(new StubCoordinator(), adapter, null, root, new NexusSettings());

        await orchestrator.SubmitAsync("one", CancellationToken.None, For("root-a"), "run-a");
        await orchestrator.SubmitAsync("two", CancellationToken.None, For("root-b"), "run-b");
        for (var i = 0; i < 100 && sink.Events.OfType<RunCompletedEvent>().Count() < 2; i++) await Task.Delay(50);

        Assert.Equal("root-a", orchestrator.GetTaskInfo("auth")!.ProjectRoot);
        Assert.Equal("root-b", orchestrator.GetTaskInfo("auth-2")!.ProjectRoot);
        var booking = sink.Events.OfType<TaskCreatedEvent>().Single(e => e.Task.Id == "booking-2").Task;
        Assert.Equal(["auth-2"], booking.DependsOn);
        Assert.Equal("run-b", booking.RunId);
    }
}
