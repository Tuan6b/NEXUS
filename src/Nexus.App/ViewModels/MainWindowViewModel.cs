using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexus.App.Controls;
using Nexus.Core.Chat;
using Nexus.Core.Domain;
using Nexus.Core.Settings;
using Nexus.Core.Workspace;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.App.ViewModels;

public sealed record PaletteItem(string Name, string Kind, string Shape, Action Go);

public sealed record SessionAction(string Name, string Detail, IRelayCommand Run);

// The window: which screen is open, the projects and sessions in the rail, and everything that
// arrives from AppHost, which raises its events on background threads.
public partial class MainWindowViewModel : ObservableObject
{
    public AppHost? Host { get; private set; }
    public ComposerViewModel Composer { get; }
    public SideViewModel Side { get; }
    public SettingsViewModel Settings { get; }

    // Set by the window; dialogs and the clipboard need it.
    public Func<Task<string?>> PickFolder { get; set; } = () => Task.FromResult<string?>(null);
    public Func<Task<IReadOnlyList<string>>> PickFiles { get; set; } = () => Task.FromResult<IReadOnlyList<string>>([]);
    public Func<string, Task> CopyText { get; set; } = _ => Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHome), nameof(IsSession), nameof(IsSettings), nameof(IsWork), nameof(IsSideVisible), nameof(IsTerminalVisible))]
    private string _screen = "home"; // home | session | settings
    public bool IsHome => Screen == "home";
    public bool IsSession => Screen == "session";
    public bool IsSettings => Screen == "settings";
    public bool IsWork => !IsSettings;

    public ObservableCollection<ProjectViewModel> Projects { get; } = [];
    public ObservableCollection<SessionViewModel> Archived { get; } = [];
    public ObservableCollection<SessionViewModel> Needs { get; } = [];
    public bool HasArchived => Archived.Count > 0;
    public bool HasNeeds => Needs.Count > 0;
    public bool HasProjects => Projects.Count > 0;
    public bool NoProjects => Projects.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSideVisible), nameof(IsTerminalVisible))]
    private SessionViewModel? _current;
    public bool IsSideVisible => IsSession && Current?.IsSideOpen == true;
    public bool IsTerminalVisible => IsSession && Current?.IsTerminalOpen == true;

    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private bool _isActionMenuOpen;
    [ObservableProperty] private IReadOnlyList<SessionAction> _actions = [];
    [ObservableProperty] private bool _isPaletteOpen;
    [ObservableProperty] private string _paletteQuery = "";
    [ObservableProperty] private IReadOnlyList<PaletteItem> _paletteItems = [];
    [ObservableProperty] private PaletteItem? _paletteSelection;

    public ObservableCollection<TerminalTab> Terminals { get; } = []; // of every session; the view filters
    public IEnumerable<TerminalTab> CurrentTerminals => Terminals.Where(t => t.SessionId == Current?.Id);

    private readonly Dictionary<string, SessionViewModel> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskViewModel> _tasks = new(StringComparer.Ordinal);

    public MainWindowViewModel()
    {
        Composer = new(this);
        Side = new(this);
        Settings = new(this);
    }

    public void SetHost(AppHost host)
    {
        Host = host;
        host.History = id => Dispatcher.UIThread.Invoke(() => _sessions.TryGetValue(id, out var s) ? s.Messages.Select(m => m.Model).ToList() : []);
        host.WorkspaceLoaded += w => Ui(() => Load(w));
        host.SessionChanged += s => Ui(() => Put(s));
        host.MessageChanged += m => Ui(() => Put(m));
        host.TaskCreated += t => Ui(() => Put(t));
        host.TaskStatusChanged += (id, status) => Ui(() => ChangeTask(id, t => t with { Status = status }, $"status   {status}"));
        host.TaskMoved += (id, agent, model) => Ui(() => ChangeTask(id, t => t with { AgentId = agent, Model = model }, $"now with {AppHost.AgentName(agent)}, {model ?? "default model"}"));
        host.TaskProgressUpdated += (id, percent, note) => Ui(() => ChangeTask(id, t => t with { ProgressPercent = percent }, $"{percent,3}%     {note}"));
        host.TaskReported += (id, report) => Ui(() => ChangeTask(id, t => t with { Report = report }, "report received"));
        host.AgentRegistered += a => Ui(() => { if (_tasks.TryGetValue(TaskOf(a.Id), out var t)) t.LastSignal = $"{a.LastSeen.LocalDateTime:HH:mm:ss}, {a.Live}"; });
        host.ActivityLogged += line => Ui(() => Log(line));
        host.Permissions.Requested += r => Ui(() => Ask(r));
    }

    private static void Ui(Action a) => Dispatcher.UIThread.Post(a);
    private static string TaskOf(string agentId) => agentId.EndsWith("-agent", StringComparison.Ordinal) ? agentId[..^6] : agentId;

    // Commands are async void at the top: an exception that escaped would end the app.
    public async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Say(ex.Message); }
    }

    private int _noticeNumber;
    public async void Say(string text)
    {
        var n = ++_noticeNumber;
        Notice = text.Trim();
        await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(text.Length / 12.0, 5, 14)));
        if (n == _noticeNumber) Notice = "";
    }

    [RelayCommand] private void CloseNotice() => Notice = "";

    // ── What arrives from the host ─────────────────────────────────────────────

    private void Load(SavedWorkspace w)
    {
        foreach (var p in w.Projects) Projects.Add(new(p));
        foreach (var s in w.Sessions.OrderBy(s => s.UpdatedAt))
        {
            Put(s);
            foreach (var m in w.Messages[s.Id]) Put(m);
        }
        foreach (var t in w.Tasks) Put(t);
        Composer.Project = Projects.FirstOrDefault(p => p.Path == w.Sessions.MaxBy(s => s.UpdatedAt)?.ProjectPath) ?? Projects.FirstOrDefault();
        Settings.ApplyLook();
        Composer.LoadDefaults();
        RefreshRail();
    }

    private void Put(Session s)
    {
        Host?.Track(s);
        if (!_sessions.TryGetValue(s.Id, out var vm)) _sessions[s.Id] = vm = new(s);
        var wasArchived = Archived.Contains(vm);
        vm.Update(s);
        if (Projects.FirstOrDefault(p => p.Path == s.ProjectPath) is { } project)
        {
            if (s.Archived) { project.Sessions.Remove(vm); if (!wasArchived) Archived.Insert(0, vm); }
            else { Archived.Remove(vm); if (!project.Sessions.Contains(vm)) project.Sessions.Insert(0, vm); }
        }
        if (vm == Current) Composer.Refresh();
        RefreshRail();
    }

    private void Put(ChatMessage m)
    {
        if (!_sessions.TryGetValue(m.SessionId, out var s)) return;
        s.Put(m);
        if (m.Role == "run") foreach (var t in _tasks.Values.Where(t => t.Item.RunId == m.Text)) AttachTask(t);
        TranscriptChanged?.Invoke(s);
    }

    // The view scrolls to the end when the reader is already there.
    public event Action<SessionViewModel>? TranscriptChanged;

    private void Put(TaskItem item)
    {
        if (_tasks.TryGetValue(item.Id, out var known)) known.Update(item);
        else _tasks[item.Id] = new(item);
        AttachTask(_tasks[item.Id]);
    }

    private void AttachTask(TaskViewModel t)
    {
        foreach (var s in _sessions.Values)
            if (s.Messages.FirstOrDefault(m => m.IsRun && m.Text == t.Item.RunId) is { } run)
            {
                if (!run.Tasks.Contains(t)) run.Tasks.Add(t);
                TasksChanged(s);
                return;
            }
    }

    private void ChangeTask(string id, Func<TaskItem, TaskItem> change, string log)
    {
        if (!_tasks.TryGetValue(id, out var t)) return;
        var before = t.Status;
        t.Update(change(t.Item));
        t.AddLog(log);
        if (SessionOf(t) is { } s) TasksChanged(s);
        if (t.Status != before && Side.Task == t) _ = Side.RefreshAsync();
    }

    private SessionViewModel? SessionOf(TaskViewModel t) => _sessions.Values.FirstOrDefault(s => s.Tasks.Contains(t));

    private void TasksChanged(SessionViewModel s)
    {
        foreach (var run in s.Messages.Where(m => m.IsRun))
            run.RunState = run.Tasks.Count == 0 ? s.IsTurnRunning ? "Deciding who is needed and splitting the work" : ""
                : string.Join(", ", run.Tasks.GroupBy(t => t.Status).OrderBy(g => g.Key).Select(g => $"{g.Count()} {Word(g.Key)}"));
        s.Refresh();
        if (s == Current) Composer.Refresh();
        RefreshRail();

        static string Word(TaskStatus status) => status switch
        {
            TaskStatus.Done => "to review", TaskStatus.Pending => "waiting", TaskStatus.Running => "working",
            TaskStatus.Orphaned => "out of contact", TaskStatus.Escalated => "gave up", TaskStatus.Flagged => "found problems", _ => status.ToString().ToLowerInvariant(),
        };
    }

    // Activity lines name their task as 'id'; the ones about no task only matter as errors.
    private void Log(string line)
    {
        var known = _tasks.Values.Where(t => line.Contains($"'{t.Id}'", StringComparison.Ordinal)).ToList();
        foreach (var t in known) t.AddLog(line);
        if (known.Count == 0 && line.StartsWith("[Error]", StringComparison.Ordinal)) Say(line[7..]);
    }

    private void Ask(PermissionRequest r)
    {
        if (!_sessions.TryGetValue(r.SessionId, out var s)) { Host!.Permissions.Answer(r.Id, false); return; }
        if (s.Ask is null) s.Ask = r; else s.Waiting.Enqueue(r);
        s.Refresh();
        RefreshRail();
        TranscriptChanged?.Invoke(s);
    }

    private void RefreshRail()
    {
        var needs = _sessions.Values.Where(s => s.NeedsYou && !s.Model.Archived).OrderByDescending(s => s.Model.UpdatedAt).ToList();
        if (!needs.SequenceEqual(Needs)) { Needs.Clear(); foreach (var s in needs) Needs.Add(s); }
        foreach (var p in new[] { nameof(HasArchived), nameof(HasNeeds), nameof(HasProjects), nameof(NoProjects) }) OnPropertyChanged(p);
    }

    // ── Permission answers ─────────────────────────────────────────────────────

    [RelayCommand] private void AllowOnce(SessionViewModel s) => Answer(s, r => Host!.Permissions.Answer(r.Id, true));
    [RelayCommand] private void Deny(SessionViewModel s) => Answer(s, r => Host!.Permissions.Answer(r.Id, false));
    [RelayCommand] private void AllowAlways(SessionViewModel s) => Answer(s, r => _ = GuardAsync(() => Host!.AllowAlwaysAsync(r)));

    private void Answer(SessionViewModel s, Action<PermissionRequest> answer)
    {
        if (s.Ask is not { } r) return;
        s.Ask = s.Waiting.TryDequeue(out var next) ? next : null;
        answer(r);
        s.Refresh();
        RefreshRail();
    }

    // ── Moving around ──────────────────────────────────────────────────────────

    private void CloseMenus() => IsActionMenuOpen = IsPaletteOpen = Composer.IsAgentMenuOpen = false;

    [RelayCommand]
    public void GoHome()
    {
        CloseMenus();
        Select(null);
        if (!IsHome) PickBackground(next: true);
        Screen = "home";
    }

    // ── Home background ──

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(BackgroundName))] private string _background = Scenes.None;
    public string BackgroundName => Background == Scenes.None ? "Add background" : Scenes.NameOf(Background);

    // "Surprise me" shows another scene on every visit; anything else stays as chosen.
    public void PickBackground(bool next = false)
    {
        var chosen = Host!.Settings.Background;
        if (chosen == Scenes.None || Scenes.Ids.Contains(chosen)) Background = chosen;
        else if (Background == Scenes.None) Background = Scenes.Ids[Random.Shared.Next(Scenes.Ids.Length)];
        else if (next) Background = Scenes.After(Background);
    }

    [RelayCommand]
    private Task NextBackgroundAsync()
    {
        Background = Scenes.After(Background);
        return Host!.Settings.Background is var chosen && (chosen == Scenes.None || Scenes.Ids.Contains(chosen))
            ? GuardAsync(() => Host!.UpdateSettingsAsync(s => s with { Background = Background })) : Task.CompletedTask;
    }

    [RelayCommand]
    private void NewIn(ProjectViewModel p)
    {
        GoHome();
        Composer.Project = p;
    }

    [RelayCommand]
    public void Open(SessionViewModel s)
    {
        CloseMenus();
        if (s.Model.Archived) { _ = GuardAsync(() => Host!.SaveSessionAsync(s.Model with { Archived = false })); }
        Select(s);
        Screen = "session";
    }

    private void Select(SessionViewModel? s)
    {
        if (Current == s) return;
        if (Current is not null) Current.IsCurrent = false;
        Current = s;
        if (s is not null) s.IsCurrent = true;
        Composer.Attach(s);
        if (s is null) Composer.LoadDefaults();
        Side.Show(null);
        BuildActions();
        OnPropertyChanged(nameof(CurrentTerminals));
        SessionShown?.Invoke();
    }

    public event Action? SessionShown;

    [RelayCommand] private void GoSettings() => OpenSettings(Settings.Section);

    public void OpenSettings(string section)
    {
        CloseMenus();
        Settings.Open(section);
        Screen = "settings";
    }

    [RelayCommand]
    private void NextSession()
    {
        var all = Projects.SelectMany(p => p.Sessions).ToList();
        if (all.Count > 0) Open(all[(all.IndexOf(Current!) + 1) % all.Count]);
    }

    [RelayCommand]
    private async Task OpenFolderAsync()
    {
        if (await PickFolder() is not { } path) return;
        await GuardAsync(async () =>
        {
            var p = await Host!.OpenProjectAsync(path);
            var vm = Projects.FirstOrDefault(x => x.Path == p.Path);
            if (vm is null) Projects.Add(vm = new(p));
            RefreshRail();
            NewIn(vm);
        });
    }

    [RelayCommand] private void FlipTheme() => Settings.ThemeIndex = Theme.IsDark ? 1 : 2;

    // ── Sessions ───────────────────────────────────────────────────────────────

    public async Task StartSessionAsync(NewSession target, string text, bool task, IReadOnlyList<string> files)
    {
        var s = await Host!.CreateSessionAsync(target);
        Put(s);
        Composer.HomeDraft = "";
        var vm = _sessions[s.Id];
        vm.IsTaskMode = task;
        Open(vm);
        await SendAsync(vm, text, task, files);
    }

    public async Task SendAsync(SessionViewModel s, string text, bool task, IReadOnlyList<string> files)
    {
        s.IsTurnRunning = true;
        TasksChanged(s);
        try { await Host!.SendAsync(s.Model, text, task, files); }
        catch (Exception ex) when (ex is not OperationCanceledException) { Say(ex.Message); }
        finally
        {
            // Through the queue: messages of this turn may still be waiting in it.
            Ui(() =>
            {
                s.IsTurnRunning = false;
                TasksChanged(s);
                if (s == Current && Side.Task is null) _ = Side.RefreshAsync();
            });
        }
    }

    [RelayCommand]
    public Task StopAsync(SessionViewModel? s) => s is null ? Task.CompletedTask : GuardAsync(async () =>
    {
        s.Waiting.Clear();
        s.Ask = null;
        Host!.Stop(s.Id);
        foreach (var run in s.Tasks.Where(t => t.IsActive).Select(t => t.Item.RunId).Distinct().ToList()) await Host.StopRunAsync(s.Id, run);
    });

    [RelayCommand] private Task Escape() { if (IsPaletteOpen || IsActionMenuOpen || Composer.IsAgentMenuOpen) { CloseMenus(); return Task.CompletedTask; } return Current?.IsBusy == true ? StopAsync(Current) : Task.CompletedTask; }

    public Task RenameAsync(SessionViewModel s, string title) =>
        title.Trim().Length == 0 || title.Trim() == s.Title ? Task.CompletedTask : GuardAsync(() => Host!.SaveSessionAsync(s.Model with { Title = title.Trim() }));

    [RelayCommand]
    private Task ArchiveAsync() => GuardAsync(async () =>
    {
        if (Current is not { } s) return;
        if (s.IsBusy) { Say("Stop the agent before archiving this session."); return; }
        await Host!.SaveSessionAsync(s.Model with { Archived = true });
        GoHome();
        Say(s.Model.Branch is null ? "Session archived." : "Session archived. Its worktree is kept; remove it under Settings, Worktrees.");
    });

    [RelayCommand] private Task CopyAsync(MessageViewModel m) => GuardAsync(async () => { await CopyText(m.Text); Say("Copied."); });
    [RelayCommand] private void EditMessage(MessageViewModel m) => Composer.Draft = m.Text;

    [RelayCommand]
    private Task RetryAsync(MessageViewModel m)
    {
        if (Current is not { IsBusy: false } s) return Task.CompletedTask;
        var asked = s.Messages.Take(s.Messages.IndexOf(m)).LastOrDefault(x => x.IsUser);
        return asked is null ? Task.CompletedTask : SendAsync(s, asked.Text, Composer.IsTask, []);
    }

    [RelayCommand]
    private Task FixAsync(MessageViewModel m) => GuardAsync(async () =>
    {
        if (Current is not { IsBusy: false } s) return;
        var asked = s.Messages.Take(s.Messages.IndexOf(m)).LastOrDefault(x => x.IsUser);
        Put(await Host!.PrepareForTasksAsync(s.Model));
        m.IsFixed = true;
        _ = Composer.LoadBranchesAsync(Composer.Project); // new sessions can have a worktree now
        if (asked is not null) await SendAsync(s, asked.Text, true, []);
    });

    [RelayCommand] private void ToggleTools(MessageViewModel m) => m.IsOpen = !m.IsOpen;

    [RelayCommand]
    private void PickTask(TaskViewModel t)
    {
        if (Current is null) return;
        Current.IsSideOpen = true;
        OnPropertyChanged(nameof(IsSideVisible));
        Side.Show(t);
    }

    [RelayCommand]
    private void ToggleSide()
    {
        if (Current is null) return;
        Current.IsSideOpen = !Current.IsSideOpen;
        OnPropertyChanged(nameof(IsSideVisible));
        if (Current.IsSideOpen) _ = Side.RefreshAsync();
    }

    // ── Actions and terminals ──────────────────────────────────────────────────

    [RelayCommand] private void ToggleActionMenu() { BuildActions(); IsActionMenuOpen = !IsActionMenuOpen; }

    [ObservableProperty] private SessionAction? _mainAction;

    private void BuildActions()
    {
        if (Current is not { } s || Host is null) { Actions = []; MainAction = null; return; }
        var env = Host.EnvironmentOf(s.Model);
        var list = new List<SessionAction>();
        void Add(string name, string? command) { if (command is { Length: > 0 }) list.Add(new(name, command, new RelayCommand(() => { IsActionMenuOpen = false; RunInTerminal(name, command); }))); }
        Add("Test", env?.Test);
        Add("Build", env?.Build);
        Add("Run", env?.Run);
        if (list.Count == 0) list.Add(new("Set up actions", "", new RelayCommand(() => OpenSettings("Environments"))));
        MainAction = list[0];
        list.Add(new("Commit changes", s.Model.Branch ?? "", new AsyncRelayCommand(() => { IsActionMenuOpen = false; return CommitAsync(s); })));
        if (s.Model.Branch is not null) list.Add(new("Create pull request", "gh", new RelayCommand(() => { IsActionMenuOpen = false; IsConfirmingPr = true; })));
        Actions = list;
    }

    private Task CommitAsync(SessionViewModel s) => GuardAsync(async () =>
    {
        var did = await SessionGit.CommitAllAsync(s.Model.WorkDir, s.Title);
        Say(did ? $"Committed on {s.Model.Branch ?? "the current branch"}." : "There is nothing to commit.");
        await Side.RefreshAsync();
    });

    // Pushing publishes the branch, so it always asks first.
    [ObservableProperty] private bool _isConfirmingPr;
    [RelayCommand] private void CancelPr() => IsConfirmingPr = false;

    [RelayCommand]
    private Task ConfirmPrAsync() => GuardAsync(async () =>
    {
        IsConfirmingPr = false;
        if (Current is not { Model.Branch: { } branch } s) return;
        await SessionGit.CommitAllAsync(s.Model.WorkDir, s.Title);
        Say("Pushing the branch and opening a pull request.");
        Say(await SessionGit.CreatePullRequestAsync(s.Model.WorkDir, branch, s.Title));
    });

    [RelayCommand]
    private void ToggleTerminal()
    {
        if (Current is not { } s) return;
        s.IsTerminalOpen = !s.IsTerminalOpen;
        if (s.IsTerminalOpen && !CurrentTerminals.Any()) NewTerminal();
        OnPropertyChanged(nameof(IsTerminalVisible));
    }

    [RelayCommand] private void NewTerminal() => RunInTerminal("Terminal", null);

    private void RunInTerminal(string name, string? command)
    {
        if (Current is not { } s) return;
        if (!Directory.Exists(s.Model.WorkDir)) { Say($"The session's folder no longer exists: {s.Model.WorkDir}"); return; }
        var env = Host?.EnvironmentOf(s.Model)?.Variables ?? [];
        var (process, args) = TerminalCommand(command, env);
        var tab = new TerminalTab(s.Id, name, s.Model.WorkDir, process, args);
        Terminals.Add(tab);
        s.IsTerminalOpen = true;
        PickTerminal(tab);
        OnPropertyChanged(nameof(IsTerminalVisible));
    }

    // PowerShell sets the environment's variables, runs the command through cmd (the shell the
    // Environments page documents), and stays open. Base64 because no quoting survives both shells.
    public static (string Process, string[] Args) TerminalCommand(string? command, IReadOnlyDictionary<string, string> env)
    {
        if (!OperatingSystem.IsWindows())
            return (Environment.GetEnvironmentVariable("SHELL") ?? "/bin/sh", command is null ? [] : ["-c", $"{command}; exec $SHELL"]);
        var script = new StringBuilder();
        foreach (var (k, v) in env) script.Append($"${{env:{k}}} = {Quote(v)}\n");
        if (command is not null)
            // Started by hand: PowerShell 5 rewrites quotes in the arguments of a native command.
            script.Append($"$c = {Quote(command)}\nWrite-Host ('> ' + $c)\n"
                + "$p = New-Object Diagnostics.ProcessStartInfo 'cmd.exe', ('/d /s /c \"' + $c + '\"')\n$p.UseShellExecute = $false\n[Diagnostics.Process]::Start($p).WaitForExit()\n");
        return ("powershell.exe", script.Length == 0 ? ["-NoLogo"]
            : ["-NoLogo", "-NoExit", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()))]);

        static string Quote(string v) => $"'{v.Replace("'", "''")}'";
    }

    [RelayCommand]
    private void PickTerminal(TerminalTab tab)
    {
        foreach (var t in Terminals.Where(t => t.SessionId == tab.SessionId)) t.IsCurrent = t == tab;
        OnPropertyChanged(nameof(CurrentTerminals));
        SessionShown?.Invoke();
    }

    [RelayCommand]
    private void CloseTerminal(TerminalTab tab)
    {
        Terminals.Remove(tab);
        if (CurrentTerminals.LastOrDefault() is { } next) PickTerminal(next);
        else if (Current is { IsTerminalOpen: true }) ToggleTerminal();
        OnPropertyChanged(nameof(CurrentTerminals));
    }

    // ── Search ─────────────────────────────────────────────────────────────────

    [RelayCommand]
    private void OpenPalette()
    {
        CloseMenus();
        PaletteQuery = "";
        Search();
        IsPaletteOpen = true;
    }

    [RelayCommand] private void ClosePalette() => IsPaletteOpen = false;
    partial void OnPaletteQueryChanged(string value) => Search();

    private void Search()
    {
        var commands = new List<PaletteItem>
        {
            new("New session", "Command", "circle", GoHome), new("Open folder", "Command", "square", () => OpenFolderCommand.Execute(null)),
            new("Switch light and dark", "Command", "flower", FlipTheme),
        };
        if (Current is not null)
        {
            commands.Add(new("Terminal", "Command", "slanted", ToggleTerminal));
            commands.Add(new("Changes and plan", "Command", "pentagon", ToggleSide));
            var memory = new Nexus.Core.History.TeamMemory(Current.Model.ProjectPath).Folder;
            if (Directory.Exists(memory) && new DirectoryInfo(memory).LinkTarget is null)
                commands.Add(new("Team memory", "Folder", "flower", () => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(memory + Path.DirectorySeparatorChar) { UseShellExecute = true })?.Dispose()));
        }
        var all = _sessions.Values.OrderByDescending(s => s.NeedsYou).ThenByDescending(s => s.Model.UpdatedAt)
            .Select(s => new PaletteItem(s.Title, s.ProjectName, s.Shape, () => Open(s)))
            .Concat(commands)
            .Concat(_sessions.Values.SelectMany(s => s.Tasks.Select(t => new PaletteItem(t.Id, $"Task, {t.State}", t.Shape, () => { Open(s); PickTask(t); }))))
            .Concat(SettingsViewModel.Sections.Select(x => new PaletteItem(x.Name, "Settings", x.Shape, () => OpenSettings(x.Name))));
        var words = PaletteQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        PaletteItems = all.Where(i => words.All(w => $"{i.Name} {i.Kind}".Contains(w, StringComparison.OrdinalIgnoreCase))).Take(40).ToList();
        PaletteSelection = PaletteItems.FirstOrDefault();
    }

    public void MovePalette(int by)
    {
        if (PaletteItems.Count == 0) return;
        var i = PaletteSelection is null ? 0 : PaletteItems.ToList().IndexOf(PaletteSelection);
        PaletteSelection = PaletteItems[Math.Clamp(i + by, 0, PaletteItems.Count - 1)];
    }

    [RelayCommand]
    private void RunPalette(PaletteItem? item)
    {
        if ((item ?? PaletteSelection) is not { } i) return;
        IsPaletteOpen = false;
        i.Go();
    }
}
