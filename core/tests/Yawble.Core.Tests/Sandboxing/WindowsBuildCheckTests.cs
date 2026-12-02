using System.Text.RegularExpressions;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.AgentCommands;

/// <summary>
/// The Windows build check (windows-builds.json, embedded): per release line below, at and above its minimum, an older
/// build, a newer unlisted line, the sandbox's refusal codes, Doctor and the launcher's check before a run. Fake build
/// values only: the real registry is never read.
/// </summary>
public class WindowsBuildCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, int, int> Lines => new()
    {
        { "24H2", 26100, 9278 },
        { "25H2", 26200, 9278 },
        { "26H2", 26300, 9550 },
        { "26H1", 28000, 2804 },
    };

    [Fact]
    public void TheTableIsTheSandboxReleasesProcessIsolationColumn_EmbeddedFromTheRepositoryFile()
    {
        Assert.Equal(
            [new("24H2", 26100, 9278), new("25H2", 26200, 9278), new("26H2", 26300, 9550), new("26H1", 28000, 2804)],
            WindowsBuildCheck.Table);
        var file = File.ReadAllText(Path.Combine(Binaries.RepoRoot, "windows-builds.json"));
        Assert.Equal(WindowsBuildCheck.Parse(file), WindowsBuildCheck.Table);
        Assert.Contains("\"sandboxRelease\": \"1.1.0\"", file);
        Assert.Contains("microsoft/mxc/blob/v1.1.0/docs/backends/process-container/os-version-support.md", file);
    }

    [Fact]
    public void DeployingMd_ListsTheTablesBuilds()
    {
        var doc = File.ReadAllText(Path.Combine(Binaries.RepoRoot, "docs", "deploying.md"));
        var rows = Regex.Matches(doc, @"^\s*\| (\d\dH\d) \| (\d+)\.(\d+) \|\s*$", RegexOptions.Multiline)
            .Select(m => new WindowsReleaseLine(m.Groups[1].Value, int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value))).ToList();
        Assert.Equal(WindowsBuildCheck.Table, rows);
        Assert.DoesNotContain("August 2026 update", doc);
    }

    [Theory]
    [MemberData(nameof(Lines))]
    public void BelowItsLinesMinimum_IsTooOld_WithThatLinesNumbers(string release, int build, int ubr)
    {
        var v = WindowsBuildCheck.Check(new WindowsBuild(build, ubr - 1));
        Assert.False(v.Supported);
        Assert.Equal(release, v.Needed!.Release);
        Assert.Equal($"Yawble needs Windows 11 {release} build {build}.{ubr} or later; this PC has build {build}.{ubr - 1}. Run Windows Update, then try again.", v.Message);
        Assert.False(WindowsBuildCheck.Check(new WindowsBuild(build, 0)).Supported);
    }

    [Theory]
    [MemberData(nameof(Lines))]
    public void AtAndAboveItsLinesMinimum_IsSupported(string release, int build, int ubr)
    {
        foreach (var u in new[] { ubr, ubr + 1, ubr + 5000 })
        {
            var v = WindowsBuildCheck.Check(new WindowsBuild(build, u));
            Assert.True(v.Supported, $"{build}.{u}");
            Assert.Equal(release, v.Needed!.Release);
            Assert.Null(v.Message);
        }
    }

    [Theory]
    [InlineData(22631, 9999)] // 23H2
    [InlineData(19045, 5000)] // Windows 10 22H2
    [InlineData(26099, 99999)]
    public void ABuildUnderTheLowestLine_IsTooOld_Naming24H2(int build, int ubr)
    {
        var v = WindowsBuildCheck.Check(new WindowsBuild(build, ubr));
        Assert.False(v.Supported);
        Assert.Equal($"Yawble needs Windows 11 24H2 build 26100.9278 or later; this PC has build {build}.{ubr}. Run Windows Update, then try again.", v.Message);
    }

    [Theory]
    [InlineData(26120)] // a line between the listed ones
    [InlineData(27000)]
    [InlineData(28001)]
    [InlineData(29500)]
    public void AnUnlistedNewerLine_PassesWhateverItsUbr(int build)
    {
        var v = WindowsBuildCheck.Check(new WindowsBuild(build, 1));
        Assert.True(v.Supported);
        Assert.Null(v.Needed);
    }

    [Fact]
    public void AnotherTable_GivesOtherNumbers()
    {
        var table = WindowsBuildCheck.Parse("""{ "lines": [ { "release": "27H2", "build": 30000, "ubr": 100 } ] }""");
        Assert.Equal("Yawble needs Windows 11 27H2 build 30000.100 or later; this PC has build 30000.99. Run Windows Update, then try again.",
            WindowsBuildCheck.Check(new WindowsBuild(30000, 99), table).Message);
        Assert.Throws<InvalidDataException>(() => WindowsBuildCheck.Parse("""{ "lines": [] }"""));
        Assert.Throws<InvalidDataException>(() => WindowsBuildCheck.Parse(
            """{ "lines": [ { "release": "24H2", "build": 1, "ubr": 1 }, { "release": "25H2", "build": 1, "ubr": 2 } ] }"""));
    }

    [Fact]
    public void TheRegistryValues_AreReadAsWindowsStoresThem()
    {
        Assert.Equal(new WindowsBuild(26100, 9278), WindowsBuildCheck.FromRegistry("26100", 9278));
        Assert.Null(WindowsBuildCheck.FromRegistry(null, 9278));
        Assert.Null(WindowsBuildCheck.FromRegistry("26100", null));
        Assert.Null(WindowsBuildCheck.FromRegistry(26100, 9278));       // CurrentBuild is REG_SZ
        Assert.Null(WindowsBuildCheck.FromRegistry("26100", "9278"));   // UBR is REG_DWORD
        Assert.Null(WindowsBuildCheck.FromRegistry(" 26100", 9278));
        Assert.Null(WindowsBuildCheck.FromRegistry("-1", 9278));
        Assert.Equal(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", WindowsBuildCheck.RegistryKey);
    }

    // ------------------------------------------------------------------ the sandbox's refusal

    [Theory]
    [InlineData("backend_unavailable")]
    [InlineData("unsupported_containment")]
    public void AHostRefusal_OnATooOldBuild_SaysTheBuildItNeeds(string code)
    {
        Assert.Equal(
            $"Yawble needs Windows 11 25H2 build 26200.9278 or later; this PC has build 26200.8000. Run Windows Update, then try again. (the sandbox refused to start: {code})",
            WindowsBuildCheck.ExplainRefusal(code, new WindowsBuild(26200, 8000)));
    }

    [Fact]
    public void AHostRefusal_OnAListedBuild_StillNamesTheBuilds()
    {
        var m = WindowsBuildCheck.ExplainRefusal("backend_unavailable", new WindowsBuild(26100, 9300))!;
        Assert.Contains("this PC has build 26100.9300", m);
        Assert.Contains("24H2 build 26100.9278 or later", m);
        Assert.Contains("Run Windows Update", m);
    }

    [Fact]
    public void AHostRefusal_OnAnUnlistedBuild_OrAnUnreadableOne_ListsEveryLine()
    {
        var lines = "24H2 build 26100.9278, 25H2 build 26200.9278, 26H2 build 26300.9550, 26H1 build 28000.2804";
        var unlisted = WindowsBuildCheck.ExplainRefusal("backend_unavailable", new WindowsBuild(27000, 5))!;
        Assert.Contains("This PC has build 27000.5", unlisted);
        Assert.Contains(lines, unlisted);
        var unreadable = WindowsBuildCheck.ExplainRefusal("unsupported_containment", null)!;
        Assert.Contains(lines, unreadable);
        Assert.Contains("could not be read", unreadable);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("policy_validation")]
    [InlineData("backend_error")]
    [InlineData("malformed_request")]
    [InlineData("Backend_Unavailable")]
    public void OtherCodes_AreNotAboutTheHost(string? code) =>
        Assert.Null(WindowsBuildCheck.ExplainRefusal(code, new WindowsBuild(19045, 1)));

    /// <summary>Sandbox 1.1.0's message for a host without the PSEC baseline contract (base_container_runner.rs:151), sent as policy_validation.</summary>
    private const string BaselineUnsupported =
        "this host does not support the baseline Process Security Environment contract version, so the BaseContainer backend cannot be provided";

    [Theory]
    [InlineData(SandboxRefusalCode.BackendUnavailable, "Windows ProcessContainer is unavailable: PSEC is not enabled", true)]
    [InlineData(SandboxRefusalCode.UnsupportedContainment, "the engine does not support it", true)]
    [InlineData(SandboxRefusalCode.PolicyValidation, BaselineUnsupported, true)]
    [InlineData(SandboxRefusalCode.PolicyValidation, BaselineUnsupported + " (0x80070032)", true)] // extended_error folded in
    [InlineData(SandboxRefusalCode.PolicyValidation, "network.allowedHosts entry 'a b' is not a host name", false)]
    [InlineData(SandboxRefusalCode.PolicyValidation, "the required Process Security Environment schema version is not supported", false)]
    [InlineData(SandboxRefusalCode.PolicyValidation, "the request says: " + BaselineUnsupported, false)] // not at the start
    [InlineData(SandboxRefusalCode.PolicyValidation, "", false)]
    [InlineData(SandboxRefusalCode.BackendError, BaselineUnsupported, false)]
    [InlineData(SandboxRefusalCode.MalformedRequest, "x", false)]
    [InlineData(SandboxRefusalCode.Unknown, BaselineUnsupported, false)]
    public void OnlyARefusalAboutTheHost_IsExplained(SandboxRefusalCode code, string message, bool host)
    {
        var refusal = new SandboxRefusal(code, code.Wire(), message);
        Assert.Equal(host, WindowsBuildCheck.IsHostRefusal(refusal));
        var explained = WindowsBuildCheck.ExplainRefusal(refusal, new WindowsBuild(26100, 9300));
        if (!host) { Assert.Null(explained); return; }
        Assert.StartsWith($"The sandbox cannot run on this Windows ({code.Wire()}), although this PC has build 26100.9300", explained);
    }

    [Fact]
    public void NoRefusal_IsNotExplained()
    {
        Assert.False(WindowsBuildCheck.IsHostRefusal(null));
        Assert.Null(WindowsBuildCheck.ExplainRefusal((SandboxRefusal?)null, new WindowsBuild(26100, 9300)));
    }

    [Fact]
    public void TheBaselineRefusal_OnATooOldBuild_SaysTheBuild_AndNamesTheCodeSent()
    {
        var refusal = new SandboxRefusal(SandboxRefusalCode.PolicyValidation, "policy_validation", BaselineUnsupported);
        Assert.Equal(
            "Yawble needs Windows 11 24H2 build 26100.9278 or later; this PC has build 26100.1. Run Windows Update, then try again. (the sandbox refused to start: policy_validation)",
            WindowsBuildCheck.ExplainRefusal(refusal, new WindowsBuild(26100, 1)));
    }

    [Fact]
    public void TheFfiStatuses_MapToTheirWireCodes()
    {
        Assert.Equal("backend_unavailable", WindowsBuildCheck.HostRefusalCode(NativeSandbox.StatusBackendUnavailable));
        Assert.Equal("unsupported_containment", WindowsBuildCheck.HostRefusalCode(NativeSandbox.StatusUnsupportedContainment));
        Assert.Null(WindowsBuildCheck.HostRefusalCode(NativeSandbox.StatusPolicyValidation));
        Assert.Null(WindowsBuildCheck.HostRefusalCode(NativeSandbox.StatusSuccess));
    }

    // ------------------------------------------------------------------ Doctor

    private sealed class FakeSystem(WindowsBuild? build, string? launcherProblem = null) : IDoctorSystem
    {
        public string QuickCheck() => "ok";
        public IReadOnlyList<string> AppliedMigrations() => [];
        public IReadOnlyList<string> ShippedMigrations() => [];
        public long FreeBytesOnDataDrive() => 1L << 40;
        public IReadOnlyDictionary<string, long> TeamFolderSizes() => new Dictionary<string, long>();
        public long LogBytes() => 0;
        public SandboxState Sandbox() => new(launcherProblem, "done", null, null);
        public LinkState Link() => new("off", null);
        public WindowsBuild? WindowsBuild() => build;
    }

    private static async Task<DoctorCheck> Sandbox(WindowsBuild? build, string? launcherProblem = null) =>
        (await new DoctorService(new FakeSystem(build, launcherProblem), null, null, null, null, null).RunAsync(Ct)).Single(c => c.Id == "sandbox");

    [Theory]
    [MemberData(nameof(Lines))]
    public async Task Doctor_FailsTheSandboxLine_BelowALinesMinimum_AndSaysWhy(string release, int build, int ubr)
    {
        var c = await Sandbox(new WindowsBuild(build, ubr - 1));
        Assert.Equal(DoctorStatus.Fail, c.Status);
        Assert.StartsWith($"Yawble needs Windows 11 {release} build {build}.{ubr} or later; this PC has build {build}.{ubr - 1}.", c.Detail);
        Assert.Contains("sandbox launcher available", c.Detail);
    }

    [Theory]
    [MemberData(nameof(Lines))]
    public async Task Doctor_ShowsTheBuild_AtItsLinesMinimum(string release, int build, int ubr)
    {
        var c = await Sandbox(new WindowsBuild(build, ubr));
        Assert.Equal(DoctorStatus.Ok, c.Status);
        Assert.StartsWith($"Windows build {build}.{ubr} (the sandbox needs {release} build {build}.{ubr} or later)", c.Detail);
    }

    [Fact]
    public async Task Doctor_AnOlderBuild_AndANewerUnlistedOne_AndNone()
    {
        var old = await Sandbox(new WindowsBuild(22631, 4000));
        Assert.Equal(DoctorStatus.Fail, old.Status);
        Assert.StartsWith("Yawble needs Windows 11 24H2 build 26100.9278 or later; this PC has build 22631.4000.", old.Detail);

        var newer = await Sandbox(new WindowsBuild(29500, 1));
        Assert.Equal(DoctorStatus.Ok, newer.Status);
        Assert.StartsWith("Windows build 29500.1 (a release newer than the sandbox's list)", newer.Detail);

        var none = await Sandbox(null); // off Windows, or unreadable: no Windows line at all
        Assert.Equal(DoctorStatus.Ok, none.Status);
        Assert.StartsWith("sandbox launcher available", none.Detail);
    }

    [Fact]
    public async Task Doctor_ATooOldBuild_IsNamedBeforeALauncherProblem()
    {
        var c = await Sandbox(new WindowsBuild(26100, 1), "wxc-exec.exe is missing");
        Assert.Equal(DoctorStatus.Fail, c.Status);
        Assert.StartsWith("Yawble needs Windows 11 24H2 build 26100.9278 or later; this PC has build 26100.1.", c.Detail);
        Assert.EndsWith("the sandbox launcher is not available: wxc-exec.exe is missing", c.Detail);
        var ok = await Sandbox(new WindowsBuild(26100, 9278), "wxc-exec.exe is missing");
        Assert.Equal("the sandbox launcher is not available: wxc-exec.exe is missing", ok.Detail);
    }

    // ------------------------------------------------------------------ the launcher, before a run

    [Fact]
    public async Task OnWindows_ARunOnATooOldBuild_DoesNotStart_AndSaysWhichBuildItNeeds()
    {
        var reads = 0;
        await using var kit = await LaunchKit.StartAsync(hostWith: (_, host) =>
            host with { Os = TargetOs.Windows, WindowsBuildNow = () => { reads++; return new WindowsBuild(26200, 9277); } });

        var outcome = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);

        Assert.Equal(RunEnd.StartFailed, outcome.End);
        Assert.Equal("Yawble needs Windows 11 25H2 build 26200.9278 or later; this PC has build 26200.9277. Run Windows Update, then try again.", outcome.Reason);
        Assert.Empty(kit.Backend.Requests);
        Assert.Equal(1, reads);
    }

    [Fact]
    public async Task ARunOnASupportedBuild_Starts()
    {
        await using var kit = await LaunchKit.StartAsync(hostWith: (_, host) =>
            host with { WindowsBuildNow = () => new WindowsBuild(26200, 9278) });
        kit.Backend.Script = (_, process) => { process.Exit(0); return Task.CompletedTask; };

        var outcome = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);

        Assert.Equal(RunEnd.Completed, outcome.End);
        Assert.Single(kit.Backend.Requests);
    }

    [Fact]
    public async Task OffWindows_TheBuildIsNeverAskedFor()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("this host is Windows: the check runs here");
        var reads = 0;
        await using var kit = await LaunchKit.StartAsync(hostWith: (_, host) =>
            host with { WindowsBuildNow = () => { reads++; return new WindowsBuild(19045, 1); } });
        kit.Backend.Script = (_, process) => { process.Exit(0); return Task.CompletedTask; };

        var outcome = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hi", null), Ct);

        Assert.Equal(RunEnd.Completed, outcome.End);
        Assert.Equal(0, reads);
    }
}
