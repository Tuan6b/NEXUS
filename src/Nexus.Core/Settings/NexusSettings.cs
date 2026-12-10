using System.Text.Json;

namespace Nexus.Core.Settings;

// UC-09 / FR-35-37: developer configuration, persisted as .nexus/settings.json next to the
// state DB. A plain JSON file (not SQLite) keeps it outside the single-writer event loop;
// it is read at submit time, so a change applies to the next run (UC-09 postcondition).
public sealed record NexusSettings
{
    public string? ProjectRoot { get; init; }          // null → NEXUS_PROJECT_ROOT env var → CWD
    public int MaxConcurrent { get; init; } = 5;        // FR-35
    public int MaxRetries { get; init; } = 3;           // FR-25
    public string WorkerAdapter { get; init; } = "auto"; // auto | opencode | claude | stub
    public string? WorkerModel { get; init; }           // FR-37, null = CLI default
    public string[] FallbackModels { get; init; } = []; // FR-26 quota failover order
    public string? CoordinatorModel { get; init; }      // FR-36, null = CLI default
    public string CoordinatorAdapter { get; init; } = "auto"; // FR-36: auto | claude | opencode | stub
    public string[] DisabledAgents { get; init; } = [];  // FR-42: catalog ids "auto" must skip

    // FR-09: from the worker's profile at apply time, never saved to settings.json.
    [System.Text.Json.Serialization.JsonIgnore] public string[] ScopeLimit { get; init; } = [];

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
        : Environment.GetEnvironmentVariable("NEXUS_PROJECT_ROOT") ?? Environment.CurrentDirectory;

    // UC-09 E1: invalid config is reported and not saved. Installed-CLI checks are async and
    // live in the caller (AppHost), this covers the static rules.
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (MaxConcurrent is < 1 or > 20) errors.Add("Max concurrent agents must be between 1 and 20.");
        if (MaxRetries is < 0 or > 10) errors.Add("Max retries must be between 0 and 10.");
        if (!KnownAdapters.Contains(WorkerAdapter)) errors.Add($"Unknown worker adapter '{WorkerAdapter}'.");
        if (!KnownCoordinators.Contains(CoordinatorAdapter)) errors.Add($"Unknown coordinator '{CoordinatorAdapter}'.");
        if (DisabledAgents.Contains(WorkerAdapter)) errors.Add($"Worker '{WorkerAdapter}' is disabled — enable it or pick another.");
        if (DisabledAgents.Contains(CoordinatorAdapter)) errors.Add($"Coordinator '{CoordinatorAdapter}' is disabled — enable it or pick another.");
        if (ProjectRoot is { Length: > 0 } && !Directory.Exists(ProjectRoot))
            errors.Add($"Project root does not exist: {ProjectRoot}");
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
