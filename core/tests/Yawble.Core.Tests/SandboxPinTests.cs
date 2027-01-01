using Yawble.Core.Sandboxing;
using Yawble.SandboxCheck;
using Xunit;

namespace Yawble.Core.Tests;

public class SandboxPinTests
{
    [Fact]
    public void ProbeRequestIsContract100WithTelemetryOff()
    {
        var r = SandboxPin.ProbeRequest();
        Assert.Equal("1.0.0", r["version"]!.GetValue<string>());
        Assert.False(r["telemetry"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("deny", r["network"]!["egress"]!["default"]!.GetValue<string>());
        Assert.True(r["ui"]!["disable"]!.GetValue<bool>());
    }

    [Fact]
    public void TheTypedSdkEmitsContract100()
    {
        Assert.Equal("1.0.0", SandboxContractProbe.SdkContract());
    }

    [Theory]
    [InlineData("1.0.1", false)]
    [InlineData("1.0.1-rc1", true)]
    [InlineData("1.1.0-alpha", true)]
    public void PrereleaseVersionsAreRecognised(string version, bool prerelease) =>
        Assert.Equal(prerelease, ReleaseGate.IsPrerelease(version));

    [Fact]
    public void ProbeFailsWhenThePinnedRequestIsRejected()
    {
        var verdict = SandboxContractProbe.Check(_ => new NativeSandbox.Outcome(NativeSandbox.StatusMalformedRequest, 0, "unsupported"), () => 0);
        Assert.False(verdict.Ok);
        Assert.Contains("no longer accepts", verdict.Summary);
    }

    [Fact]
    public void ProbeFailsWhenItCannotDiscriminate()
    {
        var verdict = SandboxContractProbe.Check(_ => new NativeSandbox.Outcome(NativeSandbox.StatusSuccess, 0, null), () => 0);
        Assert.False(verdict.Ok);
        Assert.Contains("cannot discriminate", verdict.Summary);
    }

    [Fact]
    public void RealNativeParserAcceptsThePinAndRejectsTheControls()
    {
        // Calls libmxc_ffi from the restored package. On a host without a usable backend the pinned request
        // is parsed and then fails with a backend error, which still counts as accepted.
        var verdict = SandboxContractProbe.Check(NativeSandbox.RunJson);
        Assert.True(verdict.Ok, verdict.Summary);
    }

    [Fact]
    public async Task OfflineGatePassesForTheCommittedPins()
    {
        var root = ReleaseGate.FindRepoRoot(AppContext.BaseDirectory)!;
        var report = await ReleaseGate.RunAsync(root, offline: true, new HttpClient());
        Assert.False(report.Failed, string.Join("\n", report.Lines.Select(l => $"{l.Level} {l.Text}")));
    }

    [Fact]
    public async Task ARefusedProxyOnNuGetIsReportedWithoutItsSignIn() =>
        await AssertProxySignInHidden("api.nuget.org", "could not read NuGet metadata:");

    [Fact]
    public async Task ARefusedProxyOnGitHubIsReportedWithoutItsSignIn() =>
        await AssertProxySignInHidden("api.github.com", "could not read GitHub release ");

    private static async Task AssertProxySignInHidden(string refusedHost, string failure)
    {
        var root = ReleaseGate.FindRepoRoot(AppContext.BaseDirectory)!;
        using var http = new HttpClient(new RefusingProxy(refusedHost));

        var report = await ReleaseGate.RunAsync(root, offline: false, http,
            _ => new NativeSandbox.Outcome(NativeSandbox.StatusSuccess, 0, null), () => 0);

        Assert.All(report.Lines, l =>
        {
            Assert.DoesNotContain("made-up-user", l.Text);
            Assert.DoesNotContain("made-up-password", l.Text);
        });
        var line = Assert.Single(report.Lines, l => l.Text.StartsWith(failure, StringComparison.Ordinal));
        Assert.Equal(Level.Fail, line.Level);
        Assert.Contains("'http://***@proxy.invalid:8080/'", line.Text);
        Assert.Contains("status code '403'", line.Text);
    }

    /// <summary>Fails the requests to one host the way .NET does when the proxy refuses the tunnel; answers the rest with an empty object.</summary>
    private sealed class RefusingProxy(string refusedHost) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.RequestUri!.Host == refusedHost
                ? throw new HttpRequestException("The proxy tunnel request to proxy 'http://made-up-user:made-up-password@proxy.invalid:8080/' failed with status code '403'.")
                : Task.FromResult(new HttpResponseMessage { Content = new StringContent("""{"versions":[],"prerelease":false,"draft":false}""") });
    }
}
