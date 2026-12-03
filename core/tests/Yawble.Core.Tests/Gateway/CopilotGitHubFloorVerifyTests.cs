using Yawble.Core.Gateway;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// The gateway-held Copilot floor against other spellings of a CONNECT and other team lists: a bracketed authority, mixed
/// case with a trailing dot, a team list that opens GitHub only by wildcard or apex, Read the web with GitHub as a
/// passthrough host, and a Copilot subdomain. Every other sign-in mode keeps reaching a host its team list allows.
/// Fakes only (in-memory gateway, fake dialer and DNS).
/// </summary>
public class CopilotGitHubFloorVerifyTests
{
    private static IReadOnlyList<string> Floor => AgentPresets.NeverConnectHosts(CredentialMode.CopilotGatewaySignIn);

    private static async Task<ReadWebFixture> FixtureAsync()
    {
        var f = await ReadWebFixture.StartAsync();
        foreach (var h in new[] { "api.github.com", "github.com", "codeload.github.com", "githubcopilot.com", "telemetry.enterprise.githubcopilot.com", "example.org" })
            f.Dialer.Name(h, [ReadWebDialer.Public]);
        f.Dialer.Server = ReadWebDialer.EchoAsync;
        return f;
    }

    private static async Task<string> ConnectStatusAsync(RunGateway gateway, string authority)
    {
        var (status, _, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n\r\n");
        client.Dispose();
        return status;
    }

    [Theory]
    [InlineData("[api.github.com]:443", "api.github.com")]
    [InlineData("Api.GitHub.Com.:443", "api.github.com")]
    [InlineData("API.GITHUB.COM:443", "*.github.com")]
    [InlineData("api.github.com:443", "*.github.com")]
    [InlineData("github.com:443", "github.com")]
    [InlineData("GITHUB.COM.:443", "github.com")]
    [InlineData("githubcopilot.com:443", "*.githubcopilot.com")]
    [InlineData("githubcopilot.com:443", "githubcopilot.com")]
    [InlineData("telemetry.enterprise.githubcopilot.com:443", "*.githubcopilot.com")]
    [InlineData("telemetry.enterprise.githubcopilot.com:443", "telemetry.enterprise.githubcopilot.com")]
    public async Task GatewayHeld_EachSpelling_IsRefusedWhateverTheTeamListSays(string authority, string teamEntry)
    {
        await using var f = await FixtureAsync();
        var gateway = f.Run(41, readWeb: null, allowHosts: [teamEntry], neverConnect: Floor);

        Assert.StartsWith("HTTP/1.1 403", await ConnectStatusAsync(gateway, authority));
        Assert.Empty(f.Dialer.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Empty(f.Refusals.Calls);
        var log = f.Base.Log.Read(41);
        Assert.DoesNotContain(log, e => e.Kind == GatewayEventKinds.ConnectAllowed);
        // A host name in brackets is not an IPv6 literal, so it is refused as a malformed authority before the floor.
        var reason = authority.StartsWith('[') ? "malformed authority" : "sign-in mode";
        Assert.Contains(log, e => e.Kind == GatewayEventKinds.ConnectDenied && e.Detail is { } d && d.Contains(reason));
    }

    [Theory]
    [InlineData("Api.GitHub.Com.:443")]
    [InlineData("telemetry.enterprise.githubcopilot.com:443")]
    public async Task GatewayHeld_ReadTheWebWithGitHubAsPassthrough_StillRefuses(string authority)
    {
        await using var f = await FixtureAsync();
        var gateway = f.Run(42, new ReadWebTeamSetting(true, ["api.github.com", "*.githubcopilot.com"]), allowHosts: [], neverConnect: Floor);

        Assert.StartsWith("HTTP/1.1 403", await ConnectStatusAsync(gateway, authority));
        Assert.Empty(f.Dialer.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Empty(f.Refusals.Calls);
        Assert.DoesNotContain(f.Base.Log.Read(42), e => e.Kind == GatewayEventKinds.ConnectAllowed);
    }

    [Fact]
    public async Task GatewayHeld_ASiblingUnderAWildcardEntry_AndOtherHosts_StillTunnel()
    {
        await using var f = await FixtureAsync();
        var gateway = f.Run(43, readWeb: null, allowHosts: ["*.github.com", "example.org"], neverConnect: Floor);

        Assert.StartsWith("HTTP/1.1 200", await ConnectStatusAsync(gateway, "codeload.github.com:443"));
        Assert.StartsWith("HTTP/1.1 200", await ConnectStatusAsync(gateway, "example.org:443"));
        Assert.StartsWith("HTTP/1.1 403", await ConnectStatusAsync(gateway, "api.github.com:443"));
    }

    /// <summary>Every mode but gateway-held Copilot has no floor: a team list that allows GitHub still opens it.</summary>
    [Theory]
    [MemberData(nameof(OtherModes))]
    public async Task EveryOtherMode_ANormalAllowStillPasses(CredentialMode mode)
    {
        await using var f = await FixtureAsync();
        var run = 500L + (int)mode;
        var gateway = f.Run(run, readWeb: null, allowHosts: ["api.github.com", "*.githubcopilot.com"], neverConnect: AgentPresets.NeverConnectHosts(mode));

        Assert.StartsWith("HTTP/1.1 200", await ConnectStatusAsync(gateway, "api.github.com:443"));
        Assert.StartsWith("HTTP/1.1 200", await ConnectStatusAsync(gateway, "telemetry.enterprise.githubcopilot.com:443"));
        Assert.Equal(2, f.Base.Log.Read(run).Count(e => e.Kind == GatewayEventKinds.ConnectAllowed));
    }

    public static TheoryData<CredentialMode> OtherModes()
    {
        var data = new TheoryData<CredentialMode>();
        foreach (var m in Enum.GetValues<CredentialMode>().Where(m => m != CredentialMode.CopilotGatewaySignIn)) data.Add(m);
        return data;
    }
}
