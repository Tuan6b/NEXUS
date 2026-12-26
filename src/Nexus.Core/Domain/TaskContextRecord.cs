namespace Nexus.Core.Domain;

// What the orchestrator needs to respawn a task after NEXUS restarts (FR-45 / NFR-R2):
// the per-task instruction, the worktree baseline, the coordinator's contract files and the
// run's project + dev-edit-guard base. Persisted alongside the task row.
public sealed record TaskContextRecord(
    string TaskId,
    string RunId,
    string Instruction,
    string? BaselineHash,
    string? InterfacePath,
    string? TestPath,
    string? ProjectRoot,
    string? BaseCommitHash);
