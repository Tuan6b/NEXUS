using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nexus.App.Controls;
using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Guard;
using Nexus.Core.Providers;
using Nexus.Core.Settings;
using Nexus.Core.Workspace;

namespace Nexus.App.ViewModels;

public partial class SectionViewModel(string name, string shape, string lead) : ObservableObject
{
    public string Name { get; } = name;
    public string OwnShape { get; } = shape;
    public string Lead { get; } = lead;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Shape))] private bool _isCurrent;
    public string Shape => IsCurrent ? OwnShape : "circle";
}

public partial class ProviderRow(CatalogProvider p) : ObservableObject
{
    public CatalogProvider Catalog { get; } = p;
    public string Id => Catalog.Id;
    public string Name => Catalog.Name;
    public string Kind => Catalog.Kind;
    public string ModelsText => Catalog.Models.Length switch { 0 => "", 1 => "1 model", var n => $"{n} models" };
    [ObservableProperty] private bool _isConnected;
    public string Shape => Shapes.ForAgent("api:" + Id);
}

public partial class SecretField(string name, string label) : ObservableObject
{
    public string Name { get; } = name;
    public string Label { get; } = label;
    [ObservableProperty] private string _value = "";
    [ObservableProperty] private string _hint = "";
    public bool IsSecret { get; } = !new[] { "REGION", "ACCOUNT", "PROJECT", "LOCATION", "RESOURCE", "URL", "HOST", "PROFILE", "GATEWAY_ID" }.Any(w => name.Contains(w, StringComparison.Ordinal));
    public char Mask => IsSecret ? '•' : '\0';
}

public partial class ModelRow(string id, bool isOn) : ObservableObject
{
    public string Id { get; } = id;
    [ObservableProperty] private bool _isOn = isOn;
}

public partial class TeamRow(Action save) : ObservableObject
{
    public string Shape => Shapes.ForAgent(Agent?.Value ?? "claude");
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Shape))] private Pick? _agent;
    [ObservableProperty] private string _model = "";
    [ObservableProperty] private string _goodFor = "";
    partial void OnAgentChanged(Pick? value) => save();
    partial void OnModelChanged(string value) => save();
    partial void OnGoodForChanged(string value) => save();
}

public partial class RoleRow(Role role, Action save) : ObservableObject
{
    public Role Role { get; } = role;
    public string Shape => Role.Id switch { Roles.Researcher => "sunny", Roles.Designer => "flower", Roles.Tester => "gem", Roles.Assurance => "clover8", _ => "arch" };
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsAuto), nameof(ShowsModel))] private bool _isOn = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsAuto), nameof(ShowsModel))] private Pick? _agent;
    [ObservableProperty] private string _model = "";
    [ObservableProperty] private string _autoPick = "";
    public bool IsAuto => Agent?.Value == RoleChoice.Auto;
    public bool ShowsAuto => IsOn && IsAuto;   // what Auto picked, in place of the model box
    public bool ShowsModel => IsOn && !IsAuto;
    partial void OnIsOnChanged(bool value) => save();
    partial void OnAgentChanged(Pick? value) => save();
    partial void OnModelChanged(string value) => save();
}

public sealed record GuardRow(GuardNotice N)
{
    public string Shape => N.Outcome == "allowed" ? "circle" : "burst";
    public bool IsStopped => N.Outcome != "allowed";
    public string Title => $"{(N.Outcome switch { "allowed" => "You allowed it", "refused" => "You refused it", _ => "Stopped" })}: it {N.Reason}";
    public string Action => $"{N.Tool} {N.Detail}";
    public string When => $"{AppHost.AgentName(N.Agent)}, {N.At.LocalDateTime:d MMM HH:mm}";
}

public sealed record Pick(string Value, string Label) { public override string ToString() => Label; }
public sealed record WorktreeRow(SessionViewModel Session, string Detail);
public sealed record RuleRow(string Rule, string Text, string Project);
public sealed record Shortcut(string Name, string Keys);

public partial class McpRow(McpServer m) : ObservableObject
{
    public McpServer Model { get; } = m;
    [ObservableProperty] private bool _isOn = m.Enabled;
}

public partial class SeedRow(string hex, string name, string shape) : ObservableObject
{
    public string Hex { get; } = hex;
    public string Name { get; } = name;
    public Avalonia.Media.IBrush Brush { get; } = Avalonia.Media.Brush.Parse(hex);
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(Shape))] private bool _isCurrent;
    public string Shape => IsCurrent ? shape : "circle";
}

public partial class BackgroundRow(string id) : ObservableObject
{
    public string Id { get; } = id;
    public string Name { get; } = Scenes.NameOf(id);
    public bool IsSurprise => Id == Scenes.Surprise;
    [ObservableProperty] private bool _isCurrent;
}

// Everything here saves as it is changed; a change that is not valid says why and is not saved.
public partial class SettingsViewModel : ObservableObject
{
    private readonly MainWindowViewModel _main;
    private bool _loading;
    private AppHost Host => _main.Host!;

    public SettingsViewModel(MainWindowViewModel main) => _main = main;

    public static IReadOnlyList<SectionViewModel> Sections { get; } =
    [
        new("Providers", "clamshell", "API and local models that can work as agents. Keys stay in Windows Credential Manager."),
        new("Coding agents", "cookie9", "Command-line agents that NEXUS starts headless. They use the plan you are already signed in to."),
        new("Team and roles", "cookie4", "Who works on a task. Every subtask gets its own agent and model, and they run at the same time."),
        new("Guard", "pentagon", "Looks at every action of every agent before it happens, also in Full access."),
        new("Environments", "arch", "What a fresh worktree needs before an agent can start, and the commands a session offers."),
        new("Worktrees", "puffy", "A session can have its own checkout, so agents never touch your project folder."),
        new("Permissions", "ghost", "What agents may do without asking you."),
        new("MCP servers", "bun", "Tools shared with every agent you chat with."),
        new("Appearance", "flower", "Follows your system unless you pick a theme."),
        new("Shortcuts", "slanted", "Work without leaving the keyboard."),
    ];

    public IReadOnlyList<SectionViewModel> AllSections => Sections;
    [ObservableProperty] private string _section = "Providers";
    [ObservableProperty] private string _lead = Sections[0].Lead;
    [ObservableProperty] private string _status = ""; // "Saved", or why not

    [RelayCommand] private void PickSection(SectionViewModel s) => Open(s.Name);

    public void Open(string section)
    {
        Section = section;
        foreach (var s in Sections) { s.IsCurrent = s.Name == section; if (s.IsCurrent) Lead = s.Lead; }
        Status = "";
        Load();
    }

    private void Load()
    {
        if (_main.Host is null) return;
        _loading = true;
        LoadProviders();
        LoadRoles();
        LoadEnvironments();
        LoadRest();
        GuardOn = Host.Settings.Guard;
        _loading = false;
        if (Section == "Guard") _ = _main.GuardAsync(LoadGuardLogAsync);
        if (Section == "Coding agents") _ = _main.GuardAsync(RefreshAgentsAsync);
    }

    // Typing saves once it pauses, so a half-typed value is not validated on every key.
    private int _saveNumber;
    private async void Save(Func<NexusSettings, NexusSettings> change, bool now = false)
    {
        if (_loading || _main.Host is null) return;
        var n = ++_saveNumber;
        if (!now) await Task.Delay(500);
        if (n != _saveNumber) return;
        await _main.GuardAsync(async () =>
        {
            var errors = await Host.SaveSettingsAsync(change(Host.Settings));
            Status = errors.Count > 0 ? string.Join("\n", errors) : "Saved";
            _main.Composer.RefreshEnvironments();
            _main.Composer.Refresh();
        });
    }

    // Not through the checks of the other settings: a mistake elsewhere must not leave a protection
    // off while its switch says on.
    private void SaveProtection(Func<NexusSettings, NexusSettings> change)
    {
        if (_loading || _main.Host is null) return;
        _ = _main.GuardAsync(async () => { await Host.UpdateSettingsAsync(change); Status = "Saved"; _main.Composer.Refresh(); });
    }

    // ── Providers ──────────────────────────────────────────────────────────────

    private List<ProviderRow> _providers = [];
    public static string[] Kinds { get; } = ["All types", "Connected", "Lab", "Host", "Gateway", "Cloud", "Local", "Sign-in"];
    public static string[] FormatNames { get; } = [.. ConnectedProvider.Formats.Keys];

    [ObservableProperty] private string _providerQuery = "";
    [ObservableProperty] private int _kind;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(NoProviders))] private IReadOnlyList<ProviderRow> _shown = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasProvider), nameof(ProviderTitle), nameof(ProviderNote), nameof(CanEditUrl), nameof(ConnectLabel), nameof(ProviderShape))] private ProviderRow? _provider;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasProvider), nameof(ProviderTitle), nameof(ProviderNote), nameof(CanEditUrl), nameof(ConnectLabel), nameof(ProviderShape))] private bool _isCustom;
    [ObservableProperty] private string _customName = "";
    [ObservableProperty] private string _baseUrl = "";
    [ObservableProperty] private int _format;
    [ObservableProperty] private string _newModel = "";
    [ObservableProperty] private string _connectStatus = "";
    [ObservableProperty] private bool _isConnecting;
    public ObservableCollection<SecretField> Fields { get; } = [];
    public ObservableCollection<ModelRow> Models { get; } = [];

    public bool NoProviders => Shown.Count == 0;
    public bool HasProvider => IsCustom || Provider is not null;
    public bool IsLocal => Provider?.Kind == "Local";
    public bool CanEditUrl => IsCustom || IsLocal || Provider is { Catalog.Models.Length: 0 };
    public string ProviderTitle => IsCustom ? "Custom provider" : Provider?.Name ?? "";
    public string ProviderShape => IsCustom ? "cookie6" : Provider is { } p ? Shapes.ForAgent("api:" + p.Id) : "circle";
    public string ConnectLabel => Provider?.IsConnected == true && !IsCustom ? "Save" : "Connect";
    public string ProviderNote => IsCustom ? "Any server that speaks one of these formats. Models are read from its /models list."
        : Provider?.Kind switch
        {
            "Sign-in" => "Signs in through the browser. Run this in a terminal, then use OpenCode as the agent:\nopencode auth login",
            "Local" => "Runs on your computer or network. Start the server first, then connect.",
            "Cloud" => "Uses your cloud account's own credentials.",
            _ => "Runs through OpenCode, headless, with this key.",
        };

    private void LoadProviders()
    {
        if (_providers.Count == 0)
            _providers = ProviderCatalog.All.Select(p => new ProviderRow(p)).ToList();
        foreach (var c in Host.Settings.Providers.Where(c => _providers.All(p => p.Id != c.Id)))
            _providers.Insert(0, new(new(c.Id, c.Name, "Custom", c.BaseUrl, c.Npm, c.Env, true, [])));
        foreach (var p in _providers) p.IsConnected = Host.Settings.Providers.Any(c => c.Id == p.Id);
        Filter();
        if (!HasProvider) Provider = Shown.FirstOrDefault();
    }

    partial void OnProviderQueryChanged(string value) => Filter();
    partial void OnKindChanged(int value) => Filter();

    private void Filter()
    {
        var words = ProviderQuery.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kind = Kind <= 0 ? null : Kinds[Kind];
        Shown = _providers
            .Where(p => kind is null || (kind == "Connected" ? p.IsConnected : p.Kind == kind))
            .Where(p => words.All(w => p.Name.Contains(w, StringComparison.OrdinalIgnoreCase) || p.Id.Contains(w, StringComparison.OrdinalIgnoreCase)
                                    || p.Catalog.Models.Any(m => m.Id.Contains(w, StringComparison.OrdinalIgnoreCase))))
            .OrderByDescending(p => p.IsConnected).ThenByDescending(p => p.Catalog.Featured).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    [RelayCommand]
    private void AddCustom()
    {
        Provider = null;
        IsCustom = true;
        (CustomName, BaseUrl, Format, ConnectStatus) = ("", "", 0, "");
        Fields.Clear();
        Fields.Add(new(ConnectedProvider.CustomKey, "API key") { Hint = "Leave empty if the server needs none" });
        Models.Clear();
    }

    partial void OnProviderChanged(ProviderRow? value)
    {
        if (value is null) return;
        IsCustom = false;
        ConnectStatus = "";
        var c = Connected(value.Id);
        BaseUrl = c?.BaseUrl ?? value.Catalog.Api ?? "";
        Format = Math.Max(0, Array.IndexOf([.. ConnectedProvider.Formats.Values], c?.Npm ?? value.Catalog.Npm));
        Fields.Clear();
        foreach (var name in value.Kind == "Sign-in" ? [] : value.Catalog.Env)
            Fields.Add(new(name, value.Catalog.Env.Length == 1 ? "API key" : name) { Hint = Host.Secrets.Get(value.Id, name) is { Length: > 0 } ? "Saved. Type to replace it" : name });
        Models.Clear();
        var on = c?.Models ?? [];
        foreach (var m in on) Models.Add(new(m, true));
        foreach (var m in value.Catalog.Models.Select(m => m.Id).Except(on).Take(24)) Models.Add(new(m, c is null && Models.Count < 3));
        OnPropertyChanged(nameof(IsSignIn));
    }

    public bool IsSignIn => !IsCustom && Provider?.Kind == "Sign-in";
    private ConnectedProvider? Connected(string id) => Host.Settings.Providers.FirstOrDefault(p => p.Id == id);

    [RelayCommand]
    private void AddModel()
    {
        var id = NewModel.Trim();
        if (id.Length == 0 || Models.Any(m => m.Id == id)) return;
        Models.Insert(0, new(id, true));
        NewModel = "";
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (!HasProvider || IsConnecting) return;
        IsConnecting = true;
        ConnectStatus = "Checking the connection";
        try { ConnectStatus = await ConnectCoreAsync(); }
        catch (Exception ex) { ConnectStatus = ex.Message; }
        finally { IsConnecting = false; }
    }

    private async Task<string> ConnectCoreAsync()
    {
        var name = IsCustom ? CustomName.Trim() : Provider!.Name;
        if (name.Length == 0) return "Give the provider a name.";
        var custom = IsCustom || Provider!.Kind == "Custom";
        var id = IsCustom ? Slug(name) : Provider!.Id;
        if (IsCustom && _providers.Any(p => p.Id == id)) return $"There already is a provider called {name}.";
        var url = BaseUrl.Trim();
        if (CanEditUrl && !(Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"))
            return "Enter the base URL, for example http://localhost:8000/v1";

        // An empty box keeps the saved key.
        string? Key(SecretField f) => f.Value.Trim() is { Length: > 0 } typed ? typed : Host.Secrets.Get(id, f.Name);
        var optional = custom || IsLocal;
        // Clouds accept different sets of credentials, so there any one of them will do.
        if (!optional && !Fields.Any(f => Key(f) is { Length: > 0 }))
            return Fields.Count == 1 ? "Enter the API key." : "Enter your credentials.";

        var models = Models.Where(m => m.IsOn).Select(m => m.Id).ToList();
        var note = "";
        if (url.StartsWith("http", StringComparison.Ordinal) && !url.Contains('$') && Fields.Count <= 1)
        {
            try
            {
                var found = await ProviderProbe.ListModelsAsync(url, Fields.Count == 1 ? Key(Fields[0]) : null);
                if (models.Count == 0)
                {
                    models = found.Take(5).ToList();
                    foreach (var m in found.Take(30)) if (Models.All(x => x.Id != m)) Models.Add(new(m, models.Contains(m)));
                }
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("rejected", StringComparison.Ordinal)) { return ex.Message; }
            catch (Exception ex)
            {
                if (optional && models.Count == 0) return $"Could not reach {url}. {ex.Message} You can also type a model id below.";
                note = " It has no model list to check the key against, so the first message will show whether it works.";
            }
        }
        else note = " The key was not checked. The first message will show whether it works.";
        if (models.Count == 0) return "Turn on at least one model.";

        foreach (var f in Fields.Where(f => f.Value.Trim().Length > 0))
        {
            Host.Secrets.Set(id, f.Name, f.Value.Trim());
            f.Value = "";
            f.Hint = "Saved. Type to replace it";
        }
        var entry = new ConnectedProvider
        {
            Id = id, Name = name, Custom = custom, Models = [.. models],
            BaseUrl = url.Length > 0 ? url : null,
            Npm = custom ? ConnectedProvider.Formats.Values.ElementAt(Format) : Provider!.Catalog.Npm ?? ConnectedProvider.OpenAiCompatible,
            // A keyless server must not be sent an empty key reference.
            Env = Fields.Where(f => !string.IsNullOrEmpty(Host.Secrets.Get(id, f.Name))).Select(f => f.Name).ToArray(),
        };
        await Host.UpdateSettingsAsync(s => s with { Providers = [.. s.Providers.Where(p => p.Id != id), entry] });
        LoadProviders();
        Provider = _providers.First(p => p.Id == id);
        OnPropertyChanged(nameof(ConnectLabel));
        return $"Connected. {models.Count} {(models.Count == 1 ? "model is" : "models are")} ready in the message box.{note}";
    }

    [RelayCommand]
    private Task DisconnectAsync() => _main.GuardAsync(async () =>
    {
        if (Provider is not { } p || Connected(p.Id) is not { } c) return;
        foreach (var name in c.Env) Host.Secrets.Delete(p.Id, name);
        await Host.UpdateSettingsAsync(s => s with
        {
            Providers = s.Providers.Where(x => x.Id != p.Id).ToArray(),
            WorkerAdapter = s.WorkerAdapter == "api:" + p.Id ? "auto" : s.WorkerAdapter,
            DefaultAgent = s.DefaultAgent == "api:" + p.Id ? "claude" : s.DefaultAgent,
        });
        if (p.Kind == "Custom") { _providers.Remove(p); Provider = null; }
        LoadProviders();
        if (Provider is not null) OnProviderChanged(Provider);
        OnPropertyChanged(nameof(ConnectLabel));
        ConnectStatus = "Removed, with its key.";
    });

    private static string Slug(string name)
    {
        var s = SessionGit.BranchName(name)["nexus/".Length..];
        return s == "session" ? "custom" : s;
    }

    // ── Coding agents ──────────────────────────────────────────────────────────

    public IReadOnlyList<AgentEntryViewModel> Agents { get; } = AgentCatalog.Entries.Select(e => new AgentEntryViewModel(e)).ToList();

    private async Task RefreshAgentsAsync()
    {
        foreach (var a in Agents)
        {
            a.IsEnabled = !Host.Settings.DisabledAgents.Contains(a.Entry.Id);
            var problem = await AgentCatalog.ProblemAsync(a.Entry);
            a.IsInstalled = problem is null;
            a.State = problem ?? $"Installed. Signs in with: {a.Entry.Command} auth login";
        }
    }

    [RelayCommand]
    private void FlipAgent(AgentEntryViewModel a) =>
        Save(s => s with { DisabledAgents = Agents.Where(x => !x.IsEnabled).Select(x => x.Entry.Id).ToArray() }, now: true);

    // FR-40: show source and size, then wait for an explicit yes.
    [RelayCommand]
    private Task InstallAgentAsync(AgentEntryViewModel a) => _main.GuardAsync(async () =>
    {
        a.IsBusy = true;
        a.State = "Looking up the package size";
        var size = await AgentCatalog.GetPackageSizeAsync(a.Entry, CancellationToken.None);
        a.ConfirmText = $"{a.Entry.InstallCommandLine}\nSource: {a.Entry.Source}\nSize: {size ?? "unknown, the npm registry did not answer"}";
        a.State = "Not installed";
        a.IsBusy = false;
        a.IsConfirming = true;
    });

    [RelayCommand]
    private Task ConfirmInstallAsync(AgentEntryViewModel a) => _main.GuardAsync(async () =>
    {
        (a.IsConfirming, a.IsBusy, a.State) = (false, true, "Installing");
        var ok = await Host.InstallAgentAsync(a.Entry);
        a.IsBusy = false;
        await RefreshAgentsAsync();
        if (!ok) a.State = $"The install failed. Run it yourself in a terminal: {a.Entry.InstallCommandLine}";
    });

    [RelayCommand] private void CancelInstall(AgentEntryViewModel a) => a.IsConfirming = false;

    // ── Team and roles ────────────────────────────────────────────────────────────

    public static Pick[] Coordinators { get; } = [new("auto", "Automatic"), new("claude", "Claude Code"), new("opencode", "OpenCode"), new("stub", "Demo, no model")];
    [ObservableProperty] private IReadOnlyList<Pick> _workers = [];
    [ObservableProperty] private Pick? _coordinator;
    [ObservableProperty] private Pick? _worker;
    [ObservableProperty] private Pick? _defaultAgent;
    [ObservableProperty] private IReadOnlyList<Pick> _chatAgents = [];
    [ObservableProperty] private string _coordinatorModel = "";
    [ObservableProperty] private string _workerModel = "";
    [ObservableProperty] private string _fallbackModels = "";
    [ObservableProperty] private string _maxConcurrent = "5";
    [ObservableProperty] private string _maxRetries = "3";
    [ObservableProperty] private string _rolesPerModel = "2";
    [ObservableProperty] private string _roleWarning = "";

    public ObservableCollection<TeamRow> Team { get; } = [];
    public ObservableCollection<RoleRow> RoleRows { get; } = [];
    [ObservableProperty] private IReadOnlyList<Pick> _roleAgents = [];
    private IReadOnlyList<RankedModel> _ranked = [];

    private async Task FindModelsAsync()
    {
        _ranked = await Host.RankedModelsAsync(Host.Settings);
        ShowAutoPicks(Host.Settings);
    }

    private void ShowAutoPicks(NexusSettings s)
    {
        var auto = AppHost.AutoModels(s, s.DefaultAgent, null, _ranked);
        foreach (var r in RoleRows)
            r.AutoPick = auto.TryGetValue(r.Role.Id, out var m) ? $"{m.Model}\n{AppHost.AgentName(m.Agent)}" : "Same as the session: no known model is ready";
    }

    private void LoadRoles()
    {
        var s = Host.Settings;
        var api = s.Providers.Select(p => new Pick("api:" + p.Id, p.Name)).ToList();
        Workers = [new("auto", "Automatic"), new("claude", "Claude Code"), new("opencode", "OpenCode"), .. api, new("stub", "Demo, no model")];
        ChatAgents = [new("claude", "Claude Code"), new("opencode", "OpenCode"), .. api];
        Coordinator = Coordinators.FirstOrDefault(c => c.Value == s.CoordinatorAdapter) ?? Coordinators[0];
        Worker = Workers.FirstOrDefault(c => c.Value == s.WorkerAdapter) ?? Workers[0];
        DefaultAgent = ChatAgents.FirstOrDefault(c => c.Value == s.DefaultAgent) ?? ChatAgents[0];
        CoordinatorModel = s.CoordinatorModel ?? "";
        WorkerModel = s.WorkerModel ?? "";
        FallbackModels = string.Join(", ", s.FallbackModels);
        MaxConcurrent = s.MaxConcurrent.ToString();
        MaxRetries = s.MaxRetries.ToString();
        RolesPerModel = s.RolesPerModel.ToString();
        RoleWarning = s.CoordinatorModelWarning() ?? "";

        // An agent that is no longer connected stays in the list, so that nothing is changed by looking.
        Pick PickOf(IReadOnlyList<Pick> from, string id) => from.FirstOrDefault(p => p.Value == id) ?? new Pick(id, AppHost.AgentName(id));
        Team.Clear();
        foreach (var m in s.Team) Team.Add(new(SaveRoles) { Agent = PickOf(ChatAgents, m.Agent), Model = m.Model ?? "", GoodFor = m.GoodFor });
        RoleAgents = [new("", "Same as the session"), new(RoleChoice.Auto, "Auto, best models"), .. ChatAgents];
        RoleRows.Clear();
        foreach (var r in Roles.All.Where(r => r.Id != Roles.Builder))
        {
            var c = s.RoleOf(r.Id);
            RoleRows.Add(new(r, SaveRoles) { IsOn = c.Enabled, Agent = PickOf(RoleAgents, c.Agent ?? ""), Model = c.Model ?? "" });
        }
        _ = _main.GuardAsync(FindModelsAsync);
    }

    [RelayCommand]
    private void AddTeamMember()
    {
        Team.Add(new(SaveRoles) { Agent = ChatAgents[0] });
        SaveRoles();
    }

    [RelayCommand] private void RemoveTeamMember(TeamRow row) { Team.Remove(row); SaveRoles(); }

    private void SaveRoles()
    {
        if (_loading) return;
        if (!int.TryParse(MaxConcurrent, out var concurrent) || !int.TryParse(MaxRetries, out var retries) || !int.TryParse(RolesPerModel, out var perModel))
        {
            _saveNumber++; // drop a save that is still waiting with older values
            Status = "Agents at once, retries and roles per model must be whole numbers.";
            return;
        }
        Save(s =>
        {
            s = s with
            {
                CoordinatorAdapter = Coordinator?.Value ?? "auto", CoordinatorModel = NullIfBlank(CoordinatorModel),
                WorkerAdapter = Worker?.Value ?? "auto", WorkerModel = NullIfBlank(WorkerModel), DefaultAgent = DefaultAgent?.Value ?? "claude",
                FallbackModels = FallbackModels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                MaxConcurrent = concurrent, MaxRetries = retries, RolesPerModel = perModel,
                Team = Team.Select(t => new TeamMember { Agent = t.Agent?.Value ?? "claude", Model = NullIfBlank(t.Model), GoodFor = t.GoodFor.Trim() }).ToArray(),
                Roles = RoleRows.Select(r => new RoleChoice { Role = r.Role.Id, Enabled = r.IsOn, Agent = NullIfBlank(r.Agent?.Value ?? ""), Model = r.IsAuto ? null : NullIfBlank(r.Model) }).ToArray(),
            };
            RoleWarning = s.CoordinatorModelWarning() ?? "";
            ShowAutoPicks(s);
            return s;
        });
    }

    partial void OnCoordinatorChanged(Pick? value) => SaveRoles();
    partial void OnWorkerChanged(Pick? value) => SaveRoles();
    partial void OnDefaultAgentChanged(Pick? value) => SaveRoles();
    partial void OnCoordinatorModelChanged(string value) => SaveRoles();
    partial void OnWorkerModelChanged(string value) => SaveRoles();
    partial void OnFallbackModelsChanged(string value) => SaveRoles();
    partial void OnMaxConcurrentChanged(string value) => SaveRoles();
    partial void OnMaxRetriesChanged(string value) => SaveRoles();
    partial void OnRolesPerModelChanged(string value) => SaveRoles();
    private static string? NullIfBlank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ── Guard ──────────────────────────────────────────────────────────────────

    [ObservableProperty] private bool _guardOn = true;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(NoGuardLog))] private IReadOnlyList<GuardRow> _guardLog = [];
    public bool NoGuardLog => GuardLog.Count == 0;
    partial void OnGuardOnChanged(bool value) => SaveProtection(s => s with { Guard = value });
    private async Task LoadGuardLogAsync() => GuardLog = (await Host.GuardLogAsync()).Select(n => new GuardRow(n)).ToList();

    // ── Environments ───────────────────────────────────────────────────────────

    public ObservableCollection<string> EnvironmentNames { get; } = [];
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasEnvironment), nameof(NoEnvironments))] private int _environment = -1;
    [ObservableProperty] private string _envName = "";
    [ObservableProperty] private string _envSetup = "";
    [ObservableProperty] private string _envCopy = "";
    [ObservableProperty] private string _envVariables = "";
    [ObservableProperty] private string _envTest = "";
    [ObservableProperty] private string _envBuild = "";
    [ObservableProperty] private string _envRun = "";
    public bool HasEnvironment => Environment >= 0;
    public bool NoEnvironments => Host.Settings.Environments.Length == 0;

    private void LoadEnvironments()
    {
        var keep = Environment;
        EnvironmentNames.Clear();
        foreach (var e in Host.Settings.Environments) EnvironmentNames.Add(e.Name);
        Environment = -1;
        Environment = Math.Clamp(keep, EnvironmentNames.Count > 0 ? 0 : -1, EnvironmentNames.Count - 1);
        OnPropertyChanged(nameof(NoEnvironments));
    }

    partial void OnEnvironmentChanged(int value)
    {
        if (value < 0 || value >= Host.Settings.Environments.Length) return;
        var (e, was) = (Host.Settings.Environments[value], _loading);
        _loading = true;
        (EnvName, EnvSetup, EnvTest, EnvBuild, EnvRun) = (e.Name, e.Setup, e.Test, e.Build, e.Run);
        EnvCopy = string.Join("\n", e.CopyFiles);
        EnvVariables = string.Join("\n", e.Variables.Select(v => $"{v.Key}={v.Value}"));
        _loading = was;
        Status = "";
    }

    [RelayCommand]
    private Task AddEnvironmentAsync(string kind) => _main.GuardAsync(async () =>
    {
        var e = kind switch
        {
            "maven" => new WorkEnvironment { Name = "Java and Maven", Setup = "mvn -q -DskipTests compile", CopyFiles = [".env"], Test = "mvn -q test", Build = "mvn -q -DskipTests package", Run = "mvn exec:java" },
            "node" => new WorkEnvironment { Name = "Node", Setup = "npm ci", CopyFiles = [".env"], Test = "npm test", Build = "npm run build", Run = "npm run dev" },
            _ => new WorkEnvironment { Name = "New environment" },
        };
        var name = e.Name;
        for (var i = 2; Host.Settings.Environments.Any(x => x.Name == name); i++) name = $"{e.Name} {i}";
        await Host.UpdateSettingsAsync(s => s with { Environments = [.. s.Environments, e with { Name = name }] });
        LoadEnvironments();
        Environment = EnvironmentNames.Count - 1;
        _main.Composer.RefreshEnvironments();
    });

    [RelayCommand]
    private Task RemoveEnvironmentAsync() => _main.GuardAsync(async () =>
    {
        if (Environment < 0) return;
        var name = Host.Settings.Environments[Environment].Name;
        await Host.UpdateSettingsAsync(s => s with { Environments = s.Environments.Where(e => e.Name != name).ToArray() });
        LoadEnvironments();
        _main.Composer.RefreshEnvironments();
    });

    [RelayCommand]
    private Task SaveEnvironmentAsync() => _main.GuardAsync(async () =>
    {
        if (Environment < 0) return;
        var variables = new Dictionary<string, string>();
        foreach (var line in Lines(EnvVariables))
        {
            var at = line.IndexOf('=');
            if (at < 1) { Status = $"Write variables as NAME=value. This line is not: {line}"; return; }
            variables[line[..at].Trim()] = line[(at + 1)..].Trim();
        }
        var edited = new WorkEnvironment
        {
            Name = EnvName.Trim(), Setup = EnvSetup.ReplaceLineEndings("\n").Trim(), CopyFiles = Lines(EnvCopy), Variables = variables,
            Test = EnvTest.Trim(), Build = EnvBuild.Trim(), Run = EnvRun.Trim(),
        };
        var i = Environment;
        var errors = await Host.SaveSettingsAsync(Host.Settings with { Environments = [.. Host.Settings.Environments.Select((e, n) => n == i ? edited : e)] });
        if (errors.Count == 0) { LoadEnvironments(); _main.Composer.RefreshEnvironments(); }
        Status = errors.Count > 0 ? string.Join("\n", errors) : "Saved. New sessions use it.";
    });

    private static string[] Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // ── Worktrees, permissions, MCP, appearance ────────────────────────────────

    [ObservableProperty] private bool _newWorktree = true;
    [ObservableProperty] private string _worktreeRoot = "";
    [ObservableProperty] private string _worktreeRootHint = "";
    public ObservableCollection<WorktreeRow> Worktrees { get; } = [];
    [ObservableProperty] private int _permission;
    public ObservableCollection<RuleRow> Rules { get; } = [];
    public ObservableCollection<McpRow> McpServers { get; } = [];
    [ObservableProperty] private string _mcpName = "";
    [ObservableProperty] private string _mcpTarget = "";
    [ObservableProperty] private int _themeIndex;
    [ObservableProperty] private bool _reduceMotion;
    public IReadOnlyList<SeedRow> Seeds { get; } = Theme.Seeds.Select(s => new SeedRow(s.Hex, s.Name, s.Shape)).ToList();
    public IReadOnlyList<BackgroundRow> Backgrounds { get; } = new[] { Scenes.Surprise }.Concat(Scenes.Ids).Append(Scenes.None).Select(id => new BackgroundRow(id)).ToList();
    public static string[] ThemeNames { get; } = ["System", "Light", "Dark"];
    private static readonly string[] Themes = ["system", "light", "dark"];

    public static Shortcut[] Shortcuts { get; } =
    [
        new("New session", "Ctrl N"), new("Search", "Ctrl K"), new("Send", "Enter"), new("New line", "Shift Enter"), new("Stop the agent", "Esc"),
        new("Terminal", "Ctrl `"), new("Changes and plan", "Ctrl Shift D"), new("Next session", "Ctrl Tab"), new("Agent and model", "Ctrl Shift I"),
    ];

    private void LoadRest()
    {
        var s = Host.Settings;
        NewWorktree = s.NewWorktreeByDefault;
        WorktreeRoot = s.WorktreeRoot ?? "";
        WorktreeRootHint = (s with { WorktreeRoot = null }).ResolveWorktreeRoot();
        Worktrees.Clear();
        foreach (var x in _main.Projects.SelectMany(p => p.Sessions).Concat(_main.Archived).Where(x => x.Model.Branch is not null && Directory.Exists(x.Model.WorkDir)))
            Worktrees.Add(new(x, $"{x.Model.Branch}\n{x.Model.WorkDir}"));
        Permission = Math.Max(0, Array.IndexOf(Permissions.Defaults, s.DefaultPermission));
        Rules.Clear();
        foreach (var r in s.AllowRules)
            if (r.Split('|', 3) is [var project, var tool, var detail])
                Rules.Add(new(r, detail.Length > 0 ? $"{tool}: {detail}" : $"{tool}: any file", Path.GetFileName(project)));
        McpServers.Clear();
        foreach (var m in s.McpServers) McpServers.Add(new(m));
        LoadLook();
    }

    private void LoadLook()
    {
        var s = Host.Settings;
        ThemeIndex = Math.Max(0, Array.IndexOf(Themes, s.Theme));
        ReduceMotion = s.ReduceMotion;
        var background = Backgrounds.FirstOrDefault(b => b.Id == s.Background) ?? Backgrounds[0];
        foreach (var b in Backgrounds) b.IsCurrent = b == background;
        foreach (var c in Seeds) c.IsCurrent = string.Equals(c.Hex, s.Seed, StringComparison.OrdinalIgnoreCase);
    }

    public void ApplyLook()
    {
        var was = _loading;
        _loading = true;
        LoadLook();
        _loading = was;
        _main.PickBackground();
        Motion.Reduced = Host.Settings.ReduceMotion;
        if (Application.Current is { } app) Theme.Apply(app, Host.Settings.Theme, Host.Settings.Seed);
    }

    private Task SaveLookAsync(Func<NexusSettings, NexusSettings> change) =>
        _loading ? Task.CompletedTask : _main.GuardAsync(async () => { await Host.UpdateSettingsAsync(change); ApplyLook(); });

    partial void OnThemeIndexChanged(int value) { if (value >= 0) _ = SaveLookAsync(s => s with { Theme = Themes[value] }); }
    partial void OnReduceMotionChanged(bool value) => _ = SaveLookAsync(s => s with { ReduceMotion = value });
    [RelayCommand] private Task PickBackgroundAsync(BackgroundRow b) => SaveLookAsync(s => s with { Background = b.Id });
    [RelayCommand] private Task PickSeedAsync(SeedRow c) => SaveLookAsync(s => s with { Seed = c.Hex });

    partial void OnNewWorktreeChanged(bool value) => Save(s => s with { NewWorktreeByDefault = value }, now: true);
    partial void OnPermissionChanged(int value) { if (value >= 0) SaveProtection(s => s with { DefaultPermission = Permissions.Defaults[value] }); }
    partial void OnWorktreeRootChanged(string value)
    {
        if (_loading) return;
        if (value.Trim().Length > 0 && !Path.IsPathFullyQualified(value.Trim())) { _saveNumber++; Status = "Enter a full path, or leave it empty."; return; }
        Save(s => s with { WorktreeRoot = NullIfBlank(value) });
    }

    // git itself refuses when there are uncommitted changes, and the branch is kept.
    [RelayCommand]
    private Task RemoveWorktreeAsync(WorktreeRow w) => _main.GuardAsync(async () =>
    {
        if (w.Session.IsBusy) { Status = "Stop the agent in that session first."; return; }
        try { await SessionGit.RemoveWorktreeAsync(w.Session.Model.ProjectPath, w.Session.Model.WorkDir, force: false); }
        catch (InvalidOperationException ex) { Status = $"Not removed. {ex.Message}"; return; }
        Worktrees.Remove(w);
        Status = $"Removed. The branch {w.Session.Model.Branch} still has its commits.";
    });

    [RelayCommand]
    private Task RemoveRuleAsync(RuleRow r) => _main.GuardAsync(async () =>
    {
        await Host.UpdateSettingsAsync(s => s with { AllowRules = s.AllowRules.Where(x => x != r.Rule).ToArray() });
        Rules.Remove(r);
    });

    [RelayCommand]
    private Task AddMcpAsync() => _main.GuardAsync(async () =>
    {
        var m = new McpServer { Name = McpName.Trim(), Target = McpTarget.Trim() };
        if (m.Name.Length == 0 || m.Target.Length == 0) { Status = "Enter a name, and the command or URL."; return; }
        if (!m.Name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) { Status = "Use only letters, digits, - and _ in the name."; return; }
        if (m.Name == "nexus" || McpServers.Any(x => x.Model.Name == m.Name)) { Status = $"There already is a server called {m.Name}."; return; }
        McpServers.Add(new(m));
        await SaveMcpAsync();
        (McpName, McpTarget) = ("", "");
    });

    [RelayCommand] private Task RemoveMcpAsync(McpRow m) { McpServers.Remove(m); return _main.GuardAsync(SaveMcpAsync); }
    [RelayCommand] private Task FlipMcpAsync(McpRow m) => _main.GuardAsync(SaveMcpAsync);

    private async Task SaveMcpAsync()
    {
        await Host.UpdateSettingsAsync(s => s with { McpServers = McpServers.Select(m => m.Model with { Enabled = m.IsOn }).ToArray() });
        Status = "Saved";
    }
}
