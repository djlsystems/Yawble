using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.AgentCommands;

/// <summary>
/// Sandbox 1.1.0's structured diagnostics: wxc-exec writes each error as one {"error":{"code","message"}} line on stderr and
/// exits with the code's exit code; warnings are {"warning":{"message"}} lines. All input here is fake text, never a real
/// sandbox.
/// </summary>
public class SandboxDiagnosticsTests
{
    private const string Unavailable =
        """{"error":{"code":"backend_unavailable","message":"ProcessContainer requires native PSEC support on this host","remediation":"install the latest Windows update"}}""";

    [Theory]
    [InlineData("malformed_request", SandboxRefusalCode.MalformedRequest, 1, 1)]
    [InlineData("unsupported_containment", SandboxRefusalCode.UnsupportedContainment, 2, 1)]
    [InlineData("unsupported_phase", SandboxRefusalCode.UnsupportedPhase, 3, 1)]
    [InlineData("backend_unavailable", SandboxRefusalCode.BackendUnavailable, 4, -1)]
    [InlineData("malformed_id", SandboxRefusalCode.MalformedId, 5, 1)]
    [InlineData("stale_id", SandboxRefusalCode.StaleId, 6, 1)]
    [InlineData("not_provisioned", SandboxRefusalCode.NotProvisioned, 7, 1)]
    [InlineData("not_started", SandboxRefusalCode.NotStarted, 8, 1)]
    [InlineData("already_started", SandboxRefusalCode.AlreadyStarted, 9, 1)]
    [InlineData("already_stopped", SandboxRefusalCode.AlreadyStopped, 10, 1)]
    [InlineData("policy_validation", SandboxRefusalCode.PolicyValidation, 11, 1)]
    [InlineData("backend_error", SandboxRefusalCode.BackendError, 12, -1)]
    public void EveryContractCodeMapsBothWays(string wire, SandboxRefusalCode code, int status, int exitCode)
    {
        Assert.Equal(code, SandboxRefusalCodes.FromWire(wire));
        Assert.Equal(code, SandboxRefusalCodes.FromStatus(status));
        Assert.Equal(wire, code.Wire());
        Assert.Equal(exitCode, code.ExitCode());
        Assert.Equal(code != SandboxRefusalCode.BackendError, code.RefusedBeforeLaunch());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Backend_Unavailable")]
    [InlineData("backend unavailable")]
    [InlineData("future_code")]
    public void AnUnknownWireCodeIsUnknown(string? wire) => Assert.Equal(SandboxRefusalCode.Unknown, SandboxRefusalCodes.FromWire(wire));

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(13)]
    [InlineData(100)]
    [InlineData(102)]
    public void SuccessAndFfiLocalStatusesAreNoRefusal(int status)
    {
        Assert.Equal(SandboxRefusalCode.Unknown, SandboxRefusalCodes.FromStatus(status));
        Assert.Null(SandboxRefusal.FromStatus(status, "x"));
        Assert.False(SandboxRefusalCode.Unknown.RefusedBeforeLaunch());
    }

    [Fact]
    public void AnErrorLineIsReadWithItsFields()
    {
        var lines = SandboxDiagnostics.Parse(
            "some prose the backend still prints\n" +
            """{"error":{"code":"backend_unavailable","message":"no PSEC","operation":"CreateProcessSecurityEnvironment","nativeCode":"0x80070032","remediation":"update Windows","details":{"k":1}}}""" + "\r\n");
        var error = Assert.Single(lines.Errors);
        Assert.Equal(SandboxRefusalCode.BackendUnavailable, error.Code);
        Assert.Equal("backend_unavailable", error.WireCode);
        Assert.Equal("no PSEC", error.Message);
        Assert.Equal("CreateProcessSecurityEnvironment", error.Operation);
        Assert.Equal("0x80070032", error.NativeCode);
        Assert.Equal("update Windows", error.Remediation);
        Assert.Empty(lines.Warnings);
    }

    [Fact]
    public void WarningsAreReadInOrder()
    {
        var lines = SandboxDiagnostics.Parse(
            """{"warning":{"message":"first"}}""" + "\n" + "workload text\n" + """{"warning":{"message":"second"}}""");
        Assert.Equal(["first", "second"], lines.Warnings);
        Assert.Empty(lines.Errors);
    }

    [Theory]
    [InlineData("""{"error":{"code":"backend_error"}}""")] // no message
    [InlineData("""{"error":{"message":"no code"}}""")]
    [InlineData("""{"error":{"code":"","message":"empty code"}}""")]
    [InlineData("""{"error":{"code":4,"message":"a number"}}""")]
    [InlineData("""{"error":"backend_unavailable"}""")]
    [InlineData("""{"error":{"code":"backend_unavailable","message":"x"},"result":{}}""")] // not an envelope of one key
    [InlineData("""[{"error":{"code":"backend_unavailable","message":"x"}}]""")]
    [InlineData("""{"error":{"code":"backend_unavailable","message":"x"}""")] // cut short
    [InlineData("""prefix {"error":{"code":"backend_unavailable","message":"x"}}""")]
    [InlineData("Error: backend_unavailable: ProcessContainer requires native PSEC support")] // prose is never read
    [InlineData("""{"warning":{"text":"no message"}}""")]
    public void AnythingButAWellFormedLineIsIgnored(string line)
    {
        var lines = SandboxDiagnostics.Parse(line);
        Assert.Empty(lines.Errors);
        Assert.Empty(lines.Warnings);
    }

    [Theory]
    [InlineData("\uFEFF")]            // a byte-order mark at the start of the stream
    [InlineData("  \uFEFF ")]         // after whitespace
    [InlineData("\u001b[0m\uFEFF")]   // after a terminal reset
    public void AByteOrderMarkBeforeTheLineIsSkipped(string before)
    {
        var error = Assert.Single(SandboxDiagnostics.Parse(before + Unavailable + "\n").Errors);
        Assert.Equal(SandboxRefusalCode.BackendUnavailable, error.Code);
        Assert.Equal(SandboxRefusalCode.BackendUnavailable, SandboxDiagnostics.ExecutorRefusal(before + Unavailable, -1)?.Code);
    }

    [Fact]
    public void AWarningLineBeforeTheErrorLineLeavesItTheExecutors()
    {
        var output = "WARNING: proxy support on Windows is best-effort\n[INFO] starting\n" + Unavailable + "\n";
        Assert.Equal(SandboxRefusalCode.BackendUnavailable, SandboxDiagnostics.ExecutorRefusal(output, -1)?.Code);
        // On the same line as the prose, it is prose.
        Assert.Null(SandboxDiagnostics.ExecutorRefusal("WARNING: " + Unavailable, -1));
    }

    [Fact]
    public void AnUnknownCodeKeepsItsWireString()
    {
        var error = Assert.Single(SandboxDiagnostics.Parse("""{"error":{"code":"quota_exceeded","message":"x"}}""").Errors);
        Assert.Equal(SandboxRefusalCode.Unknown, error.Code);
        Assert.Equal("quota_exceeded", error.WireCode);
    }

    [Fact]
    public void ControlCharactersAreRemovedAndLongTextIsCut()
    {
        var message = "line one\\nline two\\u001b[31m" + new string('x', 2000);
        var error = Assert.Single(SandboxDiagnostics.Parse("""{"error":{"code":"backend_error","message":""" + "\"" + message + "\"}}").Errors);
        Assert.DoesNotContain('\n', error.Message);
        Assert.DoesNotContain('\u001b', error.Message);
        Assert.True(error.Message.Length <= SandboxDiagnostics.MaxText);
    }

    [Fact]
    public void AnErrorLineOnAConPtyIsReadThroughItsEscapeSequences()
    {
        var terminal = "\u001b[?25l\u001b]0;wxc-exec\u0007\u001b[31m" + Unavailable + "\u001b[0m\r\n\u001b[?25h";
        var refusal = SandboxDiagnostics.ExecutorRefusal(terminal, -1);
        Assert.NotNull(refusal);
        Assert.Equal(SandboxRefusalCode.BackendUnavailable, refusal.Code);
    }

    [Fact]
    public void TheExecutorsRefusalIsTheLastErrorThatAgreesWithTheExitCode()
    {
        var output = "agent output\n" + """{"error":{"code":"policy_validation","message":"earlier"}}""" + "\n" + Unavailable + "\n";
        var refusal = SandboxDiagnostics.ExecutorRefusal(output, -1);
        Assert.NotNull(refusal);
        Assert.Equal(SandboxRefusalCode.BackendUnavailable, refusal.Code);
        Assert.Equal("install the latest Windows update", refusal.Remediation);
    }

    [Theory]
    [InlineData(1)]    // backend_unavailable exits -1: an exit code of 1 is not the executor's refusal
    [InlineData(0)]
    [InlineData(137)]
    [InlineData(null)]
    public void AnErrorLineThatDisagreesWithTheExitCodeIsNotTheExecutors(int? exitCode) =>
        Assert.Null(SandboxDiagnostics.ExecutorRefusal(Unavailable + "\n", exitCode));

    [Fact]
    public void ARequestRefusalExitsOne()
    {
        var line = """{"error":{"code":"policy_validation","message":"deniedPaths is not supported"}}""";
        Assert.Equal(SandboxRefusalCode.PolicyValidation, SandboxDiagnostics.ExecutorRefusal(line, 1)?.Code);
        Assert.Null(SandboxDiagnostics.ExecutorRefusal(line, -1));
    }

    [Fact]
    public void OnlyTheOutputsTailIsSearched()
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(Unavailable + "\n" + new string('y', SandboxDiagnostics.TailBytes) + "\n");
        Assert.Null(SandboxDiagnostics.ExecutorRefusal(bytes, -1));
        var near = System.Text.Encoding.UTF8.GetBytes(new string('y', SandboxDiagnostics.TailBytes) + "\n" + Unavailable + "\n");
        Assert.Equal(SandboxRefusalCode.BackendUnavailable, SandboxDiagnostics.ExecutorRefusal(near, -1)?.Code);
    }

    [Fact]
    public void NoOutputIsNoRefusal()
    {
        Assert.Null(SandboxDiagnostics.ExecutorRefusal("", -1));
        Assert.Null(SandboxDiagnostics.ExecutorRefusal((string?)null, -1));
        Assert.Null(SandboxDiagnostics.ExecutorRefusal("agent failed\n", -1));
    }

    [Fact]
    public void DescribeSaysWhoRefusedAndTheCode()
    {
        var refusal = SandboxDiagnostics.ExecutorRefusal(Unavailable, -1)!;
        Assert.Equal("the sandbox refused the run (backend_unavailable): ProcessContainer requires native PSEC support on this host (install the latest Windows update)",
            refusal.Describe());
        var failed = new SandboxRefusal(SandboxRefusalCode.BackendError, "backend_error", "boom", NativeCode: "0x80004005");
        Assert.Equal("the sandbox failed (backend_error): boom [0x80004005]", failed.Describe());
    }

    [Fact]
    public void TheInProcessLibrarysStatusCarriesItsCode()
    {
        var refusal = SandboxRefusal.FromStatus(4, "Bubblewrap (bwrap) is not installed", remediation: "install bubblewrap");
        Assert.NotNull(refusal);
        Assert.Equal(SandboxRefusalCode.BackendUnavailable, refusal.Code);
        Assert.Equal("backend_unavailable", refusal.WireCode);
        Assert.Equal("install bubblewrap", refusal.Remediation);
        Assert.Equal("the sandbox refused the request (status 4, backend_unavailable): no bwrap (install bubblewrap)",
            SandboxStreamingAbi.Describe(4, "no bwrap", "install bubblewrap"));
        Assert.Equal("the sandbox refused the request (status 102): panic", SandboxStreamingAbi.Describe(102, "panic", null));
    }

    [Fact]
    public void TheCoresOwnStartFailureCarriesNoRefusal()
    {
        Assert.Null(new SandboxStartException(4, "wxc-exec.exe is missing at C:\\x").Refusal);
        Assert.Null(new SandboxStartException(NativeSandboxBackend.PreflightStatus, NativeSandboxBackend.MissingGrantsReason + "/x").Refusal);
    }

    [Fact]
    public void OnlyTheWindowsExecutorReportsOnStderr()
    {
        Assert.True(((ISandboxBackend)new WxcExecBackend("C:\\none\\wxc-exec.exe", Path.Combine(TestTemp.Root, "wxc-requests"))).ExecutorReportsOnStderr);
        Assert.False(((ISandboxBackend)new NativeSandboxBackend()).ExecutorReportsOnStderr);
    }
}
