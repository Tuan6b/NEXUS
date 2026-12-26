namespace Nexus.Core.Domain;

public enum TaskStatus
{
    Pending,
    Running,
    Done,
    Failed,
    Orphaned,
    Escalated,
    Merged,     // UC-07 approved and copied into the project repo
    Rejected    // UC-07 rejected by the developer, worktree discarded
}
