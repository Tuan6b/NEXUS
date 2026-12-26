using System.Diagnostics;
using Nexus.Core.Adapters;
using Nexus.Core.Git;
using Nexus.Core.Orchestrator;
using Nexus.Core.Pipeline;
using Nexus.Core.Quality;

namespace Nexus.Core.Tests.Quality;

// report_done decision (UC-05) on a real shadow worktree, plus worktree seeding from the
// project (otherwise mvn can never pass). Real git, fake mvn, no LLM.
public sealed class WorkerVerifierTests : IAsyncDisposable
{
    private readonly string _project = Path.Combine(Path.GetTempPath(), $"nexus-verify-{Guid.NewGuid():N}");

    private static async Task GitAsync(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        await p.WaitForExitAsync();
    }

    private async Task<string> InitProjectWithPomAsync()
    {
        Directory.CreateDirectory(_project);
        await GitAsync(_project, "init");
        await GitAsync(_project, "config", "user.email", "t@nexus");
        await GitAsync(_project, "config", "user.name", "t");
        await File.WriteAllTextAsync(Path.Combine(_project, "pom.xml"), "<project/>");
        await GitAsync(_project, "add", ".");
        await GitAsync(_project, "commit", "-m", "init");
        return _project;
    }

    private sealed class NullSink : IEventSink
    {
        public ValueTask PublishCriticalAsync(StateEvent evt, CancellationToken ct = default) => ValueTask.CompletedTask;
        public ValueTask PublishProgressAsync(ProgressEvent evt, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class HangingAdapter : IAgentAdapter
    {
        public string Type => "hang";
        public Nexus.Core.Domain.AgentSource Source => Nexus.Core.Domain.AgentSource.Cli;
        public Task<bool> DetectInstalledAsync() => Task.FromResult(true);
        public async Task<AgentRunResult> RunAsync(AgentTask task, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new OperationCanceledException();
        }
    }

    // Submit against a real project; returns (worktree path, baseline, test path) for module "auth".
    private async Task<(string Worktree, string Baseline, string TestPath)> SubmitAsync(CancellationToken ct)
    {
        await InitProjectWithPomAsync();
        var shadow = new ShadowRepo(Path.Combine(_project, ".nexus"));
        var bridge = new WorkerReportBridge();
        var orchestrator = new NexusOrchestrator(new StubCoordinator(), new HangingAdapter(), new NullSink(),
            shadow, _project, bridge);
        await orchestrator.SubmitAsync("x", ct);
        var info = orchestrator.GetTaskInfo("auth")!;
        return (info.WorktreePath, info.BaselineHash!, info.ContractFiles[1]);
    }

    private static QualityGate Gate(int exit) => new((_, _, _) => Task.FromResult((exit, "mvn output")));

    private static TaskExecutionContext Ctx(string wt, string baseline, string testPath) =>
        new("auth", wt, baseline, ["src/main/java/com/example/auth/**"], [testPath]);

    [Fact]
    public async Task Worktree_IsSeededFromProjectHead()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (wt, _, _) = await SubmitAsync(cts.Token);
        Assert.True(File.Exists(Path.Combine(wt, "pom.xml")));
        await cts.CancelAsync();
    }

    [Fact]
    public async Task ContractFiles_HaveNoBom() // javac: "illegal character: '﻿'"
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (wt, _, testPath) = await SubmitAsync(cts.Token);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(wt, testPath));
        Assert.False(bytes is [0xEF, 0xBB, 0xBF, ..]);
        await cts.CancelAsync();
    }

    [Fact]
    public async Task ProfileScopeLimit_RejectsFileInsideOwnsButOutsideProfile()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (wt, baseline, testPath) = await SubmitAsync(cts.Token);
        var file = "src/main/java/com/example/auth/Impl.java";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(wt, file))!);
        await File.WriteAllTextAsync(Path.Combine(wt, file), "class Impl {}");

        var allowed = Ctx(wt, baseline, testPath) with { ScopeLimit = ["src/main/java/**"] };
        var limited = Ctx(wt, baseline, testPath) with { ScopeLimit = ["src/test/**"] };

        Assert.True((await WorkerVerifier.VerifyAsync(allowed, null, Gate(0), cts.Token)).Success);
        Assert.Equal(FailureKind.ScopeViolation, (await WorkerVerifier.VerifyAsync(limited, null, Gate(0), cts.Token)).Kind);
    }

    [Fact]
    public async Task Order_TamperThenScopeThenGate()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var (wt, baseline, testPath) = await SubmitAsync(cts.Token);
        var ctx = Ctx(wt, baseline, testPath);

        // Clean worktree → gate decides.
        Assert.Equal(FailureKind.QualityGate, (await WorkerVerifier.VerifyAsync(ctx, null, Gate(1), cts.Token)).Kind);
        Assert.True((await WorkerVerifier.VerifyAsync(ctx, null, Gate(0), cts.Token)).Success);

        // Out-of-scope file → scope violation, gate not consulted.
        await File.WriteAllTextAsync(Path.Combine(wt, "Evil.java"), "x");
        Assert.Equal(FailureKind.ScopeViolation, (await WorkerVerifier.VerifyAsync(ctx, null, Gate(0), cts.Token)).Kind);

        // Edited coordinator test → tamper wins over scope.
        await File.AppendAllTextAsync(Path.Combine(wt, testPath), "// make it pass");
        Assert.Equal(FailureKind.TestTampered, (await WorkerVerifier.VerifyAsync(ctx, null, Gate(0), cts.Token)).Kind);
        await cts.CancelAsync();
    }

    [Theory]
    [InlineData("QUOTA", "", true)]
    [InlineData("", "Error: 429 Too Many Requests", true)]
    [InlineData("", "Claude AI usage limit reached", true)]
    [InlineData("compile error", "QuotaService.java:429: cannot find symbol", false)]
    [InlineData("tests failed", "expected 429 but was 430", false)]
    public void IsQuota_MatchesOnlyUnambiguousSignals(string reason, string text, bool expected) =>
        Assert.Equal(expected, WorkerVerifier.IsQuota(reason, text));

    public ValueTask DisposeAsync()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(_project, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal); // git object files are read-only
            Directory.Delete(_project, recursive: true);
        }
        catch { }
        return ValueTask.CompletedTask;
    }
}
