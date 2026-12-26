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
    Rejected,   // UC-07 rejected by the developer, worktree discarded
    Passed,     // a role that only reports finished, and found nothing wrong
    Flagged     // a check found problems: read its report
}
