using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexus.Core.History;

public static class RunHistoryExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static async Task WriteAsync(string nexusDir, RunHistoryRecord record, CancellationToken ct)
    {
        var historyDir = Path.Combine(nexusDir, "history");
        Directory.CreateDirectory(historyDir);

        var idSlice = record.RunId[..Math.Min(8, record.RunId.Length)];
        var fileName = $"run-{record.StartedAt:yyyyMMdd-HHmmss}-{idSlice}.json";
        var filePath = Path.Combine(historyDir, fileName);

        var payload = new RunHistoryJson(
            record.RunId,
            record.Instruction,
            record.Modules,
            record.StartedAt,
            record.CompletedAt,
            record.BaseCommitHash,
            record.TaskStatuses.ToDictionary(kv => kv.Key, kv => kv.Value));

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        await File.WriteAllTextAsync(filePath, json, System.Text.Encoding.UTF8, ct);
    }

    private sealed record RunHistoryJson(
        [property: JsonPropertyName("run_id")] string RunId,
        [property: JsonPropertyName("instruction")] string Instruction,
        [property: JsonPropertyName("modules")] string[] Modules,
        [property: JsonPropertyName("started_at")] DateTimeOffset StartedAt,
        [property: JsonPropertyName("completed_at")] DateTimeOffset CompletedAt,
        [property: JsonPropertyName("base_commit_hash")] string? BaseCommitHash,
        [property: JsonPropertyName("task_statuses")] Dictionary<string, string> TaskStatuses);
}
