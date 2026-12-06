namespace Yawble.Core.Launch;

/// <summary>
/// The job calls the run limits make, over the one Windows Job Object that holds a run's wxc-exec.exe and everything it
/// starts (<see cref="WindowsComputeLimits"/>). <see cref="WindowsRunLimits"/> decides what to set and what a message means.
/// </summary>
public interface IComputeLimits : IDisposable
{
    /// <summary>
    /// Sets the job's hard limits (JOB_OBJECT_LIMIT_JOB_MEMORY, JOB_OBJECT_LIMIT_ACTIVE_PROCESS); null leaves that limit
    /// off. Kill-on-close stays on.
    /// </summary>
    void SetLimits(ulong? jobMemoryBytes, uint? activeProcesses);

    /// <summary>The CPU rate hard cap in 1/100 of a percent of all the machine's processors (1..10000); null sets none.</summary>
    void SetCpuRateHardCap(uint? cpuRate);

    /// <summary>Non-blocking: the next limit message the job has posted, or null when there is none now.</summary>
    JobLimitMessage? NextMessage();

    /// <summary>Every process in the job now (nested jobs included); null when the job cannot be read.</summary>
    IReadOnlyList<int>? ProcessIds() => null;
}

/// <summary>A job's limit notification (JOB_OBJECT_MSG_JOB_MEMORY_LIMIT, JOB_OBJECT_MSG_ACTIVE_PROCESS_LIMIT).</summary>
public enum JobLimitMessage { JobMemoryLimit, ActiveProcessLimit }
