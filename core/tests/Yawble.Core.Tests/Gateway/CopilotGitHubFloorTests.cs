using System.Text;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// A gateway-held Copilot run never reaches GitHub (or Copilot's own hosts) by CONNECT, whatever the team's network list or
/// Read the web say: its GitHub token is the placeholder, so the gateway refuses the tunnel before the allowlist, without a
/// network ask and without resolving or dialing. The host sign-in mode is not affected. Fakes only (in-memory gateway, fake
/// dialer and DNS); never the real copilot or GitHub.
/// </summary>
public class CopilotGitHubFloorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A team list that would open GitHub and Copilot's hosts in every spelling it may hold.</summary>
    private static readonly IReadOnlyList<string> TeamList =
        ["api.github.com", "github.com", "*.github.com", "api.githubcopilot.com", "example.org"];

    private static async Task<ReadWebFixture> FixtureAsync()
    {
        var f = await ReadWebFixture.StartAsync();
        foreach (var h in new[] { "api.github.com", "github.com", "api.githubcopilot.com", "proxy.individual.githubcopilot.com", "example.org" })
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

    private static async Task AssertTunnelAsync(RunGateway gateway, string host)
    {
        var (status, stream, client) = await ReadWebFixture.ConnectAsync(gateway, host);
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 200", status);
            await stream.WriteAsync("ping"u8.ToArray(), Ct);
            var buf = new byte[4];
            await stream.ReadExactlyAsync(buf, Ct);
            Assert.Equal("ping", Encoding.ASCII.GetString(buf));
        }
    }

    [Fact]
    public void TheFloor_IsGatewayHeldCopilotsOnly()
    {
        Assert.Equal(["api.github.com", "github.com", "githubcopilot.com", "*.githubcopilot.com"],
            AgentPresets.NeverConnectHosts(CredentialMode.CopilotGatewaySignIn));
        foreach (var mode in Enum.GetValues<CredentialMode>().Where(m => m != CredentialMode.CopilotGatewaySignIn))
            Assert.Empty(AgentPresets.NeverConnectHosts(mode));
        // The host sign-in mode keeps its own passthrough to GitHub.
        Assert.Contains("api.github.com", AgentPresets.PassthroughHosts(CredentialMode.CopilotHostSignIn));
        // Nothing the floor refuses is ever added by the gateway-held preset itself.
        Assert.DoesNotContain(AgentPresets.PassthroughHosts(CredentialMode.CopilotGatewaySignIn),
            h => Vhosts.OnRunFloor(h.TrimStart('*', '.'), AgentPresets.NeverConnectHosts(CredentialMode.CopilotGatewaySignIn)));
    }

    [Theory]
    [InlineData("api.github.com", true)]
    [InlineData("API.GITHUB.COM", true)]
    [InlineData("api.github.com.", true)]
    [InlineData("api.github.com..", true)]
    [InlineData(" Api.GitHub.com ", true)]
    [InlineData("github.com", true)]
    [InlineData("GitHub.com.", true)]
    [InlineData("githubcopilot.com", true)]
    [InlineData("api.githubcopilot.com", true)]
    [InlineData("proxy.individual.githubcopilot.com", true)]
    [InlineData("API.GITHUBCOPILOT.COM.", true)]
    // Not GitHub: a look-alike suffix, a sibling under github.com that is not on the list, an unrelated host, empty.
    [InlineData("api.github.com.evil.example", false)]
    [InlineData("notgithub.com", false)]
    [InlineData("evilgithubcopilot.com", false)]
    [InlineData("codeload.github.com", false)]
    [InlineData("example.org", false)]
    [InlineData("", false)]
    [InlineData(".", false)]
    public void OnRunFloor_MatchesEverySpelling(string host, bool refused) =>
        Assert.Equal(refused, Vhosts.OnRunFloor(host, AgentPresets.NeverConnectHosts(CredentialMode.CopilotGatewaySignIn)));

    [Fact]
    public void OnRunFloor_AnEmptyFloorRefusesNothing() => Assert.False(Vhosts.OnRunFloor("api.github.com", []));

    [Theory]
    [InlineData("api.github.com:443")]
    [InlineData("API.GITHUB.COM:443")]
    [InlineData("api.github.com.:443")]
    [InlineData("github.com:443")]
    [InlineData("api.githubcopilot.com:443")]
    [InlineData("proxy.individual.githubcopilot.com:443")]
    public async Task GatewayHeldCopilot_ConnectToGitHub_IsRefusedOverTheTeamList_NothingResolvedDialedOrAsked(string authority)
    {
        await using var f = await FixtureAsync();
        var gateway = f.Run(1, readWeb: null, allowHosts: TeamList, neverConnect: AgentPresets.NeverConnectHosts(CredentialMode.CopilotGatewaySignIn));

        Assert.StartsWith("HTTP/1.1 403", await ConnectStatusAsync(gateway, authority));

        Assert.Empty(f.Dialer.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Empty(f.Refusals.Calls);
        var log = f.Base.Log.Read(1);
        Assert.DoesNotContain(log, e => e.Kind == GatewayEventKinds.ConnectAllowed);
        var denied = Assert.Single(log, e => e.Kind == GatewayEventKinds.ConnectDenied);
        Assert.True(denied.Guardrail);
        Assert.Equal(403, denied.Status);
        Assert.Equal(authority, denied.Target);
        Assert.Contains("sign-in mode", denied.Detail);
    }

    [Fact]
    public async Task GatewayHeldCopilot_TheRefusalTellsTheAgentWhy_AndOtherTeamHostsStillTunnel()
    {
        await using var f = await FixtureAsync();
        var gateway = f.Run(2, readWeb: null, allowHosts: TeamList, neverConnect: AgentPresets.NeverConnectHosts(CredentialMode.CopilotGatewaySignIn));

        var (status, stream, client) = await ProxyClient.RawAsync(gateway, "CONNECT api.github.com:443 HTTP/1.1\r\nHost: api.github.com:443\r\n\r\n");
        using (client)
        {
            Assert.StartsWith("HTTP/1.1 403", status);
            using var reader = new StreamReader(stream);
            var rest = await reader.ReadToEndAsync(Ct);
            // The JSON body escapes the apostrophe, so the words around it are checked.
            Assert.Contains("CONNECT api.github.com:443 refused: api.github.com is not reachable in this run", rest);
            Assert.Contains("the gateway holds the sign-in; no allow list can open it", rest);
        }

        // The floor is only these hosts: the rest of the team's list is unchanged.
        await AssertTunnelAsync(gateway, "example.org");
    }

    [Fact]
    public async Task GatewayHeldCopilot_ReadTheWebOn_DoesNotReadGitHubThroughTheGatewayEither()
    {
        await using var f = await FixtureAsync();
        // Off the team list with Read the web on (GitHub would be read through the gateway), and as a passthrough host.
        var readWeb = f.Run(3, ReadWebFixture.On, allowHosts: [], neverConnect: AgentPresets.NeverConnectHosts(CredentialMode.CopilotGatewaySignIn));
        var passthrough = f.Run(4, new ReadWebTeamSetting(true, ["api.github.com"]), allowHosts: [],
            neverConnect: AgentPresets.NeverConnectHosts(CredentialMode.CopilotGatewaySignIn));

        Assert.StartsWith("HTTP/1.1 403", await ConnectStatusAsync(readWeb, "api.github.com:443"));
        Assert.StartsWith("HTTP/1.1 403", await ConnectStatusAsync(passthrough, "api.github.com:443"));

        Assert.Empty(f.Dialer.Resolved);
        Assert.Empty(f.Dialer.Dialed);
        Assert.Empty(f.Refusals.Calls);
        Assert.DoesNotContain(f.Base.Log.Read(3).Concat(f.Base.Log.Read(4)), e => e.Kind == GatewayEventKinds.ConnectAllowed);
    }

    /// <summary>The launcher's gateway factory gives a run its mode's floor: what a real run starts with.</summary>
    [Theory]
    [InlineData(CredentialMode.CopilotGatewaySignIn, "403")]
    [InlineData(CredentialMode.CopilotHostSignIn, "200")]
    public async Task TheLaunchersGatewayFactory_SetsTheFloorByMode(CredentialMode mode, string expected)
    {
        await using var f = await FixtureAsync();
        var factory = new GatewayRunFactory(f.Host);
        var run = 800L + (int)mode;
        await using var gateway = await factory.StartAsync(new RunIdentity($"rk-{run}", run, null, "Alpha", "m1", AgentCli.Copilot, mode,
            [.. TeamList, .. AgentPresets.PassthroughHosts(mode)], TimeSpan.FromHours(1), null, new NoBus()), new RunActivity(TimeProvider.System), Ct);

        await using var stream = await ProxyClient.ConnectAsync(gateway.Port);
        var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes("yawble:" + gateway.RunToken));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"CONNECT api.github.com:443 HTTP/1.1\r\nHost: api.github.com:443\r\nProxy-Authorization: Basic {auth}\r\n\r\n"), Ct);
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one, Ct) == 1 && one[0] != '\n') if (one[0] != '\r') line.Append((char)one[0]);

        Assert.StartsWith($"HTTP/1.1 {expected}", line.ToString());
        Assert.Empty(f.Refusals.Calls);
    }

    [Fact]
    public async Task CopilotHostSignIn_StillReachesGitHub()
    {
        await using var f = await FixtureAsync();
        // The host sign-in run's allowlist is the team's plus the preset's passthrough hosts, and it has no floor.
        var gateway = f.Run(5, readWeb: null, allowHosts: [.. AgentPresets.PassthroughHosts(CredentialMode.CopilotHostSignIn)],
            neverConnect: AgentPresets.NeverConnectHosts(CredentialMode.CopilotHostSignIn));

        await AssertTunnelAsync(gateway, "api.github.com");
        Assert.Contains(f.Base.Log.Read(5), e => e.Kind == GatewayEventKinds.ConnectAllowed && e.Target == "api.github.com:443");
    }
}
