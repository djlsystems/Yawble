using System.Runtime.InteropServices;

namespace Yawble.Core.Ops;

/// <summary>
/// One reading of the kernel's paged pool: its size, the FMfn pool tag's paged size when it can be read (null otherwise),
/// the computer's physical memory, and how long the computer has been up.
/// </summary>
public sealed record KernelPoolSample(long PagedPoolBytes, long? FmfnBytes, long PhysicalBytes, TimeSpan Uptime);

/// <summary>Where the kernel memory watchdog reads the paged pool. Null: not applicable (any OS but Windows, or the read failed).</summary>
public interface IKernelPoolSource
{
    KernelPoolSample? Read();
}

/// <summary>The source for this OS: Windows reads in-process; every other OS has none.</summary>
public static class KernelPoolSources
{
    public static IKernelPoolSource ForThisOs() =>
        OperatingSystem.IsWindows() ? new WindowsKernelPoolSource() : NotApplicableKernelPoolSource.Instance;
}

/// <summary>Every OS but Windows: the paged pool does not apply.</summary>
public sealed class NotApplicableKernelPoolSource : IKernelPoolSource
{
    public static readonly NotApplicableKernelPoolSource Instance = new();

    public KernelPoolSample? Read() => null;
}

/// <summary>
/// Windows: psapi GetPerformanceInfo (paged pool and physical memory, in pages) and the tick count for the uptime, all in
/// this process, without admin and without starting any program. The FMfn tag's paged bytes come from the pool tag list
/// (NtQuerySystemInformation) on 64-bit Windows when it answers; otherwise FMfn is null. Any failure reads as null.
/// </summary>
public sealed partial class WindowsKernelPoolSource : IKernelPoolSource
{
    public KernelPoolSample? Read()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var info = new PerformanceInformation { Cb = (uint)Marshal.SizeOf<PerformanceInformation>() };
            if (!GetPerformanceInfo(ref info, info.Cb)) return null;
            var page = (long)info.PageSize;
            var paged = (long)info.KernelPaged * page;
            var physical = (long)info.PhysicalTotal * page;
            if (page <= 0 || physical <= 0) return null;
            return new KernelPoolSample(paged, FmfnPagedBytes(), physical, TimeSpan.FromMilliseconds(Environment.TickCount64));
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or MarshalDirectiveException or OverflowException)
        {
            return null;
        }
    }

    private const int SystemPoolTagInformation = 22;
    private const uint StatusInfoLengthMismatch = 0xC0000004;
    private const int MaxPoolTagBuffer = 16 * 1024 * 1024;

    /// <summary>The FMfn tag's paged bytes from the pool tag list, or null when the list cannot be read here.</summary>
    private static long? FmfnPagedBytes()
    {
        // The entry layout below is the 64-bit one: a 4-byte count, padding, then 40-byte entries.
        if (IntPtr.Size != 8) return null;
        var size = 256 * 1024;
        while (size <= MaxPoolTagBuffer)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = (uint)NtQuerySystemInformation(SystemPoolTagInformation, buffer, (uint)size, out var needed);
                if (status == StatusInfoLengthMismatch)
                {
                    size = Math.Max(size * 2, (int)Math.Min(needed + 64 * 1024L, int.MaxValue));
                    continue;
                }
                if (status != 0) return null;
                var count = Marshal.ReadInt32(buffer);
                const int first = 8, entry = 40;
                if (count < 0 || first + (long)count * entry > size) return null;
                var fmfn = BitConverter.ToInt32("FMfn"u8);
                for (var i = 0; i < count; i++)
                {
                    var at = buffer + first + i * entry;
                    if (Marshal.ReadInt32(at) == fmfn) return Marshal.ReadInt64(at + 16);
                }
                return 0;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Cb;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [LibraryImport("psapi.dll", EntryPoint = "GetPerformanceInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetPerformanceInfo(ref PerformanceInformation info, uint size);

    [LibraryImport("ntdll.dll", EntryPoint = "NtQuerySystemInformation")]
    private static partial int NtQuerySystemInformation(int infoClass, IntPtr buffer, uint length, out uint returnLength);
}
