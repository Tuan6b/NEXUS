namespace Nexus.Core.Workspace;

public sealed record Project(string Path, string Name, DateTimeOffset AddedAt);

// One conversation. WorkDir is where its agents work: the project folder itself, or a git
// worktree NEXUS made for the session (then Branch is set). A Task-mode run uses WorkDir as
// its project root, so approved subtasks land on the session's branch, not on the user's.
public sealed record Session
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string ProjectPath { get; init; } = "";
    public string Title { get; init; } = "";
    public string Agent { get; init; } = "claude";      // claude | opencode | api:<provider id>
    public string? Model { get; init; }                 // null = the agent's default
    public string Permission { get; init; } = Permissions.Ask;
    public string WorkDir { get; init; } = "";
    public string? Branch { get; init; }
    public string? BaseRef { get; init; }               // what "Changes" compares against
    public string? Environment { get; init; }
    public string? AgentSessionId { get; init; }        // the CLI's own id, to resume the conversation
    public string? AgentSessionOwner { get; init; }     // which agent that id belongs to
    public int ContextTokens { get; init; }
    public bool Archived { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
}

// Role: user | assistant | tool | note | error | run (Text = run id; the view shows its subtasks)
public sealed record ChatMessage(
    string Id, string SessionId, string Role, string Author, string Text, DateTimeOffset At)
{
    // Author of an error that a button can fix: "needs-git\t<what the button says>".
    public const string NeedsGit = "needs-git";

    public static ChatMessage New(string sessionId, string role, string author, string text) =>
        new(Guid.NewGuid().ToString("N"), sessionId, role, author, text, DateTimeOffset.UtcNow);
}

public static class Permissions
{
    public const string Ask = "ask", Edits = "edits", Plan = "plan", Full = "full";
    public static readonly string[] All = [Ask, Edits, Plan, Full];
    // Full access runs unsandboxed and unasked, so it is chosen per session, never by default.
    public static readonly string[] Defaults = [Ask, Edits, Plan];
}

// "claude", "opencode", or "api:<provider>": an API or local model, driven through OpenCode.
public static class AgentRef
{
    public const string ApiPrefix = "api:";
    public static string? ProviderOf(string agent) =>
        agent.StartsWith(ApiPrefix, StringComparison.Ordinal) ? agent[ApiPrefix.Length..] : null;
}

// What a new worktree needs before an agent can work in it, and the commands a session offers.
public sealed record WorkEnvironment
{
    public string Name { get; init; } = "";
    public string Setup { get; init; } = "";
    public string[] CopyFiles { get; init; } = [];
    public Dictionary<string, string> Variables { get; init; } = new();
    public string Test { get; init; } = "";
    public string Build { get; init; } = "";
    public string Run { get; init; } = "";
}

public sealed record McpServer
{
    public string Name { get; init; } = "";
    public string Target { get; init; } = ""; // http(s) URL, or a command line
    public bool Enabled { get; init; } = true;
    public bool IsUrl => Target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                      || Target.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}
