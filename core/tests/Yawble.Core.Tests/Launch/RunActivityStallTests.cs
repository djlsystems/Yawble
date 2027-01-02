using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Tests.Gateway;
using Xunit;
using ManualClock = Yawble.Core.Tests.Board.TimelineCalculatorTests.ManualClock;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Stalled means the agent showed no sign of work for 10 minutes. A model request going out or streaming back
/// is a sign of work: a run that talks to the model without calling the bus is working, not stalled, even
/// when its last bus call is 15 minutes old and it makes model requests every few seconds. The idle watchdog waits
/// for a bus call or a complete answer all the same.
/// </summary>
public class RunActivityStallTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 18, 20, 36, 0, TimeSpan.Zero);

    [Fact]
    public void ModelRequestsEveryFewMinutes_AreNotAStall()
    {
        var clock = new ManualClock(T0);
        var activity = new RunActivity(clock);
        activity.Touch(); // a progress call
        for (var i = 0; i < 5; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(3));
            activity.Saw(); // a model request
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        activity.Touch(); // the next progress call, 16 minutes after the first
        Assert.Empty(activity.Spans(clock.GetUtcNow()).Stalls);
    }

    [Fact]
    public void TenQuietMinutes_StillAStall_EvenAfterAModelRequest()
    {
        var clock = new ManualClock(T0);
        var activity = new RunActivity(clock);
        activity.Saw();
        clock.Advance(TimeSpan.FromMinutes(12));
        activity.Touch();
        var stall = Assert.Single(activity.Spans(clock.GetUtcNow()).Stalls);
        Assert.Equal(T0, stall.Start);
        Assert.Equal(T0.AddMinutes(12), stall.End);

        // An open stall is measured from the last model request too.
        clock.Advance(TimeSpan.FromMinutes(2));
        activity.Saw();
        clock.Advance(TimeSpan.FromMinutes(11));
        var open = activity.Spans(clock.GetUtcNow()).Stalls;
        Assert.Equal(2, open.Count);
        Assert.Equal(T0.AddMinutes(14), open[1].Start);
    }

    [Fact]
    public void OnlyACompleteAnswer_ResetsTheIdleWatchdog()
    {
        var clock = new ManualClock(T0);
        var activity = new RunActivity(clock);
        activity.Touch();
        clock.Advance(TimeSpan.FromMinutes(5));
        activity.Saw();
        var answered = activity.ModelRequest();
        var failing = activity.ModelRequest();
        Assert.Equal(TimeSpan.FromMinutes(5), activity.Idle);

        answered(null);
        Assert.Equal(TimeSpan.Zero, activity.Idle);
        Assert.Equal("last seen: an answer from the model at 2026-11-18 20:41 UTC", activity.Seen());

        // A failure after it does not undo it; a call is told only once.
        clock.Advance(TimeSpan.FromMinutes(2));
        failing("status 529");
        failing(null);
        Assert.Equal(TimeSpan.FromMinutes(2), activity.Idle);
        Assert.Equal("last seen: a model request that failed (status 529) at 2026-11-18 20:43 UTC; last progress: an answer from the model at 2026-11-18 20:41 UTC", activity.Seen());

        activity.Touch();
        Assert.Equal("last seen: a team tool call at 2026-11-18 20:43 UTC", activity.Seen());
    }

    [Fact]
    public void TheEndOfTheWaitForTheLease_IsWhatWasLastSeen()
    {
        var clock = new ManualClock(T0);
        var activity = new RunActivity(clock);
        activity.Started();
        Assert.Equal("last seen: the run's start at 2026-11-18 20:36 UTC", activity.Seen());
        activity.Hold();
        clock.Advance(TimeSpan.FromMinutes(40));
        activity.Resume();
        Assert.Equal("last seen: the end of the wait for the heavy-work lease at 2026-11-18 21:16 UTC", activity.Seen());
    }

    [Fact]
    public async Task AForwardedModelRequest_ReportsActivity_WhenItGoesOut_AndAsItStreamsBack()
    {
        await using var f = await GatewayFixture.StartAsync();
        f.Credentials.Set(CredentialSlot.ClaudeSetupToken, FakeSecrets.SetupToken);
        var seen = 0;
        await using var gateway = f.Host.Start(new RunGatewaySpec(71, "Alpha/m71", GatewayFixture.AllModelVhosts, [], TimeSpan.FromHours(1))
        {
            RunKey = "run-71",
            ModelActivity = () => Interlocked.Increment(ref seen),
        }, new NoBus());
        using var http = ProxyClient.For(gateway);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://{Vhosts.Model}/v1/messages?beta=true")
        {
            Content = new StringContent("{\"model\":\"fake\",\"stream\":true}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gateway.Token.Value);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var atHeaders = Volatile.Read(ref seen);
        Assert.True(atHeaders >= 1, "told when the request went out");

        await using var stream = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        using var reader = new StreamReader(stream);
        await reader.ReadLineAsync(TestContext.Current.CancellationToken);
        f.Upstream.ReleaseStream();
        await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.True(Volatile.Read(ref seen) > atHeaders, "told again as the answer streamed back");
    }
}
