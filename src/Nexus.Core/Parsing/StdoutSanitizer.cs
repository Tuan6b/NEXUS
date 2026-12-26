using System.Text.RegularExpressions;

namespace Nexus.Core.Parsing;

public static class StdoutSanitizer
{
    private static readonly Regex AnsiPattern =
        new(@"\x1B\[[0-9;]*[a-zA-Z]|\x1B\][^\x07]*\x07|\x1B[^[]", RegexOptions.Compiled);

    private const string JsonStart = "<<<JSON>>>";
    private const string JsonEnd = "<<<END>>>";

    public static string StripAnsi(string raw) =>
        AnsiPattern.Replace(raw, string.Empty);

    public static string? ExtractJson(string raw)
    {
        var clean = StripAnsi(raw);

        // Strategy 1: explicit delimiters. Scan from the END: some CLIs (opencode run) echo the
        // prompt, which itself names the markers ("between <<<JSON>>> and <<<END>>>") and
        // contains a schema example — the model's real answer is the last delimited JSON.
        var startIdx = clean.LastIndexOf(JsonStart, StringComparison.Ordinal);
        while (startIdx >= 0)
        {
            var endIdx = clean.IndexOf(JsonEnd, startIdx + JsonStart.Length, StringComparison.Ordinal);
            if (endIdx > startIdx)
            {
                var content = clean[(startIdx + JsonStart.Length)..endIdx].Trim();
                if (content.StartsWith('{') || content.StartsWith('['))
                    return content;
            }
            startIdx = startIdx == 0 ? -1 : clean.LastIndexOf(JsonStart, startIdx - 1, StringComparison.Ordinal);
        }

        // Strategy 2: brace-count to find first balanced {...}
        var firstBrace = clean.IndexOf('{');
        if (firstBrace < 0)
            return null;

        var depth = 0;
        var inString = false;
        var escape = false;

        for (var i = firstBrace; i < clean.Length; i++)
        {
            var ch = clean[i];

            if (escape) { escape = false; continue; }

            if (ch == '\\' && inString) { escape = true; continue; }

            if (ch == '"') { inString = !inString; continue; }

            if (inString) continue;

            if (ch == '{') depth++;
            else if (ch == '}')
            {
                depth--;
                if (depth == 0)
                    return clean[firstBrace..(i + 1)];
            }
        }

        return null;
    }
}
