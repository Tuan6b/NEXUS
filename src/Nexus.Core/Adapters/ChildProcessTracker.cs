using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Nexus.Core.Adapters;

// §11 / NFR-Po2: long-running children (agent CLIs, coordinator, mvn) must not outlive NEXUS.
// Windows: every tracked process joins one Job Object with KILL_ON_JOB_CLOSE — when NEXUS
// exits for ANY reason (crash, Task Manager kill) the OS closes the handle and kills the whole
// job, grandchildren included (they inherit the job).
// Linux/macOS: kill tracked processes from ProcessExit.
// ponytail: ProcessExit doesn't run on SIGKILL; true PR_SET_PDEATHSIG needs a native exec
// shim (.NET can't run code between fork and exec). Add one if orphans show up on Linux.
public static class ChildProcessTracker
{
    private static readonly IntPtr Job = OperatingSystem.IsWindows() ? CreateKillOnCloseJob() : IntPtr.Zero;
    private static readonly ConcurrentDictionary<int, Process> Tracked = new();

    static ChildProcessTracker()
    {
        if (!OperatingSystem.IsWindows())
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                foreach (var p in Tracked.Values)
                    try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            };
    }

    // Call right after Process.Start. Never throws — losing zombie protection must not fail a run.
    public static void Track(Process process)
    {
        try
        {
            if (Job != IntPtr.Zero)
            {
                AssignProcessToJobObject(Job, process.Handle);
                return;
            }
            Tracked[process.Id] = process;
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => Tracked.TryRemove(process.Id, out _);
        }
        catch { /* process already exited, or no job support */ }
    }

    internal static bool IsTracked(Process process) =>
        Job != IntPtr.Zero
            ? IsProcessInJob(process.Handle, Job, out var inJob) && inJob
            : Tracked.ContainsKey(process.Id);

    private static IntPtr CreateKillOnCloseJob()
    {
        var job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;

        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE },
        };
        return SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info,
            (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>())
            ? job
            : IntPtr.Zero;
    }

    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const int JobObjectExtendedLimitInformation = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoType,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessInJob(IntPtr hProcess, IntPtr hJob, out bool result);
}
