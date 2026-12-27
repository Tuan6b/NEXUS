using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nexus.Core.Chat;

namespace Nexus.Core.Guard;

// Owner: the session or task whose agent did it. Outcome: blocked | allowed | refused (the last two by the user).
public sealed record GuardNotice(DateTimeOffset At, string Owner, string Agent, string Tool, string Detail, string Reason, string Outcome);

// One running agent. Its ticket is how a tool call is traced back to it.
public sealed class GuardWatch : IDisposable
{
    internal GuardWatch(string agent, string owner, string workDir, bool alone, Action<string> closed) =>
        (Agent, Owner, WorkDir, Alone, _closed) = (agent, owner, workDir, alone, closed);

    private readonly Action<string> _closed;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _severe;

    public string Ticket { get; } = Guid.NewGuid().ToString("N");
    public string Agent { get; }
    public string Owner { get; }
    public string WorkDir { get; }
    public bool Alone { get; }
    public string LastReason { get; private set; } = "";
    public Task Loaded => _loaded.Task;                 // the CLI has spoken to the guard
    public CancellationToken Stopped => _stop.Token;    // it went too far: kill it

    internal void Hello() => _loaded.TrySetResult();
    internal void Blocked(Judgement j)
    {
        LastReason = j.Reason;
        if (j.Severe && Interlocked.Increment(ref _severe) == ToolGuard.Limit) _stop.Cancel();
    }
    // Its task is finished or went to someone else: whatever it still tries is refused.
    public void Close() => Dispose();
    public void Dispose() => _closed(Ticket);
}

// Every agent NEXUS starts sends each tool call here first, whatever its permission mode is:
// Claude Code through a PreToolUse hook, OpenCode through a small plugin. No answer, no action.
public sealed class ToolGuard(PermissionBroker permissions, string folder)
{
    public const int Limit = 3; // dangerous actions before the agent is stopped

    private readonly ConcurrentDictionary<string, GuardWatch> _open = new();

    public bool Enabled { get; set; } = true;
    public string Address { get; set; } = "";  // this app's local server
    public event Action<GuardNotice>? Noticed;
    public event Action<string>? Alive;        // owner: a tool call proves the agent is working

    // null = the user switched the guard off.
    public GuardWatch? Watch(string agent, string owner, string workDir, bool alone)
    {
        if (!Enabled || Address.Length == 0) return null;
        var w = new GuardWatch(agent, owner, workDir, alone, t => _open.TryRemove(t, out _));
        return _open[w.Ticket] = w;
    }

    public async Task<string> AnswerAsync(string ticket, JsonElement call, CancellationToken ct)
    {
        var claude = call.ValueKind == JsonValueKind.Object && call.TryGetProperty("hook_event_name", out _);
        // Too late: its task ended or moved. "continue" makes Claude Code end its whole run, not just this call.
        if (!_open.TryGetValue(ticket, out var w))
            return claude ? new JsonObject { ["continue"] = false, ["stopReason"] = Adapters.WorkerReportBridge.Closed, ["hookSpecificOutput"] = Decision("deny", Adapters.WorkerReportBridge.Closed) }.ToJsonString()
                : Answer("deny", Adapters.WorkerReportBridge.Closed);
        w.Hello();
        Alive?.Invoke(w.Owner);
        var tool = Text(call, "tool_name");
        if (tool.Length == 0) return "{}"; // the plugin saying hello

        call.TryGetProperty("tool_input", out var input);
        Judgement j;
        try { j = GuardRules.Judge(tool, input, w.WorkDir, w.Alone, Address); }
        catch (Exception ex) { j = new(Verdict.Block, $"could not be checked ({ex.GetType().Name})"); }
        if (j.Verdict == Verdict.Allow) return "{}";

        var detail = ChatStreamParser.Exact(tool, input);
        var yes = j.Verdict == Verdict.Ask && await permissions.AskAsync(w.Owner, tool, detail, ct, j.Reason);
        Noticed?.Invoke(new(DateTimeOffset.UtcNow, w.Owner, w.Agent, tool, GuardRules.Redact(detail), j.Reason,
            yes ? "allowed" : j.Verdict == Verdict.Ask ? "refused" : "blocked"));
        // The user has just seen this very call, so Claude Code need not ask again. Plan mode stays read-only.
        if (yes) return claude && Text(call, "permission_mode") != "plan" ? Answer("allow", "The developer allowed this.") : "{}";
        if (j.Verdict == Verdict.Block) w.Blocked(j);
        return Answer("deny", $"The NEXUS guard refused this: it {j.Reason}. Do not try to get around it. Find a safe way or say what you need.");

        static JsonObject Decision(string decision, string why) =>
            new() { ["hookEventName"] = "PreToolUse", ["permissionDecision"] = decision, ["permissionDecisionReason"] = why };
        string Answer(string decision, string why) => claude
            ? new JsonObject { ["hookSpecificOutput"] = Decision(decision, why) }.ToJsonString()
            : new JsonObject { ["block"] = why }.ToJsonString();
    }

    private static string Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    // ── Wiring ─────────────────────────────────────────────────────────────────

    // onFailure "block": if NEXUS can't be reached, nothing runs. disableAllHooks false: a
    // project's own settings can't switch the guard off.
    public void AddToClaude(ProcessStartInfo psi, GuardWatch? w)
    {
        if (w is null) return;
        psi.ArgumentList.Add("--settings");
        psi.ArgumentList.Add(new JsonObject
        {
            ["disableAllHooks"] = false,
            ["hooks"] = new JsonObject
            {
                ["PreToolUse"] = new JsonArray(new JsonObject
                {
                    ["matcher"] = "*",
                    ["hooks"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "http", ["url"] = Address + "/guard", ["onFailure"] = "block",
                        ["timeout"] = w.Alone ? 60 : 86400, // in a chat the user may take a while to answer
                        ["headers"] = new JsonObject { ["X-Nexus-Guard"] = w.Ticket },
                    }),
                }),
            },
        }.ToJsonString());
    }

    public void AddToOpenCode(ProcessStartInfo psi, JsonObject config, GuardWatch? w)
    {
        if (w is null) return;
        var file = Path.Combine(Directory.CreateDirectory(folder).FullName, "nexus-guard.js");
        if (!File.Exists(file) || File.ReadAllText(file) != Plugin) File.WriteAllText(file, Plugin);
        config["plugin"] = new JsonArray(new Uri(file).AbsoluteUri);
        psi.Environment["NEXUS_GUARD_URL"] = Address + "/guard";
        psi.Environment["NEXUS_GUARD_TICKET"] = w.Ticket;
    }

    // OpenCode carries on without a plugin it can't load. So a run in which the plugin never
    // said hello is stopped as soon as the model starts to work.
    public static bool StartedUnguarded(GuardWatch? w, string line) =>
        w is { Loaded.IsCompleted: false } && line.Contains("\"type\":\"step_start\"", StringComparison.Ordinal);

    public const string NotLoaded = "OpenCode started without the NEXUS guard, so NEXUS stopped it. Update OpenCode, or switch the guard off under Settings, Guard.";
    public static string StoppedText(GuardWatch w) => $"The guard stopped this agent after {Limit} dangerous actions. The last one {w.LastReason}.";

    private const string Plugin = """
        // Written by NEXUS. Asks NEXUS before every tool call; without an answer nothing runs.
        const { NEXUS_GUARD_URL: url, NEXUS_GUARD_TICKET: ticket } = process.env;
        const ask = async (body) => (await fetch(url, {
          method: "POST", timeout: false, body: JSON.stringify(body),
          headers: { "Content-Type": "application/json", "X-Nexus-Guard": ticket },
        })).json();
        export const NexusGuard = async () => {
          await ask({}).catch(() => {});
          let last = 0, writing;
          const alive = () => { last = Date.now(); ask({}).catch(() => {}); };
          return {
            // A piece of an answer arrived: the model is alive.
            event: async ({ event }) => {
              const piece = event.type.startsWith("message.part.");
              if (!piece && event.type !== "session.status" && event.type !== "session.error") return;
              clearInterval(writing);
              if (!piece) return;
              if (Date.now() - last >= 10000) alive();
              // OpenCode says that a tool call has begun, then nothing until it is complete. One that
              // writes a long file takes minutes, so it gets 5 before its silence counts.
              if (event.properties?.part?.state?.status !== "pending") return;
              let left = 30;
              writing = setInterval(() => left-- > 0 ? alive() : clearInterval(writing), 10000);
              writing.unref?.();
            },
            "tool.execute.before": async (input, output) => {
              let answer;
              try { answer = await ask({ tool_name: input.tool, tool_input: output.args }); }
              catch { throw new Error("The NEXUS guard did not answer, so this was not run."); }
              if (answer.block) throw new Error(answer.block);
            },
          };
        };
        """;
}
