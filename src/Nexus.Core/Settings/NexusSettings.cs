using System.Text.Json;
using Nexus.Core.Providers;
using Nexus.Core.Workspace;

namespace Nexus.Core.Settings;

// UC-09 / FR-35-37: developer configuration, persisted as .nexus/settings.json next to the
// state DB. A plain JSON file (not SQLite) keeps it outside the single-writer event loop;
// it is read at submit time, so a change applies to the next run (UC-09 postcondition).
public sealed record NexusSettings
{
    public string? ProjectRoot { get; init; }          // null → NEXUS_PROJECT_ROOT env var → CWD
    public int MaxConcurrent { get; init; } = 5;        // FR-35
    public int MaxRetries { get; init; } = 3;           // FR-25
    public string WorkerAdapter { get; init; } = "auto"; // auto | opencode | claude | stub | api:<provider>
    public string? WorkerModel { get; init; }           // FR-37, null = CLI default
    public string[] FallbackModels { get; init; } = []; // FR-26: who takes over first
    public string? CoordinatorModel { get; init; }      // FR-36, null = CLI default
    public string CoordinatorAdapter { get; init; } = "auto"; // FR-36: auto | claude | opencode | stub
    public string[] DisabledAgents { get; init; } = [];  // FR-42: catalog ids "auto" must skip

    // Who else builds, next to the session's own agent. The same agent may be listed more than
    // once with different models. The coordinator gives each subtask to one of them.
    public TeamMember[] Team { get; init; } = [];
    public RoleChoice[] Roles { get; init; } = [];      // only what differs from the default
    public int RolesPerModel { get; init; } = 2;        // how many roles may use one model before Auto takes the next; Claude Code counts as one, for subtasks too
    public bool Guard { get; init; } = true;

    public RoleChoice RoleOf(string id) => Roles.FirstOrDefault(r => r.Role == id) ?? new RoleChoice { Role = id };

    // Workspace: what the session UI offers. API keys are never here (see ISecretStore).
    public ConnectedProvider[] Providers { get; init; } = [];
    public WorkEnvironment[] Environments { get; init; } = [];
    public McpServer[] McpServers { get; init; } = [];
    public string[] AllowRules { get; init; } = [];     // "<project>|<tool>|<detail>", from "Always allow"
    public string DefaultPermission { get; init; } = Permissions.Ask;
    public string DefaultAgent { get; init; } = "claude";
    public bool NewWorktreeByDefault { get; init; } = true;
    public string? WorktreeRoot { get; init; }          // null = ~/.nexus/worktrees
    public string Theme { get; init; } = "system";      // system | light | dark
    public string Seed { get; init; } = "#1463E0";
    public bool ReduceMotion { get; init; }
    public string Background { get; init; } = "surprise"; // home screen: surprise | none | a scene id

    public string ResolveWorktreeRoot() => WorktreeRoot is { Length: > 0 } ? WorktreeRoot
        : Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".nexus", "worktrees");

    // FR-09: from the worker's profile at apply time, never saved to settings.json.
    [System.Text.Json.Serialization.JsonIgnore] public string[] ScopeLimit { get; init; } = [];

    // The session's own, at apply time: its commands check the agents' work when the project has no Maven build.
    [System.Text.Json.Serialization.JsonIgnore] public WorkEnvironment? Environment { get; init; }

    public NexusSettings WithProfile(AgentProfile? p) => p is null ? this : this with
    {
        WorkerModel = p.Model ?? WorkerModel,
        FallbackModels = p.FallbackModels ?? FallbackModels,
        ScopeLimit = p.Scope?.Owns ?? [],
    };

    public static readonly string[] KnownAdapters = ["auto", "opencode", "claude", "stub"];
    public static readonly string[] KnownCoordinators = ["auto", "claude", "opencode", "stub"];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static NexusSettings Load(string path)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<NexusSettings>(File.ReadAllText(path)) ?? new()
                : new();
        }
        catch (JsonException) { return new(); } // corrupt file → defaults, never crash startup
    }

    public Task SaveAsync(string path) =>
        File.WriteAllTextAsync(path, JsonSerializer.Serialize(this, Json));

    public string ResolveProjectRoot() =>
        ProjectRoot is { Length: > 0 } ? ProjectRoot
        : System.Environment.GetEnvironmentVariable("NEXUS_PROJECT_ROOT") ?? System.Environment.CurrentDirectory;

    // UC-09 E1: invalid config is reported and not saved. Installed-CLI checks are async and
    // live in the caller (AppHost), this covers the static rules.
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (MaxConcurrent is < 1 or > 20) errors.Add("Max concurrent agents must be between 1 and 20.");
        if (MaxRetries is < 0 or > 10) errors.Add("Max retries must be between 0 and 10.");
        if (RolesPerModel is < 1 or > 5) errors.Add("Roles per model must be between 1 and 5.");
        if (AgentRef.ProviderOf(WorkerAdapter) is { } api)
        {
            if (Providers.All(p => p.Id != api)) errors.Add($"Worker provider '{api}' is not connected.");
        }
        else if (!KnownAdapters.Contains(WorkerAdapter)) errors.Add($"Unknown worker adapter '{WorkerAdapter}'.");
        if (Environments.GroupBy(e => e.Name).Any(g => g.Key.Trim().Length == 0 || g.Count() > 1))
            errors.Add("Every environment needs its own name.");
        if (!KnownCoordinators.Contains(CoordinatorAdapter)) errors.Add($"Unknown coordinator '{CoordinatorAdapter}'.");
        if (DisabledAgents.Contains(WorkerAdapter)) errors.Add($"Worker '{WorkerAdapter}' is disabled — enable it or pick another.");
        if (DisabledAgents.Contains(CoordinatorAdapter)) errors.Add($"Coordinator '{CoordinatorAdapter}' is disabled — enable it or pick another.");
        if (ProjectRoot is { Length: > 0 } && !Directory.Exists(ProjectRoot))
            errors.Add($"Project root does not exist: {ProjectRoot}");
        foreach (var agent in Team.Select(t => t.Agent).Concat(Roles.Select(r => r.Agent).OfType<string>()).Distinct())
            if (AgentRef.ProviderOf(agent) is { } id ? Providers.All(p => p.Id != id) : !KnownAdapters.Contains(agent))
                errors.Add($"'{agent}' is in the team but not connected.");
        if (FallbackModels.Any(string.IsNullOrWhiteSpace)) errors.Add("Fallback models must not be blank.");
        return errors;
    }

    // FR-06: a weak coordinator decomposes badly and sinks the whole run. Recommended =
    // CLI default, or an Opus/Sonnet-class model.
    public string? CoordinatorModelWarning() =>
        CoordinatorModel is { Length: > 0 } m
            ? m.Contains("opus", StringComparison.OrdinalIgnoreCase) || m.Contains("sonnet", StringComparison.OrdinalIgnoreCase)
                ? null
                : $"Coordinator model '{m}' is below the recommended tier (Opus/Sonnet) — decomposition quality may suffer."
            : CoordinatorAdapter == "opencode"
                ? "Coordinator runs on OpenCode's default model — set an Opus/Sonnet-class model for reliable decomposition."
                : null;
}

public sealed record TeamMember
{
    public string Agent { get; init; } = "claude";
    public string? Model { get; init; }
    public string GoodFor { get; init; } = ""; // tells the coordinator what to give it
}

// Agent null = the session's own agent and model. Auto = the best models available when the run starts, shared out by RolesPerModel.
public sealed record RoleChoice
{
    public const string Auto = "auto";
    public string Role { get; init; } = "";
    public bool Enabled { get; init; } = true;
    public string? Agent { get; init; }
    public string? Model { get; init; }
}
