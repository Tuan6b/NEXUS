using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Nexus.Core.Adapters;
using Nexus.Core.Guard;
using Nexus.Core.Providers;
using Nexus.Core.Workspace;

namespace Nexus.Core.Chat;

public sealed record ChatRequest(
    Session Session, string Prompt, string NexusMcpUrl,
    ConnectedProvider? Provider, IReadOnlyDictionary<string, string> Environment, IReadOnlyList<McpServer> McpServers, ToolGuard? Guard = null);

// One turn with one agent, headless, in the session's folder. Claude Code runs as itself;
// OpenCode runs as itself or as the harness for an API or local model.
public static class ChatRunner
{
    public static bool UsesClaude(string agent) => agent == "claude";

    public static ProcessStartInfo BuildProcess(ChatRequest r, GuardWatch? watch = null)
    {
        var s = r.Session;
        var claude = UsesClaude(s.Agent);
        var psi = new ProcessStartInfo
        {
            FileName = claude ? "claude" : "opencode",
            WorkingDirectory = s.WorkDir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var (k, v) in r.Environment) psi.Environment[k] = v;
        // OpenCode believes an inherited PWD (NEXUS started from Git Bash) over its real folder.
        psi.Environment["PWD"] = s.WorkDir;
        var a = psi.ArgumentList;
        var resume = s.AgentSessionOwner == s.Agent ? s.AgentSessionId : null;

        if (claude)
        {
            Add("-p", "--output-format", "stream-json", "--verbose", "--include-partial-messages");
            Add("--permission-mode", s.Permission switch
            {
                Permissions.Plan => "plan", Permissions.Edits => "acceptEdits", Permissions.Full => "bypassPermissions", _ => "default",
            });
            if (s.Model is { Length: > 0 }) Add("--model", s.Model);
            if (resume is not null) Add("--resume", resume);
            Add("--mcp-config", ClaudeMcp(r).ToJsonString(), "--permission-prompt-tool", "mcp__nexus__approve");
            r.Guard?.AddToClaude(psi, watch);
            psi.Environment["MCP_TOOL_TIMEOUT"] = "86400000"; // the user may take a while to answer
        }
        else
        {
            Add("run", "--format", "json", "--agent", s.Permission == Permissions.Plan ? "plan" : "build");
            var model = r.Provider is { } p ? $"{p.Id}/{s.Model ?? p.Models.FirstOrDefault()}" : s.Model;
            if (model is { Length: > 0 }) Add("--model", model);
            if (resume is not null) Add("--session", resume);
            // Inline config: nothing is written into the user's folder.
            var config = OpenCodeConfig(r);
            r.Guard?.AddToOpenCode(psi, config, watch);
            if (r.Provider is not null) OpenCodeAdapter.UseOwnConfig(psi);
            psi.Environment["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString();
        }
        return psi;

        void Add(params string[] args) { foreach (var x in args) a.Add(x); }
    }

    private static JsonObject ClaudeMcp(ChatRequest r)
    {
        var servers = new JsonObject
        {
            ["nexus"] = new JsonObject
            {
                ["type"] = "http", ["url"] = r.NexusMcpUrl,
                ["headers"] = new JsonObject { ["X-Nexus-Session"] = r.Session.Id },
            },
        };
        foreach (var m in r.McpServers.Where(m => m.Enabled))
        {
            var words = SplitCommand(m.Target);
            servers[m.Name] = m.IsUrl
                ? new JsonObject { ["type"] = "http", ["url"] = m.Target }
                : new JsonObject { ["command"] = words[0], ["args"] = new JsonArray(words.Skip(1).Select(w => (JsonNode)w).ToArray()) };
        }
        return new JsonObject { ["mcpServers"] = servers };
    }

    private static JsonObject OpenCodeConfig(ChatRequest r)
    {
        // Headless OpenCode can't ask: whatever is "ask" here is refused and reported as such.
        var (edit, bash) = r.Session.Permission switch
        {
            Permissions.Full => ("allow", "allow"), Permissions.Edits => ("allow", "ask"), _ => ("ask", "ask"),
        };
        var config = new JsonObject { ["permission"] = new JsonObject { ["edit"] = edit, ["bash"] = bash } };
        if (r.Provider is { } p) config["provider"] = new JsonObject { [p.Id] = p.ToOpenCode() };
        var mcp = new JsonObject();
        foreach (var m in r.McpServers.Where(m => m.Enabled))
            mcp[m.Name] = m.IsUrl
                ? new JsonObject { ["type"] = "remote", ["url"] = m.Target, ["enabled"] = true }
                : new JsonObject { ["type"] = "local", ["command"] = new JsonArray(SplitCommand(m.Target).Select(w => (JsonNode)w).ToArray()), ["enabled"] = true };
        if (mcp.Count > 0) config["mcp"] = mcp;
        return config;
    }

    // Splits on spaces, keeping "quoted parts" together.
    public static string[] SplitCommand(string line)
    {
        var words = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        foreach (var c in line.Trim())
        {
            if (c == '"') quoted = !quoted;
            else if (c == ' ' && !quoted) { if (sb.Length > 0) words.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        if (sb.Length > 0) words.Add(sb.ToString());
        return words.Count > 0 ? words.ToArray() : [""];
    }

    // Never throws for an agent problem: it arrives as ChatFailed. Cancelling kills the process.
    public static async Task RunAsync(ChatRequest request, Action<ChatEvent> onEvent, CancellationToken ct)
    {
        using var watch = request.Guard?.Watch(request.Session.Agent, request.Session.Id, request.Session.WorkDir, alone: false);
        var psi = BuildProcess(request, watch);
        using var turn = await OpenCodeStart.TurnAsync(psi.FileName, ct);
        Process process;
        try { process = Process.Start(psi) ?? throw new InvalidOperationException("no process"); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            onEvent(new ChatFailed(!Directory.Exists(psi.WorkingDirectory)
                ? $"The session's folder no longer exists: {psi.WorkingDirectory}"
                : $"'{psi.FileName}' could not be started. Install it under Settings, Coding agents."));
            return;
        }

        using (process)
        {
            ChildProcessTracker.Track(process);
            using var kill = ct.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });
            using var tooFar = watch?.Stopped.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });
            var exited = process.WaitForExitAsync(CancellationToken.None);
            _ = OpenCodeStart.EndWhenUpAsync(turn, ct, watch?.Loaded ?? exited, exited);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var parser = new ChatStreamParser(UsesClaude(request.Session.Agent));
            var failed = false;
            try
            {
                // stdin, not an argument: no length limit and no shell quoting to get wrong.
                await process.StandardInput.WriteAsync(request.Prompt.AsMemory(), ct);
                process.StandardInput.Close();
            }
            catch (IOException) { /* it exited early; the reason is on stderr */ }

            while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                turn.Dispose();
                if (!failed && !UsesClaude(request.Session.Agent) && ToolGuard.StartedUnguarded(watch, line))
                {
                    failed = true;
                    try { process.Kill(entireProcessTree: true); } catch { }
                    onEvent(new ChatFailed(ToolGuard.NotLoaded));
                }
                foreach (var e in parser.Parse(line))
                {
                    failed |= e is ChatFailed;
                    onEvent(e);
                }
            }
            await process.WaitForExitAsync(ct);
            if (watch?.Stopped.IsCancellationRequested == true) onEvent(new ChatFailed(ToolGuard.StoppedText(watch)));
            else if (process.ExitCode != 0 && !failed)
            {
                var text = Parsing.StdoutSanitizer.StripAnsi(await stderr).Trim();
                onEvent(new ChatFailed(text.Length > 0 ? text : $"{psi.FileName} stopped with code {process.ExitCode}."));
            }
        }
    }
}
