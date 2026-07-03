using Dapper;
using Microsoft.Data.Sqlite;

namespace Nexus.State.Repositories;

public sealed record RunMeta(
    string RunId,
    string Instruction,
    string[] Modules,
    DateTimeOffset StartedAt,
    string? BaseCommitHash,
    DateTimeOffset? CompletedAt);

public sealed class RunMetaRepository
{
    private readonly SqliteConnection _conn;

    public RunMetaRepository(SqliteConnection conn) => _conn = conn;

    public async Task InsertAsync(RunMeta meta)
    {
        await _conn.ExecuteAsync("""
            INSERT OR IGNORE INTO RunMeta (RunId, Instruction, Modules, StartedAt, BaseCommitHash)
            VALUES (@RunId, @Instruction, @Modules, @StartedAt, @BaseCommitHash)
            """,
            new
            {
                meta.RunId,
                meta.Instruction,
                Modules = string.Join("|", meta.Modules),
                StartedAt = meta.StartedAt.ToString("O"),
                meta.BaseCommitHash
            });
    }

    public async Task SetCompletedAsync(string runId, DateTimeOffset completedAt)
    {
        await _conn.ExecuteAsync(
            "UPDATE RunMeta SET CompletedAt = @CompletedAt WHERE RunId = @RunId",
            new { RunId = runId, CompletedAt = completedAt.ToString("O") });
    }

    public async Task<RunMeta?> GetByIdAsync(string runId)
    {
        var row = await _conn.QueryFirstOrDefaultAsync<RunMetaRow>(
            "SELECT * FROM RunMeta WHERE RunId = @RunId", new { RunId = runId });
        return row is null ? null : MapRow(row);
    }

    private static RunMeta MapRow(RunMetaRow r) => new(
        r.RunId,
        r.Instruction,
        r.Modules.Length > 0 ? r.Modules.Split('|') : Array.Empty<string>(),
        DateTimeOffset.Parse(r.StartedAt),
        r.BaseCommitHash,
        r.CompletedAt is not null ? DateTimeOffset.Parse(r.CompletedAt) : null);

    private sealed class RunMetaRow
    {
        public string RunId { get; set; } = "";
        public string Instruction { get; set; } = "";
        public string Modules { get; set; } = "";
        public string StartedAt { get; set; } = "";
        public string? BaseCommitHash { get; set; }
        public string? CompletedAt { get; set; }
    }
}
