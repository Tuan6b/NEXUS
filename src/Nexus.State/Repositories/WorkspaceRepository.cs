using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Nexus.Core.Workspace;

namespace Nexus.State.Repositories;

// Projects, sessions and messages. A session is stored as JSON beside the columns it is
// looked up by, so a new field needs no migration.
public sealed class WorkspaceRepository(SqliteConnection conn)
{
    public Task SaveProjectAsync(Project p) => conn.ExecuteAsync(
        "INSERT INTO Projects (Path, Name, AddedAt) VALUES (@Path, @Name, @At) ON CONFLICT(Path) DO UPDATE SET Name = @Name",
        new { p.Path, p.Name, At = Iso(p.AddedAt) });

    // Only forgets the project. Its sessions and messages stay for when it is opened again.
    public Task RemoveProjectAsync(string path) => conn.ExecuteAsync("DELETE FROM Projects WHERE Path = @path", new { path });

    public async Task<IReadOnlyList<Project>> LoadProjectsAsync() =>
        (await conn.QueryAsync<(string Path, string Name, string At)>("SELECT Path, Name, AddedAt FROM Projects ORDER BY AddedAt"))
        .Select(r => new Project(r.Path, r.Name, Date(r.At))).ToList();

    public Task SaveSessionAsync(Session s) => conn.ExecuteAsync(
        "INSERT INTO Sessions (Id, UpdatedAt, Json) VALUES (@Id, @At, @Json) ON CONFLICT(Id) DO UPDATE SET UpdatedAt = @At, Json = @Json",
        new { s.Id, At = Iso(s.UpdatedAt), Json = JsonSerializer.Serialize(s) });

    public async Task<IReadOnlyList<Session>> LoadSessionsAsync() =>
        (await conn.QueryAsync<string>("SELECT Json FROM Sessions ORDER BY UpdatedAt DESC"))
        .Select(j => JsonSerializer.Deserialize<Session>(j)!).ToList();

    public Task SaveMessageAsync(ChatMessage m) => conn.ExecuteAsync(
        "INSERT INTO Messages (Id, SessionId, Role, Author, Text, At) VALUES (@Id, @SessionId, @Role, @Author, @Text, @At) " +
        "ON CONFLICT(Id) DO UPDATE SET Role = @Role, Author = @Author, Text = @Text",
        new { m.Id, m.SessionId, m.Role, m.Author, m.Text, At = Iso(m.At) });

    public async Task<IReadOnlyList<ChatMessage>> LoadMessagesAsync(string sessionId) =>
        (await conn.QueryAsync<(string Id, string SessionId, string Role, string Author, string Text, string At)>(
            "SELECT Id, SessionId, Role, Author, Text, At FROM Messages WHERE SessionId = @sessionId ORDER BY At, rowid", new { sessionId }))
        .Select(r => new ChatMessage(r.Id, r.SessionId, r.Role, r.Author, r.Text, Date(r.At))).ToList();

    private static string Iso(DateTimeOffset d) => d.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static DateTimeOffset Date(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture);
}
