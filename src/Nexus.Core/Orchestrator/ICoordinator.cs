namespace Nexus.Core.Orchestrator;

// Roles: who is needed besides the builders; null = the coordinator didn't say, so everyone who is on.
// Without subtasks it either answered by itself, or wants the reports of Roles before it plans.
// Remember: what later requests in this project should know.
public sealed record TeamPlan(IReadOnlyList<SubTask> SubTasks, string[]? Roles = null, string Answer = "", string[]? Remember = null);

public interface ICoordinator
{
    Task<TeamPlan> DecomposeAsync(string instruction, CancellationToken ct);

    // FR-03: generate a Java interface + JUnit 5 test for the given module. null = this project gets none.
    // Written into the module's worktree before the worker agent is spawned.
    Task<ContractGenerationResult?> GenerateContractAsync(SubTask subTask, CancellationToken ct);
}
