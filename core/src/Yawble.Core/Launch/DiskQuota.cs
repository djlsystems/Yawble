using System.IO.Enumeration;

namespace Yawble.Core.Launch;

/// <summary>How many bytes the files under some folders hold.</summary>
public interface IDiskMeasurer
{
    long Bytes(IReadOnlyList<string> roots);
}

/// <summary>
/// The sum of the sizes of the regular files under each root. A link (a symbolic link, a junction, any reparse point) is
/// never followed and never counted: neither its target's size nor what is under a linked folder. A root that is itself a
/// link, or is missing, counts nothing. A file or folder that goes away or cannot be read while it is walked is skipped.
/// </summary>
public sealed class FileTreeMeasurer : IDiskMeasurer
{
    public static FileTreeMeasurer Instance { get; } = new();

    public long Bytes(IReadOnlyList<string> roots)
    {
        long sum = 0;
        foreach (var root in roots) sum += Under(root);
        return sum;
    }

    public static long Under(string root)
    {
        try
        {
            var info = new DirectoryInfo(root);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false,
        };
        var files = new FileSystemEnumerable<long>(root, (ref FileSystemEntry e) => e.Length, options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && (e.Attributes & FileAttributes.ReparsePoint) == 0,
            ShouldRecursePredicate = (ref FileSystemEntry e) => (e.Attributes & FileAttributes.ReparsePoint) == 0,
        };
        long sum = 0;
        try
        {
            foreach (var length in files) sum += length;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A folder removed while it was walked: what was counted so far stands; the next measure sees the rest.
        }
        return sum;
    }
}

/// <summary>
/// A run's disk quota (compute.diskMb): the member's folders are measured every <c>every</c> on the run's clock while it
/// runs, and once when it ends. <see cref="Check"/> is called from the supervisor's loop and never waits on a measure: a
/// measure runs on the thread pool and its result is read at a later call. Over the quota is more than diskMb MB
/// (1 MB = 1024 * 1024 bytes).
/// </summary>
public sealed class DiskQuota
{
    /// <summary>How often the folders are measured while a run runs, by default.</summary>
    public static TimeSpan DefaultEvery { get; } = TimeSpan.FromSeconds(30);

    private readonly IReadOnlyList<string> _roots;
    private readonly IDiskMeasurer _measurer;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _every;
    private Task<long>? _measuring;
    private long? _measuredAt; // the clock's timestamp when the last measure's result was read; null: the first is due
    private long? _last;

    public DiskQuota(IReadOnlyList<string> roots, int diskMb, IDiskMeasurer? measurer = null, TimeProvider? clock = null, TimeSpan? every = null)
    {
        if (diskMb < 1) throw new ArgumentOutOfRangeException(nameof(diskMb), "a disk quota is at least 1 MB");
        _roots = roots;
        DiskMb = diskMb;
        _measurer = measurer ?? FileTreeMeasurer.Instance;
        _clock = clock ?? TimeProvider.System;
        _every = every ?? DefaultEvery;
    }

    public int DiskMb { get; }

    public long LimitBytes => DiskMb * 1024L * 1024L;

    /// <summary>The last finished measure, in bytes (null before the first).</summary>
    public long? LastBytes => _last;

    private SandboxLimitHit Hit => new(SandboxLimitKind.Disk, DiskMb);

    /// <summary>
    /// The supervisor's poll: takes a finished measure's result, starts the next one when it is due and none is running,
    /// and returns the hit when the last finished measure is over the quota. Never blocks.
    /// </summary>
    public SandboxLimitHit? Check()
    {
        if (_measuring is { IsCompleted: true } done)
        {
            _measuring = null;
            if (done.IsCompletedSuccessfully) _last = done.Result;
            _measuredAt = _clock.GetTimestamp();
        }
        if (_last > LimitBytes) return Hit;
        if (_measuring is null && (_measuredAt is not { } at || _clock.GetElapsedTime(at) >= _every))
            _measuring = Task.Run(() => _measurer.Bytes(_roots));
        return null;
    }

    /// <summary>The measure when the run has ended: synchronous (nothing is left to supervise). Null when under the quota or the folders cannot be measured.</summary>
    public SandboxLimitHit? Final()
    {
        try
        {
            _last = _measurer.Bytes(_roots);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        return _last > LimitBytes ? Hit : null;
    }
}
