using System.Diagnostics;

namespace Nexus.Core.Orchestrator;

// Coordinator that invokes the Claude Code CLI in headless print mode:
//   claude -p "<prompt>"
// Core design principle (§3): "Xài quota đã mua, không gọi API".
// All LLM calls go through the CLI (Plan Pro quota), never via the HTTP API.
//
// processRunner: injectable seam for unit tests — pass a fake to skip spawning a real process.
public sealed class ClaudeCliCoordinator : ICoordinator
{
    // §12: <<<JSON>>>/<<<END>>> delimiters let StdoutSanitizer extract the payload
    // reliably regardless of ANSI noise or update-check banners in the CLI output.
    private const string SystemPrompt =
        "You are an orchestration router. " +
        "Decompose the user request into disjoint modules with non-overlapping file ownership. " +
        "Each module must be independently implementable by a separate coding agent. " +
        "Output ONLY valid JSON wrapped exactly between <<<JSON>>> and <<<END>>> markers — " +
        "no preamble, no markdown fences, no trailing explanation. " +
        "Schema: {\"subtasks\":[{\"module\":\"<kebab-name>\",\"instruction\":\"<coding task>\",\"owns_files\":[\"<glob>\"],\"depends_on\":[\"<module>\"]}]}. " +
        "Rules: module names are unique lowercase kebab-case; owns_files are non-overlapping globs " +
        "relative to the repo root; depends_on lists only module names defined in this same response; " +
        "no circular dependencies. A single subtask with empty depends_on is correct when the work fits one agent.";

    private readonly string? _model;
    private readonly Func<string, CancellationToken, Task<string>> _processRunner;

    // cli: "claude" (default, `claude -p`) or "opencode" (`opencode run --agent plan`, the
    // free option in §4.1 — the read-only plan agent, since the coordinator must not edit code).
    // Same prompts and StdoutSanitizer either way; only the spawn differs (FR-36).
    public ClaudeCliCoordinator(string? model = null,
        Func<string, CancellationToken, Task<string>>? processRunner = null, string cli = "claude",
        string? workingDirectory = null)
    {
        _model = model;
        Cli = cli;
        _processRunner = processRunner ?? ((prompt, ct) => SpawnAsync(prompt, _model, cli, workingDirectory, ct));
    }

    public string Cli { get; }

    public static async Task<bool> IsCliInstalledAsync(CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "claude",
                Arguments = "--version",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return false;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { p.Kill(); } catch { } return false; }

            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private const string ContractPrompt =
        "You are a Java architect. Generate a Java interface and a JUnit 5 unit test for the module below.\n" +
        "Output ONLY valid JSON between <<<JSON>>> and <<<END>>> markers — no markdown fences, no explanation.\n" +
        "Schema: {\"interface_path\":\"<relative Maven path under src/main/java>\",\"interface_code\":\"<full Java interface source>\"," +
        "\"test_path\":\"<relative Maven path under src/test/java>\",\"test_code\":\"<full JUnit 5 test source>\"}\n" +
        "Rules:\n" +
        "- Paths are relative to the project root (e.g. \"src/main/java/com/example/auth/IAuthService.java\").\n" +
        "- The interface declares every public method for the instruction; each method has a one-line JavaDoc.\n" +
        "- The test file has one @Test per interface method verifying a meaningful postcondition.\n" +
        "- Both files must be syntactically valid Java 17.\n" +
        "- test_path must be a NEW file that matches none of the Owns files: the agent edits owned files, the test is read-only.\n" +
        "- The interface file must NOT contain an implementation class.\n";

    public async Task<IReadOnlyList<SubTask>> DecomposeAsync(string instruction, CancellationToken ct)
    {
        var prompt = $"{SystemPrompt}\n\nUser request: {instruction}";
        var stdout = await _processRunner(prompt, ct);
        return SubTaskDeserializer.Parse(stdout);
    }

    public async Task<ContractGenerationResult> GenerateContractAsync(SubTask subTask, CancellationToken ct)
    {
        var prompt =
            $"{ContractPrompt}\n" +
            $"Module: {subTask.ModuleName}\n" +
            $"Instruction: {subTask.Instruction}\n" +
            $"Owns files: {string.Join(", ", subTask.OwnsFiles)}";
        var stdout = await _processRunner(prompt, ct);
        return ContractResultDeserializer.Parse(subTask.ModuleName, stdout);
    }

    // workingDirectory: the configured project root, so the coordinator decomposes against
    // the codebase NEXUS is orchestrating, not whatever folder NEXUS was launched from.
    private static async Task<string> SpawnAsync(
        string prompt, string? model, string cli, string? workingDirectory, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = cli,
            WorkingDirectory = workingDirectory ?? "",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (cli == "opencode")
        {
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--agent");
            psi.ArgumentList.Add("plan");
        }
        else
        {
            psi.ArgumentList.Add("-p");
        }
        if (model is { Length: > 0 })
        {
            psi.ArgumentList.Add("--model");
            psi.ArgumentList.Add(model);
        }
        psi.ArgumentList.Add(prompt);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException(
                $"Failed to start '{cli}' CLI — is it installed and in PATH?");
        Adapters.ChildProcessTracker.Track(process);

        // Kill the child process if the caller cancels.
        using var killReg = ct.Register(() =>
        {
            try { process.Kill(entireProcessTree: true); } catch { }
        });

        // Both reads must start before WaitForExitAsync to avoid deadlock when
        // either pipe's buffer fills while the other is not being consumed.
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"{cli} CLI exited with code {process.ExitCode}: {stderr.Trim()}");

        return stdout;
    }
}
