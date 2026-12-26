using System.Diagnostics;
using Nexus.Core.Domain;
using Nexus.Core.Orchestrator;

namespace Nexus.Core.Adapters;

// UC-02: real worker adapter — spawns `claude -p` as a one-shot agent inside its worktree,
// wired to NEXUS's embedded MCP server via --mcp-config so it can heartbeat/report_progress/
// publish_contract/read_contract/report_done/report_failed (§9). Reuses the same CLI-headless
// pattern as ClaudeCliCoordinator (§3: quota sub, never the HTTP API).
public sealed class ClaudeCliWorkerAdapter : IAgentAdapter
{
    // Tools the one-shot run is allowed to use without an interactive permission prompt —
    // required in headless mode or the spawn hangs forever waiting for approval.
    // Deliberately NOT Bash: this process has no sandbox (no container/jail) around it, so
    // shell access would let the model run arbitrary commands on the host — read/write/network,
    // not just inside the worktree — regardless of the FR-12 scope check, which only inspects
    // git-visible file changes after the fact. Read/Edit/Write cover everything a worker needs
    // to implement code; NEXUS itself runs compile/test via QualityGate, not the agent.
    private const string AllowedTools =
        "Read,Edit,Write," +
        "mcp__nexus__register,mcp__nexus__heartbeat,mcp__nexus__report_progress," +
        "mcp__nexus__publish_contract,mcp__nexus__read_contract," +
        "mcp__nexus__report_done,mcp__nexus__report_failed";

    private readonly WorkerReportBridge _bridge;
    private readonly string _mcpConfigJson;
    private readonly string? _model;

    public string Type => "claude-cli-worker";
    public AgentSource Source => AgentSource.Cli;

    public ClaudeCliWorkerAdapter(WorkerReportBridge bridge, string mcpConfigJson, string? model = null)
    {
        _bridge = bridge;
        _mcpConfigJson = mcpConfigJson;
        _model = model;
    }

    public Task<bool> DetectInstalledAsync() => ClaudeCliCoordinator.IsCliInstalledAsync();

    public Task<AgentRunResult> RunAsync(AgentTask task, CancellationToken ct)
    {
        Directory.CreateDirectory(task.WorktreePath);

        var psi = new ProcessStartInfo
        {
            FileName = "claude",
            WorkingDirectory = task.WorktreePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-p");
        psi.ArgumentList.Add(WorkerPrompt.Build(task));
        psi.ArgumentList.Add("--mcp-config");
        psi.ArgumentList.Add(_mcpConfigJson);
        psi.ArgumentList.Add("--allowedTools");
        psi.ArgumentList.Add(AllowedTools);
        if ((task.Model ?? _model) is { Length: > 0 } model)
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
        }

        return CliWorkerRunner.RunAsync(psi, task, _bridge, ct);
    }
}
