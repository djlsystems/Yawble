using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Link;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The Cloud Link when the site closes its socket: an exact "restarting" close (status 1001) reconnects after a short
/// jittered wait and keeps the wait short while the replacement starts; any other close keeps the usual backoff
/// (1 s, doubling on each failed connect up to 30 s). A fake socket stands in for the site; the waits are recorded, not slept.
/// </summary>
public sealed class RestartReconnectTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("restart-reconnect-");

    public void Dispose()
    {
        try { _dir.Delete(true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "restarting", true)]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "Restarting", false)]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "restarting ", false)]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, " restarting", false)]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "restarting-x", false)]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "RESTARTING", false)]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "restarting\0", false)]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "", false)]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, null, false)]
    [InlineData(WebSocketCloseStatus.NormalClosure, "restarting", false)]
    [InlineData(WebSocketCloseStatus.InternalServerError, "restarting", false)]
    [InlineData(null, "restarting", false)]
    public void OnlyTheExactRestartingCloseCounts(WebSocketCloseStatus? status, string? reason, bool restarting) =>
        Assert.Equal(restarting, CloudLink.IsRestartClose(status, reason));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0.5, 2)]
    [InlineData(1, 3)]
    [InlineData(-4, 1)]
    [InlineData(9, 3)]
    public void TheRestartWait_IsOneToThreeSeconds(double jitter, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), CloudLink.RestartDelay(jitter));

    [Fact]
    public async Task ARestartingClose_ReconnectsSoon_AndFailedConnectsWhileTheSiteStarts_DoNotGrowTheWait()
    {
        var run = await RunAsync(WebSocketCloseStatus.EndpointUnavailable, "restarting", failedConnects: 4);
        // The close, then four failed connects: each waits the jittered 2 s (jitter 0.5), never 4, 8, 16.
        Assert.Equal(Seconds(2, 2, 2, 2, 2), run.Waits);
        Assert.Equal(6, run.Connects);
    }

    [Fact]
    public async Task AfterTheRestartRetriesAreUsed_TheUsualBackoffResumes()
    {
        var run = await RunAsync(WebSocketCloseStatus.EndpointUnavailable, "restarting", failedConnects: CloudLink.RestartRetries + 3);
        var expected = new List<TimeSpan> { TimeSpan.FromSeconds(2) };
        expected.AddRange(Enumerable.Repeat(TimeSpan.FromSeconds(2), CloudLink.RestartRetries));
        expected.AddRange(Seconds(1, 2, 4));
        Assert.Equal(expected, run.Waits);
    }

    [Fact]
    public async Task AConnectionAfterTheRestart_ResetsTheBackoff_SoALaterOtherCloseIsTheUsualOne()
    {
        // restarting close, 2 failures, connected; then that socket closes normally and 3 connects fail.
        var run = await RunAsync([
            Socket(WebSocketCloseStatus.EndpointUnavailable, "restarting"), Fail(), Fail(),
            Socket(WebSocketCloseStatus.NormalClosure, "bye"), Fail(), Fail(), Fail(),
        ]);
        Assert.Equal(Seconds(2, 2, 2, 1, 1, 2, 4), run.Waits);
    }

    [Theory]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "Restarting ")]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "restarting-x")]
    [InlineData(WebSocketCloseStatus.EndpointUnavailable, "going away")]
    [InlineData(WebSocketCloseStatus.NormalClosure, "restarting")]
    [InlineData(WebSocketCloseStatus.InternalServerError, "")]
    public async Task AnyOtherClose_KeepsTheUsualBackoff(WebSocketCloseStatus status, string reason)
    {
        var run = await RunAsync(status, reason, failedConnects: 4);
        // Today's backoff: 1 s after the close, then 1, 2, 4 s on the failed connects (doubling).
        Assert.Equal(Seconds(1, 1, 2, 4, 8), run.Waits);
    }

    private static List<TimeSpan> Seconds(params double[] s) => s.Select(TimeSpan.FromSeconds).ToList();

    private sealed record Step(WebSocketCloseStatus? Status, string? Reason, bool Fails);

    private static Step Socket(WebSocketCloseStatus status, string reason) => new(status, reason, false);

    private static Step Fail() => new(null, null, true);

    private Task<(List<TimeSpan> Waits, int Connects)> RunAsync(WebSocketCloseStatus status, string reason, int failedConnects) =>
        RunAsync([Socket(status, reason), .. Enumerable.Repeat(Fail(), failedConnects)]);

    /// <summary>Runs the link through the steps (a socket the site closes, or a connect that fails), then a last socket
    /// that stays open; returns the waits between connects and how many connects were made.</summary>
    private async Task<(List<TimeSpan> Waits, int Connects)> RunAsync(IReadOnlyList<Step> steps)
    {
        File.WriteAllText(Path.Combine(_dir.FullName, "cloud-link.json"),
            JsonSerializer.Serialize(new LinkSettings("https://cloud.example.test/", "inst-1", "secret-1", "Desk", "Org", "Group"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var waits = new List<TimeSpan>();
        var connects = 0;
        var lastOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var link = new CloudLink(_dir.FullName, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());
        link.Jitter = () => 0.5;
        link.Wait = (d, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            lock (waits) waits.Add(d);
            return Task.CompletedTask;
        };
        link.OpenSocket = (_, _) =>
        {
            var i = Interlocked.Increment(ref connects) - 1;
            if (i >= steps.Count)
            {
                lastOpen.TrySetResult();
                return Task.FromResult<WebSocket>(new FakeSocket(null, null));
            }
            if (steps[i].Fails) throw new WebSocketException("the site is not up");
            return Task.FromResult<WebSocket>(new FakeSocket(steps[i].Status, steps[i].Reason));
        };
        link.Start();
        await lastOpen.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await link.DisposeAsync();
        lock (waits) return (waits.ToList(), connects);
    }

    /// <summary>A link socket the site closes with the given status and reason right after the hello; with no status it
    /// stays open until the link stops.</summary>
    private sealed class FakeSocket(WebSocketCloseStatus? closeWith, string? reason) : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _status;
        private string? _description;

        public override WebSocketCloseStatus? CloseStatus => _status;
        public override string? CloseStatusDescription => _description;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            if (closeWith is null) await Task.Delay(Timeout.Infinite, ct);
            _status = closeWith;
            _description = reason;
            _state = WebSocketState.CloseReceived;
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true, closeWith, reason);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken ct) => Task.CompletedTask;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken ct) => CloseAsync(closeStatus, statusDescription, ct);

        public override void Abort() => _state = WebSocketState.Aborted;

        public override void Dispose() => _state = WebSocketState.Closed;
    }
}
