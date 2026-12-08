using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Yawble.Core.Launch;

/// <summary>
/// A headless process the core owns in a kill-on-close job: stdout and stderr piped, stdin at end of input from the
/// start. As <see cref="ConPtyProcess"/>: created suspended, put in the job (and its limits set), then resumed, so nothing
/// it starts can escape the job, and the whole tree ends on Kill or when the core dies. The child inherits only its three
/// pipe ends (PROC_THREAD_ATTRIBUTE_HANDLE_LIST), never another handle of the core.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class JobPipeProcess : IDisposable
{
    private readonly SafeProcessHandle _process;
    private readonly SafeFileHandle _job;
    private readonly FileStream _output;
    private readonly FileStream _error;
    private int _disposed;

    public int Id { get; }
    public Stream Output => _output;
    public Stream Error => _error;

    private JobPipeProcess(SafeProcessHandle process, int id, SafeFileHandle job, FileStream output, FileStream error)
    {
        _process = process;
        Id = id;
        _job = job;
        _output = output;
        _error = error;
    }

    /// <summary>
    /// Starts <paramref name="commandLine"/> (an exact Windows command line). <paramref name="configureJob"/> is given the
    /// job and the process's id while the process is in the job and still suspended. <paramref name="desktop"/> ("station\desktop",
    /// <see cref="RunDesktop.Name"/>) is the desktop it and everything it starts open their windows on; null keeps the core's own.
    /// </summary>
    public static JobPipeProcess Start(string commandLine, Action<SafeFileHandle, int>? configureJob = null, string? desktop = null)
    {
        SafeFileHandle? inRead = null, inWrite = null, outRead = null, outWrite = null, errRead = null, errWrite = null, job = null;
        var attrList = IntPtr.Zero;
        var handles = IntPtr.Zero;
        try
        {
            if (!CreatePipe(out inRead, out inWrite, IntPtr.Zero, 0)) throw new Win32Exception();
            if (!CreatePipe(out outRead, out outWrite, IntPtr.Zero, 0)) throw new Win32Exception();
            if (!CreatePipe(out errRead, out errWrite, IntPtr.Zero, 0)) throw new Win32Exception();
            // Only the child's ends are inheritable, and only for the moment of CreateProcess; the handle list keeps any
            // other inheritable handle of the core out of the child.
            foreach (var h in new[] { inRead, outWrite, errWrite })
                if (!SetHandleInformation(h, HandleFlagInherit, HandleFlagInherit)) throw new Win32Exception();

            var attrSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
            attrList = Marshal.AllocHGlobal(attrSize);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize)) throw new Win32Exception();
            handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
            Marshal.WriteIntPtr(handles, 0, inRead.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size, outWrite.DangerousGetHandle());
            Marshal.WriteIntPtr(handles, IntPtr.Size * 2, errWrite.DangerousGetHandle());
            if (!UpdateProcThreadAttribute(attrList, 0, ProcThreadAttributeHandleList, handles, IntPtr.Size * 3, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();

            var si = NewStartupInfo(attrList, inRead.DangerousGetHandle(), outWrite.DangerousGetHandle(), errWrite.DangerousGetHandle(), desktop);

            var cmd = new StringBuilder(commandLine);
            if (!CreateProcessW(null, cmd, IntPtr.Zero, IntPtr.Zero, true,
                    ExtendedStartupInfoPresent | CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow, IntPtr.Zero, null, ref si, out var pi))
                throw new Win32Exception();
            // The child holds its own copies now: the core's copies of its ends go, so the streams end when it does.
            inRead.Dispose();
            outWrite.Dispose();
            errWrite.Dispose();
            // The CLI must not wait on stdin: end of input at once.
            inWrite.Dispose();

            var process = new SafeProcessHandle(pi.hProcess, ownsHandle: true);
            var thread = new SafeProcessHandle(pi.hThread, ownsHandle: true);
            try
            {
                job = CreateJob();
                if (!AssignProcessToJobObject(job, process)) throw new Win32Exception();
                configureJob?.Invoke(job, (int)pi.dwProcessId);
                if (ResumeThread(thread) == uint.MaxValue) throw new Win32Exception();
            }
            catch
            {
                TerminateProcess(process, 1);
                process.Dispose();
                throw;
            }
            finally { thread.Dispose(); }

            return new JobPipeProcess(process, pi.dwProcessId, job,
                new FileStream(outRead, FileAccess.Read, 4096), new FileStream(errRead, FileAccess.Read, 4096));
        }
        catch
        {
            job?.Dispose();
            inRead?.Dispose(); inWrite?.Dispose();
            outRead?.Dispose(); outWrite?.Dispose();
            errRead?.Dispose(); errWrite?.Dispose();
            throw;
        }
        finally
        {
            if (attrList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
            }
            if (handles != IntPtr.Zero) Marshal.FreeHGlobal(handles);
        }
    }

    /// <summary>The STARTUPINFOEX the process is created with: the attribute list, its three pipe ends, and the desktop.</summary>
    internal static StartupInfoEx NewStartupInfo(IntPtr attrList, IntPtr stdIn, IntPtr stdOut, IntPtr stdErr, string? desktop)
    {
        var si = new StartupInfoEx { StartupInfo = { cb = Marshal.SizeOf<StartupInfoEx>() }, lpAttributeList = attrList };
        si.StartupInfo.dwFlags = StartfUseStdHandles;
        si.StartupInfo.hStdInput = stdIn;
        si.StartupInfo.hStdOutput = stdOut;
        si.StartupInfo.hStdError = stdErr;
        si.StartupInfo.lpDesktop = desktop;
        return si;
    }

    /// <summary>Exit code once the process has ended; null while it runs.</summary>
    public int? TryGetExitCode()
    {
        if (WaitForSingleObject(_process, 0) != 0) return null;
        return GetExitCodeProcess(_process, out var code) ? unchecked((int)code) : -1;
    }

    /// <summary>Ends the whole job and waits up to 5 s for the process to be gone (TerminateJobObject is asynchronous).</summary>
    public void Kill()
    {
        if (TryGetExitCode() is not null && JobIsEmpty()) return;
        TerminateJobObject(_job, 1);
        WaitForSingleObject(_process, 5000);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Kill(); } catch (Win32Exception) { }
        _output.Dispose();
        _error.Dispose();
        _job.Dispose();
        _process.Dispose();
    }

    private bool JobIsEmpty()
    {
        var info = new JobBasicAccounting();
        return QueryInformationJobObject(_job, 1 /* JobObjectBasicAccountingInformation */, ref info, Marshal.SizeOf<JobBasicAccounting>(), IntPtr.Zero)
               && info.ActiveProcesses == 0;
    }

    private static SafeFileHandle CreateJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid) throw new Win32Exception();
        var limits = new JobExtendedLimit { BasicLimitInformation = { LimitFlags = JobObjectLimitKillOnJobClose } };
        if (!SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ref limits, Marshal.SizeOf<JobExtendedLimit>()))
        {
            var error = new Win32Exception();
            job.Dispose();
            throw error;
        }
        return job;
    }

    // ---- Win32

    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    internal const int StartfUseStdHandles = 0x00000100;
    private const uint HandleFlagInherit = 0x00000001;
    private static readonly IntPtr ProcThreadAttributeHandleList = 0x00020002;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct StartupInfo
    {
        public int cb;
        public string? lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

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
    private struct JobBasicAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, IntPtr attributes, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? app, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint flags, IntPtr environment, string? currentDirectory, ref StartupInfoEx startupInfo, out ProcessInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(SafeProcessHandle thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint ms);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint code);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int cls, ref JobExtendedLimit info, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int cls, ref JobBasicAccounting info, int size, IntPtr ret);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint code);
}
