using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Core.Domain;

namespace Nexus.Core.Adapters;

// UC-02: real worker adapter for opencode (doc §4.9 — "Free: opencode + DeepSeek V3").
// Spawns `opencode run --agent build "<prompt>"` — deliberately NOT `serve` + `run --attach`
// (noted bug #13851). opencode's `run` has no per-invocation MCP flag: MCP servers are only
// read from a project config file, so this adapter merges (never overwrites) an entry into
// <worktree>/opencode.json before spawning.
public sealed class OpenCodeAdapter : IAgentAdapter
{
    private readonly WorkerReportBridge _bridge;
    private readonly int _mcpPort;
    private readonly string? _model;

    public string Type => "opencode";
    public AgentSource Source => AgentSource.Cli;

    public OpenCodeAdapter(WorkerReportBridge bridge, int mcpPort, string? model = null)
    {
        _bridge = bridge;
        _mcpPort = mcpPort;
        _model = model;
    }

    public Task<bool> DetectInstalledAsync() => CliDetector.IsInstalledAsync("opencode");

    public async Task<AgentRunResult> RunAsync(AgentTask task, CancellationToken ct)
    {
        Directory.CreateDirectory(task.WorktreePath);
        await WriteMcpConfigAsync(task.WorktreePath, _mcpPort, ct);

        var psi = new ProcessStartInfo
        {
            FileName = "opencode",
            WorkingDirectory = task.WorktreePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--agent");
        psi.ArgumentList.Add("build");
        if ((task.Model ?? _model) is { Length: > 0 } model)
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
        }
        psi.ArgumentList.Add(WorkerPrompt.Build(task));

        return await CliWorkerRunner.RunAsync(psi, task, _bridge, ct);
    }

    // Merges (does not overwrite) an MCP server entry into the worktree's opencode.json, per
    // opencode's documented remote-MCP config schema. Internal (not private) so it's
    // directly unit-testable without spawning the real opencode CLI.
    internal static async Task WriteMcpConfigAsync(string worktreePath, int port, CancellationToken ct)
    {
        var configPath = Path.Combine(worktreePath, "opencode.json");

        JsonObject root;
        if (File.Exists(configPath))
        {
            var existing = await File.ReadAllTextAsync(configPath, ct);
            root = JsonNode.Parse(existing) as JsonObject ?? new JsonObject();
        }
        else
        {
            root = new JsonObject();
        }

        if (root["mcp"] is not JsonObject mcp)
        {
            mcp = new JsonObject();
            root["mcp"] = mcp;
        }

        mcp["nexus"] = new JsonObject
        {
            ["type"] = "remote",
            ["url"] = $"http://127.0.0.1:{port}",
            ["enabled"] = true
        };

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(configPath, json, ct);
    }
}
