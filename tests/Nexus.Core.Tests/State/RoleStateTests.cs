using Dapper;
using Microsoft.Data.Sqlite;
using Nexus.Core.Domain;
using Nexus.State;
using Nexus.State.Repositories;
using TaskStatus = Nexus.Core.Domain.TaskStatus;

namespace Nexus.Core.Tests.State;

public sealed class RoleStateTests
{
    [Fact]
    public async Task Role_model_report_and_guard_log_are_kept_and_an_old_database_gets_them()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        DatabaseInitializer.EnsureSchema(db);
        foreach (var c in new[] { "Role", "Model", "Report" }) db.Execute($"ALTER TABLE Tasks DROP COLUMN {c}"); // as it was before roles
        DatabaseInitializer.EnsureSchema(db);

        var repo = new TaskRepository(db);
        await repo.UpsertAsync(new TaskItem("lawyer", "claude", TaskStatus.Flagged, 0, [], ["a"], 0, "run1", Roles.Lawyer, "opus", "GPL in pom.xml"));
        await repo.UpsertAsync(new TaskItem("a", "claude-cli-worker", TaskStatus.Done, 0, [], [], 0, "run1"));
        var back = (await repo.LoadAllAsync()).ToDictionary(t => t.Id);
        Assert.Equal((Roles.Lawyer, "opus", "GPL in pom.xml", TaskStatus.Flagged), (back["lawyer"].Role, back["lawyer"].Model, back["lawyer"].Report, back["lawyer"].Status));
        Assert.Equal(("claude", Roles.Builder), (back["a"].AgentId, back["a"].Role));

        var guard = new GuardRepository(db);
        await guard.SaveAsync(new(DateTimeOffset.UtcNow, "lawyer", "claude", "Bash", "rm -rf ~", "deletes", "blocked"));
        await guard.SaveAsync(new(DateTimeOffset.UtcNow, "s1", "claude", "Bash", "git push", "sends", "allowed"));
        Assert.Equal(["allowed", "blocked"], (await guard.LatestAsync(5)).Select(n => n.Outcome));
        await new WorkspaceRepository(db).SaveMessageAsync(Nexus.Core.Workspace.ChatMessage.New("s9", "run", "", "run1"));
        Assert.Equal("s9", await guard.SessionOfAsync("lawyer"));
        Assert.Null(await guard.SessionOfAsync("nobody"));
    }
}
