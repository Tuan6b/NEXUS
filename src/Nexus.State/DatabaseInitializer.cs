using Microsoft.Data.Sqlite;

namespace Nexus.State;

public static class DatabaseInitializer
{
    public static string GetDbPath()
    {
        // NEXUS_HOME: keep state somewhere other than next to the executable.
        var basePath = Environment.GetEnvironmentVariable("NEXUS_HOME") is { Length: > 0 } home ? home : AppContext.BaseDirectory;
        var nexusDir = Path.Combine(basePath, ".nexus");
        Directory.CreateDirectory(nexusDir);
        return Path.Combine(nexusDir, "state.db");
    }

    public static SqliteConnection CreateConnection(string dbPath)
    {
        var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var wal = conn.CreateCommand();
        wal.CommandText = "PRAGMA journal_mode=WAL;";
        wal.ExecuteNonQuery();
        return conn;
    }

    public static void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Tasks (
                Id TEXT PRIMARY KEY,
                AgentId TEXT NOT NULL,
                Status TEXT NOT NULL,
                ProgressPercent INTEGER NOT NULL DEFAULT 0,
                OwnsFiles TEXT NOT NULL DEFAULT '',
                DependsOn TEXT NOT NULL DEFAULT '',
                RetryCount INTEGER NOT NULL DEFAULT 0,
                RunId TEXT NOT NULL DEFAULT ''
            );

            CREATE TABLE IF NOT EXISTS Agents (
                Id TEXT PRIMARY KEY,
                AdapterType TEXT NOT NULL,
                Source TEXT NOT NULL,
                Live TEXT NOT NULL,
                LastSeen TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Contracts (
                Module TEXT NOT NULL,
                Method TEXT NOT NULL,
                Signature TEXT NOT NULL,
                Status TEXT NOT NULL DEFAULT 'Stub',
                PRIMARY KEY (Module, Method)
            );

            CREATE TABLE IF NOT EXISTS TaskContexts (
                TaskId TEXT PRIMARY KEY,
                RunId TEXT NOT NULL,
                Instruction TEXT NOT NULL,
                BaselineHash TEXT,
                InterfacePath TEXT,
                TestPath TEXT,
                ProjectRoot TEXT,
                BaseCommitHash TEXT
            );

            CREATE TABLE IF NOT EXISTS RunMeta (
                RunId TEXT PRIMARY KEY,
                Instruction TEXT NOT NULL,
                Modules TEXT NOT NULL DEFAULT '',
                StartedAt TEXT NOT NULL,
                BaseCommitHash TEXT,
                CompletedAt TEXT
            );

            CREATE TABLE IF NOT EXISTS Projects (Path TEXT PRIMARY KEY, Name TEXT NOT NULL, AddedAt TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Sessions (Id TEXT PRIMARY KEY, UpdatedAt TEXT NOT NULL, Json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS Messages (
                Id TEXT PRIMARY KEY,
                SessionId TEXT NOT NULL,
                Role TEXT NOT NULL,
                Author TEXT NOT NULL,
                Text TEXT NOT NULL,
                At TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS GuardLog (
                At TEXT NOT NULL, Owner TEXT NOT NULL, Agent TEXT NOT NULL, Tool TEXT NOT NULL,
                Detail TEXT NOT NULL, Reason TEXT NOT NULL, Outcome TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS MessagesBySession ON Messages (SessionId, At);
            """;
        cmd.ExecuteNonQuery();

        // Idempotent column additions for existing databases.
        TryAddColumn(conn, "Tasks", "RunId", "TEXT NOT NULL DEFAULT ''");
        TryAddColumn(conn, "Tasks", "Role", "TEXT NOT NULL DEFAULT 'builder'");
        TryAddColumn(conn, "Tasks", "Model", "TEXT");
        TryAddColumn(conn, "Tasks", "Report", "TEXT NOT NULL DEFAULT ''");
    }

    private static void TryAddColumn(SqliteConnection conn, string table, string column, string definition)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
            cmd.ExecuteNonQuery();
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // Column already exists — ignore.
        }
    }
}
