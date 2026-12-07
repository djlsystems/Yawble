using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Yawble.Core.Launch;

/// <summary>
/// Windows: the kill-on-close Job Object that holds a run's wxc-exec.exe and everything it starts. Containment, never a
/// limit: the job ends the whole tree when its handle closes, and lists the run's processes for the run's marker.
/// </summary>
public interface IRunJob
{
    /// <summary>Every process in the job now (nested jobs included); null when the job cannot be read.</summary>
    IReadOnlyList<int>? ProcessIds();
}

/// <summary>
/// <see cref="IRunJob"/> on the job the process starter made (JobObjectBasicProcessIdList). The job stays the
/// starter's: it is closed with the process.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsRunJob(SafeHandle job) : IRunJob
{
    public IReadOnlyList<int>? ProcessIds()
    {
        if (job.IsClosed || job.IsInvalid) return null;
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
                if (QueryInformationJobObject(job, JobObjectBasicProcessIdList, buffer, size, IntPtr.Zero))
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

    private const int JobObjectBasicProcessIdList = 3;
    private const int ErrorMoreData = 234;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeHandle job, int cls, IntPtr info, int size, IntPtr returned);
}

/// <summary>A run in a job: the job lists the run's processes for its marker (<see cref="IRunProcessSource"/>).</summary>
public sealed class JobSandboxProcess(ISandboxProcess inner, IRunJob job) : ISandboxProcess, IRunProcessSource
{
    public IReadOnlyList<int>? RunProcessIds() => job.ProcessIds();

    public int Id => inner.Id;
    public Stream? Output => inner.Output;
    public Stream? Error => inner.Error;
    public Stream? Input => inner.Input;

    public SandboxExit? TryWait() => inner.TryWait();

    public void Kill() => inner.Kill();

    public void KillForTimeout() => inner.KillForTimeout();

    public void Resize(PtySize size) => inner.Resize(size);

    public void Dispose() => inner.Dispose();
}
