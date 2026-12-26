using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexus.App.Controls;
using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Providers;
using Nexus.Core.Workspace;

namespace Nexus.App.ViewModels;

public sealed record AgentChoice(string Agent, string? Model, string Name, string ModelLabel, bool IsReady, bool IsCurrent)
{
    public string Shape => Shapes.ForAgent(Agent);
}

public sealed record AgentGroup(string Name, IReadOnlyList<AgentChoice> Items);

// The one message box. On the home screen it also decides where a new session runs; inside a
// session it edits that session's agent, model and permission.
public partial class ComposerViewModel : ObservableObject
{
    private readonly MainWindowViewModel _main;
    private SessionViewModel? _session;
    private bool _loading;

    public ComposerViewModel(MainWindowViewModel main) => _main = main;

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanSend))] private string _draft = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Placeholder), nameof(TeamLabel))] private bool _isTask = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(AgentName), nameof(ModelLabel), nameof(AgentShape), nameof(SendShape))] private string _agent = "claude";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ModelLabel))] private string? _model;
    [ObservableProperty] private int _permission;
    [ObservableProperty] private bool _isAgentMenuOpen;
    [ObservableProperty] private string _customModel = "";
    [ObservableProperty] private IReadOnlyList<AgentGroup> _agentGroups = [];

    // New session only
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanSend), nameof(HasProject))] private ProjectViewModel? _project;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(NewWorktree))] private int _where;
    [ObservableProperty] private bool _canWorktree = true;
    [ObservableProperty] private string? _base;
    [ObservableProperty] private string _environment = NoEnvironment;
    public ObservableCollection<string> Bases { get; } = [];
    public ObservableCollection<string> Environments { get; } = [];
    public ObservableCollection<string> Files { get; } = [];
    public const string NoEnvironment = "No environment";

    public static string[] PermissionNames { get; } = ["Ask first", "Accept edits", "Plan only", "Full access"];
    public static string[] DefaultPermissionNames { get; } = PermissionNames[..Permissions.Defaults.Length];
    public static string[] WhereNames { get; } = ["New worktree", "In project folder"];

    public bool HasProject => Project is not null;
    public bool NewWorktree => Where == 0;
    public bool HasFiles => Files.Count > 0;
    public bool IsBusy => _session?.IsBusy == true;
    public bool IsIdle => !IsBusy;
    public string AgentName => AppHost.AgentName(Agent);
    public string ModelLabel => Model is { Length: > 0 } m ? m : AgentRef.ProviderOf(Agent) is null ? "default model" : "";
    // The rest of the team, in Task mode.
    public string TeamLabel => IsTask && _main.Host?.Settings.Team.Length is > 0 and var n ? $"+{n}" : "";
    public string TeamText
    {
        get
        {
            if (_main.Host?.Settings is not { } s) return "";
            var roles = Roles.All.Count(r => r.Id != Roles.Builder && s.RoleOf(r.Id).Enabled);
            return $"{(s.Team.Length switch { 0 => "no extra agents", 1 => "1 more agent", var n => $"{n} more agents" })}, {(roles == 1 ? "1 role" : $"{roles} roles")}";
        }
    }
    [RelayCommand] private void OpenTeam() { IsAgentMenuOpen = false; _main.OpenSettings("Team and roles"); }

    public string AgentShape => Shapes.ForAgent(Agent);
    public string SendShape => IsBusy ? "run" : AgentShape;
    public string SendLabel => IsBusy ? "Stop (Esc)" : "Send (Enter)";
    public bool CanSend => IsBusy || Draft.Trim().Length > 0 && (_session is not null || Project is not null);
    public string Placeholder => IsTask ? "Describe what to build. Subtasks run in parallel." : "One agent answers. Use Task to put the whole team on it.";

    // Called when the user moves to another session, or home (null).
    public void Attach(SessionViewModel? s)
    {
        if (_session is not null) { _session.Draft = Draft; _session.IsTaskMode = IsTask; }
        else if (s is not null) HomeDraft = Draft;
        _session = s;
        _loading = true;
        Files.Clear();
        OnPropertyChanged(nameof(HasFiles));
        Draft = s?.Draft ?? HomeDraft;
        if (s is not null)
        {
            IsTask = s.IsTaskMode;
            (Agent, Model) = (s.Model.Agent, s.Model.Model);
            Permission = Math.Max(0, Array.IndexOf(Permissions.All, s.Model.Permission));
        }
        _loading = false;
        IsAgentMenuOpen = false;
        Refresh();
    }

    public string HomeDraft { get; set; } = "";

    public void Refresh()
    {
        foreach (var p in new[] { nameof(IsBusy), nameof(IsIdle), nameof(SendShape), nameof(SendLabel), nameof(CanSend), nameof(TeamLabel), nameof(TeamText) }) OnPropertyChanged(p);
        SendCommand.NotifyCanExecuteChanged();
    }

    public void LoadDefaults()
    {
        var s = _main.Host!.Settings;
        _loading = true;
        if (_session is null)
        {
            Agent = s.DefaultAgent;
            if (AgentRef.ProviderOf(Agent) is { } id) Model = s.Providers.FirstOrDefault(p => p.Id == id)?.Models.FirstOrDefault();
            Permission = Math.Max(0, Array.IndexOf(Permissions.Defaults, s.DefaultPermission));
            Where = s.NewWorktreeByDefault && CanWorktree ? 0 : 1;
        }
        _loading = false;
        RefreshEnvironments();
    }

    public void RefreshEnvironments()
    {
        var keep = Environment;
        Environments.Clear();
        foreach (var e in _main.Host!.Settings.Environments) Environments.Add(e.Name);
        Environments.Add(NoEnvironment);
        Environment = null!; // the picker lost its selection with the old items; make it look again
        Environment = Environments.Contains(keep) && keep != NoEnvironment ? keep : Environments[0];
    }

    partial void OnDraftChanged(string value) => SendCommand.NotifyCanExecuteChanged();
    partial void OnPermissionChanged(int value)
    {
        if (value < 0) return;
        if (!_loading && Permissions.All[value] == Permissions.Full) _main.Say("Full access: in this session the agent can run any command and change any file on this computer without asking you.");
        SaveToSession();
    }

    partial void OnProjectChanged(ProjectViewModel? value)
    {
        SendCommand.NotifyCanExecuteChanged();
        _ = LoadBranchesAsync(value);
    }

    internal async Task LoadBranchesAsync(ProjectViewModel? p)
    {
        Bases.Clear();
        if (p is null) return;
        try
        {
            var branches = await SessionGit.HasCommitsAsync(p.Path) ? await SessionGit.BranchesAsync(p.Path) : [];
            if (Project != p) return;
            foreach (var b in branches) Bases.Add(b);
        }
        catch (Exception ex) { _main.Say(ex.Message); }
        Base = Bases.FirstOrDefault();
        CanWorktree = Bases.Count > 0; // no git, or no commit yet
        Where = CanWorktree && _main.Host?.Settings.NewWorktreeByDefault != false ? 0 : 1;
    }

    // ── Agent and model ────────────────────────────────────────────────────────

    private Dictionary<string, bool> _installed = new();

    [RelayCommand(AllowConcurrentExecutions = true)]
    public async Task ToggleAgentMenuAsync()
    {
        IsAgentMenuOpen = !IsAgentMenuOpen;
        if (!IsAgentMenuOpen) return;
        CustomModel = Model ?? "";
        BuildAgentGroups();
        foreach (var e in AgentCatalog.Entries) _installed[e.Id] = await AgentCatalog.IsInstalledAsync(e);
        BuildAgentGroups();
    }

    private void BuildAgentGroups()
    {
        var s = _main.Host!.Settings;
        AgentChoice Choice(string agent, string? model, string name, string label, bool ready) =>
            new(agent, model, name, label, ready, agent == Agent && (model ?? "") == (Model ?? ""));
        AgentChoice Cli(string id, string? model, string label)
        {
            var ready = _installed.GetValueOrDefault(id, true) && !s.DisabledAgents.Contains(id);
            return Choice(id, model, AppHost.AgentName(id), ready ? label : "not installed", ready);
        }
        var groups = new List<AgentGroup>
        {
            new("Coding agents", [Cli("claude", null, "default"), .. BestModel.Claude.Select(m => Cli("claude", m, m)), Cli("opencode", null, "default")]),
        };
        var api = s.Providers.SelectMany(p => p.Models.Select(m => Choice(AgentRef.ApiPrefix + p.Id, m, AppHost.AgentName("api:" + p.Id), m, true))).ToList();
        if (api.Count > 0) groups.Add(new("API and local models", api));
        AgentGroups = groups;
    }

    [RelayCommand]
    private void PickAgent(AgentChoice c)
    {
        IsAgentMenuOpen = false;
        if (!c.IsReady) { _main.OpenSettings("Coding agents"); return; }
        (Agent, Model) = (c.Agent, c.Model);
        SaveToSession();
    }

    [RelayCommand]
    private void UseCustomModel()
    {
        Model = CustomModel.Trim() is { Length: > 0 } m ? m : null;
        IsAgentMenuOpen = false;
        SaveToSession();
    }

    [RelayCommand] private void ConnectProvider() { IsAgentMenuOpen = false; _main.OpenSettings("Providers"); }

    private void SaveToSession()
    {
        if (_loading || _session is null || _main.Host is null) return;
        _ = _main.GuardAsync(() => _main.Host.SaveSessionAsync(_session.Model with
        {
            Agent = Agent, Model = Model, Permission = Permissions.All[Math.Max(0, Permission)],
        }));
    }

    // ── Files ──────────────────────────────────────────────────────────────────

    [RelayCommand]
    private async Task AttachFilesAsync() => AddFiles(await _main.PickFiles());

    public void AddFiles(IEnumerable<string> paths)
    {
        foreach (var f in paths) if (!Files.Contains(f)) Files.Add(f);
        OnPropertyChanged(nameof(HasFiles));
    }

    [RelayCommand] private void RemoveFile(string path) { Files.Remove(path); OnPropertyChanged(nameof(HasFiles)); }

    // ── Send ───────────────────────────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(CanSend), AllowConcurrentExecutions = true)]
    private async Task SendAsync()
    {
        if (IsBusy) { await _main.StopAsync(_session!); return; }
        var (text, files, task) = (Draft.Trim(), Files.ToList(), IsTask);
        if (text.Length == 0) return;
        Draft = "";
        Files.Clear();
        OnPropertyChanged(nameof(HasFiles));
        if (_session is { } s) { await _main.SendAsync(s, text, task, files); return; }

        var target = new NewSession(Project!.Path, text, Agent, Model, Permissions.All[Permission], NewWorktree,
            Base, Environment == NoEnvironment ? null : Environment);
        try { await _main.StartSessionAsync(target, text, task, files); }
        catch (Exception ex)
        {
            Draft = text; // nothing was started: give the words back
            AddFiles(files);
            _main.Say(ex.Message);
        }
    }
}
