using System.Globalization;
using Dapper;
using Microsoft.Data.Sqlite;
using Nexus.Core.Guard;

namespace Nexus.State.Repositories;

public sealed class GuardRepository(SqliteConnection conn)
{
    public Task SaveAsync(GuardNotice n) => conn.ExecuteAsync(
        "INSERT INTO GuardLog (At, Owner, Agent, Tool, Detail, Reason, Outcome) VALUES (@At, @Owner, @Agent, @Tool, @Detail, @Reason, @Outcome)",
        new { At = n.At.ToString("O"), n.Owner, n.Agent, n.Tool, n.Detail, n.Reason, n.Outcome });

    public async Task<IReadOnlyList<GuardNotice>> LatestAsync(int count) =>
        (await conn.QueryAsync<(string At, string Owner, string Agent, string Tool, string Detail, string Reason, string Outcome)>(
            "SELECT At, Owner, Agent, Tool, Detail, Reason, Outcome FROM GuardLog ORDER BY rowid DESC LIMIT @count", new { count }))
        .Select(r => new GuardNotice(DateTimeOffset.Parse(r.At, CultureInfo.InvariantCulture), r.Owner, r.Agent, r.Tool, r.Detail, r.Reason, r.Outcome)).ToList();

    // The session an owner belongs to: itself, or the one whose run the task is part of.
    public Task<string?> SessionOfAsync(string owner) => conn.QueryFirstOrDefaultAsync<string?>("""
        SELECT Id FROM Sessions WHERE Id = @owner
        UNION ALL
        SELECT m.SessionId FROM Tasks t JOIN Messages m ON m.Role = 'run' AND m.Text = t.RunId WHERE t.Id = @owner LIMIT 1
        """, new { owner });
}
