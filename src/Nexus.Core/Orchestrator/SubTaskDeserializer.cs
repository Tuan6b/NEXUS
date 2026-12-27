using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Nexus.Core.Parsing;

namespace Nexus.Core.Orchestrator;

// Parses the JSON emitted by any ICoordinator into a plan.
// Kept separate from ClaudeCoordinator so it can be unit-tested without HTTP.
public static class SubTaskDeserializer
{
    // Strict allowlist: lowercase kebab-case, 1-64 chars.
    // Validated here so the check covers all downstream consumers:
    // worktree paths, git branch names, event payloads, and file writes.
    private static readonly Regex ValidModuleName =
        new(@"^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.Compiled);

    public static TeamPlan Parse(string raw)
    {
        var json = StdoutSanitizer.ExtractJson(raw)
            ?? throw new InvalidOperationException(
                "Cannot parse decomposition: no JSON object found in coordinator output.");

        DecompositionDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize<DecompositionDto>(json);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"Cannot parse decomposition JSON: {ex.Message}", ex);
        }

        var answer = dto?.Answer is { ValueKind: JsonValueKind.String } a ? a.GetString()!.Trim() : "";
        var roles = Texts(dto?.Roles)?.Select(r => r.Trim().ToLowerInvariant()).ToArray();
        if (dto?.Subtasks is null or { Count: 0 } && answer.Length == 0 && roles is null or [])
            throw new InvalidOperationException(
                "Coordinator returned no subtasks — check the model output and retry.");

        var subTasks = (dto!.Subtasks ?? [])
            .Select(s =>
            {
                if (!ValidModuleName.IsMatch(s.Module))
                    throw new InvalidOperationException(
                        $"Coordinator returned invalid module name '{s.Module}'. " +
                        "Module names must be lowercase kebab-case (a-z, 0-9, -, _), 1-64 chars.");
                return new SubTask(
                    s.Module,
                    s.Instruction,
                    s.OwnsFiles?.ToArray() ?? Array.Empty<string>(),
                    s.DependsOn?.ToArray() ?? Array.Empty<string>(),
                    s.Worker.ValueKind is JsonValueKind.String or JsonValueKind.Number ? s.Worker.ToString() : null,
                    s.Interface.ValueKind switch { JsonValueKind.Undefined or JsonValueKind.Null => "", JsonValueKind.String => s.Interface.GetString()!, _ => s.Interface.GetRawText() },
                    s.Continues is { ValueKind: JsonValueKind.String } c && c.GetString() is { Length: > 0 } id ? id : null);
            })
            .ToList();
        return new TeamPlan(subTasks, roles, subTasks.Count == 0 ? answer : "", Texts(dto.Remember));
    }

    // A list of texts, or one text; models mix them up. null = not there.
    private static string[]? Texts(JsonElement? e) => e switch
    {
        { ValueKind: JsonValueKind.Array } list => list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray(),
        { ValueKind: JsonValueKind.String } one => [one.GetString()!],
        _ => null,
    };

    private sealed class DecompositionDto
    {
        [JsonPropertyName("subtasks")]
        public List<SubTaskDto>? Subtasks { get; set; }

        [JsonPropertyName("roles")]
        public JsonElement? Roles { get; set; }

        [JsonPropertyName("answer")]
        public JsonElement? Answer { get; set; }

        [JsonPropertyName("remember")]
        public JsonElement? Remember { get; set; }
    }

    private sealed class SubTaskDto
    {
        [JsonPropertyName("module")]
        public string Module { get; set; } = "";

        [JsonPropertyName("instruction")]
        public string Instruction { get; set; } = "";

        [JsonPropertyName("owns_files")]
        public List<string>? OwnsFiles { get; set; }

        [JsonPropertyName("depends_on")]
        public List<string>? DependsOn { get; set; }

        [JsonPropertyName("worker")] // a number from the team list; models also send it as text
        public JsonElement Worker { get; set; }

        [JsonPropertyName("interface")] // text, but models like to make a list of it
        public JsonElement Interface { get; set; }

        [JsonPropertyName("continues")]
        public JsonElement? Continues { get; set; }
    }
}
