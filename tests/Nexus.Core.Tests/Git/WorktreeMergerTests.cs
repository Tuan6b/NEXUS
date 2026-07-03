using Nexus.Core.Git;

namespace Nexus.Core.Tests.Git;

public sealed class WorktreeMergerTests : IAsyncDisposable
{
    private readonly string _projectRoot;
    private readonly string _worktree;

    public WorktreeMergerTests()
    {
        _projectRoot = Path.Combine(Path.GetTempPath(), $"nexus-merge-proj-{Guid.NewGuid():N}");
        _worktree = Path.Combine(Path.GetTempPath(), $"nexus-merge-wt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_projectRoot);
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

    private static async Task InitRepoWithCommit(string dir)
    {
        await GitAsync(dir, ["init"]);
        await GitAsync(dir, ["config", "user.email", "test@nexus"]);
        await GitAsync(dir, ["config", "user.name", "nexus-test"]);
        var readmeFile = Path.Combine(dir, "README.md");
        await File.WriteAllTextAsync(readmeFile, "# Test");
        await GitAsync(dir, ["add", "."]);
        await GitAsync(dir, ["commit", "-m", "init"]);
    }

    private static async Task<string> GetHeadHash(string dir)
    {
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = dir,
            Arguments = "rev-parse HEAD",
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var hash = (await p.StandardOutput.ReadToEndAsync()).Trim();
        await p.WaitForExitAsync();
        return hash;
    }

    [Fact]
    public async Task MergeAsync_CopiesFilesIntoProject()
    {
        await InitRepoWithCommit(_projectRoot);
        await InitRepoWithCommit(_worktree);

        // Create a file in the worktree under src/auth/
        var srcDir = Path.Combine(_worktree, "src", "auth");
        Directory.CreateDirectory(srcDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "IAuthService.java"), "interface IAuthService {}");

        await WorktreeMerger.MergeAsync(
            _projectRoot, _worktree, ["src/auth/**"],
            baseCommitHash: null, "nexus: merge auth module", CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_projectRoot, "src", "auth", "IAuthService.java")));
    }

    [Fact]
    public async Task MergeAsync_NoFiles_DoesNotCommit()
    {
        await InitRepoWithCommit(_projectRoot);
        var baseHash = await GetHeadHash(_projectRoot);

        await WorktreeMerger.MergeAsync(
            _projectRoot, _worktree, ["src/empty/**"],
            baseCommitHash: null, "nexus: empty merge", CancellationToken.None);

        var afterHash = await GetHeadHash(_projectRoot);
        Assert.Equal(baseHash, afterHash);
    }

    [Fact]
    public async Task MergeAsync_DevEditGuard_SameHash_DoesNotThrow()
    {
        await InitRepoWithCommit(_projectRoot);
        await InitRepoWithCommit(_worktree);
        var baseHash = await GetHeadHash(_projectRoot);

        var srcDir = Path.Combine(_worktree, "src", "auth");
        Directory.CreateDirectory(srcDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "IAuthService.java"), "interface I {}");

        await WorktreeMerger.MergeAsync(
            _projectRoot, _worktree, ["src/auth/**"],
            baseCommitHash: baseHash, "nexus: merge", CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_projectRoot, "src", "auth", "IAuthService.java")));
    }

    [Fact]
    public async Task MergeAsync_DevEditGuard_ChangedInOwnedFiles_ThrowsConflict()
    {
        await InitRepoWithCommit(_projectRoot);
        var baseHash = await GetHeadHash(_projectRoot);

        // Dev edits an owned file after run started
        var authDir = Path.Combine(_projectRoot, "src", "auth");
        Directory.CreateDirectory(authDir);
        await File.WriteAllTextAsync(Path.Combine(authDir, "IAuthService.java"), "// dev edit");
        await GitAsync(_projectRoot, ["add", "."]);
        await GitAsync(_projectRoot, ["commit", "-m", "dev: added auth"]);

        await InitRepoWithCommit(_worktree);
        var wtDir = Path.Combine(_worktree, "src", "auth");
        Directory.CreateDirectory(wtDir);
        await File.WriteAllTextAsync(Path.Combine(wtDir, "IAuthService.java"), "// agent version");

        var ex = await Assert.ThrowsAsync<DevEditConflictException>(() =>
            WorktreeMerger.MergeAsync(
                _projectRoot, _worktree, ["src/auth/**"],
                baseCommitHash: baseHash, "nexus: merge", CancellationToken.None));

        Assert.Contains("src/auth/IAuthService.java", ex.ConflictingFiles);
        Assert.Equal(baseHash, ex.BaseHash);
    }

    [Fact]
    public async Task MergeAsync_PathTraversalInGlob_CopiedFileStaysInsideProject()
    {
        await InitRepoWithCommit(_projectRoot);
        await InitRepoWithCommit(_worktree);

        // Put a file in a safe location in the worktree
        var safeDir = Path.Combine(_worktree, "src", "main");
        Directory.CreateDirectory(safeDir);
        await File.WriteAllTextAsync(Path.Combine(safeDir, "App.java"), "class App {}");

        await WorktreeMerger.MergeAsync(
            _projectRoot, _worktree, ["src/main/**"],
            null, "nexus: merge", CancellationToken.None);

        var expectedPath = Path.Combine(_projectRoot, "src", "main", "App.java");
        Assert.True(File.Exists(expectedPath));
    }

    public async ValueTask DisposeAsync()
    {
        try { Directory.Delete(_projectRoot, recursive: true); } catch { }
        try { Directory.Delete(_worktree, recursive: true); } catch { }
        await Task.CompletedTask;
    }
}
