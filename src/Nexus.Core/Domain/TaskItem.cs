namespace Nexus.Core.Domain;

public record TaskItem(
    string Id,
    string AgentId,
    TaskStatus Status,
    int ProgressPercent,
    string[] OwnsFiles,
    string[] DependsOn,
    int RetryCount,
    string RunId = "",
    string Role = "builder",   // see Roles
    string? Model = null,      // null = the agent's default
    string Report = "");       // what a role that reports found
