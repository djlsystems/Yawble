namespace Yawble.Core.Launch;

/// <summary>A run limit the sandbox host enforces.</summary>
public enum SandboxLimitKind { Memory, Cpu, Processes, Disk }

/// <summary>The limit a run hit and was stopped at: Limit is in MB (Memory, Disk), percent (Cpu) or a count (Processes).</summary>
public readonly record struct SandboxLimitHit(SandboxLimitKind Kind, long Limit)
{
    /// <summary>The run's end reason, exactly as the person reads it.</summary>
    public string Reason => Kind switch
    {
        SandboxLimitKind.Memory => $"stopped: memory limit ({Limit} MB)",
        SandboxLimitKind.Cpu => $"stopped: CPU limit ({Limit}%)",
        SandboxLimitKind.Processes => $"stopped: process limit ({Limit})",
        SandboxLimitKind.Disk => $"stopped: disk quota ({Limit} MB)",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind)),
    };
}
