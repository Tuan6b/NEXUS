using System.Collections.Concurrent;

namespace Nexus.Core.Chat;

public sealed record PermissionRequest(string Id, string SessionId, string Tool, string Detail,
    string Why = ""); // set when the guard asks: what is risky about it

// Carries "may I run this?" from an agent (through the MCP approve tool) to the UI and back.
public sealed class PermissionBroker
{
    private readonly ConcurrentDictionary<string, (PermissionRequest Request, TaskCompletionSource<bool> Answer)> _open = new();

    public event Action<PermissionRequest>? Requested;
    // Set by the app: true when the user already chose "always allow" for this in the project.
    public Func<PermissionRequest, bool> IsAllowed { get; set; } = _ => false;

    public async Task<bool> AskAsync(string sessionId, string tool, string detail, CancellationToken ct, string why = "")
    {
        var request = new PermissionRequest(Guid.NewGuid().ToString("N"), sessionId, tool, detail, why);
        if (IsAllowed(request)) return true;
        if (Requested is null) return false; // nobody to ask: refuse
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _open[request.Id] = (request, answer);
        using var cancel = ct.Register(() => answer.TrySetResult(false));
        Requested.Invoke(request);
        try { return await answer.Task; }
        finally { _open.TryRemove(request.Id, out _); }
    }

    public void Answer(string requestId, bool allow)
    {
        if (_open.TryGetValue(requestId, out var x)) x.Answer.TrySetResult(allow);
    }

    // The session was stopped: whatever it still asks for is refused.
    public void RefuseAll(string sessionId)
    {
        foreach (var x in _open.Values.Where(x => x.Request.SessionId == sessionId)) x.Answer.TrySetResult(false);
    }
}
