using System.ComponentModel;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Server;
using Nexus.Core.Adapters;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.Pipeline;
using Nexus.Core.Quality;

namespace Nexus.Mcp;

// Hosts an embedded Streamable HTTP MCP server for worker agents to call back into NEXUS.
// Workers receive the server URL via --mcp-config flag injected at spawn time.
// Transport: HTTP POST (Streamable HTTP per MCP 2025-03-26 spec).
public sealed class NexusMcpServer : IAsyncDisposable
{
    private WebApplication? _app;
    public int Port { get; private set; }

    public async Task StartAsync(IEventSink sink, IContractReader contractReader, WorkerReportBridge bridge, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(sink);
        builder.Services.AddSingleton(contractReader);
        builder.Services.AddSingleton(bridge);
        builder.Services.AddSingleton(new QualityGate());
        builder.Services.AddMcpServer()
            .WithHttpTransport()
            .WithTools<NexusTools>();

        builder.WebHost.UseUrls("http://127.0.0.1:0");

        _app = builder.Build();
        _app.MapMcp();

        await _app.StartAsync(ct);

        var server = _app.Services.GetRequiredService<IServer>();
        var feature = server.Features.Get<IServerAddressesFeature>();
        var address = feature?.Addresses.FirstOrDefault() ?? "http://127.0.0.1:0";
        Port = new Uri(address).Port;
    }

    public string McpConfigJson =>
        $"{{\"mcpServers\":{{\"nexus\":{{\"type\":\"http\",\"url\":\"http://127.0.0.1:{Port}\"}}}}}}";


    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }
}

// All 7 MCP tool implementations. Each maps directly to an event on the pipeline.
// Tools are stateless; IEventSink is injected per-request from DI.
[McpServerToolType]
public sealed class NexusTools(
    IEventSink sink, IContractReader contractReader, WorkerReportBridge bridge, QualityGate qualityGate)
{
    [McpServerTool(Name = "register")]
    [Description("Register a worker agent with NEXUS at startup.")]
    public async Task<string> Register(
        [Description("Unique agent instance ID")] string agent_id,
        [Description("Role or adapter type (e.g. claude-cli)")] string role,
        CancellationToken ct)
    {
        var info = new AgentInfo(
            agent_id, role, AgentSource.Cli, AgentLiveStatus.Alive, DateTimeOffset.UtcNow);
        await sink.PublishCriticalAsync(new AgentRegisteredEvent(info), ct);
        return "ok";
    }

    [McpServerTool(Name = "heartbeat")]
    [Description("Send a heartbeat to prevent the watchdog from marking this task as orphaned.")]
    public async Task<string> Heartbeat(
        [Description("Task ID this agent is working on")] string task_id,
        CancellationToken ct)
    {
        // Heartbeats go to the critical channel — the orphan watchdog must not miss them.
        await sink.PublishCriticalAsync(new HeartbeatEvent(task_id, DateTimeOffset.UtcNow), ct);
        return "ok";
    }

    [McpServerTool(Name = "report_progress")]
    [Description("Report work progress percentage and a short status note.")]
    public async Task<string> ReportProgress(
        [Description("Task ID")] string task_id,
        [Description("Progress percentage 0-100")] int percent,
        [Description("Short human-readable note")] string note,
        CancellationToken ct)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        await sink.PublishProgressAsync(new ProgressEvent(task_id, clamped, note), ct);
        return "ok";
    }

    [McpServerTool(Name = "publish_contract")]
    [Description("Publish a method signature discovered or implemented by this agent.")]
    public async Task<string> PublishContract(
        [Description("Module name")] string module,
        [Description("Method name")] string method,
        [Description("Full method signature")] string signature,
        CancellationToken ct)
    {
        await sink.PublishCriticalAsync(
            new ContractPublishedEvent(module, method, signature), ct);
        return "ok";
    }

    [McpServerTool(Name = "read_contract")]
    [Description("Read the contract (interface + test) that NEXUS generated for a module.")]
    public async Task<string> ReadContract(
        [Description("Module name to look up")] string module,
        CancellationToken ct)
    {
        var contracts = (await contractReader.GetByModuleAsync(module)).ToList();

        if (contracts.Count == 0)
            return JsonSerializer.Serialize(new { module, status = "NotPublished" });

        return JsonSerializer.Serialize(new
        {
            module,
            status = "Published",
            contracts = contracts.Select(c => new { c.Method, c.Signature, c.Status })
        });
    }

    [McpServerTool(Name = "report_done")]
    [Description("Signal that the agent has finished its task. NEXUS verifies with a scope check plus compile+test (FR-12/19/20) before accepting.")]
    public async Task<string> ReportDone(
        [Description("Task ID")] string task_id,
        [Description("Path to the unified diff produced by the agent")] string diff_path,
        CancellationToken ct)
    {
        var context = bridge.GetContext(task_id);
        if (context is null)
            return JsonSerializer.Serialize(new { status = "error", reason = "unknown task_id" });

        // FR-12: reject if the agent touched files outside its owns_files scope.
        var violations = await WorktreeScopeGuard.GetOutOfScopeFilesAsync(
            context.WorktreePath, context.BaselineHash, context.OwnsFiles, ct);
        if (violations.Count > 0)
        {
            var scopeReason = $"scope violation — touched files outside owns_files: {string.Join(", ", violations)}";
            bridge.Complete(task_id, new AgentRunResult(task_id, false, null, "", scopeReason));
            return JsonSerializer.Serialize(new { status = "rejected", reason = scopeReason });
        }

        // FR-19/FR-20: compile + test must both be green — don't trust the agent's word.
        var gate = await qualityGate.RunAsync(context.WorktreePath, ct);
        bridge.Complete(task_id, new AgentRunResult(
            task_id, gate.Passed, diff_path, gate.Log, gate.Passed ? null : gate.Log));

        return gate.Passed
            ? "ok"
            : JsonSerializer.Serialize(new { status = "rejected", reason = "quality gate failed", log = gate.Log });
    }

    [McpServerTool(Name = "report_failed")]
    [Description("Signal that the agent has failed its task and provide the error log.")]
    public Task<string> ReportFailed(
        [Description("Task ID")] string task_id,
        [Description("Error log or exception message")] string error_log,
        [Description("Short human-readable failure reason")] string reason,
        CancellationToken ct)
    {
        var context = bridge.GetContext(task_id);
        if (context is null)
            return Task.FromResult(JsonSerializer.Serialize(new { status = "error", reason = "unknown task_id" }));

        bridge.Complete(task_id, new AgentRunResult(task_id, false, null, "", $"{reason}: {error_log}"));
        return Task.FromResult("ok");
    }
}
