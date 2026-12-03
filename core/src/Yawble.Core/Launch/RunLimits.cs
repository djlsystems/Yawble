using Yawble.Core.Sandboxing;

namespace Yawble.Core.Launch;

/// <summary>
/// A run's memory, process-count and CPU limits on its job, from the compiled request's compute block (a null field is
/// no limit). Memory and process count are hard limits: hitting one stops the run, reported as that limit. CPU is a
/// throttle (a hard cap on the job's CPU rate): the run goes slower, it is never stopped for it.
/// </summary>
public sealed class RunLimits : IDisposable
{
    private readonly IComputeLimits _job;
    private readonly ComputeLimits? _compute;

    private RunLimits(IComputeLimits job, ComputeLimits? compute)
    {
        _job = job;
        _compute = compute;
    }

    /// <summary>The limit the run hit first; null while it has hit none.</summary>
    public SandboxLimitHit? Hit { get; private set; }

    /// <summary>Sets every limit <paramref name="compute"/> carries on <paramref name="job"/> (null: none of them).</summary>
    public static RunLimits Apply(IComputeLimits job, ComputeLimits? compute)
    {
        try
        {
            job.SetLimits(
                compute?.MemoryMb is { } mb ? (ulong)Math.Max(1, mb) * 1024 * 1024 : null,
                compute?.MaxProcesses is { } n ? (uint)Math.Max(1, n) : null);
            job.SetCpuRateHardCap(compute?.CpuPercent is { } pct ? (uint)Math.Clamp(pct, 1, 100) * 100 : null);
        }
        catch
        {
            job.Dispose();
            throw;
        }
        return new RunLimits(job, compute);
    }

    /// <summary>Reads every message the job has posted; returns the limit hit (the first one stays).</summary>
    public SandboxLimitHit? Poll()
    {
        while (_job.NextMessage() is { } message)
        {
            Hit ??= message switch
            {
                JobLimitMessage.JobMemoryLimit when _compute?.MemoryMb is { } mb => new SandboxLimitHit(SandboxLimitKind.Memory, mb),
                JobLimitMessage.ActiveProcessLimit when _compute?.MaxProcesses is { } n => new SandboxLimitHit(SandboxLimitKind.Processes, n),
                _ => null,
            };
        }
        return Hit;
    }

    public void Dispose() => _job.Dispose();
}

/// <summary>
/// A run with limits on its job: when the job reports a memory or process-count hit, the whole tree is killed and the
/// exit carries the hit (<see cref="SandboxExit.Limit"/>).
/// </summary>
public sealed class LimitedSandboxProcess(ISandboxProcess inner, RunLimits limits) : ISandboxProcess
{
    private bool _killed;

    public int Id => inner.Id;
    public Stream? Output => inner.Output;
    public Stream? Error => inner.Error;
    public Stream? Input => inner.Input;

    public SandboxExit? TryWait()
    {
        var exit = inner.TryWait();
        // Read after the exit check: a message the job posted before the run ended is seen with that exit.
        var hit = limits.Poll();
        if (exit is { } done) return done with { Limit = hit };
        if (hit is not null && !_killed)
        {
            _killed = true;
            inner.Kill();
        }
        return null;
    }

    public void Kill() => inner.Kill();

    public void KillForTimeout() => inner.KillForTimeout();

    public void Resize(PtySize size) => inner.Resize(size);

    public void Dispose()
    {
        inner.Dispose();
        limits.Dispose();
    }
}

/// <summary>
/// A backend that puts the compute block's limits on the run itself (Windows: the job that holds wxc-exec.exe). The
/// launcher starts every run on such a backend through these.
/// </summary>
public interface IComputeLimitedBackend
{
    /// <summary><see cref="ISandboxBackend.Spawn"/> with <paramref name="compute"/>'s limits on the run.</summary>
    ISandboxProcess Spawn(string requestJson, ComputeLimits? compute);

    /// <summary><see cref="ISandboxBackend.SpawnWithPty"/> with <paramref name="compute"/>'s limits on the run.</summary>
    ISandboxProcess SpawnWithPty(string requestJson, PtySize size, ComputeLimits? compute);
}
