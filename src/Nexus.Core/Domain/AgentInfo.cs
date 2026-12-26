namespace Nexus.Core.Domain;

public record AgentInfo(
    string Id,
    string AdapterType,
    AgentSource Source,
    AgentLiveStatus Live,
    DateTimeOffset LastSeen)
{
    // FR-30: one agent instance per task attempt, named after the task it works on.
    public static string ForTask(string taskId) => $"{taskId}-agent";
}
