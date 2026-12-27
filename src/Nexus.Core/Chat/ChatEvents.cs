using System.Text.Json;

namespace Nexus.Core.Chat;

public abstract record ChatEvent;
public sealed record TextChunk(string Text) : ChatEvent;             // append to the open reply
public sealed record ToolUsed(string Tool, string Detail) : ChatEvent; // ends the open reply
public sealed record AgentSession(string Id) : ChatEvent;
public sealed record ContextUsed(int Tokens) : ChatEvent;
public sealed record ChatFailed(string Message) : ChatEvent;
public sealed record ToolRefused(string Tool) : ChatEvent;           // needed approval nobody could give

// Turns one CLI's JSON lines into ChatEvents. Formats captured from claude 2.1.326 and
// opencode 1.17.11 (tests/Nexus.Core.Tests/Chat/*.jsonl). Unknown lines are ignored.
public sealed class ChatStreamParser(bool claude)
{
    private bool _sawText;

    public IEnumerable<ChatEvent> Parse(string line)
    {
        if (!line.StartsWith('{')) return [];
        try
        {
            using var doc = JsonDocument.Parse(line);
            return (claude ? Claude(doc.RootElement) : OpenCode(doc.RootElement)).ToList();
        }
        catch (JsonException) { return []; }
    }

    private IEnumerable<ChatEvent> Claude(JsonElement e)
    {
        // Lines from a subagent carry the id of the tool call that started it.
        if (e.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind == JsonValueKind.String) yield break;
        switch (Str(e, "type"))
        {
            case "system" when Str(e, "subtype") == "init":
                yield return new AgentSession(Str(e, "session_id"));
                break;
            case "stream_event":
                var ev = e.GetProperty("event");
                if (Str(ev, "type") == "message_start" && ev.GetProperty("message").TryGetProperty("usage", out var u))
                    yield return new ContextUsed(Int(u, "input_tokens") + Int(u, "cache_read_input_tokens") + Int(u, "cache_creation_input_tokens"));
                else if (Str(ev, "type") == "content_block_delta" && Str(ev.GetProperty("delta"), "type") == "text_delta")
                {
                    _sawText = true;
                    yield return new TextChunk(Str(ev.GetProperty("delta"), "text"));
                }
                break;
            case "assistant":
                // Text already arrived as deltas; tool input is only complete here.
                foreach (var b in e.GetProperty("message").GetProperty("content").EnumerateArray())
                    if (Str(b, "type") == "tool_use")
                        yield return new ToolUsed(Str(b, "name"), Describe(b.GetProperty("input")));
                break;
            case "result":
                var text = Str(e, "result");
                if (e.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True)
                    yield return new ChatFailed(text.Length > 0 ? text : Str(e, "subtype"));
                else if (!_sawText && text.Length > 0)
                    yield return new TextChunk(text);
                if (e.TryGetProperty("permission_denials", out var denied) && denied.ValueKind == JsonValueKind.Array)
                    foreach (var d in denied.EnumerateArray()) yield return new ToolRefused(Str(d, "tool_name"));
                break;
        }
    }

    private bool _sentSession;

    private IEnumerable<ChatEvent> OpenCode(JsonElement e)
    {
        if (!_sentSession && Str(e, "sessionID") is { Length: > 0 } id)
        {
            _sentSession = true;
            yield return new AgentSession(id);
        }
        e.TryGetProperty("part", out var part);
        switch (Str(e, "type"))
        {
            case "text": yield return new TextChunk(Str(part, "text")); break;
            case "tool_use":
                var state = part.GetProperty("state");
                yield return new ToolUsed(Str(part, "tool"), state.TryGetProperty("input", out var input) ? Describe(input) : "");
                if (Str(state, "status") == "error" && Str(state, "error").Contains("permission", StringComparison.OrdinalIgnoreCase))
                    yield return new ToolRefused(Str(part, "tool"));
                break;
            case "step_finish" when part.TryGetProperty("tokens", out var t):
                yield return new ContextUsed(Int(t, "input") + (t.TryGetProperty("cache", out var c) ? Int(c, "read") + Int(c, "write") : 0));
                break;
            case "error":
                var error = e.GetProperty("error");
                yield return new ChatFailed(error.TryGetProperty("data", out var data) && Str(data, "message") is { Length: > 0 } m
                    ? m : Str(error, "name"));
                break;
        }
    }

    // The one input worth showing next to a tool's name.
    public static string Describe(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return "";
        foreach (var key in (string[])["command", "file_path", "filePath", "path", "pattern", "url", "query", "description"])
            if (Str(input, key) is { Length: > 0 } v) return v;
        return "";
    }

    private static readonly string[] Matters = ["command", "workdir", "file_path", "filePath", "path", "notebook_path", "pattern", "url", "query", "patchText"];
    // Beside one of those, these change nothing about what a yes means.
    private static readonly string[] Harmless = ["description", "timeout", "run_in_background", "old_string", "new_string", "oldString", "newString",
        "replace_all", "replaceAll", "content", "offset", "limit", "prompt", "format", "output_mode", "cell_id", "cell_type", "edit_mode", "new_source"];
    private static readonly string[] Known = ["bash", "powershell", "read", "write", "edit", "multiedit", "notebookedit", "glob", "grep", "list", "ls",
        "webfetch", "websearch", "patch", "apply_patch"];
    private static readonly JsonSerializerOptions Readable = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // What the user says yes to, and what "Always allow" remembers. The agent writes the input, so
    // when more than one field matters all of it is shown: "ls" must not hide the file next to it.
    // The same goes for a field or a tool that NEXUS doesn't know.
    public static string Exact(string tool, JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return input.ToString();
        var found = input.EnumerateObject().Where(p => Matters.Contains(p.Name)).Take(2).ToList();
        return found is [var only] && Known.Contains(tool.ToLowerInvariant())
            && input.EnumerateObject().All(p => p.Name == only.Name || Harmless.Contains(p.Name)) && only.Value.ValueKind == JsonValueKind.String && only.Value.GetString() is { Length: > 0 } v
            ? v : JsonSerializer.Serialize(input, Readable);
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static int Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : 0;
}
