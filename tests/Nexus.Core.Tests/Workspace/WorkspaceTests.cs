using Nexus.Core.Workspace;
using Nexus.State;
using Nexus.State.Repositories;

namespace Nexus.Core.Tests.Workspace;

public sealed class WorkspaceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "nxws-" + Guid.NewGuid().ToString("N")[..8]);
    private string Project => Path.Combine(_root, "shop");

    public WorkspaceTests() => Directory.CreateDirectory(Project);

    public void Dispose()
    {
        foreach (var f in new DirectoryInfo(_root).EnumerateFiles("*", SearchOption.AllDirectories)) f.Attributes = FileAttributes.Normal;
        Directory.Delete(_root, true);
    }

    private async Task GitAsync(string dir, params string[] args)
    {
        var (exit, _, err) = await Shell.RunAsync("git", args, dir, default);
        Assert.True(exit == 0, err);
    }

    private async Task InitAsync()
    {
        await GitAsync(Project, "init", "-q", "-b", "main");
        await GitAsync(Project, "config", "user.email", "t@t");
        await GitAsync(Project, "config", "user.name", "t");
        File.WriteAllText(Path.Combine(Project, ".gitignore"), ".env\nconf/*.local\n");
        File.WriteAllText(Path.Combine(Project, "a.txt"), "one\ntwo\nthree\n");
        await GitAsync(Project, "add", "-A");
        await GitAsync(Project, "commit", "-qm", "init");
    }

    [Theory]
    [InlineData("Add link expiry!", "nexus/add-link-expiry")]
    [InlineData("Thêm đăng nhập", "nexus/them-dang-nhap")]
    [InlineData("  --force  ", "nexus/force")]
    [InlineData("日本", "nexus/session")]
    public void Branch_names_are_safe(string title, string branch) => Assert.Equal(branch, SessionGit.BranchName(title));

    [Fact]
    public async Task Two_sessions_with_one_title_get_their_own_worktrees_and_diffs()
    {
        await InitAsync();
        var trees = Path.Combine(_root, "trees");
        var a = await SessionGit.CreateWorktreeAsync(Project, trees, "Fix it", "main");
        var b = await SessionGit.CreateWorktreeAsync(Project, trees, "Fix it", "main");
        Assert.Equal(("nexus/fix-it", "nexus/fix-it-2"), (a.Branch, b.Branch));

        File.WriteAllText(Path.Combine(a.Dir, "a.txt"), "one\nTWO\nthree\n");
        File.WriteAllText(Path.Combine(a.Dir, "new file.txt"), "x\ny\n");
        Assert.Equal([new("a.txt", 1, 1), new("new file.txt", 2, 0)], await SessionGit.ChangesAsync(a.Dir, "main"));
        Assert.Empty(await SessionGit.ChangesAsync(b.Dir, "main"));

        var diff = await SessionGit.DiffAsync(a.Dir, "main", "a.txt");
        Assert.Equal([new(' ', 1, "one"), new('-', 2, "two"), new('+', 2, "TWO"), new(' ', 3, "three")], diff);
        Assert.Equal(2, (await SessionGit.DiffAsync(a.Dir, "main", "new file.txt")).Count);

        // Committed work still counts as the session's changes; main is untouched.
        Assert.True(await SessionGit.CommitAllAsync(a.Dir, "work"));
        Assert.False(await SessionGit.CommitAllAsync(a.Dir, "nothing"));
        Assert.Equal(2, (await SessionGit.ChangesAsync(a.Dir, "main")).Count);
        Assert.Equal("one\ntwo\nthree\n", File.ReadAllText(Path.Combine(Project, "a.txt")).Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task Sessions_created_at_the_same_moment_do_not_share_a_branch()
    {
        await InitAsync();
        var all = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => SessionGit.CreateWorktreeAsync(Project, Path.Combine(_root, "trees"), "Same", "main")));
        Assert.Equal(["nexus/same", "nexus/same-2", "nexus/same-3"], all.Select(a => a.Branch).Order());
    }

    [Fact]
    public async Task Removing_a_worktree_refuses_to_lose_uncommitted_work()
    {
        await InitAsync();
        var w = await SessionGit.CreateWorktreeAsync(Project, Path.Combine(_root, "trees"), "x", "main");
        File.WriteAllText(Path.Combine(w.Dir, "wip.txt"), "wip");
        await Assert.ThrowsAsync<InvalidOperationException>(() => SessionGit.RemoveWorktreeAsync(Project, w.Dir, force: false));
        Assert.True(File.Exists(Path.Combine(w.Dir, "wip.txt")));
        await SessionGit.CommitAllAsync(w.Dir, "wip");
        await SessionGit.RemoveWorktreeAsync(Project, w.Dir, force: false);
        Assert.Contains(w.Branch, await SessionGit.BranchesAsync(Project));
    }

    [Fact]
    public void Copies_ignored_files_without_overwriting_or_escaping()
    {
        var dir = Path.Combine(_root, "wt");
        Directory.CreateDirectory(Path.Combine(Project, "conf"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(_root, "secret"), "outside");
        File.WriteAllText(Path.Combine(Project, ".env"), "A=1");
        File.WriteAllText(Path.Combine(Project, "conf", "db.local"), "db");
        File.WriteAllText(Path.Combine(Project, "conf", "db.txt"), "no");
        Assert.Equal([".env", "conf/db.local"], SessionGit.CopyFiles(Project, dir, [".env", "conf/*.local", "../secret", "missing"]));
        File.WriteAllText(Path.Combine(dir, ".env"), "mine");
        Assert.Empty(SessionGit.CopyFiles(Project, dir, [".env"]));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(dir, ".env")));
    }

    [Fact]
    public async Task Setup_script_stops_at_the_first_failing_line_and_sees_variables()
    {
        var env = new Dictionary<string, string> { ["NX_WHO"] = "me" };
        var show = OperatingSystem.IsWindows() ? "echo hi %NX_WHO%" : "echo hi $NX_WHO";
        var ok = await Shell.ScriptAsync($"{show}\necho two", Project, default, env);
        Assert.Equal((0, true, true), (ok.Exit, ok.Out.Contains("hi me"), ok.Out.Contains("two")));
        var bad = await Shell.ScriptAsync("git no-such-command\necho after", Project, default);
        Assert.NotEqual(0, bad.Exit);
        Assert.DoesNotContain("after", bad.Out);
    }

    [Fact]
    public async Task Sessions_and_messages_survive_a_restart()
    {
        var db = Path.Combine(_root, "state.db");
        var s = new Session { ProjectPath = Project, Title = "T", Agent = "api:deepseek", Model = "m" };
        var first = ChatMessage.New(s.Id, "user", "", "hello");
        var second = ChatMessage.New(s.Id, "assistant", "Claude Code", "hi") with { At = first.At.AddSeconds(1) };
        using (var c = DatabaseInitializer.CreateConnection(db))
        {
            DatabaseInitializer.EnsureSchema(c);
            var repo = new WorkspaceRepository(c);
            await repo.SaveProjectAsync(new Project(Project, "shop", DateTimeOffset.UtcNow));
            await repo.SaveSessionAsync(s);
            await repo.SaveMessageAsync(first);
            await repo.SaveMessageAsync(second);
            await repo.SaveMessageAsync(second with { Text = "hi there" });
        }
        using (var c = DatabaseInitializer.CreateConnection(db))
        {
            var repo = new WorkspaceRepository(c);
            Assert.Equal("shop", Assert.Single(await repo.LoadProjectsAsync()).Name);
            Assert.Equal(s, Assert.Single(await repo.LoadSessionsAsync()));
            Assert.Equal(["hello", "hi there"], (await repo.LoadMessagesAsync(s.Id)).Select(m => m.Text));
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }
}
