using System.ComponentModel;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Nexus.Core.Adapters;
using Nexus.Core.Chat;
using Nexus.Core.Domain;
using Nexus.Core.Git;
using Nexus.Core.Guard;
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

    public async Task StartAsync(IEventSink sink, IContractReader contractReader, WorkerReportBridge bridge, CancellationToken ct,
        PermissionBroker? permissions = null, ToolGuard? guard = null)
    {
        var builder = WebApplication.CreateBuilder();
        // Per-request info logs are noise for a desktop app; keep warnings and errors.
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton(sink);
        builder.Services.AddSingleton(contractReader);
        builder.Services.AddSingleton(bridge);
        builder.Services.AddSingleton(new QualityGate());
        builder.Services.AddSingleton(permissions ?? new PermissionBroker());
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddMcpServer()
            .WithHttpTransport()
            .WithTools<NexusTools>();

        builder.WebHost.UseUrls("http://127.0.0.1:0");

        _app = builder.Build();
        _app.MapMcp();
        // Every tool call of every agent, before it runs. See ToolGuard.
        if (guard is not null)
            _app.MapPost("/guard", async (HttpContext http) =>
            {
                using var call = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
                var answer = await guard.AnswerAsync(http.Request.Headers["X-Nexus-Guard"].ToString(), call.RootElement, http.RequestAborted);
                return Results.Content(answer, "application/json");
            });

        await _app.StartAsync(ct);

        var server = _app.Services.GetRequiredService<IServer>();
        var feature = server.Features.Get<IServerAddressesFeature>();
        var address = feature?.Addresses.FirstOrDefault() ?? "http://127.0.0.1:0";
        Port = new Uri(address).Port;
        if (guard is not null) guard.Address = Url;
    }

    public string Url => $"http://127.0.0.1:{Port}";

    public string McpConfigJson =>
        $"{{\"mcpServers\":{{\"nexus\":{{\"type\":\"http\",\"url\":\"http://127.0.0.1:{Port}\"}}}}}}";


    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
    }
}

// The MCP tools: 8 for workers, 1 for chat sessions. Each maps directly to an event on the pipeline.
// Tools are stateless; IEventSink is injected per-request from DI.
[McpServerToolType]
public sealed class NexusTools(
    IEventSink sink, IContractReader contractReader, WorkerReportBridge bridge, QualityGate qualityGate,
    PermissionBroker permissions, IHttpContextAccessor http)
{
    // Chat sessions only: Claude Code calls this (--permission-prompt-tool) when it needs a yes.
    // The header says which session is asking. The reply format is Claude Code's.
    [McpServerTool(Name = "approve")]
    [Description("Ask the developer whether a tool may run.")]
    public async Task<string> Approve(
        [Description("Tool that wants to run")] string tool_name,
        [Description("Its input")] JsonElement input,
        CancellationToken ct,
        [Description("Tool call id")] string? tool_use_id = null)
    {
        var session = http.HttpContext?.Request.Headers["X-Nexus-Session"].ToString() ?? "";
        var allowed = await permissions.AskAsync(session, tool_name, ChatStreamParser.Exact(tool_name, input), ct);
        return allowed
            ? JsonSerializer.Serialize(new { behavior = "allow", updatedInput = input })
            : JsonSerializer.Serialize(new { behavior = "deny", message = "The developer did not allow this." });
    }

    // Agents started by NEXUS say which attempt they are. null = go on.
    private string? Refuse(string? taskId = null)
    {
        var attempt = http.HttpContext?.Request.Headers[WorkerReportBridge.AttemptHeader].ToString() ?? "";
        if (attempt.Length == 0) return null;
        if (bridge.TaskOf(attempt) is not { } own) return Closed();
        return taskId is null || taskId == own ? null
            : JsonSerializer.Serialize(new { status = "error", reason = $"unknown task_id, yours is {own}" });
    }
    private static string Closed() => JsonSerializer.Serialize(new { status = "closed", reason = WorkerReportBridge.Closed });

    [McpServerTool(Name = "register")]
    [Description("Register a worker agent with NEXUS at startup.")]
    public async Task<string> Register(
        [Description("Unique agent instance ID")] string agent_id,
        [Description("Role or adapter type (e.g. claude-cli)")] string role,
        CancellationToken ct)
    {
        if (Refuse() is { } no) return no;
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
        if (Refuse(task_id) is { } no) return no;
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
        if (Refuse(task_id) is { } no) return no;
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
        if (Refuse() is { } no) return no;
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
        CancellationToken ct,
        [Description("Optional: path to a diff file; NEXUS diffs the worktree itself")] string? diff_path = null,
        [Description("What you made and what the next agent must know about it, in at most 3 sentences")] string? summary = null)
    {
        if (Refuse(task_id) is { } no) return no;
        var context = bridge.GetContext(task_id);
        if (context is null)
            return JsonSerializer.Serialize(new { status = "error", reason = "unknown task_id" });
        if (Roles.Get(context.Role).Reports)
            return JsonSerializer.Serialize(new { status = "error", reason = "your job is a report: call report_findings instead" });

        // Verification can outlast the 90s heartbeat window (mvn) — tell the watchdog.
        bridge.BeginVerify(task_id);

        AgentRunResult result;
        try
        {
            result = await WorkerVerifier.VerifyAsync(context, diff_path, qualityGate, ct);
        }
        catch (Exception ex)
        {
            // Always resolve the bridge: otherwise the orchestrator waits forever and the
            // watchdog's verify exemption is never lifted.
            result = new AgentRunResult(task_id, false, null, "", $"verification error: {ex.Message}", FailureKind.NoReport);
        }
        if (result.Success && summary?.Trim() is { Length: > 0 } made) result = result with { Report = made.Length <= 600 ? made : made[..600] };
        if (!bridge.Complete(task_id, result, context)) return Closed(); // it moved on while this was checked

        return result.Success
            ? "ok"
            : JsonSerializer.Serialize(new { status = "rejected", reason = result.Kind.ToString(), log = result.Error });
    }

    [McpServerTool(Name = "report_findings")]
    [Description("Finish a task whose result is a report: research, a review, or problems found while testing.")]
    public async Task<string> ReportFindings(
        [Description("Task ID")] string task_id,
        [Description("True only if something must be fixed")] bool problems,
        [Description("The report, in Markdown")] string report,
        CancellationToken ct)
    {
        if (Refuse(task_id) is { } no) return no;
        var context = bridge.GetContext(task_id);
        if (context is null)
            return JsonSerializer.Serialize(new { status = "error", reason = "unknown task_id" });
        var role = Roles.Get(context.Role);
        if (!role.Reports && !(role.Checks && problems))
            return JsonSerializer.Serialize(new { status = "error", reason = "call report_done instead" });
        if (string.IsNullOrWhiteSpace(report))
            return JsonSerializer.Serialize(new { status = "error", reason = "the report is empty" });

        var result = new AgentRunResult(task_id, true, null, "", null, Report: report.Trim(), Problems: problems && role.Checks);
        // It has no tool to change a file; this is the check that it really did not.
        if (role.Reports && context.BaselineHash.Length > 0
            && await WorktreeScopeGuard.GetChangedFilesAsync(context.WorktreePath, context.BaselineHash, ct) is { Count: > 0 } changed)
            result = new AgentRunResult(task_id, false, null, "", $"changed files although it may only report: {string.Join(", ", changed)}", FailureKind.ScopeViolation);
        if (!bridge.Complete(task_id, result, context)) return Closed(); // it moved on while this was checked
        return result.Success ? "ok" : JsonSerializer.Serialize(new { status = "rejected", reason = result.Error });
    }

    [McpServerTool(Name = "report_failed")]
    [Description("Signal that the agent has failed its task and provide the error log.")]
    public Task<string> ReportFailed(
        [Description("Task ID")] string task_id,
        [Description("Short human-readable failure reason (use QUOTA for usage/rate limits)")] string reason,
        CancellationToken ct,
        [Description("Optional: error log or exception message")] string error_log = "")
    {
        if (Refuse(task_id) is { } no) return Task.FromResult(no);
        var context = bridge.GetContext(task_id);
        if (context is null)
            return Task.FromResult(JsonSerializer.Serialize(new { status = "error", reason = "unknown task_id" }));

        return Task.FromResult(bridge.Complete(task_id, new AgentRunResult(task_id, false, null, "", $"{reason}: {error_log}",
            WorkerVerifier.IsQuota(reason, error_log) ? FailureKind.Quota : FailureKind.AgentReported), context)
            ? "ok. " + WorkerReportBridge.Closed : Closed());
    }
}
