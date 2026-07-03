using System.Diagnostics;

namespace Nexus.Core.Adapters;

// Shared "is this CLI installed" check (3s timeout, exit code 0) for the worker adapters.
// ClaudeCliCoordinator.IsCliInstalledAsync predates this and stays as-is (also used by the
// coordinator role); this generalises the same pattern for opencode/agy.
internal static class CliDetector
{
    public static async Task<bool> IsInstalledAsync(
        string command, string versionArg = "--version", CancellationToken ct = default)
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
            if (p is null) return false;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { p.Kill(); } catch { } return false; }

            return p.ExitCode == 0;
        }
        catch { return false; }
    }
}
