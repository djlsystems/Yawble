namespace Yawble.Core.Sandboxing;

/// <summary>
/// What the sandbox itself sends, as facts. Release 1.1.0's Windows executor writes four Required diagnostic
/// events to its <c>Microsoft.MXC</c> provider, routed to Microsoft's collection group, for every request of a supported
/// contract (1.0.0 included). The request's <c>telemetry.enabled: false</c> (<see cref="SandboxPin.TelemetryEnabled"/>),
/// consent and administrative policy do not stop them; it turns off only the optional events. Linux (Bubblewrap) and
/// macOS (Seatbelt) builds send no telemetry. Source: microsoft/mxc v1.1.0 docs/development/architecture/telemetry.md
/// and the v1.1.0 release notes ("Windows diagnostic data"). The System panel shows <see cref="Summary"/>; docs/architecture.md
/// ("What the sandbox sends") has the same list.
/// </summary>
public static class SandboxTelemetry
{
    /// <summary>The four Required events, in the order the sandbox's documentation lists them.</summary>
    public static IReadOnlyList<string> RequiredEvents { get; } =
        ["MXC.ExecutionStart", "MXC.ExecutionEnd", "MXC.Error", "MXC.ProcessExited"];

    /// <summary>The fields those events carry, in words (telemetry.md: Part C, ExecutionStart/End, Error, M-ETW-1).</summary>
    public const string Fields =
        "the sandbox's version and channel, whether it is a debug build, a random session id, the sandbox kind and backend, " +
        "the outcome, exit code, duration, failure category or error category, the lifecycle phase, the learning-mode " +
        "setting, and for a process that exited, the sandbox's own identity for it and its process id";

    /// <summary>
    /// The sandbox's own names for the fields it fills in itself (telemetry.md; docs/architecture.md has them per event).
    /// The repository's name check allows exactly these, so a new one is added here and there together.
    /// </summary>
    public static IReadOnlyList<string> FieldNames { get; } =
    [
        "mxc.session_id", "mxc.sandbox_kind", "mxc.backend", "mxc.capture_denials", "mxc.outcome", "mxc.exit_code",
        "mxc.duration_ms", "mxc.failure_reason", "mxc.phase", "mxc.error_type",
    ];

    /// <summary>What they never carry (telemetry.md: "Data inventory", "ETW privacy and collection contract").</summary>
    public const string NeverSent =
        "no command lines, environment values, file paths, user names, credentials, program output or error text";

    /// <summary>The sentence the System panel shows beside the request contract.</summary>
    public static string Summary { get; } =
        $"On Windows, every sandboxed run sends Microsoft four diagnostic events ({string.Join(", ", RequiredEvents)}), " +
        $"even with the request's telemetry off: {Fields}; {NeverSent}. On Linux and macOS the sandbox sends no telemetry.";
}
