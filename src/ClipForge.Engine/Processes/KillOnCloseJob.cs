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
    private const int BasicProcessIdList = 3;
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

    /// <summary>
    /// Asks every process of the job to close; false when none is left. A closing one counts until it is really gone.
    /// Not TerminateJobObject: after it Windows stops counting processes that are still being taken down.
    /// </summary>
    internal static bool CloseRest(SafeFileHandle job)
    {
        // JOBOBJECT_BASIC_PROCESS_ID_LIST: two 32-bit counts, then the ids. What does not fit comes in the next call.
        var list = new long[256];
        var known = QueryInformationJobObject(job, BasicProcessIdList, list, list.Length * sizeof(long), 0);
        foreach (var id in list.Skip(1).Take((int)(list[0] >> 32)))
        {
            try
            {
                using var process = Process.GetProcessById((int)id);
                // The number may already belong to a stranger.
                if (IsProcessInJob(process.SafeHandle, job, out var ours) && ours)
                {
                    process.Kill();
                }
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // It has just ended or is ending; the next call tells.
            }
        }

        return !known || (uint)list[0] > 0; // no answer is not "nobody"
    }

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
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, [Out] long[] list, int size, nint returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);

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
