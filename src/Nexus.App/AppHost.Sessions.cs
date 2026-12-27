using System.Collections.Concurrent;
using System.Text;
using Nexus.Core.Adapters;
using Nexus.Core.Chat;
using Nexus.Core.Domain;
using Nexus.Core.Guard;
using Nexus.Core.Git;
using Nexus.Core.History;
using Nexus.Core.Orchestrator;
using Nexus.Core.Pipeline;
using Nexus.Core.Providers;
using Nexus.Core.Settings;
using Nexus.Core.Workspace;
using Nexus.State.Repositories;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App;

public sealed record TaskDetails(string Instruction, string Worktree, string Contract);

public sealed record SavedWorkspace(
    IReadOnlyList<Project> Projects, IReadOnlyList<Session> Sessions,
    IReadOnlyDictionary<string, IReadOnlyList<ChatMessage>> Messages, IReadOnlyList<TaskItem> Tasks);

public sealed record NewSession(
    string ProjectPath, string FirstMessage, string Agent, string? Model, string Permission,
    bool NewWorktree, string? BaseRef, string? Environment);

// Projects, sessions, chat turns, and handing a session's task to the orchestrator.
// Everything saved goes through the pipeline, like the rest of NEXUS's state.
public sealed partial class AppHost
{
    private readonly WorkspaceRepository _workspace;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _turns = new(StringComparer.Ordinal);

    public PermissionBroker Permissions { get; } = new();
    public ISecretStore Secrets { get; } = SecretStores.Default();

    public event Action<SavedWorkspace>? WorkspaceLoaded;
    public event Action<Session>? SessionChanged;
    public event Action<ChatMessage>? MessageChanged; // new, or the same id with more text

    private IReadOnlyList<Session> _saved = []; // as they were at startup, to pick up unfinished runs

    private async Task LoadWorkspaceAsync(IReadOnlyList<TaskItem> tasks)
    {
        var sessions = await _workspace.LoadSessionsAsync();
        // ponytail: every message is loaded at startup; load per session on open if history gets big.
        var messages = new Dictionary<string, IReadOnlyList<ChatMessage>>(StringComparer.Ordinal);
        foreach (var s in sessions) messages[s.Id] = await _workspace.LoadMessagesAsync(s.Id);
        _saved = sessions;
        WorkspaceLoaded?.Invoke(new(await _workspace.LoadProjectsAsync(), sessions, messages, tasks));
    }

    public async Task<Project> OpenProjectAsync(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var project = new Project(path, Path.GetFileName(path) is { Length: > 0 } n ? n : path, DateTimeOffset.UtcNow);
        await SaveAsync(new ProjectSavedEvent(project));
        return project;
    }

    public Task ForgetProjectAsync(string path) => SaveAsync(new ProjectRemovedEvent(path));

    public async Task SaveSessionAsync(Session s)
    {
        await SaveAsync(new SessionSavedEvent(s));
        SessionChanged?.Invoke(s);
    }

    private Task SaveAsync(StateEvent e) => _pipeline.PublishCriticalAsync(e, _cts.Token).AsTask();

    private async Task PostAsync(ChatMessage m)
    {
        await SaveAsync(new MessageSavedEvent(m));
        MessageChanged?.Invoke(m);
    }

    // ── New session ────────────────────────────────────────────────────────────

    public async Task<Session> CreateSessionAsync(NewSession n)
    {
        var title = TitleFrom(n.FirstMessage);
        var s = new Session
        {
            ProjectPath = n.ProjectPath, Title = title, Agent = n.Agent, Model = n.Model, Permission = n.Permission,
            WorkDir = n.ProjectPath, Environment = n.Environment,
        };
        if (!n.NewWorktree)
        {
            await SaveSessionAsync(s);
            return s;
        }

        if (!await SessionGit.HasCommitsAsync(n.ProjectPath, _cts.Token))
            throw new InvalidOperationException("A new worktree needs a git repository with at least one commit. Choose \"In project folder\" instead.");
        var baseRef = n.BaseRef ?? "HEAD";
        var (branch, dir) = await SessionGit.CreateWorktreeAsync(n.ProjectPath, _settings.ResolveWorktreeRoot(), title, baseRef, _cts.Token);
        s = s with { WorkDir = dir, Branch = branch, BaseRef = baseRef == "HEAD" ? await ShadowRepo.TryGetProjectHeadHashAsync(n.ProjectPath) : baseRef };
        await SaveSessionAsync(s);
        await PrepareWorktreeAsync(s);
        return s;
    }

    private async Task PrepareWorktreeAsync(Session s)
    {
        if (EnvironmentOf(s) is not { } env) return;
        var copied = SessionGit.CopyFiles(s.ProjectPath, s.WorkDir, env.CopyFiles);
        if (copied.Count > 0) await PostAsync(ChatMessage.New(s.Id, "note", env.Name, $"Copied {string.Join(", ", copied)}"));
        if (env.Setup.Trim().Length == 0) return;
        var (exit, o, e) = await Shell.ScriptAsync(env.Setup, s.WorkDir, _cts.Token, env.Variables);
        await PostAsync(exit == 0
            ? ChatMessage.New(s.Id, "note", env.Name, "Setup finished")
            : ChatMessage.New(s.Id, "error", env.Name, $"Setup stopped with code {exit}.\n{Tail(o + e, 1500)}"));
    }

    public WorkEnvironment? EnvironmentOf(Session s) => _settings.Environments.FirstOrDefault(e => e.Name == s.Environment);

    public static string TitleFrom(string message)
    {
        var line = message.Trim().Split('\n')[0].Trim();
        return line.Length <= 60 ? line : line[..60].TrimEnd() + "…";
    }

    // ── One turn ───────────────────────────────────────────────────────────────

    public bool IsBusy(string sessionId) => _turns.ContainsKey(sessionId);

    // Returns when the turn is over. Problems with the agent end up in the transcript.
    public async Task SendAsync(Session s, string text, bool asTask, IReadOnlyList<string> attachments)
    {
        using var turn = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        if (!_turns.TryAdd(s.Id, turn)) throw new InvalidOperationException("This session is still working. Stop it first.");
        var history = History(s.Id);
        try
        {
            var prompt = attachments.Count == 0 ? text
                : $"{text}\n\nAttached files:\n{string.Join("\n", attachments.Select(a => "- " + a))}";
            await PostAsync(ChatMessage.New(s.Id, "user", "", prompt));
            s = s with { UpdatedAt = DateTimeOffset.UtcNow };
            await SaveSessionAsync(s);
            if (asTask) await RunTaskAsync(s, prompt, history, turn);
            else await RunChatAsync(s, prompt, history, turn.Token);
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
        {
            await PostAsync(ChatMessage.New(s.Id, "note", "", Stopped));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await PostAsync(ChatMessage.New(s.Id, "error", "", ex.Message));
        }
        finally
        {
            _turns.TryRemove(s.Id, out _);
            if (!_cts.IsCancellationRequested) await SaveAsync(new TurnEndedEvent(s.Id));
        }
    }

    public void Stop(string sessionId)
    {
        Permissions.RefuseAll(sessionId);
        if (_turns.TryGetValue(sessionId, out var turn)) turn.Cancel();
    }

    // Set by the UI: the transcript it already holds, so no second reader touches the database.
    public Func<string, IReadOnlyList<ChatMessage>> History { get; set; } = _ => [];

    private async Task RunChatAsync(Session s, string prompt, IReadOnlyList<ChatMessage> history, CancellationToken ct)
    {
        var provider = AgentRef.ProviderOf(s.Agent) is { } id
            ? ProviderOf(_settings, id) ?? throw new InvalidOperationException($"The provider '{id}' is no longer connected.") : null;
        var env = new Dictionary<string, string>(EnvironmentOf(s)?.Variables ?? []);
        foreach (var (k, v) in provider?.Secrets(Secrets) ?? []) env[k] = v;

        // Another agent answered so far: its CLI session can't be resumed, so pass the transcript. What the
        // team did is news to an agent that starts here, or that answered last before the team worked.
        var starts = s.AgentSessionOwner != s.Agent;
        var earlier = starts ? Transcript(history) : "";
        var memory = starts || history.Reverse().TakeWhile(m => m.Role != "assistant").Any(m => m.Role == "run") ? new TeamMemory(s.ProjectPath).Digest() : "";
        if (earlier.Length > 0) earlier = $"Conversation so far, with another assistant:\n{earlier}";
        if (earlier.Length + memory.Length > 0)
            prompt = string.Join("\n\n", new[] { memory, earlier, $"Now answer this:\n{prompt}" }.Where(t => t.Length > 0));

        var name = AgentName(s.Agent);
        ChatMessage? reply = null, tools = null;
        var text = new StringBuilder();
        var lastPost = Environment.TickCount64;
        var refused = new HashSet<string>();
        var queue = System.Threading.Channels.Channel.CreateUnbounded<ChatEvent>();

        var run = Task.Run(async () =>
        {
            try { await ChatRunner.RunAsync(new(s, prompt, _mcpServer!.Url, provider, env, _settings.McpServers, _guard), e => queue.Writer.TryWrite(e), ct); }
            finally { queue.Writer.Complete(); }
        }, CancellationToken.None);

        async Task CloseReplyAsync()
        {
            if (reply is null) return;
            await PostAsync(reply with { Text = text.ToString().Trim() });
            reply = null;
            text.Clear();
        }

        await foreach (var e in queue.Reader.ReadAllAsync(CancellationToken.None))
            switch (e)
            {
                case TextChunk t:
                    tools = null;
                    reply ??= ChatMessage.New(s.Id, "assistant", $"{name}\t{s.Model}", "");
                    text.Append(t.Text);
                    if (Environment.TickCount64 - lastPost < 60) break; // redraw at most ~16 times a second
                    lastPost = Environment.TickCount64;
                    MessageChanged?.Invoke(reply with { Text = text.ToString() });
                    break;
                case ToolUsed t:
                    await CloseReplyAsync();
                    tools = tools is null ? ChatMessage.New(s.Id, "tool", name, $"{t.Tool}\t{t.Detail.ReplaceLineEndings(" ")}")
                                          : tools with { Text = $"{tools.Text}\n{t.Tool}\t{t.Detail.ReplaceLineEndings(" ")}" };
                    await PostAsync(tools);
                    break;
                case AgentSession a:
                    s = s with { AgentSessionId = a.Id, AgentSessionOwner = s.Agent };
                    await SaveSessionAsync(s);
                    break;
                case ContextUsed c when c.Tokens > 0:
                    s = s with { ContextTokens = c.Tokens };
                    await SaveSessionAsync(s);
                    break;
                case ToolRefused r: refused.Add(r.Tool); break;
                case ChatFailed f:
                    await CloseReplyAsync();
                    await PostAsync(ChatMessage.New(s.Id, "error", name, Explain(f.Message, s.Agent)));
                    break;
            }
        await CloseReplyAsync();
        await run;
        if (refused.Count > 0 && s.Agent != "claude")
            await PostAsync(ChatMessage.New(s.Id, "note", name,
                $"Refused: {string.Join(", ", refused)}. OpenCode can't ask while it runs headless. Choose Accept edits or Full access to let it."));
    }

    // Says what to do about the failures people actually hit.
    private static string Explain(string message, string agent) =>
        message.Contains("authenticate", StringComparison.OrdinalIgnoreCase) || message.Contains("/login", StringComparison.OrdinalIgnoreCase)
            ? $"{message}\n\nSign in from the terminal: {(agent == "claude" ? "claude auth login" : "opencode auth login")}"
        : message.Contains("Configuration is invalid", StringComparison.OrdinalIgnoreCase)
            ? $"{message}\n\nOpenCode can't start until that file is fixed."
        : message;

    private static string Transcript(IReadOnlyList<ChatMessage> history)
    {
        var lines = history.Where(m => m.Role is "user" or "assistant")
            .Select(m => $"{(m.Role == "user" ? "User" : "Assistant")}: {m.Text}").Distinct(); // "Try again" says the same thing again
        var all = string.Join("\n\n", lines);
        return all.Length <= 24_000 ? all : "…" + all[^24_000..];
    }

    // Static so that any row can name its agent; the app has one host.
    private static ConnectedProvider[] s_connected = [];

    public static string AgentName(string agent) => AgentRef.ProviderOf(agent) is { } id
        ? s_connected.FirstOrDefault(p => p.Id == id)?.Name ?? ProviderCatalog.Find(id)?.Name ?? id
        : AgentCatalog.Entries.FirstOrDefault(e => e.Id == agent)?.DisplayName ?? (agent == "stub" ? "Demo" : agent);

    // The agent behind a saved reply, which may not be the one the session uses now.
    public static string? AgentOf(string name) => AgentCatalog.Entries.FirstOrDefault(e => e.DisplayName == name)?.Id
        ?? ((s_connected.FirstOrDefault(p => p.Name == name)?.Id ?? ProviderCatalog.All.FirstOrDefault(p => p.Name == name)?.Id) is { } id ? AgentRef.ApiPrefix + id : null);

    private static ConnectedProvider? ProviderOf(NexusSettings s, string id) => s.Providers.FirstOrDefault(p => p.Id == id);

    // ── Task mode ──────────────────────────────────────────────────────────────

    // The session's agent builds, together with the team from the settings. Every subtask gets one
    // agent and model; the same agent can work on several at once. The other roles go around them.
    private async Task RunTaskAsync(Session s, string instruction, IReadOnlyList<ChatMessage> history, CancellationTokenSource turn)
    {
        if (!await SessionGit.HasCommitsAsync(s.WorkDir, turn.Token))
        {
            var (fix, why) = SessionGit.InnerRepositories(s.WorkDir) switch
            {
                [] => ("Set up git and start", "Task mode gives every agent its own copy of the project, and that needs git. This folder has none yet.\n\n" +
                    "NEXUS can set it up: it saves everything in the folder as a first commit, only on this computer. Files that usually hold keys, such as .env, are left out."),
                [var one] => ($"Work in {Path.GetFileName(one)} and start", $"The project with git is in the folder {Path.GetRelativePath(s.WorkDir, one)}. The agents have to work there."),
                var many => ("", $"This folder holds several projects with their own git: {string.Join(", ", many.Select(m => Path.GetRelativePath(s.WorkDir, m)))}. Open the one you mean with Open folder."),
            };
            await PostAsync(ChatMessage.New(s.Id, "error", $"{ChatMessage.NeedsGit}\t{fix}", why));
            return;
        }
        if (await SessionGit.PrefixAsync(s.WorkDir, turn.Token) is { Length: > 0 })
            throw new InvalidOperationException("This folder is only a part of a git repository. Open the repository's top folder to use Task mode, or use Chat here.");
        var conversation = Transcript(history) is not { Length: > 0 } earlier ? "" :
            "\n\nEarlier in this session, so that you know what this is about. What is asked above comes first:\n<conversation>\n" +
                (earlier.Length <= 4000 ? earlier : "…" + earlier[^4000..]) + "\n</conversation>";
        var memory = new TeamMemory(s.ProjectPath);

        var settings = _settings with { WorkerAdapter = s.Agent, WorkerModel = s.Model };
        // Fallback models are ids of the default worker's agent; they mean nothing to another one.
        if (s.Agent != _settings.WorkerAdapter) settings = settings with { FallbackModels = [] };
        if (AgentRef.ProviderOf(s.Agent) is null)
            settings = settings.WithProfile(AgentProfile.Load(AgentProfile.PathFor(_nexusDir, s.Agent)).Profile);
        settings = settings with { WorkerModel = s.Model ?? settings.WorkerModel, Environment = EnvironmentOf(s) };

        var worker = await SelectAdapterAsync(s.Agent, settings) ?? throw new InvalidOperationException(
            AgentRef.ProviderOf(s.Agent) is null ? $"{AgentName(s.Agent)} is not installed. Install it under Settings, Coding agents."
            : "API workers run through OpenCode. Install it under Settings, Coding agents.");
        var coordinator = await SelectCoordinatorAsync(settings.CoordinatorAdapter, settings, s.WorkDir, note => _ = PostAsync(ChatMessage.New(s.Id, "note", "", note)))
            ?? throw new InvalidOperationException($"The coordinator '{settings.CoordinatorAdapter}' is not available. Choose another under Settings, Team and roles.");

        var ranked = await RankedModelsAsync(settings);
        async Task<Worker?> BackedAsync(string agent, string? model, string goodFor) => await WorkerAsync(agent, model, goodFor, settings) is { } w
            ? w with { Next = await NextAsync(w.Adapter, w.Model, ranked, settings) } : null;
        var team = new List<Worker>();
        var missing = new List<string>();
        foreach (var m in settings.Team)
            if (await BackedAsync(m.Agent, m.Model, m.GoodFor) is { } w) team.Add(w); else missing.Add(AgentName(m.Agent));
        var helpers = new Dictionary<string, Worker>(StringComparer.Ordinal);
        (string Agent, string? Model) own = (s.Agent, settings.WorkerModel);
        var auto = AutoModels(settings, own.Agent, own.Model, ranked);
        foreach (var role in Roles.All.Where(r => r.Id != Roles.Builder))
            if (settings.RoleOf(role.Id) is { Enabled: true } choice)
            {
                var (agent, model) = choice.Agent switch { null => (own.Agent, choice.Model ?? own.Model), RoleChoice.Auto => auto.TryGetValue(role.Id, out var best) ? (best.Agent, best.Model) : own, var a => (a, choice.Model) };
                if (await BackedAsync(agent, model, "") is { } w) helpers[role.Id] = w; else missing.Add($"{AgentName(agent)} as {role.Name.ToLowerInvariant()}");
            }
        if (missing.Count > 0)
            await PostAsync(ChatMessage.New(s.Id, "note", "", $"Left out, because it is not installed or connected: {string.Join(", ", missing.Distinct())}."));

        if (settings.CoordinatorAdapter != "stub" && !Nexus.Core.Quality.QualityGate.IsMaven(s.WorkDir) && !Nexus.Core.Quality.QualityGate.HasCommands(settings.Environment))
            await PostAsync(ChatMessage.New(s.Id, "note", "", "Nothing builds or tests this project by itself, so the agents' work is only read, not run. To change that, choose an environment with a Build or Test command for the session."));

        // Keeps the run's own worktrees out of the session's status, commits and cleanup.
        var nexusDir = Directory.CreateDirectory(Path.Combine(s.WorkDir, ".nexus")).FullName;
        TeamMemory.KeepOutOfGit(nexusDir);

        var run = ChatMessage.New(s.Id, "run", coordinator is BackupCoordinator ? AgentName("claude") : coordinator is ClaudeCliCoordinator c ? AgentName(c.Cli) : "Built-in stub",
            Guid.NewGuid().ToString("N"));
        await PostAsync(run);
        // The app's token, not the turn's: the run outlives this method and must end with the app.
        using var stop = turn.Token.Register(() => _orchestrator.StopRun(run.Text));
        var done = await _orchestrator.SubmitAsync(instruction, _cts.Token,
            new RunTarget(coordinator, worker, new ShadowRepo(nexusDir), s.WorkDir, settings, team, helpers,
                await NextAsync(worker, settings.WorkerModel, ranked, settings), new(conversation, memory.Digest(), memory.Reports())), run.Text);
        // SubmitAsync returns once agents are starting; from here StopRun ends it, not this turn.
        try { memory.Remember(done.Remember); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log($"Could not write the team's memory in {s.ProjectPath}: {ex.Message}"); }
        if (done.Builders == 0 && done.Called.Length == 0)
            await PostAsync(run with { Role = "assistant", Text = done.Answer.Length > 0 ? done.Answer : GoesOn(done) });
        else
        {
            if (done.Answer.Length > 0) await PostAsync(ChatMessage.New(s.Id, "assistant", run.Author, done.Answer));
            if (Team(done) is { Length: > 0 } who) await PostAsync(ChatMessage.New(s.Id, "note", "", who));
        }
    }

    private static string GoesOn(Submitted d) => d.Continued.Length == 0 ? "" :
        $"{string.Join(", ", d.Continued)}: {(d.Continued.Length == 1 ? "the agent that made it goes" : "the agents that made them go")} on with this. {(d.Continued.Length == 1 ? "Its" : "Their")} work was not approved yet, so nobody new is needed.";

    // Who was called and who was not, so that a check nobody made is no surprise.
    private static string Team(Submitted d)
    {
        static string Names(IEnumerable<string> roles) => string.Join(", ", Roles.All.Where(r => roles.Contains(r.Id)).Select(r => r.Name.ToLowerInvariant()));
        var called = $"{(d.Builders == 1 ? "1 builder" : $"{d.Builders} builders")}{(d.Called.Length > 0 ? ", " + Names(d.Called) : "")}";
        return string.Join(" ", new[] { GoesOn(d), d.Skipped.Length == 0 || d.Builders == 0 ? "" : $"Called for this: {called}. Not needed: {Names(d.Skipped)}." }.Where(t => t.Length > 0));
    }

    // The answer to ChatMessage.NeedsGit: the session moves to the repository inside its folder, or its folder becomes one.
    public async Task<Session> PrepareForTasksAsync(Session s)
    {
        if (await SessionGit.HasCommitsAsync(s.WorkDir, _cts.Token)) return s;
        var note = "Git is set up. Everything that was in the folder is in the first commit.";
        if (SessionGit.InnerRepositories(s.WorkDir) is [var inner])
        {
            // An agent's own memory of the talk belongs to the old folder; it gets the transcript instead.
            s = s with { WorkDir = inner, AgentSessionId = null, AgentSessionOwner = null };
            note = $"This session now works in {inner}";
        }
        if (!await SessionGit.HasCommitsAsync(s.WorkDir, _cts.Token)) await SessionGit.SetUpAsync(s.WorkDir, _cts.Token);
        s = s with { BaseRef = await ShadowRepo.TryGetProjectHeadHashAsync(s.WorkDir, _cts.Token) };
        await SaveSessionAsync(s);
        await PostAsync(ChatMessage.New(s.Id, "note", "", note));
        return s;
    }

    public const string Stopped = "Stopped";

    public async Task StopRunAsync(string sessionId, string runId)
    {
        _orchestrator.StopRun(runId);
        var tasks = await ReadAsync(db => new TaskRepository(db).LoadAllAsync());
        foreach (var t in tasks.Where(t => t.RunId == runId && t.Status is (TaskStatus.Pending or TaskStatus.Running or TaskStatus.Orphaned)))
            await SaveAsync(new TaskStatusChangedEvent(t.Id, TaskStatus.Failed));
        await PostAsync(ChatMessage.New(sessionId, "note", "", Stopped));
    }

    // ── Permissions ────────────────────────────────────────────────────────────

    private readonly ConcurrentDictionary<string, (string Project, string WorkDir)> _projectOf = new(StringComparer.Ordinal);
    public void Track(Session s) => _projectOf[s.Id] = (s.ProjectPath, s.WorkDir);

    // "Always" means this exact command, or for the edit tools any file of the project. A file
    // that the guard would ask about stays this exact file, also while the guard is off.
    private static string RuleFor((string Project, string WorkDir) at, PermissionRequest r) =>
        // What the guard asks about is always this exact thing for this reason: "any file" must not cover it.
        r.Why.Length > 0 ? $"{at.Project}|Guard, {r.Tool}, {r.Why}|{r.Detail}"
        : $"{at.Project}|{r.Tool}|{(r.Tool is "Edit" or "Write" or "NotebookEdit" && IsProjectFile(r, at.WorkDir) ? "" : r.Detail)}";

    private static bool IsProjectFile(PermissionRequest r, string workDir) => workDir.Length > 0 && GuardRules.Judge(r.Tool,
        System.Text.Json.JsonSerializer.SerializeToElement(new { file_path = r.Detail }), workDir, alone: false).Verdict == Verdict.Allow;

    private bool IsAlwaysAllowed(PermissionRequest r) =>
        _projectOf.TryGetValue(r.SessionId, out var project) && _settings.AllowRules.Contains(RuleFor(project, r));

    public async Task AllowAlwaysAsync(PermissionRequest r)
    {
        if (_projectOf.TryGetValue(r.SessionId, out var project))
            await UpdateSettingsAsync(s => s with { AllowRules = s.AllowRules.Append(RuleFor(project, r)).Distinct().ToArray() });
        Permissions.Answer(r.Id, true);
    }

    // For preferences that need no validation and don't touch agents already chosen for a run.
    public async Task UpdateSettingsAsync(Func<NexusSettings, NexusSettings> change)
    {
        _settings = change(_settings);
        await _settings.SaveAsync(SettingsPath);
    }
}
