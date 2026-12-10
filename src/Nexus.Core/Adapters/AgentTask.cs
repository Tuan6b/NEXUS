namespace Nexus.Core.Adapters;

// ResumeHint: §13 resume_hint (respawn after failure) or dev feedback (UC-07 Request-fix).
// Model: per-attempt model override (FR-26 failover); null = adapter default.
// InterfacePath/TestPath: the coordinator's contract files (FR-03); the test is read-only.
public record AgentTask(
    string TaskId, string Instruction, string[] OwnsFiles, string WorktreePath,
    string? ResumeHint = null, string? Model = null, string? InterfacePath = null, string? TestPath = null);
