using Nexus.Core.Adapters;
using Nexus.Core.Domain;

namespace Nexus.Core.Tests.Adapters;

public sealed class OpenCodeAdapterTests
{
    [Fact]
    public void Config_points_at_this_app_and_gives_each_role_only_its_tools()
    {
        Assert.Equal("http://127.0.0.1:4096", OpenCodeAdapter.Config(Roles.Get(Roles.Builder), 4096, null)["mcp"]!["nexus"]!["url"]!.GetValue<string>());
        static string Rule(string role, string tool) => OpenCodeAdapter.Config(Roles.Get(role), 1, null)["permission"]![tool]?.GetValue<string>() ?? "none";

        foreach (var r in Roles.All)
            foreach (var never in new[] { "*", "bash", "task" }) Assert.Equal("deny", Rule(r.Id, never)); // a subagent could have other limits
        Assert.Equal("allow", Rule(Roles.Builder, "edit"));
        Assert.Equal("allow", Rule(Roles.Tester, "edit"));
        Assert.Equal("deny", Rule(Roles.Lawyer, "edit"));
        Assert.Equal("allow", Rule(Roles.Lawyer, "websearch"));
        Assert.Equal("deny", Rule(Roles.Lawyer, "webfetch"));   // it can read the project, so it may not send
        Assert.Equal(("allow", "deny", "deny"), (Rule(Roles.Designer, "read"), Rule(Roles.Designer, "edit"), Rule(Roles.Designer, "webfetch")));
        Assert.Equal("allow", Rule(Roles.Researcher, "webfetch"));
        Assert.Equal("none", Rule(Roles.Researcher, "read"));   // it can use the web, so it may not read
        Assert.Equal("none", Rule(Roles.Lawyer, "nexus_report_done"));
        Assert.Equal("allow", Rule(Roles.Lawyer, "nexus_report_findings"));
    }

    [Fact]
    public async Task OpenCode_starts_one_at_a_time_and_Claude_does_not_wait()
    {
        var first = await OpenCodeStart.TurnAsync("opencode", default);
        var second = OpenCodeStart.TurnAsync("opencode", default);
        (await OpenCodeStart.TurnAsync("claude", default)).Dispose();
        Assert.False(second.IsCompleted);

        first.Dispose();
        first.Dispose(); // twice must not let two in
        var two = await second.WaitAsync(TimeSpan.FromSeconds(30));
        var third = OpenCodeStart.TurnAsync("opencode", default);
        Assert.False(third.IsCompleted);
        two.Dispose();
        (await third.WaitAsync(TimeSpan.FromSeconds(30))).Dispose();
    }
}
