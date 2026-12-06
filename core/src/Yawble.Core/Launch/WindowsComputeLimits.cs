using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Yawble.Core.Launch;

/// <summary>
/// <see cref="IComputeLimits"/> on a Windows Job Object: the limits through SetInformationJobObject, the job's
/// notifications through an I/O completion port associated with it (read without waiting). The job stays the caller's;
/// this owns only the port.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsComputeLimits : IComputeLimits
{
    private readonly SafeHandle _job;
    private readonly SafeFileHandle _port;

    public WindowsComputeLimits(SafeHandle job)
    {
        _job = job;
        _port = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1);
        if (_port.IsInvalid) throw new Win32Exception();
        var associate = new AssociateCompletionPort { CompletionKey = IntPtr.Zero, CompletionPort = _port.DangerousGetHandle() };
        if (!SetInformationJobObject(_job, JobObjectAssociateCompletionPortInformation, ref associate, Marshal.SizeOf<AssociateCompletionPort>()))
        {
            var error = new Win32Exception();
            _port.Dispose();
            throw error;
        }
    }

    public void SetLimits(ulong? jobMemoryBytes, uint? activeProcesses)
    {
        var info = new JobExtendedLimit { BasicLimitInformation = { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (jobMemoryBytes is { } bytes)
        {
            info.BasicLimitInformation.LimitFlags |= JobObjectLimitJobMemory;
            info.JobMemoryLimit = (UIntPtr)bytes;
        }
        if (activeProcesses is { } count)
        {
            info.BasicLimitInformation.LimitFlags |= JobObjectLimitActiveProcess;
            info.BasicLimitInformation.ActiveProcessLimit = count;
        }
        if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, ref info, Marshal.SizeOf<JobExtendedLimit>()))
            throw new Win32Exception();
    }

    public void SetCpuRateHardCap(uint? cpuRate)
    {
        if (cpuRate is not { } rate) return; // a new job has no CPU rate control
        var info = new CpuRateControl { ControlFlags = JobObjectCpuRateControlEnable | JobObjectCpuRateControlHardCap, CpuRate = Math.Clamp(rate, 1u, 10000u) };
        if (!SetInformationJobObject(_job, JobObjectCpuRateControlInformation, ref info, Marshal.SizeOf<CpuRateControl>()))
            throw new Win32Exception();
    }

    public JobLimitMessage? NextMessage()
    {
        while (GetQueuedCompletionStatus(_port, out var message, out _, out _, 0))
        {
            switch (message)
            {
                case JobObjectMsgJobMemoryLimit: return JobLimitMessage.JobMemoryLimit;
                case JobObjectMsgActiveProcessLimit: return JobLimitMessage.ActiveProcessLimit;
                // New process, exit, and the rest: not a limit.
            }
        }
        return null;
    }

    /// <summary>
    /// The job's processes (JobObjectBasicProcessIdList; a nested job's are the outer job's too): the run's marker reads
    /// them. Null when the job is closed or cannot be read.
    /// </summary>
    public IReadOnlyList<int>? ProcessIds()
    {
        if (_job.IsClosed || _job.IsInvalid) return null;
        var capacity = 64;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var header = 2 * sizeof(uint);
            var size = header + capacity * IntPtr.Size;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.WriteInt32(buffer, 0, capacity);
                Marshal.WriteInt32(buffer, sizeof(uint), 0);
                if (QueryInformationJobObject(_job, JobObjectBasicProcessIdList, buffer, size, IntPtr.Zero))
                {
                    var count = Marshal.ReadInt32(buffer, sizeof(uint));
                    var pids = new List<int>(count);
                    for (var i = 0; i < count; i++) pids.Add((int)Marshal.ReadIntPtr(buffer, header + i * IntPtr.Size).ToInt64());
                    return pids;
                }
                if (Marshal.GetLastPInvokeError() != ErrorMoreData) return null;
                var assigned = Marshal.ReadInt32(buffer, 0);
                capacity = Math.Max(capacity * 2, assigned + 16);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return null;
    }

    public void Dispose() => _port.Dispose();

    // ---- Win32

    private const int JobObjectBasicProcessIdList = 3;
    private const int ErrorMoreData = 234;

    private const int JobObjectExtendedLimitInformation = 9;
    private const int JobObjectAssociateCompletionPortInformation = 7;
    private const int JobObjectCpuRateControlInformation = 15;
    private const uint JobObjectLimitActiveProcess = 0x00000008;
    private const uint JobObjectLimitJobMemory = 0x00000200;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const uint JobObjectCpuRateControlEnable = 0x1;
    private const uint JobObjectCpuRateControlHardCap = 0x4;
    private const uint JobObjectMsgActiveProcessLimit = 3;
    private const uint JobObjectMsgJobMemoryLimit = 10;

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimit
    {
        public JobBasicLimit BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AssociateCompletionPort
    {
        public IntPtr CompletionKey, CompletionPort;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuRateControl
    {
        public uint ControlFlags, CpuRate;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateIoCompletionPort(IntPtr file, IntPtr existingPort, UIntPtr key, uint threads);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetQueuedCompletionStatus(SafeFileHandle port, out uint bytes, out UIntPtr key, out IntPtr overlapped, uint ms);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeHandle job, int cls, ref JobExtendedLimit info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeHandle job, int cls, ref AssociateCompletionPort info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeHandle job, int cls, ref CpuRateControl info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeHandle job, int cls, IntPtr info, int size, IntPtr returned);
}
