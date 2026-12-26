using System.Text.Json.Nodes;
using Nexus.Core.Chat;
using Nexus.Core.Providers;
using Nexus.Core.Workspace;

namespace Nexus.Core.Tests.Chat;

public class ChatTests
{
    private static List<ChatEvent> Replay(string file, bool claude)
    {
        var parser = new ChatStreamParser(claude);
        return File.ReadLines(Path.Combine(AppContext.BaseDirectory, "Chat", file)).SelectMany(parser.Parse).ToList();
    }

    // Both files are real output of the CLIs, recorded against a fake model server.
    [Theory]
    [InlineData("claude.jsonl", true, "I will write the file. Done. The file is written. ", "Write", 1200)]
    [InlineData("opencode.jsonl", false, "Done. The file is written. ", "write", 1200)]
    public void Recorded_stream_becomes_text_tool_session_and_usage(string file, bool claude, string text, string tool, int tokens)
    {
        var events = Replay(file, claude);
        Assert.Equal(text, string.Concat(events.OfType<TextChunk>().Select(t => t.Text)));
        Assert.Equal(new ToolUsed(tool, "note.txt"), Assert.Single(events.OfType<ToolUsed>()));
        Assert.NotEmpty(Assert.Single(events.OfType<AgentSession>()).Id);
        Assert.Equal(tokens, events.OfType<ContextUsed>().Last().Tokens);
        Assert.Empty(events.OfType<ChatFailed>());
    }

    [Theory]
    [InlineData(true, """{"type":"result","subtype":"success","is_error":true,"result":"Failed to authenticate"}""", "Failed to authenticate")]
    [InlineData(false, """{"type":"error","sessionID":"s","error":{"name":"APIError","data":{"message":"Update OpenCode"}}}""", "Update OpenCode")]
    public void Agent_errors_are_reported(bool claude, string line, string message) =>
        Assert.Equal(message, new ChatStreamParser(claude).Parse(line).OfType<ChatFailed>().Single().Message);

    [Theory]
    [InlineData("not json")]
    [InlineData("{broken")]
    [InlineData("""{"type":"something_new","x":1}""")]
    public void Unknown_lines_are_ignored(string line) => Assert.Empty(new ChatStreamParser(true).Parse(line));

    private static ChatRequest Request(string agent, string permission, ConnectedProvider? provider = null) => new(
        new Session { Agent = agent, Permission = permission, WorkDir = ".", AgentSessionId = "abc", AgentSessionOwner = agent },
        "hi", "http://127.0.0.1:1", provider, new Dictionary<string, string>(),
        [new McpServer { Name = "docs", Target = "npx -y \"my docs\"" }]);

    [Fact]
    public void Claude_resumes_asks_through_nexus_and_gets_the_extra_mcp_server()
    {
        var args = ChatRunner.BuildProcess(Request("claude", Permissions.Ask)).ArgumentList;
        Assert.Equal("abc", args[args.IndexOf("--resume") + 1]);
        Assert.Equal("default", args[args.IndexOf("--permission-mode") + 1]);
        Assert.Equal("mcp__nexus__approve", args[args.IndexOf("--permission-prompt-tool") + 1]);
        var servers = JsonNode.Parse(args[args.IndexOf("--mcp-config") + 1])!["mcpServers"]!;
        Assert.Equal("my docs", (string?)servers["docs"]!["args"]![1]);
        Assert.DoesNotContain("hi", args); // the prompt goes through stdin
    }

    [Fact]
    public void Api_model_runs_through_opencode_without_the_key_in_config()
    {
        var provider = new ConnectedProvider { Id = "mine", Name = "Mine", Custom = true, BaseUrl = "http://x/v1", Env = ["MY_KEY"], Models = ["m1"] };
        var r = Request("api:mine", Permissions.Edits, provider) with { Environment = new Dictionary<string, string> { ["MY_KEY"] = "secret" } };
        var psi = ChatRunner.BuildProcess(r);
        Assert.Equal("opencode", psi.FileName);
        Assert.Equal("mine/m1", psi.ArgumentList[psi.ArgumentList.IndexOf("--model") + 1]);
        var config = psi.Environment["OPENCODE_CONFIG_CONTENT"]!;
        Assert.DoesNotContain("secret", config + string.Join(" ", psi.ArgumentList));
        Assert.Equal("{env:MY_KEY}", (string?)JsonNode.Parse(config)!["provider"]!["mine"]!["options"]!["apiKey"]);
        Assert.Equal("secret", psi.Environment["MY_KEY"]);
        Assert.Equal(r.Session.WorkDir, psi.Environment["PWD"]); // else OpenCode writes elsewhere
    }

    [Fact]
    public void A_conversation_is_not_resumed_with_a_different_agent()
    {
        var r = Request("claude", Permissions.Ask);
        r = r with { Session = r.Session with { AgentSessionOwner = "opencode" } };
        Assert.DoesNotContain("--resume", ChatRunner.BuildProcess(r).ArgumentList);
    }

    [Fact]
    public async Task Broker_waits_for_the_answer_and_refuses_when_stopped()
    {
        var broker = new PermissionBroker();
        PermissionRequest? asked = null;
        broker.Requested += r => asked = r;
        var yes = broker.AskAsync("s", "Bash", "mvn test", default);
        Assert.False(yes.IsCompleted);
        broker.Answer(asked!.Id, true);
        Assert.True(await yes);
        var stopped = broker.AskAsync("s", "Bash", "rm", default);
        broker.RefuseAll("s");
        Assert.False(await stopped);
        Assert.False(await new PermissionBroker().AskAsync("s", "Bash", "x", default)); // nobody listening
    }
}
