namespace Yawble.Core.Launch;

public enum SandboxLimitKind { Memory, Cpu, Processes, Disk }

public readonly record struct SandboxLimitHit(SandboxLimitKind Kind, long Limit)
{
    public string Reason => Kind switch
    {
        SandboxLimitKind.Memory => $"stopped: memory limit ({Limit} MB)",
        SandboxLimitKind.Cpu => $"stopped: CPU limit ({Limit}%)",
        SandboxLimitKind.Processes => $"stopped: process limit ({Limit})",
        SandboxLimitKind.Disk => $"stopped: disk quota ({Limit} MB)",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind)),
    };
}
