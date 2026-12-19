using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static AgentStudio.CliHosting.WindowsJobObjectInterop;

namespace AgentRunner.WorkContainers;

/// <summary>
/// Windows bound for the worktree process executor: one Job Object per attempt
/// with kill-on-close, an active-process ceiling, a job memory ceiling from the
/// same grant, and a hard CPU rate cap. Closing the handle kills every process
/// still in the tree, including detached descendants.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsProcessTreeBound : IDisposable
{
    private IntPtr _job;

    private WindowsProcessTreeBound(IntPtr job) => _job = job;

    public static WindowsProcessTreeBound Create(WorkContainerLimits limits)
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            throw new InvalidOperationException($"CreateJobObject failed (Win32 {Marshal.GetLastWin32Error()}).");
        try
        {
            var extended = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                {
                    LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_ACTIVE_PROCESS | JOB_OBJECT_LIMIT_JOB_MEMORY,
                    ActiveProcessLimit = (uint)limits.PidsLimit,
                },
                JobMemoryLimit = (UIntPtr)(ulong)limits.MemoryBytes,
            };
            Set(job, JobObjectExtendedLimitInformation, extended);
            // CpuRate is in 1/100 of a percent of the whole machine.
            var rate = (uint)Math.Clamp(limits.HalfCores * 5000L / Math.Max(1, Environment.ProcessorCount), 1, 10_000);
            Set(job, JobObjectCpuRateControlInformation, new JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
            {
                ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
                CpuRate = rate,
            });
            return new WindowsProcessTreeBound(job);
        }
        catch
        {
            CloseHandle(job);
            throw;
        }
    }

    public void Assign(Process process)
    {
        if (!AssignProcessToJobObject(_job, process.Handle))
            throw new InvalidOperationException($"AssignProcessToJobObject failed (Win32 {Marshal.GetLastWin32Error()}).");
    }

    public void Dispose()
    {
        if (_job == IntPtr.Zero) return;
        CloseHandle(_job);
        _job = IntPtr.Zero;
    }

    private static void Set<T>(IntPtr job, int informationClass, T value) where T : struct
    {
        var length = Marshal.SizeOf<T>();
        var pointer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(value, pointer, false);
            if (!SetInformationJobObject(job, informationClass, pointer, (uint)length))
                throw new InvalidOperationException($"SetInformationJobObject({informationClass}) failed (Win32 {Marshal.GetLastWin32Error()}).");
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }
}
