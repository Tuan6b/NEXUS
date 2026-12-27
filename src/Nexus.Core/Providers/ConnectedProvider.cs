using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nexus.Core.Providers;

// A provider the user connected. Holds no secret: keys live in the ISecretStore under
// (Id, environment variable name) and reach OpenCode only as environment variables.
public sealed record ConnectedProvider
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string? BaseUrl { get; init; }              // null = OpenCode's built-in URL for this id
    public string Npm { get; init; } = OpenAiCompatible;
    public string[] Env { get; init; } = [];
    public string[] Models { get; init; } = [];        // enabled models, first = default
    public bool Custom { get; init; }

    // Runs on this computer or in this network, so the code stays there. May look up the name of an address the user typed.
    // unknown: the answer when that can't be told.
    public bool IsLocal(bool unknown, Func<string, System.Net.IPAddress[]>? lookup = null) =>
        BaseUrl is null ? Uri.TryCreate(ProviderCatalog.Find(Id)?.Api, UriKind.Absolute, out var known) && known.IsLoopback
        : Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) ? Guard.GuardRules.IsNear(u, unknown, lookup) : unknown;

    public const string OpenAiCompatible = "@ai-sdk/openai-compatible";
    public const string CustomKey = "NEXUS_PROVIDER_KEY";

    public static readonly IReadOnlyDictionary<string, string> Formats = new Dictionary<string, string>
    {
        ["OpenAI-compatible"] = OpenAiCompatible,
        ["OpenAI Responses"] = "@ai-sdk/openai",
        ["Anthropic Messages"] = "@ai-sdk/anthropic",
        ["Google Gemini"] = "@ai-sdk/google",
    };

    // The "provider" entry of an opencode config. `{env:NAME}` is OpenCode's own substitution, so
    // the file or variable this ends up in never contains the key.
    public JsonObject ToOpenCode()
    {
        var known = !Custom && ProviderCatalog.Find(Id) is { Models.Length: > 0 };
        var options = new JsonObject();
        if (Env.Length == 1) options["apiKey"] = $"{{env:{Env[0]}}}";
        if (BaseUrl is { Length: > 0 } url && (!known || url != ProviderCatalog.Find(Id)?.Api)) options["baseURL"] = url;
        var entry = new JsonObject { ["options"] = options };
        if (known) return entry;
        entry["npm"] = Npm;
        entry["name"] = Name;
        entry["models"] = new JsonObject(Models.Select(m => KeyValuePair.Create(m, (JsonNode?)new JsonObject { ["name"] = m })));
        return entry;
    }

    public Dictionary<string, string> Secrets(ISecretStore store) =>
        Env.Select(e => (e, v: store.Get(Id, e))).Where(x => x.v is { Length: > 0 }).ToDictionary(x => x.e, x => x.v!);
}

public static class ProviderProbe
{
    // Asks an OpenAI-compatible server for its models. Doubles as the connection test.
    public static async Task<IReadOnlyList<string>> ListModelsAsync(string baseUrl, string? key, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/models");
        if (key is { Length: > 0 }) req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {key}");
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
            throw new InvalidOperationException((int)res.StatusCode is 401 or 403
                ? "The server rejected this key." : $"The server answered {(int)res.StatusCode} for {req.RequestUri}.");
        try
        {
            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            return doc.RootElement.GetProperty("data").EnumerateArray().Select(m => m.GetProperty("id").GetString()!).ToList();
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new InvalidOperationException($"{req.RequestUri} did not return a model list.");
        }
    }
}
