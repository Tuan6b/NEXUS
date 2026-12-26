using System.Diagnostics;
using System.Globalization;

namespace Nexus.Core.Adapters;

// UC-10 / FR-38-41: worker CLIs NEXUS can detect and install from the GUI. Install source is
// the official npm package only (NFR-S3) — the same `npm install -g` works on Windows, Linux
// and macOS, so one command covers the per-OS requirement. agy is deliberately absent: its
// provider no longer permits driving it in headless mode.
public sealed record AgentCatalogEntry(string Id, string DisplayName, string Command, string NpmPackage)
{
    public string InstallCommandLine => $"npm install -g {NpmPackage}";
    public string Source => $"npm (official): {NpmPackage}";
}

public static class AgentCatalog
{
    public static readonly AgentCatalogEntry[] Entries =
    [
        new("opencode", "OpenCode", "opencode", "opencode-ai"),
        new("claude", "Claude Code", "claude", "@anthropic-ai/claude-code"),
    ];

    public static AgentCatalogEntry Get(string id) => Entries.Single(e => e.Id == id);

    public static Task<bool> IsInstalledAsync(AgentCatalogEntry entry) =>
        CliDetector.IsInstalledAsync(entry.Command);

    // Claude Code says it by its exit code. An API key in the environment counts.
    public static Task<bool> IsClaudeSignedInAsync() => CliDetector.IsInstalledAsync("claude", "auth status");

    // FR-40: show the download size before asking for confirmation — read from the npm
    // registry rather than hard-coded. null if npm is missing or the registry is unreachable.
    public static async Task<string?> GetPackageSizeAsync(AgentCatalogEntry entry, CancellationToken ct)
    {
        try
        {
            var (exit, output) = await NpmAsync(["view", entry.NpmPackage, "dist.unpackedSize"], ct);
            return exit == 0 && long.TryParse(output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes)
                ? $"{bytes / 1024d / 1024d:0.#} MB (npm package; platform binaries may add more)"
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    // FR-41: run only after the developer confirmed (FR-40 — never install silently).
    public static Task<(int ExitCode, string Output)> InstallAsync(AgentCatalogEntry entry, CancellationToken ct) =>
        NpmAsync(["install", "-g", entry.NpmPackage], ct);

    private static async Task<(int, string)> NpmAsync(string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // npm is a .cmd shim on Windows; UseShellExecute=false can't start it directly.
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("npm");
        }
        else
        {
            psi.FileName = "npm";
        }
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start npm — is Node.js installed?");
        using var kill = ct.Register(() => { try { p.Kill(entireProcessTree: true); } catch { } });
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, await stdout + await stderr);
    }
}
