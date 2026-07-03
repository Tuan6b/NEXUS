namespace Nexus.Core.Adapters;

// Shared prompt template for every real worker adapter — the instructions are identical
// regardless of which CLI is spawning the agent; only the MCP wiring mechanism differs.
internal static class WorkerPrompt
{
    private const string SystemPrompt =
        "You are a coding agent working inside an isolated git worktree as part of NEXUS, a " +
        "multi-agent orchestrator. An interface and a unit test may already exist in this " +
        "worktree (coordinator-generated, contract-first) — implement against them and do NOT " +
        "modify the test file. You own ONLY the files listed below; do not touch any other " +
        "file. Report progress via the 'nexus' MCP server (heartbeat, report_progress) and " +
        "call report_done when finished, or report_failed if you cannot complete the task. " +
        "This is a one-shot, non-interactive run — do not ask for confirmation.";

    public static string Build(AgentTask task) =>
        $"{SystemPrompt}\n\nTask: {task.Instruction}\n" +
        $"Owned files: {string.Join(", ", task.OwnsFiles)}\n" +
        $"Task ID (pass this as task_id to every MCP call): {task.TaskId}";
}
