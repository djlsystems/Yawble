using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// A Windows sandbox refusal told in plain words, and the Windows version check, against unusual inputs. The texts are
/// sandbox 1.1.0's own (microsoft/mxc at v1.1.0: the ProcessContainer backend's base_container_runner.rs:146-153, sent
/// at :452 and :455-459; models.rs:1211-1215 reports a rejected response as policy_validation, exit code 1).
/// </summary>
public class SandboxRefusalVerifyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>PSEC_BASELINE_UNSUPPORTED_MSG at v1.1.0, verbatim.</summary>
    private const string Baseline =
        "this host does not support the baseline Process Security Environment contract version, so the BaseContainer backend cannot be provided";

    /// <summary>PSEC_ENUMERATE_PATHS_UNSUPPORTED_MSG at v1.1.0 (a version the request raised: enumeratePaths needs PSEC 1.1).</summary>
    private const string EnumerateRaised =
        "processContainer.filesystem.enumeratePaths requires Process Security Environment contract version 1.1 and " +
        "QueryProcessSecurityEnvironmentSupport to advertise PSE_SUPPORT_FS_ENUMERATE; this OS build does not support that policy, " +
        "and enumeration-only access cannot fall back to AppContainer enforcement";

    /// <summary>The other version a request raised, at v1.1.0 (:458).</summary>
    private const string SchemaRaised = "the required Process Security Environment schema version is not supported";

    private static string Line(string code, string message, string extra = "") =>
        "{\"error\":{\"code\":\"" + code + "\",\"message\":\"" + message + "\"" + extra + "}}";

    /// <remarks>
    /// The launch kit's paths are this host's: a launch host told it is Windows refuses a Linux or macOS home
    /// ("/home/...", "/Volumes/...") before any run, so the Windows cases run on a Windows host only.
    /// </remarks>
    private static async Task<LaunchKit> Kit(TargetOs os, string stderr, int exitCode, Func<WindowsBuild?>? build)
    {
        Assert.SkipWhen(os == TargetOs.Windows && !OperatingSystem.IsWindows(),
            "a Windows launch host needs this host's paths to be Windows paths");
        var kit = await LaunchKit.StartAsync(hostWith: (_, host) => host with { Os = os, WindowsBuildNow = build });
        kit.Backend.ExecutorReportsOnStderr = true;
        kit.Backend.Stdout = stderr;
        kit.Backend.Script = async (_, p) => { await Task.Delay(200); p.Exit(exitCode); };
        return kit;
    }

    private static Task<LaunchOutcome> RunOnce(LaunchKit kit) =>
        kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);

    private static readonly Func<WindowsBuild?> Build25H2 = () => new WindowsBuild(26200, 9974);

    private const string Explained25H2 =
        "The sandbox cannot run on this Windows (policy_validation), although this PC has build 26200.9974 and the sandbox lists Windows 11 " +
        "25H2 build 26200.9278 or later. Run Windows Update, then try again; the Health tab in Settings shows the sandbox's own check.";

    // ------------------------------------------------------------------ what maps: the baseline sentence at the start

    public static TheoryData<string, string> BaselineStderr => new()
    {
        { "plain", Line("policy_validation", Baseline) + "\n" },
        { "only the sentence's start", Line("policy_validation", "this host does not support the baseline Process Security Environment contract version") + "\n" },
        { "extended_error and future fields inside error", Line("policy_validation", Baseline, ",\"extended_error\":\"0x80070032\",\"phase\":\"rejected\",\"x\":{\"y\":[1,2]}") + "\n" },
        { "UTF-8 BOM before the line", "\uFEFF" + Line("policy_validation", Baseline) + "\n" },
        { "BOM, then CRLF", "\uFEFF" + Line("policy_validation", Baseline) + "\r\n" },
        { "WARNING line first", "WARNING: proxy support on Windows is best-effort\n" + Line("policy_validation", Baseline) + "\n" },
        { "[INFO] line first", "[INFO] sandbox 1.1.0 starting\n" + Line("policy_validation", Baseline) + "\n" },
        { "a JSON warning envelope first", "{\"warning\":{\"message\":\"proxy best-effort\"}}\n" + Line("policy_validation", Baseline) + "\n" },
        { "BOM, WARNING and [INFO] first", "\uFEFFWARNING: w\r\n[INFO] i\r\n" + Line("policy_validation", Baseline) + "\r\n" },
        { "ConPTY colour codes around the line", "\u001b[0m" + Line("policy_validation", Baseline) + "\u001b[0m\r\n" },
        { "no trailing newline", Line("policy_validation", Baseline) },
        { "leading spaces inside the message (trimmed)", Line("policy_validation", "   " + Baseline) + "\n" },
        { "an earlier bad-request line, the baseline line last", Line("policy_validation", "network.allowedHosts entry 'a b' is not a host name") + "\n" + Line("policy_validation", Baseline) + "\n" },
    };

    [Theory]
    [MemberData(nameof(BaselineStderr))]
    public async Task OnWindows_TheBaselineRefusal_IsExplained(string name, string stderr)
    {
        _ = name;
        await using var kit = await Kit(TargetOs.Windows, stderr, 1, Build25H2);
        var outcome = await RunOnce(kit);
        Assert.Equal(RunEnd.StartFailed, outcome.End);
        Assert.Equal(SandboxRefusalCode.PolicyValidation, outcome.Refusal?.Code);
        Assert.Equal(Explained25H2, outcome.Reason);
    }

    // ------------------------------------------------------------------ what does not map: its own reason stays

    public static TheoryData<string, string, int, string?> NotMapped => new()
    {
        // A version the request raised is the request's fault in 1.1.0: its own reason.
        { "enumeratePaths raised the version", Line("policy_validation", EnumerateRaised) + "\n", 1,
            "the sandbox refused the run (policy_validation): " + EnumerateRaised },
        { "schema version raised", Line("policy_validation", SchemaRaised) + "\n", 1, "the sandbox refused the run (policy_validation): " + SchemaRaised },
        { "a bad request", Line("policy_validation", "deniedPaths entry 'C:' is not absolute") + "\n", 1,
            "the sandbox refused the run (policy_validation): deniedPaths entry 'C:' is not absolute" },
        { "the sentence not at the start", Line("policy_validation", "request rejected: " + Baseline) + "\n", 1,
            "the sandbox refused the run (policy_validation): request rejected: " + Baseline },
        { "the sentence cut short", Line("policy_validation", "this host does not support the baseline Process Security Environment") + "\n", 1,
            "the sandbox refused the run (policy_validation): this host does not support the baseline Process Security Environment" },
        { "a BOM inside the message", Line("policy_validation", "\uFEFF" + Baseline) + "\n", 1, null },
        // An extra top-level key: not the executor's envelope, so no refusal at all.
        { "extra top-level key", "{\"error\":{\"code\":\"policy_validation\",\"message\":\"" + Baseline + "\"},\"phase\":\"rejected\"}\n", 1,
            "the agent CLI exited with code 1" },
        { "extra top-level key first", "{\"phase\":\"rejected\",\"error\":{\"code\":\"policy_validation\",\"message\":\"" + Baseline + "\"}}\n", 1,
            "the agent CLI exited with code 1" },
        { "two envelopes in one object", "{\"error\":{\"code\":\"policy_validation\",\"message\":\"" + Baseline + "\"},\"warning\":{\"message\":\"w\"}}\n", 1,
            "the agent CLI exited with code 1" },
        // The line after prose on the same line is prose.
        { "WARNING on the same line", "WARNING: " + Line("policy_validation", Baseline) + "\n", 1, "the agent CLI exited with code 1" },
        // The exit code disagrees (policy_validation exits 1): the line is the workload's.
        { "exit code -1", Line("policy_validation", Baseline) + "\n", -1, "the agent CLI exited with code -1" },
        { "exit code 0", Line("policy_validation", Baseline) + "\n", 0, null },
        // The baseline text under another code.
        { "baseline text as backend_error", Line("backend_error", Baseline) + "\n", -1, "the sandbox failed (backend_error): " + Baseline },
        { "baseline text as malformed_request", Line("malformed_request", Baseline) + "\n", 1, "the sandbox refused the run (malformed_request): " + Baseline },
        { "code in another case", Line("Policy_Validation", Baseline) + "\n", 1, "the sandbox failed (Policy_Validation): " + Baseline },
        // The workload printed the baseline line, then the executor's own last line is a bad request.
        { "baseline earlier, a bad request last", Line("policy_validation", Baseline) + "\n" + Line("policy_validation", "bad path") + "\n", 1,
            "the sandbox refused the run (policy_validation): bad path" },
        // Non-string message or code: not an envelope.
        { "message not a string", "{\"error\":{\"code\":\"policy_validation\",\"message\":[\"" + Baseline + "\"]}}\n", 1, "the agent CLI exited with code 1" },
    };

    [Theory]
    [MemberData(nameof(NotMapped))]
    public async Task OnWindows_AnythingElse_KeepsItsOwnReason(string name, string stderr, int exitCode, string? reason)
    {
        _ = name;
        await using var kit = await Kit(TargetOs.Windows, stderr, exitCode, Build25H2);
        var outcome = await RunOnce(kit);
        if (reason is not null) Assert.Equal(reason, outcome.Reason);
        Assert.DoesNotContain("Windows Update", outcome.Reason ?? "");
        Assert.DoesNotContain("cannot run on this Windows", outcome.Reason ?? "");
    }

    // ------------------------------------------------------------------ no build read

    [Fact]
    public async Task OnWindows_TheBaselineRefusal_WithNoBuildRead_SaysWhatToDo()
    {
        await using var kit = await Kit(TargetOs.Windows, Line("policy_validation", Baseline) + "\n", 1, () => null);
        var outcome = await RunOnce(kit);
        Assert.Equal(RunEnd.StartFailed, outcome.End);
        Assert.Equal(
            "The sandbox cannot run on this Windows (policy_validation). Yawble needs Windows 11 24H2 build 26100.9278, 25H2 build 26200.9278, " +
            "26H2 build 26300.9550, 26H1 build 28000.2804 or later, by release; this PC's build could not be read. Run Windows Update, then try again.",
            outcome.Reason);
    }

    [Fact]
    public async Task OnWindows_TheBaselineRefusal_WhenTheBuildReadThrows_IsNotHidden()
    {
        // The registry read itself is guarded in ReadThisPc; a fake that returns null on the second read (pre-run read worked).
        var reads = 0;
        await using var kit = await Kit(TargetOs.Windows, Line("policy_validation", Baseline) + "\n", 1,
            () => ++reads == 1 ? new WindowsBuild(26200, 9974) : null);
        var outcome = await RunOnce(kit);
        Assert.Contains("this PC's build could not be read", outcome.Reason);
        Assert.Contains("(policy_validation)", outcome.Reason);
    }

    [Theory]
    [InlineData(26100, 9277, "Yawble needs Windows 11 24H2 build 26100.9278 or later; this PC has build 26100.9277. Run Windows Update, then try again. (the sandbox refused to start: policy_validation)")]
    [InlineData(27000, 1, "The sandbox cannot run on this Windows (policy_validation). This PC has build 27000.1, a release the sandbox does not list (it lists Windows 11 24H2 build 26100.9278, 25H2 build 26200.9278, 26H2 build 26300.9550, 26H1 build 28000.2804 or later). Run Windows Update, then try again.")]
    public void TheBaselineRefusal_NamesTheBuild(int build, int ubr, string expected) =>
        Assert.Equal(expected, WindowsBuildCheck.ExplainRefusal(new SandboxRefusal(SandboxRefusalCode.PolicyValidation, "policy_validation", Baseline), new WindowsBuild(build, ubr)));

    // ------------------------------------------------------------------ the library route

    [Fact]
    public async Task OnWindows_TheLibrarysBaselineRefusal_IsExplained_AndItsRaisedVersionIsNot()
    {
        await using var kit = await Kit(TargetOs.Windows, "", 0, Build25H2);
        kit.Backend.Refuse = new SandboxStartException(11, "raw", SandboxRefusal.FromStatus(11, Baseline));
        Assert.Equal(Explained25H2, (await RunOnce(kit)).Reason);

        kit.Backend.Refuse = new SandboxStartException(11, "raw enumerate", SandboxRefusal.FromStatus(11, EnumerateRaised));
        Assert.Equal("raw enumerate", (await RunOnce(kit)).Reason);

        kit.Backend.Refuse = new SandboxStartException(11, "raw null", SandboxRefusal.FromStatus(11, null));
        Assert.Equal("raw null", (await RunOnce(kit)).Reason);
    }

    // ------------------------------------------------------------------ off Windows nothing changes

    [Theory]
    [InlineData(TargetOs.Linux)]
    [InlineData(TargetOs.MacOS)]
    public async Task OffWindows_NothingIsExplained_EvenWithABuildReader(TargetOs os)
    {
        // The launch kit's paths are this host's: a Linux or macOS host runs its own case (the macOS and Linux
        // commands in the verify notes). Production also wires no build reader off Windows (LaunchWiring.cs:137).
        if (os != TargetOsExtensions.Host) Assert.Skip($"runs on a {os} host");
        var reads = 0;
        Func<WindowsBuild?> build = () => { reads++; return new WindowsBuild(26200, 9974); };
        await using var kit = await Kit(os, Line("policy_validation", Baseline) + "\n", 1, build);
        Assert.Equal("the sandbox refused the run (policy_validation): " + Baseline, (await RunOnce(kit)).Reason);

        kit.Backend.Script = async (_, p) => { await Task.Delay(50); p.Exit(0); };
        kit.Backend.Refuse = new SandboxStartException(4, "raw unavailable", SandboxRefusal.FromStatus(4, "no PSEC"));
        Assert.Equal("raw unavailable", (await RunOnce(kit)).Reason);
        Assert.Equal(0, reads);
    }

    // ------------------------------------------------------------------ the version check's unusual inputs

    [Theory]
    [InlineData(26100, 9278, true)]   // exactly at the minimum
    [InlineData(26100, 9277, false)]  // UBR one below
    [InlineData(26200, 9278, true)]
    [InlineData(26200, 9277, false)]
    [InlineData(26300, 9549, false)]
    [InlineData(26300, 9550, true)]
    [InlineData(28000, 2803, false)]
    [InlineData(28000, 2804, true)]
    [InlineData(22631, 99999, false)] // 23H2, any UBR
    [InlineData(22000, 0, false)]
    [InlineData(26099, 99999, false)] // below the lowest line
    [InlineData(26101, 0, true)]      // unknown line above the lowest
    [InlineData(27000, 0, true)]      // unknown newer line
    [InlineData(99999, 0, true)]
    [InlineData(26200, 9974, true)]   // this PC
    public void TheBuildCheck(int build, int ubr, bool supported) =>
        Assert.Equal(supported, WindowsBuildCheck.Check(new WindowsBuild(build, ubr)).Supported);

    public static TheoryData<object?, object?> UnreadableRegistry => new()
    {
        { "26100", null },           // missing UBR
        { null, 9278 },              // missing CurrentBuild
        { "26100", "9278" },         // UBR as a string (not a DWORD)
        { "26100", 9278L },          // UBR as a QWORD
        { "26100", -1 },             // negative DWORD read as int
        { 26100, 9278 },             // CurrentBuild as a number
        { "26100a", 9278 },
        { " 26100", 9278 },
        { "+26100", 9278 },
        { "-26100", 9278 },
        { "", 9278 },
        { "26100.9278", 9278 },
        { "99999999999", 9278 },     // overflows int
        { "２６１００", 9278 },        // full-width digits
        { new[] { "26100" }, 9278 }, // REG_MULTI_SZ
    };

    [Theory]
    [MemberData(nameof(UnreadableRegistry))]
    public void UnreadableRegistryValues_AreNoBuild(object? currentBuild, object? ubr) =>
        Assert.Null(WindowsBuildCheck.FromRegistry(currentBuild, ubr));

    [Fact]
    public void RegistryValuesAsWindowsStoresThem_AreTheBuild() =>
        Assert.Equal(new WindowsBuild(26200, 9974), WindowsBuildCheck.FromRegistry("26200", 9974));

    [Fact]
    public async Task OnWindows_ATooOldBuild_StopsBeforeTheSandbox_AndAnUnreadableOneDoesNot()
    {
        var spawned = 0;
        await using var old = await Kit(TargetOs.Windows, "", 0, () => new WindowsBuild(22631, 4460));
        old.Backend.Script = async (_, p) => { spawned++; await Task.Delay(50); p.Exit(0); };
        var outcome = await RunOnce(old);
        Assert.Equal(RunEnd.StartFailed, outcome.End);
        Assert.Equal("Yawble needs Windows 11 24H2 build 26100.9278 or later; this PC has build 22631.4460. Run Windows Update, then try again.", outcome.Reason);
        Assert.Equal(0, spawned);

        await using var unread = await Kit(TargetOs.Windows, "", 0, () => null);
        unread.Backend.Script = async (_, p) => { spawned++; await Task.Delay(50); p.Exit(0); };
        Assert.Equal(RunEnd.Completed, (await RunOnce(unread)).End);
        Assert.Equal(1, spawned);
    }

    [Fact]
    public void TheEmbeddedTable_IsTheRepositoryFile()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "windows-builds.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var file = WindowsBuildCheck.Parse(File.ReadAllText(Path.Combine(dir.FullName, "windows-builds.json")));
        Assert.Equal(file, WindowsBuildCheck.Table);
        Assert.Equal("24H2 build 26100.9278, 25H2 build 26200.9278, 26H2 build 26300.9550, 26H1 build 28000.2804", WindowsBuildCheck.Lines());
    }
}
