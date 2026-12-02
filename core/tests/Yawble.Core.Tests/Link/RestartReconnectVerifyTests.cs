using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Link;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// Verify of the Cloud Link's quick reconnect, driven through the real connect loop (not only the predicate): only a
/// close with status 1001 and the exact reason "restarting" waits the short jittered delay; look-alike reasons and
/// other statuses keep the usual backoff (1 s, then doubling on each failed connect). A fake socket stands in for the
/// site; the waits are recorded, never slept, and the run ends on a gate (the last socket opening), not a timer.
/// </summary>
public sealed class RestartReconnectVerifyTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("restart-reconnect-verify-");

    public void Dispose()
    {
        try { _dir.Delete(true); } catch (IOException) { }
    }

    public static TheoryData<WebSocketCloseStatus, string?> LookAlikes => new()
    {
        { WebSocketCloseStatus.EndpointUnavailable, "Restarting" },
        { WebSocketCloseStatus.EndpointUnavailable, " restarting" },
        { WebSocketCloseStatus.EndpointUnavailable, "restarting " },
        { WebSocketCloseStatus.EndpointUnavailable, "restarting\0" },
        { WebSocketCloseStatus.EndpointUnavailable, "restarting\n" },
        { WebSocketCloseStatus.EndpointUnavailable, "restart" },
        { WebSocketCloseStatus.EndpointUnavailable, "reсtarting" }, // Cyrillic es
        { WebSocketCloseStatus.EndpointUnavailable, "" },
        { WebSocketCloseStatus.EndpointUnavailable, null },
        { WebSocketCloseStatus.NormalClosure, "restarting" },
        { WebSocketCloseStatus.InternalServerError, "restarting" },
        { WebSocketCloseStatus.PolicyViolation, "restarting" },
        { WebSocketCloseStatus.NormalClosure, "" },
        { WebSocketCloseStatus.InternalServerError, "" },
    };

    [Theory]
    [MemberData(nameof(LookAlikes))]
    public async Task ALookAlikeClose_KeepsTheUsualBackoff_ThroughTheConnectLoop(WebSocketCloseStatus status, string? reason)
    {
        Assert.False(CloudLink.IsRestartClose(status, reason));
        var run = await RunAsync([Socket(status, reason), Fail(), Fail(), Fail(), Fail()]);
        Assert.Equal(Seconds(1, 1, 2, 4, 8), run.Waits);
        Assert.Equal(6, run.Connects);
    }

    [Fact]
    public async Task TheExactClose_WaitsTheShortDelay_ThroughTheConnectLoop()
    {
        var run = await RunAsync([Socket(WebSocketCloseStatus.EndpointUnavailable, "restarting"), Fail(), Fail(), Fail(), Fail()]);
        Assert.Equal(Seconds(2, 2, 2, 2, 2), run.Waits);
    }

    [Fact]
    public async Task ALookAlikeAfterARealRestart_DoesNotKeepTheShortWait()
    {
        // restarting close, connected again, then a look-alike close and failed connects: the usual backoff.
        var run = await RunAsync([
            Socket(WebSocketCloseStatus.EndpointUnavailable, "restarting"),
            Socket(WebSocketCloseStatus.EndpointUnavailable, "Restarting"), Fail(), Fail(), Fail(),
        ]);
        Assert.Equal(Seconds(2, 1, 1, 2, 4), run.Waits);
    }

    [Fact]
    public async Task ASecondRealRestart_GetsTheShortWaitAgain()
    {
        var run = await RunAsync([
            Socket(WebSocketCloseStatus.EndpointUnavailable, "restarting"), Fail(),
            Socket(WebSocketCloseStatus.EndpointUnavailable, "restarting"), Fail(), Fail(),
        ]);
        Assert.Equal(Seconds(2, 2, 2, 2, 2), run.Waits);
    }

    private static List<TimeSpan> Seconds(params double[] s) => s.Select(TimeSpan.FromSeconds).ToList();

    private sealed record Step(WebSocketCloseStatus? Status, string? Reason, bool Fails);

    private static Step Socket(WebSocketCloseStatus status, string? reason) => new(status, reason, false);

    private static Step Fail() => new(null, null, true);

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
