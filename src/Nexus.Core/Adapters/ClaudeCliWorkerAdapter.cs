using System.Diagnostics;
using Nexus.Core.Domain;
using Nexus.Core.Guard;
using Nexus.Core.Orchestrator;

namespace Nexus.Core.Adapters;

// UC-02: real worker adapter — spawns `claude -p` as a one-shot agent inside its worktree,
// wired to NEXUS's embedded MCP server via --mcp-config so it can heartbeat/report_progress/
// publish_contract/read_contract/report_done/report_failed (§9). Reuses the same CLI-headless
// pattern as ClaudeCliCoordinator (§3: quota sub, never the HTTP API).
public sealed class ClaudeCliWorkerAdapter : IAgentAdapter
{
    // Which tools it has comes from its role (Roles). None has Bash: this process has no sandbox
    // around it, so shell access would let the model run arbitrary commands on the host — read/
    // write/network, not just inside the worktree — regardless of the FR-12 scope check, which
    // only inspects git-visible file changes after the fact. NEXUS itself runs compile/test via
    // QualityGate, not the agent.
    private readonly WorkerReportBridge _bridge;
    private readonly string _mcpConfigJson;
    private readonly string? _model;
    private readonly ToolGuard? _guard;

    public string Type => "claude";
    public AgentSource Source => AgentSource.Cli;

    public ClaudeCliWorkerAdapter(WorkerReportBridge bridge, string mcpConfigJson, string? model = null, ToolGuard? guard = null)
    {
        _guard = guard;
        _bridge = bridge;
        _mcpConfigJson = mcpConfigJson;
        _model = model;
    }

    public Task<bool> DetectInstalledAsync() => ClaudeCliCoordinator.IsCliInstalledAsync();

    public async Task<AgentRunResult> RunAsync(AgentTask task, CancellationToken ct)
    {
        var role = Roles.Get(task.Role);
        using var watch = _guard?.Watch(Type, task.TaskId, task.WorktreePath, alone: true);
        Directory.CreateDirectory(task.WorktreePath);

        var psi = new ProcessStartInfo
        {
            FileName = "claude",
            WorkingDirectory = task.WorktreePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, // not the console code page
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(WorkerPrompt.Build(task));
        foreach (var a in (string[])["--output-format", "stream-json", "--verbose", "--include-partial-messages"]) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--mcp-config");
        var mcp = System.Text.Json.Nodes.JsonNode.Parse(_mcpConfigJson)!;
        if (_bridge.GetContext(task.TaskId) is { } context && mcp["mcpServers"]?["nexus"] is { } nexus)
            nexus["headers"] = new System.Text.Json.Nodes.JsonObject { [WorkerReportBridge.AttemptHeader] = context.Attempt };
        psi.ArgumentList.Add(mcp.ToJsonString());
        psi.ArgumentList.Add("--strict-mcp-config"); // only NEXUS's, not the user's other servers
        psi.ArgumentList.Add("--tools");
        psi.ArgumentList.Add(role.ClaudeTools);
        psi.ArgumentList.Add("--allowedTools");
        psi.ArgumentList.Add(role.ClaudeAllowed);
        if ((task.Model ?? _model) is { Length: > 0 } model)
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
        }

        _guard?.AddToClaude(psi, watch);

        return await CliWorkerRunner.RunAsync(psi, task, _bridge, watch, ct);
    }
}
