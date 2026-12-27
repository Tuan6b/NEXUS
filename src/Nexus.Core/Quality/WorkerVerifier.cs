using System.Text.RegularExpressions;
using Nexus.Core.Adapters;
using Nexus.Core.Git;

namespace Nexus.Core.Quality;

// What report_done decides (UC-05), in order: test tampering (FR-21) → scope (FR-12) →
// compile + test (FR-19/20). Lives in Core so it is testable without the MCP host.
public static class WorkerVerifier
{
    public static async Task<AgentRunResult> VerifyAsync(
        TaskExecutionContext context, string? diffPath, QualityGate gate, CancellationToken ct)
    {
        var id = context.TaskId;
        var changed = await WorktreeScopeGuard.GetAgentFilesAsync(context.WorktreePath, context.BaselineHash, ct);

        // The coordinator's test is the spec — an agent that edits it to go green is rejected
        // outright. Checked explicitly because the test may sit inside owns_files.
        var tampered = changed.Where(f => context.ProtectedFiles?.Contains(f) == true).ToList();
        if (tampered.Count > 0)
            return new AgentRunResult(id, false, null, "",
                $"modified coordinator-generated test file(s): {string.Join(", ", tampered)}", FailureKind.TestTampered);

        var limit = context.ScopeLimit ?? [];
        var violations = changed.Where(f => !context.OwnsFiles.Any(p => GlobMatch.Matches(p, f))
                                            || (limit.Count > 0 && !limit.Any(p => GlobMatch.Matches(p, f)))).ToList();
        if (violations.Count > 0)
            return new AgentRunResult(id, false, null, "",
                $"scope violation — touched files outside owns_files: {string.Join(", ", violations)}", FailureKind.ScopeViolation);

        // Don't trust the agent's word: compile + test must both be green.
        var maven = QualityGate.IsMaven(context.WorktreePath);
        var result = maven ? await gate.RunAsync(context.WorktreePath, ct) : await QualityGate.RunCommandsAsync(context.WorktreePath, context.Environment, ct);
        // What the commands left behind is not the agent's work and must not count as such next time.
        if (!maven && result.Ran)
            await WorktreeScopeGuard.RestoreAsync(context.WorktreePath, context.BaselineHash,
                (await WorktreeScopeGuard.GetChangedFilesAsync(context.WorktreePath, context.BaselineHash, ct)).Except(changed).ToList(), ct);
        if (result.Ran) await WorktreeScopeGuard.NoteLeftBehindAsync(context.WorktreePath, ct);
        if (!result.Ran && changed.Count == 0 && context.Role == Domain.Roles.Builder)
            result = new(false, "report_done was called, but no file was created or changed.");
        return new AgentRunResult(id, result.Passed, diffPath, result.Log, result.Passed ? null : result.Log,
            result.Passed ? FailureKind.None : FailureKind.QualityGate);
    }

    // FR-26. reason: what the agent passed to report_failed (WorkerPrompt asks for "QUOTA").
    // text: free-form log/stderr — matched only on unambiguous phrases, never a bare "429"
    // (that could be a line number), so a normal failure isn't mistaken for a quota hit and
    // escalated without retry.
    public static bool IsQuota(string reason, string text) =>
        reason.Contains("quota", StringComparison.OrdinalIgnoreCase)
        || reason.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
        || reason.Trim() == "429"
        || QuotaPhrase.IsMatch(text);

    private static readonly Regex QuotaPhrase = new(
        @"rate[ _-]?limit(ed)?\b|usage limit|hit your (\w+ )?limit|quota (exceeded|exhausted)|too many requests|\b429 too many",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
