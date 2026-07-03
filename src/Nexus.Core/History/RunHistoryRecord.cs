namespace Nexus.Core.History;

public sealed record RunHistoryRecord(
    string RunId,
    string Instruction,
    string[] Modules,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    string? BaseCommitHash,
    IReadOnlyDictionary<string, string> TaskStatuses);
