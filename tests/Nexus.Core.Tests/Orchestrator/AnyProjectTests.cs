using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.Orchestrator;
using Nexus.Core.Pipeline;
using Nexus.Core.Quality;
using Nexus.Core.Settings;
using Nexus.Core.Workspace;

namespace Nexus.Core.Tests.Orchestrator;

// Task mode on a project without Maven: a small web page, real git, no model.
public sealed class AnyProjectTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nxany-").FullName;
    private string Site => Path.Combine(_root, "site");

    public void Dispose()
    {
        foreach (var f in new DirectoryInfo(_root).EnumerateFiles("*", SearchOption.AllDirectories)) f.Attributes = FileAttributes.Normal;
        Directory.Delete(_root, true);
    }

    private static void Put(string dir, string file, string text)
    {
        var path = Path.Combine(dir, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
    private static async Task<string> Git(string dir, params string[] args) => (await Shell.RunAsync("git", args, dir, default)).Out.Trim();

    [Fact]
    public async Task Git_is_set_up_with_everything_but_keys_and_finds_a_project_inside()
    {
        Put(Site, "index.html", "<h1>Hi</h1>");
        Put(Site, "img/Ảnh 1.jpg", "x");
        Put(Site, ".env", "KEY=1");
        Put(Site, "node_modules/a/index.js", "x");
        Assert.False(await SessionGit.HasCommitsAsync(Site));
        Assert.Empty(SessionGit.InnerRepositories(_root));
        await SessionGit.SetUpAsync(Site);
        Assert.Equal(["img/Ảnh 1.jpg", "index.html"], (await Git(Site, "-c", "core.quotepath=off", "ls-files")).Split('\n').Order(StringComparer.Ordinal));
        Assert.Equal("", await Git(Site, "status", "--porcelain"));
        Assert.Equal([Site], SessionGit.InnerRepositories(_root));
        Assert.Equal("", await SessionGit.PrefixAsync(Site));
        Assert.Equal("img/", await SessionGit.PrefixAsync(Path.Combine(Site, "img")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SessionGit.SetUpAsync(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SessionGit.SetUpAsync(Path.GetPathRoot(_root)!));
    }

    private sealed class Sink : IEventSink
    {
        public System.Collections.Concurrent.ConcurrentQueue<StateEvent> Seen { get; } = new();
        public ValueTask PublishCriticalAsync(StateEvent e, CancellationToken ct = default) { Seen.Enqueue(e); return ValueTask.CompletedTask; }
        public ValueTask PublishProgressAsync(ProgressEvent e, CancellationToken ct = default) => ValueTask.CompletedTask;
    }

    private sealed class Writer(WorkEnvironment? env) : IAgentAdapter
    {
        public System.Collections.Concurrent.ConcurrentDictionary<string, AgentTask> Got { get; } = new();
        public string Type => "writer";
        public AgentSource Source => AgentSource.Cli;
        public Task<bool> DetectInstalledAsync() => Task.FromResult(true);
        public async Task<AgentRunResult> RunAsync(AgentTask t, CancellationToken ct)
        {
            Got[t.TaskId] = t;
            Put(t.WorktreePath, t.TaskId == "page" ? "index.html" : "js/room.js", "made by " + t.TaskId);
            var baseline = (await Git(t.WorktreePath, "rev-parse", "HEAD"));
            return await WorkerVerifier.VerifyAsync(new(t.TaskId, t.WorktreePath, baseline, t.OwnsFiles, Environment: env), null,
                new QualityGate((_, _, _) => throw new Exception("Maven has no business here")), ct);
        }
    }

    [Fact]
    public async Task Web_project_runs_without_java_and_the_parts_know_each_other()
    {
        Put(Site, "index.html", "old");
        await SessionGit.SetUpAsync(Site);
        var asked = new List<string>();
        var coordinator = new ClaudeCliCoordinator(processRunner: (p, _) =>
        {
            lock (asked) asked.Add(p);
            return Task.FromResult("""
                <<<JSON>>>{"subtasks":[
                 {"module":"room","instruction":"walls","owns_files":["js/**"],"depends_on":[],"interface":"js/room.js exports buildRoom(scene)"},
                 {"module":"page","instruction":"entry","owns_files":["index.html"],"depends_on":["room"],"interface":["canvas#view"]}]}<<<END>>>
                """);
        }, workingDirectory: Site);
        var (sink, writer) = (new Sink(), new Writer(null));
        var o = new NexusOrchestrator(coordinator, writer, sink, new ShadowRepo(Path.Combine(Site, ".nexus")), Site, settings: new NexusSettings());
        await o.SubmitAsync("a museum", default);
        for (var i = 0; i < 400 && !sink.Seen.OfType<RunCompletedEvent>().Any(); i++) await Task.Delay(50);

        Assert.Equal(["page", "room"], sink.Seen.OfType<RunCompletedEvent>().Single().DoneModules.Order());
        Assert.Single(asked); // no Java interface or test was asked for
        Assert.Contains("\"interface\"", asked[0].Replace("\\", ""));
        Assert.Contains("js/room.js exports buildRoom(scene)", writer.Got["page"].Instruction);
        Assert.Contains("- page (yours), files index.html: [\"canvas#view\"]", writer.Got["page"].Instruction);
        Assert.Null(writer.Got["page"].TestPath);
        Assert.True(File.Exists(Path.Combine(writer.Got["page"].WorktreePath, "js/room.js"))); // it builds on the finished part

        var info = o.GetTaskInfo("room")!;
        var merged = await WorktreeMerger.MergeAsync(Site, info.WorktreePath, info.OwnsFiles, info.BaseCommitHash, "nexus: merge room", default, info.ContractFiles);
        Assert.Equal(["js/room.js"], merged.CopiedFiles);
        Assert.Equal("made by room", File.ReadAllText(Path.Combine(Site, "js/room.js")));
    }

    [Fact]
    public async Task Work_is_checked_by_the_users_own_commands_and_their_leftovers_go()
    {
        Put(Site, "index.html", "old");
        await SessionGit.SetUpAsync(Site);
        var shadow = new ShadowRepo(Path.Combine(Site, ".nexus"));
        await shadow.EnsureInitializedAsync();
        await shadow.ResetWorktreeAsync("all", await shadow.ImportProjectHeadAsync(Site));
        var tree = shadow.GetWorktreePath("all");
        var ctx = new TaskExecutionContext("all", tree, await Git(tree, "rev-parse", "HEAD"), ["**"]);
        var noMaven = new QualityGate((_, _, _) => throw new Exception("Maven has no business here"));
        Task<AgentRunResult> Check(WorkEnvironment? env) => WorkerVerifier.VerifyAsync(ctx with { Environment = env }, null, noMaven, default);

        Assert.Contains("no file was", (await Check(null)).Error);
        Put(tree, "app.js", "1");
        Assert.True((await Check(null)).Success);
        // A script the agent may have written is never run by itself
        Put(tree, "package.json", """{"scripts":{"test":"echo x > ran.txt"}}""");
        Assert.True((await Check(null)).Success);
        Assert.False(File.Exists(Path.Combine(tree, "ran.txt")));

        var bad = await Check(new() { Test = "echo it broke\nexit 3" });
        Assert.Equal((false, FailureKind.QualityGate), (bad.Success, bad.Kind));
        Assert.Contains("it broke", bad.Error);
        Assert.True((await Check(new() { Build = "echo out > built.txt\necho changed > index.html" })).Success);
        Assert.False(File.Exists(Path.Combine(tree, "built.txt")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(tree, "index.html")).Trim());
        Assert.True(File.Exists(Path.Combine(tree, "app.js")));

        // "**" is everything the agent made, not the worktree's own .git or what was installed
        Put(tree, "node_modules/x/y.js", "x");
        var merged = await WorktreeMerger.MergeAsync(Site, tree, ["**"], await Git(Site, "rev-parse", "HEAD"), "nexus: merge all", default);
        Assert.Equal(["app.js", "index.html", "package.json"], merged.CopiedFiles);
        Assert.True(await SessionGit.HasCommitsAsync(Site));
    }

    [Fact]
    public async Task A_command_that_never_ends_is_stopped()
    {
        Directory.CreateDirectory(Site);
        var r = await QualityGate.RunCommandsAsync(Site, new() { Test = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1" : "sleep 30" }, default, TimeSpan.FromSeconds(1));
        Assert.Contains("did not end in time", r.Log);
    }
}
