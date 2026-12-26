using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Nexus.Core.Settings;

// FR-09 / FR-37: per-agent-type profile, `.nexus/profiles/<agent>.yaml` (agent = catalog id:
// opencode | claude). Overrides the global worker model + fallbacks for that agent type.
//   source_type: cli            # only cli; API and local workers are set up under Settings, Providers
//   model: anthropic/claude-sonnet-4
//   fallback_models: [openai/gpt-4.1]
//   scope:
//     owns: ["src/**"]          # outer limit: a task's owns_files can never reach past it
// The worktree is NOT a profile field: NEXUS creates one per task in the shadow repo (FR-27).
public sealed class AgentProfile
{
    public string SourceType { get; set; } = "cli";
    public string? Model { get; set; }
    public string[]? FallbackModels { get; set; }
    public ProfileScope? Scope { get; set; }

    public sealed class ProfileScope
    {
        public string[] Owns { get; set; } = [];
    }

    private static readonly IDeserializer Yaml = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build(); // unknown keys are errors — a typo'd field must not be silently ignored

    public static string PathFor(string nexusDir, string agentId) =>
        Path.Combine(nexusDir, "profiles", agentId + ".yaml");

    // Missing file → (null, null): profiles are optional. Bad file → (null, error).
    public static (AgentProfile? Profile, string? Error) Load(string path)
    {
        if (!File.Exists(path)) return (null, null);
        try
        {
            var p = Yaml.Deserialize<AgentProfile?>(File.ReadAllText(path)) ?? new AgentProfile();
            var error = p.Validate();
            return error is null ? (p, null) : (null, $"{path}: {error}");
        }
        catch (YamlException ex)
        {
            return (null, $"{path}: {ex.Message}");
        }
    }

    private string? Validate() =>
        SourceType != "cli" ? $"source_type '{SourceType}' is not supported (only 'cli')."
        : FallbackModels?.Any(string.IsNullOrWhiteSpace) == true ? "fallback_models must not be blank."
        : Scope?.Owns.Any(string.IsNullOrWhiteSpace) == true ? "scope.owns entries must not be blank."
        : null;
}
