namespace Nexus.Core.Adapters;

// Why an attempt failed — drives the UC-06 decision (retry / failover / fail outright)
// without parsing error strings.
public enum FailureKind
{
    None,
    QualityGate,          // UC-05 E1/E2: compile or test red → retry with the log
    ScopeViolation,       // UC-02 E2 / FR-12: touched files outside owns_files → FAILED, no retry
    TestTampered,         // UC-05 E3 / FR-21: modified the coordinator's test → FAILED, no retry
    AgentReported,        // report_failed (generic) → retry
    Quota,                // report_failed reason=QUOTA / 429 → FR-26 failover to fallback model
    Orphaned,             // heartbeat lost >90s (FR-23) → retry
    NoReport,             // process exited / crashed without report_done → retry
    Guard,                // the guard stopped it after repeated dangerous actions → FAILED, no retry
}

public record AgentRunResult(
    string TaskId, bool Success, string? DiffPath, string RawStdout, string? Error,
    FailureKind Kind = FailureKind.None, string Report = "", bool Problems = false)
{
    public bool IsRetryable => Kind is not (FailureKind.ScopeViolation or FailureKind.TestTampered or FailureKind.Guard);
}
