using System.Diagnostics;
using Nexus.Core.Domain;
using Nexus.Core.Guard;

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
        "no circular dependencies. A single subtask with empty depends_on is correct when the work fits one agent. " +
        "Each agent sees only its own instruction, not the user's request, so put in everything it needs.";

    // Without Maven there is no interface or test written ahead of the agents: the plan itself says how the parts fit.
    private const string AnyProject =
        " Look at the project first and build on what is there. Split the work into 2 to 5 subtasks when it can be split. " +
        "Add to every subtask \"interface\": what the others can rely on, in exact terms and at most 80 words: file paths, exported names " +
        "with parameters and results, element ids, events, data formats. The agents work at the same time in separate copies and know each " +
        "other only through these, so every name one subtask uses from another must be in that other's interface. " +
        "owns_files must cover every file a subtask creates or changes, the entry page and configuration included: an agent that touches any other file is rejected. " +
        "Let one subtask own the entry point and depend on the parts it loads. " +
        "Agents can only read and write text files. They cannot run commands, install, download or make images, so plan nothing that needs it.";

    private readonly string? _model;
    private readonly bool _anyProject;
    private readonly Func<string, CancellationToken, Task<string>> _processRunner;

    // cli: "claude" (default, `claude -p`) or "opencode" (`opencode run --agent plan`, the
    // free option in §4.1 — the read-only plan agent, since the coordinator must not edit code).
    // Same prompts and StdoutSanitizer either way; only the spawn differs (FR-36).
    public ClaudeCliCoordinator(string? model = null,
        Func<string, CancellationToken, Task<string>>? processRunner = null, string cli = "claude",
        string? workingDirectory = null, ToolGuard? guard = null)
    {
        _model = model;
        Cli = cli;
        _anyProject = workingDirectory is { Length: > 0 } dir && !Quality.QualityGate.IsMaven(dir);
        _processRunner = processRunner ?? ((prompt, ct) => SpawnAsync(prompt, _model, cli, workingDirectory, guard, ct));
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
                StandardOutputEncoding = System.Text.Encoding.UTF8, // not the console code page
                StandardErrorEncoding = System.Text.Encoding.UTF8,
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
        var prompt = $"{SystemPrompt}{(_anyProject ? AnyProject : "")}\n\nUser request: {instruction}";
        var stdout = await _processRunner(prompt, ct);
        return SubTaskDeserializer.Parse(stdout);
    }

    public async Task<ContractGenerationResult?> GenerateContractAsync(SubTask subTask, CancellationToken ct)
    {
        if (_anyProject) return null;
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
        string prompt, string? model, string cli, string? workingDirectory, ToolGuard? guard, CancellationToken ct)
    {
        using var watch = guard?.Watch(cli, "coordinator", workingDirectory ?? Environment.CurrentDirectory, alone: true);
        var psi = new ProcessStartInfo
        {
            FileName = cli,
            WorkingDirectory = workingDirectory ?? "",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, // not the console code page
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (cli == "opencode")
        {
            if (workingDirectory is { Length: > 0 }) psi.Environment["PWD"] = workingDirectory;
            psi.ArgumentList.Add("run");
            psi.ArgumentList.Add("--agent");
            psi.ArgumentList.Add("plan");
            var config = new System.Text.Json.Nodes.JsonObject { ["permission"] = Roles.Planner.OpenCodePermission() };
            guard?.AddToOpenCode(psi, config, watch);
            psi.Environment["OPENCODE_CONFIG_CONTENT"] = config.ToJsonString();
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
        if (cli != "opencode")
        {
            // After the prompt: --tools takes every word that follows it.
            psi.ArgumentList.Add("--tools");
            psi.ArgumentList.Add(Roles.Planner.ClaudeTools);
            guard?.AddToClaude(psi, watch);
        }

        using var turn = await Adapters.OpenCodeStart.TurnAsync(cli, ct);
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException(
                $"Failed to start '{cli}' CLI — is it installed and in PATH?");
        process.StandardInput.Close(); // the CLI reads it to the end first, and NEXUS's own may never end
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

        var exited = process.WaitForExitAsync(ct);
        _ = Adapters.OpenCodeStart.EndWhenUpAsync(turn, ct, watch?.Loaded ?? exited, exited);
        await exited;
        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                $"{cli} CLI exited with code {process.ExitCode}: {Why(stderr) ?? Why(stdout) ?? "it gave no reason"}"); // Claude Code gives it as its answer

        return stdout;
    }

    private static string? Why(string text) => text.Trim() is { Length: > 0 } t ? t[Math.Max(0, t.Length - 500)..] : null;
}
