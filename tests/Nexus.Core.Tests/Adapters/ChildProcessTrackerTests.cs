using System.Diagnostics;
using Nexus.Core.Adapters;

namespace Nexus.Core.Tests.Adapters;

public sealed class ChildProcessTrackerTests
{
    [Fact]
    public void Track_PutsProcessUnderNexusLifetime()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1")
            : new ProcessStartInfo("sleep", "30");
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;

        using var p = Process.Start(psi)!;
        try
        {
            ChildProcessTracker.Track(p);
            Assert.True(ChildProcessTracker.IsTracked(p));
        }
        finally
        {
            p.Kill(entireProcessTree: true);
        }
    }
}
