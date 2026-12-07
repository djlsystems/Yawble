namespace Yawble.Core.Launch;

/// <summary>The one hard limit the core ends a run at, besides its timeouts: the disk quota (<see cref="DiskQuota"/>).</summary>
public enum SandboxLimitKind { Disk }

public readonly record struct SandboxLimitHit(SandboxLimitKind Kind, long Limit)
{
    public string Reason => Kind switch
    {
        SandboxLimitKind.Disk => $"stopped: disk quota ({Limit} MB)",
        _ => throw new ArgumentOutOfRangeException(nameof(Kind)),
    };
}
