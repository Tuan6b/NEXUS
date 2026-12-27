using System.Diagnostics;
using System.Text.Json.Nodes;
using Nexus.Core.Domain;
using Nexus.Core.Guard;
using Nexus.Core.Providers;
using Nexus.Core.Workspace;

namespace Nexus.Core.Adapters;

// UC-02: real worker adapter for opencode (doc §4.9 — "Free: opencode + DeepSeek V3").
// Spawns `opencode run --agent build "<prompt>"` — deliberately NOT `serve` + `run --attach`
// (noted bug #13851).
public sealed class OpenCodeAdapter : IAgentAdapter
{
    private readonly WorkerReportBridge _bridge;
    private readonly int _mcpPort;
    private readonly string? _model;
    private readonly ConnectedProvider? _provider;
    private readonly ToolGuard? _guard;
    private readonly IReadOnlyDictionary<string, string> _secrets;

    // An API worker is OpenCode driving that provider's model: same tools, same MCP reporting,
    // same scope and quality checks as any other worker.
    public string Type => _provider is null ? "opencode" : AgentRef.ApiPrefix + _provider.Id;
    public AgentSource Source => _provider is null ? AgentSource.Cli : AgentSource.Api;

    public OpenCodeAdapter(WorkerReportBridge bridge, int mcpPort, string? model = null,
        ConnectedProvider? provider = null, IReadOnlyDictionary<string, string>? secrets = null, ToolGuard? guard = null)
    {
        _guard = guard;
        _provider = provider;
        _secrets = secrets ?? new Dictionary<string, string>();
        _bridge = bridge;
        _mcpPort = mcpPort;
        _model = model;
    }

    public Task<bool> DetectInstalledAsync() => AgentCatalog.IsInstalledAsync(AgentCatalog.Get("opencode"));

    public async Task<AgentRunResult> RunAsync(AgentTask task, CancellationToken ct)
    {
        Directory.CreateDirectory(task.WorktreePath);
        var role = Roles.Get(task.Role);
        using var watch = _guard?.Watch(Type, task.TaskId, task.WorktreePath, alone: true);

        var psi = new ProcessStartInfo
        {
            FileName = "opencode",
            WorkingDirectory = task.WorktreePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, // not the console code page
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // OpenCode believes an inherited PWD over its real folder and would write outside the worktree.
        psi.Environment["PWD"] = task.WorktreePath;
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--agent");
        psi.ArgumentList.Add("build");
        psi.ArgumentList.Add("--format");
        psi.ArgumentList.Add("json");
        // Keys travel only in the child's environment; the config refers to them by name.
        foreach (var (name, value) in _secrets) psi.Environment[name] = value;
        var chosen = task.Model ?? _model ?? _provider?.Models.FirstOrDefault();
        if (chosen is { Length: > 0 } model)
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(_provider is null ? model : $"{_provider.Id}/{model}");
        }

        var config = Config(role, _mcpPort, _provider);
        if (_bridge.GetContext(task.TaskId) is { } context)
            config["mcp"]!["nexus"]!["headers"] = new JsonObject { [WorkerReportBridge.AttemptHeader] = context.Attempt };
        _guard?.AddToOpenCode(psi, config, watch);
        if (_provider is not null) UseOwnConfig(psi);
        psi.Environment["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString();
        // OpenCode has web search only with this switch. The queries go to Exa, its search service.
        if (role.Tools.Contains("WebSearch")) psi.Environment["OPENCODE_ENABLE_EXA"] = "1";

        var result = await CliWorkerRunner.RunAsync(psi, task, _bridge, watch, ct);
        return result with { Error = WithoutSecrets(result.Error, _secrets.Values) };
    }

    // A provider connected in NEXUS brings everything along. OpenCode won't start at all with a mistake
    // in the user's own opencode.json, so for these models it looks for that file in an empty folder.
    internal static void UseOwnConfig(ProcessStartInfo psi)
    {
        var home = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_HOME") is { Length: > 0 } h ? h
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nexus", "opencode");
        // In a folder without this OpenCode first installs its plugin package from npm, which can take
        // longer than the silence after which the next model takes over. NEXUS's plugin doesn't need it.
        var folder = Directory.CreateDirectory(Path.Combine(home, "opencode", "node_modules")).Parent!.FullName;
        var locked = Path.Combine(folder, "package-lock.json");
        try { if (!File.Exists(locked)) File.WriteAllText(locked, """{"packages":{"":{"dependencies":{"@opencode-ai/plugin":"*"}}}}"""); }
        catch (IOException) { } // another agent that starts now writes the same
        psi.Environment["XDG_CONFIG_HOME"] = home;
    }

    // Keys of any shape; Redact knows only some.
    internal static string? WithoutSecrets(string? text, IEnumerable<string> secrets) =>
        secrets.Where(s => s.Length >= 8).Aggregate(text, (t, s) => t?.Replace(s, "[key removed]"));

    // Passed inline (OPENCODE_CONFIG_CONTENT), which wins over the project's own config: nothing is
    // written into the worktree, so an agent can't loosen its own limits either. Internal so it's
    // directly unit-testable without spawning the real opencode CLI.
    internal static JsonObject Config(Role role, int port, ConnectedProvider? provider)
    {
        var root = new JsonObject
        {
            ["permission"] = role.OpenCodePermission(),
            ["mcp"] = new JsonObject
            {
                ["nexus"] = new JsonObject { ["type"] = "remote", ["url"] = $"http://127.0.0.1:{port}", ["enabled"] = true },
            },
        };
        if (provider is not null) root["provider"] = new JsonObject { [provider.Id] = provider.ToOpenCode() };
        return root;
    }
}
