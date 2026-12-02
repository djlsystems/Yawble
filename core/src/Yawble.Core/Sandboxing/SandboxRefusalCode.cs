namespace Yawble.Core.Sandboxing;

/// <summary>
/// Why the sandbox refused or failed a request: the executor's structured error code (sandbox release 1.1.0,
/// microsoft/mxc docs/development/architecture/versioning.md "Error Contract"). wxc-exec writes it on stderr as
/// <c>{"error":{"code":"backend_unavailable",...}}</c>; the in-process library returns the same codes as its
/// MXC_STATUS_* value. Code that explains a refusal to the person switches on this, never on the message text.
/// </summary>
public enum SandboxRefusalCode
{
    /// <summary>A code this build does not know (a newer sandbox), or a status outside the contract.</summary>
    Unknown = 0,

    /// <summary>malformed_request: the request did not parse against the contract.</summary>
    MalformedRequest,

    /// <summary>unsupported_containment: this sandbox cannot run that containment at all (another OS, or not built in).</summary>
    UnsupportedContainment,

    /// <summary>unsupported_phase: a lifecycle phase the backend does not have.</summary>
    UnsupportedPhase,

    /// <summary>
    /// backend_unavailable: the HOST cannot run it, and no change to the request helps. On Windows this is a build
    /// without native ProcessContainer (PSEC) support; 1.1.0 refuses such a host before the workload starts.
    /// </summary>
    BackendUnavailable,

    /// <summary>malformed_id: a lifecycle id was malformed.</summary>
    MalformedId,

    /// <summary>stale_id: a lifecycle id referred to state that is gone.</summary>
    StaleId,

    /// <summary>not_provisioned: the container was not provisioned.</summary>
    NotProvisioned,

    /// <summary>not_started: the container was not started.</summary>
    NotStarted,

    /// <summary>already_started: the container was already started.</summary>
    AlreadyStarted,

    /// <summary>already_stopped: the container was already stopped.</summary>
    AlreadyStopped,

    /// <summary>policy_validation: the REQUEST asks for something the backend refuses; a different request succeeds.</summary>
    PolicyValidation,

    /// <summary>backend_error: the runtime failed, possibly during an accepted run.</summary>
    BackendError,
}

/// <summary>The wire strings and MXC_STATUS_* values of <see cref="SandboxRefusalCode"/>, both ways.</summary>
public static class SandboxRefusalCodes
{
    private static readonly (SandboxRefusalCode Code, string Wire, int Status)[] Table =
    [
        (SandboxRefusalCode.MalformedRequest, "malformed_request", 1),
        (SandboxRefusalCode.UnsupportedContainment, "unsupported_containment", 2),
        (SandboxRefusalCode.UnsupportedPhase, "unsupported_phase", 3),
        (SandboxRefusalCode.BackendUnavailable, "backend_unavailable", 4),
        (SandboxRefusalCode.MalformedId, "malformed_id", 5),
        (SandboxRefusalCode.StaleId, "stale_id", 6),
        (SandboxRefusalCode.NotProvisioned, "not_provisioned", 7),
        (SandboxRefusalCode.NotStarted, "not_started", 8),
        (SandboxRefusalCode.AlreadyStarted, "already_started", 9),
        (SandboxRefusalCode.AlreadyStopped, "already_stopped", 10),
        (SandboxRefusalCode.PolicyValidation, "policy_validation", 11),
        (SandboxRefusalCode.BackendError, "backend_error", 12),
    ];

    /// <summary>The code for a wire string ("backend_unavailable"); Unknown for anything else.</summary>
    public static SandboxRefusalCode FromWire(string? wire)
    {
        foreach (var row in Table)
            if (string.Equals(row.Wire, wire, StringComparison.Ordinal)) return row.Code;
        return SandboxRefusalCode.Unknown;
    }

    /// <summary>The code for an MXC_STATUS_* value of the native library; Unknown for 0 and the FFI-local 100+ values.</summary>
    public static SandboxRefusalCode FromStatus(int status)
    {
        foreach (var row in Table)
            if (row.Status == status) return row.Code;
        return SandboxRefusalCode.Unknown;
    }

    /// <summary>The wire string ("backend_unavailable"); "unknown" for Unknown.</summary>
    public static string Wire(this SandboxRefusalCode code)
    {
        foreach (var row in Table)
            if (row.Code == code) return row.Wire;
        return "unknown";
    }

    /// <summary>
    /// The executor's exit code for this code: -1 when the host or the runtime is at fault (backend_unavailable,
    /// backend_error), 1 for every refusal of the request itself.
    /// </summary>
    public static int ExitCode(this SandboxRefusalCode code) =>
        code is SandboxRefusalCode.BackendUnavailable or SandboxRefusalCode.BackendError ? -1 : 1;

    /// <summary>
    /// True when the sandbox refuses before any workload starts (every code but backend_error, which can also come
    /// from an accepted run).
    /// </summary>
    public static bool RefusedBeforeLaunch(this SandboxRefusalCode code) =>
        code is not (SandboxRefusalCode.Unknown or SandboxRefusalCode.BackendError);
}
