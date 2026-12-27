using System.Net.Http.Json;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Nexus.Core.Adapters;
using Nexus.Core.Chat;
using Nexus.Core.Domain;
using Nexus.Core.Guard;
using Nexus.Core.Pipeline;
using Nexus.Mcp;

namespace Nexus.App.Tests;

// A model runs out of quota, its task moves on, the quota returns and the old agent calls again.
public sealed class HandoverTests
{
    private sealed class Sink : IEventSink, IContractReader
    {
        public int Count;
        public ValueTask PublishCriticalAsync(StateEvent evt, CancellationToken ct = default) { Interlocked.Increment(ref Count); return default; }
        public ValueTask PublishProgressAsync(ProgressEvent evt, CancellationToken ct = default) => PublishCriticalAsync(evt, ct);
        public Task<IEnumerable<Contract>> GetByModuleAsync(string module) => Task.FromResult<IEnumerable<Contract>>([]);
    }

    [Fact]
    public async Task An_agent_that_lost_its_task_is_told_to_stop_and_changes_nothing()
    {
        var sink = new Sink();
        var bridge = new WorkerReportBridge();
        var guard = new ToolGuard(new PermissionBroker(), Path.GetTempPath());
        await using var server = new NexusMcpServer();
        await server.StartAsync(sink, sink, bridge, default, guard: guard);

        async Task<Func<string, Dictionary<string, object?>, Task<string>>> AgentAsync(TaskExecutionContext attempt)
        {
            var client = await McpClient.CreateAsync(new HttpClientTransport(new()
            {
                Endpoint = new(server.Url), AdditionalHeaders = new Dictionary<string, string> { [WorkerReportBridge.AttemptHeader] = attempt.Attempt },
            }));
            return async (tool, args) => ((TextContentBlock)(await client.CallToolAsync(tool, args)).Content[0]).Text;
        }
        static TaskExecutionContext Attempt() => new("m1", Path.GetTempPath(), "", [], Role: Roles.Lawyer);
        var quota = new Dictionary<string, object?> { ["task_id"] = "m1", ["reason"] = "QUOTA" };
        var report = new Dictionary<string, object?> { ["task_id"] = "m1", ["problems"] = true, ["report"] = "from the old one" };

        // The first one is out of quota
        var first = Attempt();
        bridge.Register(first);
        var old = await AgentAsync(first);
        Assert.Equal("ok", await old("heartbeat", new() { ["task_id"] = "m1" }));
        Assert.Contains("unknown task_id", await old("heartbeat", new() { ["task_id"] = "m2" })); // a slip, not a reason to stop
        var firstResult = bridge.WaitForReportAsync("m1", default);
        Assert.Contains("Stop here", await old("report_failed", quota));
        Assert.Equal(FailureKind.Quota, (await firstResult).Kind);

        // Another model has the task now, and the first one wakes up
        var second = Attempt();
        bridge.Register(second);
        var result = bridge.WaitForReportAsync("m1", default);
        var before = sink.Count;
        foreach (var (tool, args) in new (string, Dictionary<string, object?>)[]
        {
            ("heartbeat", new() { ["task_id"] = "m1" }), ("report_failed", quota), ("report_findings", report), ("report_done", new() { ["task_id"] = "m1" }),
            ("report_progress", new() { ["task_id"] = "m1", ["percent"] = 5, ["note"] = "back" }),
        })
            Assert.Contains("another model is working on it", await old(tool, args));
        Assert.Equal(before, sink.Count); // it does not even look alive
        Assert.False(result.IsCompleted);
        Assert.False(bridge.Complete("m1", new("m1", false, null, "", "a late check"), first));

        // Only the one that has the task decides about it
        var now = await AgentAsync(second);
        Assert.Equal("ok", await now("report_findings", new() { ["task_id"] = "m1", ["problems"] = false, ["report"] = "from the new one" }));
        Assert.Equal("from the new one", (await result).Report);
        Assert.Contains("it is finished", await old("report_done", new() { ["task_id"] = "m1" }));
    }

    [Fact]
    public void Work_on_a_local_model_stays_on_this_computer()
    {
        var s = new Nexus.Core.Settings.NexusSettings { Providers = [new() { Id = "ollama" }, new() { Id = "lmstudio" }, new() { Id = "deepseek" }] };
        Nexus.Core.Providers.RankedModel[] all = [new("claude", "opus", "a", 3), new("api:deepseek", "x", "b", 2), new("api:lmstudio", "y", "c", 1)];
        Assert.Equal(["api:lmstudio"], AppHost.StayLocal(all, "api:ollama", s).Select(r => r.Agent));
        Assert.Equal(3, AppHost.StayLocal(all, "api:deepseek", s).Count);
    }

    [Fact]
    public async Task A_closed_agent_can_not_use_any_tool()
    {
        var sink = new Sink();
        var guard = new ToolGuard(new PermissionBroker(), Path.GetTempPath());
        await using var server = new NexusMcpServer();
        await server.StartAsync(sink, sink, new WorkerReportBridge(), default, guard: guard);
        var work = Path.GetTempPath();
        var watch = guard.Watch("claude", "m1", work, alone: true)!;
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Add("X-Nexus-Guard", watch.Ticket);
        async Task<JsonElement> Write(bool claude)
        {
            var call = new Dictionary<string, object> { ["tool_name"] = "Write", ["tool_input"] = new { file_path = Path.Combine(work, "a.txt") } };
            if (claude) call["hook_event_name"] = "PreToolUse";
            return await (await http.PostAsJsonAsync(server.Url + "/guard", call)).Content.ReadFromJsonAsync<JsonElement>();
        }

        Assert.Equal("{}", (await Write(claude: true)).GetRawText());
        watch.Close();
        var answer = await Write(claude: true);
        Assert.False(answer.GetProperty("continue").GetBoolean()); // ends Claude Code's whole run
        Assert.Equal("deny", answer.GetProperty("hookSpecificOutput").GetProperty("permissionDecision").GetString());
        Assert.Contains("Stop here", (await Write(claude: false)).GetProperty("block").GetString());
    }
}
