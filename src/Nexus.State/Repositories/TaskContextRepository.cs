using Dapper;
using Microsoft.Data.Sqlite;
using Nexus.Core.Domain;

namespace Nexus.State.Repositories;

public sealed class TaskContextRepository
{
    private readonly SqliteConnection _conn;

    public TaskContextRepository(SqliteConnection conn) => _conn = conn;

    public Task UpsertAsync(TaskContextRecord c) =>
        _conn.ExecuteAsync("""
            INSERT INTO TaskContexts (TaskId, RunId, Instruction, BaselineHash, InterfacePath, TestPath, ProjectRoot, BaseCommitHash)
            VALUES (@TaskId, @RunId, @Instruction, @BaselineHash, @InterfacePath, @TestPath, @ProjectRoot, @BaseCommitHash)
            ON CONFLICT(TaskId) DO UPDATE SET
                RunId = excluded.RunId,
                Instruction = excluded.Instruction,
                BaselineHash = excluded.BaselineHash,
                InterfacePath = excluded.InterfacePath,
                TestPath = excluded.TestPath,
                ProjectRoot = excluded.ProjectRoot,
                BaseCommitHash = excluded.BaseCommitHash
            """, c);

    public async Task<IReadOnlyList<TaskContextRecord>> LoadAllAsync() =>
        (await _conn.QueryAsync<Row>("SELECT * FROM TaskContexts"))
        .Select(r => new TaskContextRecord(r.TaskId, r.RunId, r.Instruction, r.BaselineHash,
            r.InterfacePath, r.TestPath, r.ProjectRoot, r.BaseCommitHash))
        .ToList();

    private sealed class Row
    {
        public string TaskId { get; set; } = "";
        public string RunId { get; set; } = "";
        public string Instruction { get; set; } = "";
        public string? BaselineHash { get; set; }
        public string? InterfacePath { get; set; }
        public string? TestPath { get; set; }
        public string? ProjectRoot { get; set; }
        public string? BaseCommitHash { get; set; }
    }
}
