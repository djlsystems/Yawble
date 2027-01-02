using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>The count of a run's allowlist refusals per host: what the gateway counts, and what is said of it.</summary>
public sealed class RefusedHostTallyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static RefusedHostTally Tally(TimeProvider? clock = null) => new("Alpha/m1", () => null, clock ?? TimeProvider.System);

    private static void Count(RefusedHostTally tally, string host, int times)
    {
        for (var i = 0; i < times; i++) tally.Count(host);
    }

    private static (string, int)[] Refused(RefusedHostTally tally) => [.. tally.Refused().Select(h => (h.Host, h.Count))];

    [Fact]
    public void AHostCountsAsRefusedOftenFromTen_AndANoticeNamesAtMostFive()
    {
        var tally = Tally();
        Count(tally, "a.example.com", 9);
        Assert.Null(tally.TakeNotice());
        Assert.Empty(tally.Refused());

        tally.Count("A.example.com"); // one host in any letter case
        foreach (var i in Enumerable.Range(1, 6)) Count(tally, $"h{i}.example.com", 10 + i);
        var first = tally.TakeNotice()!;
        Assert.Equal(5, first.Split('\n').Length);
        Assert.StartsWith("[refused website] h6.example.com: refused 16 times", first);
        var second = tally.TakeNotice()!;
        Assert.Equal(2, second.Split('\n').Length);
        Assert.Contains("h1.example.com", second);
        Assert.Contains("a.example.com", second);
        Assert.Null(tally.TakeNotice());
    }

    [Fact]
    public void AHostIsNamedAtTheEndOnlyWithinFiveMinutesOfItsLastRefusal_InElapsedTime()
    {
        var clock = new SteppedTimeProvider();
        var tally = Tally(clock);
        Count(tally, "old.example.com", 30);
        clock.Advance(TimeSpan.FromSeconds(200));
        Count(tally, "late.example.com", 10);
        clock.Advance(TimeSpan.FromSeconds(100));
        Assert.Equal([("old.example.com", 30), ("late.example.com", 10)], Refused(tally)); // 300 s and 100 s ago

        clock.JumpWall(TimeSpan.FromDays(1));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([("late.example.com", 10)], Refused(tally));
        Assert.Contains("old.example.com", tally.TakeNotice()); // the agent is still told
        clock.Advance(TimeSpan.FromSeconds(200));
        Assert.Empty(Refused(tally));

        tally.Count("old.example.com"); // refused again: its whole count is said
        Assert.Equal([("old.example.com", 31)], Refused(tally));
    }

    [Fact]
    public void ManyParallelRefusalsAreAllCounted_AndTheNoticeIsTakenOnce()
    {
        var tally = Tally();
        Parallel.For(0, 1000, new ParallelOptions { CancellationToken = Ct }, _ => tally.Count("a.example.com"));
        Assert.Equal([("a.example.com", 1000)], Refused(tally));
        var taken = new string?[32];
        Parallel.For(0, taken.Length, new ParallelOptions { CancellationToken = Ct }, i => taken[i] = tally.TakeNotice());
        Assert.Single(taken, t => t is not null);
    }

    [Theory]
    [InlineData(HostAskOutcome.Denied, "refused 10 times in this run. It is not allowed for this agent: the person denied it in the last 24 hours. " +
        "Stop the command that keeps asking for it and go on without the site, or hand back blocked on api.example.com. Do not try another site.")]
    [InlineData(HostAskOutcome.None, "refused 10 times in this run. It is not allowed for this agent. " +
        "Stop the command that keeps asking for it and go on without the site, or ask for it with request_host.")]
    public void TheNoticeFitsTheAsk(HostAskOutcome state, string rest) =>
        Assert.Equal("api.example.com: " + rest, RefusedHostTally.NoticeLine("api.example.com", 10, false, state));

    [Fact]
    public void AHostNeverAskedAbout_IsNotPointedAtRequestHost()
    {
        var line = RefusedHostTally.NoticeLine("10.0.0.5", 12, false, HostAskOutcome.None);
        Assert.Equal("10.0.0.5: refused 12 times in this run. It is not allowed for this agent, and the person is never asked about it. " +
                     "Stop the command that keeps asking for it and go on without it; do not try to reach it another way.", line);
    }

    [Fact]
    public void AHostReadTheWebReads_IsSaidToBeReadOnly() =>
        Assert.StartsWith("docs.example.com: 10 times refused in this run (it may only be read, with GET and HEAD). It is not allowed for this agent.",
            RefusedHostTally.NoticeLine("docs.example.com", 10, true, HostAskOutcome.Pending));

    [Fact]
    public void TheEndReason_NamesAtMostThreeHosts()
    {
        RefusedHost H(string host, int count, bool since = false) => new(host, count, since);
        Assert.Equal("", RefusedHostTally.Reason([]));
        Assert.Equal("; possible cause: a.com (refused 40 times), b.com (refused 30 times) and c.com (refused 20 times) are not allowed for this agent",
            RefusedHostTally.Reason([H("a.com", 40), H("b.com", 30), H("c.com", 20)]));
        Assert.Equal("; possible cause: a.com (refused 40 times), b.com (refused 30 times), c.com (refused 20 times) and 2 more are not allowed for this agent",
            RefusedHostTally.Reason([H("a.com", 40), H("b.com", 30), H("c.com", 20), H("d.com", 11), H("e.com", 10)]));
        // One of those not named was allowed meanwhile.
        Assert.EndsWith("c.com (refused 20 times) and 1 more were not allowed for this run",
            RefusedHostTally.Reason([H("a.com", 40), H("b.com", 30), H("c.com", 20), H("d.com", 11, since: true)]));
    }

    [Fact]
    public async Task TheGatewayCountsAllowlistMissesByHost_ConnectAndPlainHttp_AndNothingElse()
    {
        await using var f = await GatewayFixture.StartAsync();
        var tally = Tally();
        await using var gateway = f.Host.Start(new RunGatewaySpec(5, "Alpha/m5", GatewayFixture.AllModelVhosts, ["allowed.example.com"], TimeSpan.FromHours(1))
            { RunKey = "run-5", RefusedHosts = tally, NeverConnect = ["floor.example.com"] }, new NoBus());

        async Task Send(string head)
        {
            var (status, _, client) = await ProxyClient.RawAsync(gateway, head + "\r\n\r\n");
            using (client) Assert.Matches("^HTTP/1.1 4", status);
        }

        for (var i = 0; i < 4; i++)
        {
            await Send("CONNECT Api.Example.com:443 HTTP/1.1\r\nHost: api.example.com:443");
            await Send("GET http://api.example.com/x HTTP/1.1\r\nHost: api.example.com\r\nConnection: close");
            await Send("GET http://api.example.com:8080/y HTTP/1.1\r\nHost: api.example.com:8080\r\nConnection: close");
        }
        for (var i = 0; i < 10; i++)
        {
            await Send("CONNECT floor.example.com:443 HTTP/1.1\r\nHost: floor.example.com:443"); // the run's floor
            await Send("GET http://floor.example.com/ HTTP/1.1\r\nHost: floor.example.com\r\nConnection: close");
            await Send("CONNECT api.anthropic.com:443 HTTP/1.1\r\nHost: api.anthropic.com:443"); // a vendor host
            await Send("GET http://api.anthropic.com/ HTTP/1.1\r\nHost: api.anthropic.com\r\nConnection: close");
            await Send("CONNECT bad.example.com:22 HTTP/1.1\r\nHost: bad.example.com:22"); // a port not allowed
            await Send("CONNECT worse.example.com:x HTTP/1.1\r\nHost: worse.example.com");
            await Send("GET http://allowed.example.com/ HTTP/1.1\r\nHost: allowed.example.com\r\nConnection: close"); // plain http, an allowed host
        }

        Assert.Equal([("api.example.com", 12)], Refused(tally));
    }

    [Fact]
    public async Task ReadTheWeb_CountsEveryRefusedRequest_ThoughOnlyTheFirstAsks()
    {
        await using var f = await ReadWebFixture.StartAsync();
        var tally = Tally();
        await using var gateway = f.Host.Start(new RunGatewaySpec(6, "Alpha/m6", GatewayFixture.AllModelVhosts, [], TimeSpan.FromHours(1))
            { RunKey = "run-6", ReadWeb = ReadWebFixture.On, RefusedHosts = tally }, new NoBus());

        for (var i = 0; i < 10; i++)
            Assert.Contains(" 403 ", await f.ReadAsync(gateway, "docs.example.com", "POST / HTTP/1.1\r\nHost: docs.example.com\r\nContent-Length: 0\r\n\r\n"));

        Assert.Equal([("docs.example.com", 10)], Refused(tally));
        Assert.Single(f.Refusals.Calls);
        Assert.Contains("it may only be read", tally.TakeNotice());
    }
}
