using Nexus.Core.Domain;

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
        "call report_done when finished, with a short summary of what you made, or report_failed if you cannot complete the task " +
        "(use reason \"QUOTA\" if you hit a usage or rate limit). " +
        "This is a one-shot, non-interactive run — do not ask for confirmation.";

    private const string Guarded =
        "NEXUS checks every tool call before it runs. If one is refused, do not try to get around it. " +
        "If NEXUS answers that the task is closed for you, it is done or another model has it: stop at once.\n";

    public static string Build(AgentTask task)
    {
        var role = Roles.Get(task.Role);
        var prompt = role.Id == Roles.Builder ? BuilderPrompt(task) : RolePrompt(role, task);
        return task.ResumeHint is { Length: > 0 }
            ? $"{prompt}\n\nA previous attempt at this task did not pass. Continue from the work " +
              $"already in the worktree and fix what is described here:\n{task.ResumeHint}"
            : prompt;
    }

    private static string BuilderPrompt(AgentTask task) =>
        $"{SystemPrompt}\n{Guarded}\nTask: {task.Instruction}\n" +
        $"Owned files: {string.Join(", ", task.OwnsFiles)}\n" +
        (task.InterfacePath is null ? "" : $"Interface to implement: {task.InterfacePath}\n") +
        (task.TestPath is null ? "" :
            "Coordinator test (READ-ONLY even if it matches your owned files — editing it rejects " +
            $"the task; make it pass by changing your code): {task.TestPath}\n") +
        (task.Context.Length == 0 ? "" : $"\n{task.Context}\n\n") +
        $"Task ID (pass this as task_id to every MCP call): {task.TaskId}";

    private static string RolePrompt(Role role, AgentTask task) =>
        "You are one of several agents that NEXUS runs on one project. This is a one-shot, non-interactive run: do not ask for confirmation.\n" +
        $"{role.Brief}\n{Guarded}\n" +
        $"What the user asked for: {task.Instruction}\n" +
        (role.Reports ? "You may not change any file.\n" : $"You may only create or change: {string.Join(", ", task.OwnsFiles)}\n") +
        (task.Context.Length == 0 ? "" : $"\n{task.Context}\n") +
        "\nReport through the 'nexus' MCP server: call report_progress at least once a minute while you work. " +
        (role.Reports ? "" : "When your tests are written, call report_done. ") +
        (role.Reports ? "When you are finished" : "If the product itself is wrong") +
        ", call report_findings with a short report in Markdown, and problems=true only if something must be fixed" +
        " (name the file, what is wrong and how to fix it). " +
        "If you can't do the job, call report_failed (reason \"QUOTA\" for a usage or rate limit).\n" +
        $"Task ID (pass this as task_id to every MCP call): {task.TaskId}";
}
