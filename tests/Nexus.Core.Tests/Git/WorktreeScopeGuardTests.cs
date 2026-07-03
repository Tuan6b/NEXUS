using Nexus.Core.Git;

namespace Nexus.Core.Tests.Git;

public sealed class WorktreeScopeGuardTests : IAsyncDisposable
{
    private readonly string _worktree;

    public WorktreeScopeGuardTests()
    {
        _worktree = Path.Combine(Path.GetTempPath(), $"nexus-scope-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_worktree);
    }

    private static async Task GitAsync(string dir, string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        await p.WaitForExitAsync();
    }

    private async Task InitRepoWithContractFiles()
    {
        await GitAsync(_worktree, ["init"]);
        await GitAsync(_worktree, ["config", "user.email", "test@nexus"]);
        await GitAsync(_worktree, ["config", "user.name", "nexus-test"]);
        var contractDir = Path.Combine(_worktree, "src", "test", "java");
        Directory.CreateDirectory(contractDir);
        await File.WriteAllTextAsync(Path.Combine(contractDir, "AuthTest.java"), "// contract test");
    }

    [Fact]
    public async Task GetOutOfScopeFiles_ContractFilesAtBaseline_NotFlagged()
    {
        await InitRepoWithContractFiles();
        var baseline = await WorktreeScopeGuard.CommitBaselineAsync(_worktree, "nexus: contract", CancellationToken.None);

        var violations = await WorktreeScopeGuard.GetOutOfScopeFilesAsync(
            _worktree, baseline, ["src/main/java/com/example/auth/**"], CancellationToken.None);

        Assert.Empty(violations);
    }

    [Fact]
    public async Task GetOutOfScopeFiles_AgentWritesInScope_NotFlagged()
    {
        await InitRepoWithContractFiles();
        var baseline = await WorktreeScopeGuard.CommitBaselineAsync(_worktree, "nexus: contract", CancellationToken.None);

        var srcDir = Path.Combine(_worktree, "src", "main", "java", "com", "example", "auth");
        Directory.CreateDirectory(srcDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "AuthServiceImpl.java"), "class AuthServiceImpl {}");

        var violations = await WorktreeScopeGuard.GetOutOfScopeFilesAsync(
            _worktree, baseline, ["src/main/java/com/example/auth/**"], CancellationToken.None);

        Assert.Empty(violations);
    }

    [Fact]
    public async Task GetOutOfScopeFiles_AgentWritesOutsideScope_Flagged()
    {
        await InitRepoWithContractFiles();
        var baseline = await WorktreeScopeGuard.CommitBaselineAsync(_worktree, "nexus: contract", CancellationToken.None);

        var otherDir = Path.Combine(_worktree, "src", "main", "java", "com", "example", "booking");
        Directory.CreateDirectory(otherDir);
        await File.WriteAllTextAsync(Path.Combine(otherDir, "BookingServiceImpl.java"), "class BookingServiceImpl {}");

        var violations = await WorktreeScopeGuard.GetOutOfScopeFilesAsync(
            _worktree, baseline, ["src/main/java/com/example/auth/**"], CancellationToken.None);

        Assert.Contains("src/main/java/com/example/booking/BookingServiceImpl.java", violations);
    }

    [Fact]
    public async Task GetOutOfScopeFiles_CommittedAgentChange_AlsoChecked()
    {
        await InitRepoWithContractFiles();
        var baseline = await WorktreeScopeGuard.CommitBaselineAsync(_worktree, "nexus: contract", CancellationToken.None);

        var otherDir = Path.Combine(_worktree, "src", "main", "java", "com", "example", "booking");
        Directory.CreateDirectory(otherDir);
        await File.WriteAllTextAsync(Path.Combine(otherDir, "BookingServiceImpl.java"), "class BookingServiceImpl {}");
        await GitAsync(_worktree, ["add", "-A"]);
        await GitAsync(_worktree, ["commit", "-m", "agent wip"]);

        var violations = await WorktreeScopeGuard.GetOutOfScopeFilesAsync(
            _worktree, baseline, ["src/main/java/com/example/auth/**"], CancellationToken.None);

        Assert.Contains("src/main/java/com/example/booking/BookingServiceImpl.java", violations);
    }

    public async ValueTask DisposeAsync()
    {
        try { Directory.Delete(_worktree, recursive: true); } catch { }
        await Task.CompletedTask;
    }
}
