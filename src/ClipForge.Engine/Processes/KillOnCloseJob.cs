using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ClipForge.Engine.Processes;

/// <summary>
/// RUN-2: a Windows job "close everybody together with me". This process enters it, its children
/// get into it by themselves; when this process ends in any way, Windows closes them all.
/// </summary>
public static class KillOnCloseJob
{
    private const int ExtendedLimitInformation = 9;
    private const int BasicAccounting = 1;
    private const uint KillOnJobClose = 0x2000;

    private static readonly Lock Gate = new();

    // Never closed: Windows closes it when the process ends, and that is what closes the children.
    private static SafeFileHandle? job;

    /// <summary>Throws when Windows refuses: then no work may start. A second call does nothing.</summary>
    public static void Enter()
    {
        lock (Gate)
        {
            if (job is not null)
            {
                return;
            }

            using var me = Process.GetCurrentProcess();
            job = CreateFor(me);
        }
    }

    /// <summary>A job with this process in it; closing the job closes the process and everything it starts from now on.</summary>
    internal static SafeFileHandle CreateFor(Process process)
    {
        var created = CreateJobObjectW(0, null);
        var limits = new ExtendedLimits { Basic = { LimitFlags = KillOnJobClose } };
        if (created.IsInvalid
            || !SetInformationJobObject(created, ExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>())
            || !AssignProcessToJobObject(created, process.Handle))
        {
            var error = new Win32Exception();
            created.Dispose();
            throw error;
        }

        return created;
    }

    /// <summary>Closes everything in the job, but does not wait; the job stays open to be asked with <see cref="HasProcesses"/>.</summary>
    internal static void Terminate(SafeFileHandle? job)
    {
        if (job is not null)
        {
            _ = TerminateJobObject(job, 1); // refused: closing the job does the same
        }
    }

    /// <summary>A process counts until Windows has taken it down completely. No answer is not "nobody".</summary>
    internal static bool HasProcesses(SafeFileHandle? job) =>
        job is not null
        && (!QueryInformationJobObject(job, BasicAccounting, out var now, Marshal.SizeOf<Accounting>(), 0) || now.ActiveProcesses > 0);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimits limits, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting now, int size, nint returned);

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperations;
        public ulong WriteOperations;
        public ulong OtherOperations;
        public ulong ReadBytes;
        public ulong WriteBytes;
        public ulong OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
