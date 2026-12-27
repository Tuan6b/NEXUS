using System.Diagnostics;

namespace Nexus.Core.Adapters;

// Shared "is this CLI installed" check (3s timeout, exit code 0) for the worker adapters.
// ClaudeCliCoordinator.IsCliInstalledAsync predates this and stays as-is (also used by the
// coordinator role); this generalises the same pattern for opencode/agy.
internal static class CliDetector
{
    public static async Task<bool> IsInstalledAsync(string command, string versionArg = "--version", CancellationToken ct = default) =>
        await OutputAsync(command, versionArg, ct) is not null;

    // What it printed, or null when it is missing or fails.
    public static async Task<string?> OutputAsync(string command, string versionArg = "--version", CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = command,
                Arguments = versionArg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync(ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { p.Kill(); } catch { } return null; }

            return p.ExitCode == 0 ? await output : null;
        }
        catch { return null; }
    }
}
