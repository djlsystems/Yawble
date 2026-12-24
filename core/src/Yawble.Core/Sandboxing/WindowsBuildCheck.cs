using System.Text.Json;

namespace Yawble.Core.Sandboxing;

/// <summary>A Windows build: CurrentBuild and UBR (the update revision), as "26100.9278".</summary>
public readonly record struct WindowsBuild(int Build, int Ubr)
{
    public override string ToString() => $"{Build}.{Ubr}";
}

/// <summary>One release line of the table: its CurrentBuild and the lowest UBR the sandbox runs on.</summary>
public sealed record WindowsReleaseLine(string Release, int Build, int Ubr)
{
    /// <summary>"24H2 build 26100.9278", as the messages name it.</summary>
    public string Needs => $"{Release} build {Build}.{Ubr}";
}

/// <summary>
/// <paramref name="Needed"/>: the line this PC's build is checked against (its own, or the lowest for an older build); null
/// for a release line the table does not list. <paramref name="Message"/>: what to tell the person when not supported.
/// </summary>
public sealed record WindowsBuildVerdict(bool Supported, WindowsBuild Current, WindowsReleaseLine? Needed, string? Message);

/// <summary>
/// The Windows builds the sandbox's ProcessContainer needs (windows-builds.json at the repository root, embedded here; the
/// installer's check, packaging/nsis-include.mjs, is built from the same file). Taken from microsoft/mxc
/// docs/backends/process-container/os-version-support.md at the table's sandbox release. A build of a listed line below
/// its UBR, or below the lowest line, is too old; a line the table does not list, above the lowest, is newer and passes.
/// The table is a quick hint: the sandbox's own refusal (<see cref="ExplainRefusal"/>) is what decides.
/// </summary>
public static class WindowsBuildCheck
{
    public const string ResourceName = "Yawble.Core.windows-builds.json";

    /// <summary>Where Windows keeps CurrentBuild (REG_SZ) and UBR (REG_DWORD), under HKLM.</summary>
    public const string RegistryKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    /// <summary>
    /// The sandbox's refusal codes that mean "this host cannot run it", whatever the request (microsoft/mxc
    /// docs/development/architecture/versioning.md, Error Contract, at v1.1.0): backend_unavailable (a missing host
    /// capability such as no native PSEC) and unsupported_containment (the backend is not available here).
    /// </summary>
    public static IReadOnlyList<string> HostRefusalCodes { get; } = ["backend_unavailable", "unsupported_containment"];

    private static readonly Lazy<IReadOnlyList<WindowsReleaseLine>> s_table = new(() =>
    {
        using var stream = typeof(WindowsBuildCheck).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"{ResourceName} is not embedded in the core");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    });

    /// <summary>The embedded table, lowest build first.</summary>
    public static IReadOnlyList<WindowsReleaseLine> Table => s_table.Value;

    /// <summary>The table's release lines from windows-builds.json's text, lowest build first.</summary>
    public static IReadOnlyList<WindowsReleaseLine> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var lines = doc.RootElement.GetProperty("lines").EnumerateArray()
            .Select(l => new WindowsReleaseLine(l.GetProperty("release").GetString()!, l.GetProperty("build").GetInt32(), l.GetProperty("ubr").GetInt32()))
            .OrderBy(l => l.Build).ToList();
        if (lines.Count == 0) throw new InvalidDataException("windows-builds.json lists no release line");
        if (lines.Select(l => l.Build).Distinct().Count() != lines.Count) throw new InvalidDataException("windows-builds.json lists a build twice");
        return lines;
    }

    /// <summary>The person-facing message for a build below what its line needs.</summary>
    public static string TooOld(WindowsReleaseLine needed, WindowsBuild current) =>
        $"Yawble needs Windows 11 {needed.Needs} or later; this PC has build {current}. Run Windows Update, then try again.";

    public static WindowsBuildVerdict Check(WindowsBuild current, IReadOnlyList<WindowsReleaseLine>? table = null)
    {
        table ??= Table;
        var lowest = table[0];
        var line = table.FirstOrDefault(l => l.Build == current.Build);
        if (line is not null)
            return current.Ubr < line.Ubr ? new(false, current, line, TooOld(line, current)) : new(true, current, line, null);
        if (current.Build < lowest.Build) return new(false, current, lowest, TooOld(lowest, current));
        return new(true, current, null, null);
    }

    /// <summary>"24H2 build 26100.9278, 25H2 build 26200.9278, ...": every line the sandbox lists.</summary>
    public static string Lines(IReadOnlyList<WindowsReleaseLine>? table = null) => string.Join(", ", (table ?? Table).Select(l => l.Needs));

    /// <summary>
    /// The plain message for the sandbox's structured refusal on Windows (ProcessContainer), or null when
    /// <paramref name="code"/> (the wire code, e.g. "backend_unavailable") is not one that says this host cannot run it.
    /// <paramref name="current"/> is this PC's build (null when it could not be read).
    /// </summary>
    public static string? ExplainRefusal(string? code, WindowsBuild? current, IReadOnlyList<WindowsReleaseLine>? table = null) =>
        code is null || !HostRefusalCodes.Contains(code, StringComparer.Ordinal) ? null : Explain(code, current, table);

    /// <summary>
    /// The start of the message sandbox 1.1.0 refuses a host with when the host has the PSEC API set but not its baseline
    /// contract version (microsoft/mxc at v1.1.0: the ProcessContainer backend's base_container_runner.rs:151,
    /// PSEC_BASELINE_UNSUPPORTED_MSG, sent at :452 as a rejected response). 1.1.0 reports a rejected response as
    /// policy_validation (FailurePhase::error_code, models.rs:1213), the code that otherwise means a bad request; the
    /// error line has no phase field, so only this message tells it apart.
    /// </summary>
    public const string BaselineUnsupportedMessage = "this host does not support the baseline Process Security Environment contract version";

    /// <summary>
    /// Whether the sandbox's refusal says this host cannot run it: backend_unavailable, unsupported_containment, or
    /// 1.1.0's policy_validation whose message is <see cref="BaselineUnsupportedMessage"/>. Any other policy_validation is
    /// the request's fault and is not.
    /// </summary>
    public static bool IsHostRefusal(SandboxRefusal? refusal) => refusal?.Code switch
    {
        SandboxRefusalCode.BackendUnavailable or SandboxRefusalCode.UnsupportedContainment => true,
        SandboxRefusalCode.PolicyValidation => refusal.Message.StartsWith(BaselineUnsupportedMessage, StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    /// <summary>
    /// The plain message for the sandbox's parsed refusal (<see cref="SandboxDiagnostics"/>, or the in-process library's
    /// status), or null when it is none (the app's own problem) or does not say this host cannot run it
    /// (<see cref="IsHostRefusal"/>). The message names the code the sandbox sent.
    /// </summary>
    public static string? ExplainRefusal(SandboxRefusal? refusal, WindowsBuild? current, IReadOnlyList<WindowsReleaseLine>? table = null) =>
        refusal is not null && IsHostRefusal(refusal) ? Explain(refusal.WireCode, current, table) : null;

    private static string Explain(string code, WindowsBuild? current, IReadOnlyList<WindowsReleaseLine>? table)
    {
        table ??= Table;
        if (current is not { } build)
            return $"The sandbox cannot run on this Windows ({code}). Yawble needs Windows 11 {Lines(table)} or later, by release; " +
                   "this PC's build could not be read. Run Windows Update, then try again.";
        var verdict = Check(build, table);
        if (!verdict.Supported) return verdict.Message + $" (the sandbox refused to start: {code})";
        return verdict.Needed is { } line
            ? $"The sandbox cannot run on this Windows ({code}), although this PC has build {build} and the sandbox lists Windows 11 " +
              $"{line.Needs} or later. Run Windows Update, then try again; the Health tab in Settings shows the sandbox's own check."
            : $"The sandbox cannot run on this Windows ({code}). This PC has build {build}, a release the sandbox does not list " +
              $"(it lists Windows 11 {Lines(table)} or later). Run Windows Update, then try again.";
    }

    /// <summary>The wire code of an MXC_STATUS_* value that says this host cannot run the sandbox, else null.</summary>
    public static string? HostRefusalCode(int status) => status switch
    {
        NativeSandbox.StatusBackendUnavailable => "backend_unavailable",
        NativeSandbox.StatusUnsupportedContainment => "unsupported_containment",
        _ => null,
    };

    /// <summary>This PC's build from the registry (HKLM, 64-bit view), or null off Windows or when it cannot be read.</summary>
    public static WindowsBuild? ReadThisPc()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.OpenSubKey(RegistryKey);
            return FromRegistry(key?.GetValue("CurrentBuild"), key?.GetValue("UBR"));
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    /// <summary>The build from the two registry values as Windows stores them (CurrentBuild a string, UBR a DWORD); null when either is missing or not a number.</summary>
    public static WindowsBuild? FromRegistry(object? currentBuild, object? ubr)
    {
        if (currentBuild is not string s || !int.TryParse(s, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var build)) return null;
        return ubr is int u && u >= 0 ? new WindowsBuild(build, u) : null;
    }
}
