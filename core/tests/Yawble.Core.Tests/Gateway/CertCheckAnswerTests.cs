using System.Net;
using System.Text;
using Yawble.Core.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>
/// A certificate check is never closed without an answer while its client waits: each failure is forced by a seam on the
/// gateway's upstream connection (or its log), not by timing.
/// </summary>
public class CertCheckAnswerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Host = "ocsp.digicert.com";

    /// <summary>The upstream connection with the send's end held, or the reads failing.</summary>
    private sealed class SeamStream(Stream inner, Task? holdFlush, bool failReads) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            failReads ? throw new IOException("the connection was reset") : inner.ReadAsync(buffer, ct);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => inner.WriteAsync(buffer, ct);

        public override async Task FlushAsync(CancellationToken ct)
        {
            if (holdFlush is not null) await holdFlush.WaitAsync(ct);
            await inner.FlushAsync(ct);
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override async ValueTask DisposeAsync() => await inner.DisposeAsync();
    }

    private sealed class SeamDialer(IConnectDialer inner, Task? holdFlush, bool failReads) : IConnectDialer
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => inner.ResolveAsync(host, ct);

        public async Task<Stream> ConnectAsync(IPAddress[] addresses, int port, CancellationToken ct) =>
            new SeamStream(await inner.ConnectAsync(addresses, port, ct), holdFlush, failReads);
    }

    /// <summary>A run whose port 80 reads the request, answers and closes; <paramref name="closed"/> completes once it has.</summary>
    private static async Task<(GatewayFixture F, RunGateway Gateway)> StartAsync(TaskCompletionSource closed, Task? holdFlush = null, bool failReads = false)
    {
        var f = await GatewayFixture.StartAsync(wrapDialer: d => new SeamDialer(d, holdFlush, failReads));
        f.Dialer!.AddName(Host, IPAddress.Parse("93.184.216.34"));
        f.Dialer.Serve(80, async server =>
        {
            var head = await HttpWire.ReadHeadAsync(server, CancellationToken.None);
            if (head is null) return;
            await HttpWire.ReadBodyAsync(server, head, 1 << 20, CancellationToken.None);
            await HttpWire.WriteAsync(server, "HTTP/1.1 200 OK\r\nContent-Length: 6\r\n\r\nSIGNED", CancellationToken.None);
            await server.DisposeAsync();
            closed.TrySetResult();
        });
        return (f, f.StartRun(1, allowHosts: []));
    }

    private static async Task<(string Status, string After)> SendAsync(RunGateway gateway, string method)
    {
        var request = method == "GET"
            ? $"GET http://{Host}/x HTTP/1.1\r\nHost: {Host}\r\n\r\n"
            : $"POST http://{Host}/x HTTP/1.1\r\nHost: {Host}\r\nContent-Length: 3\r\n\r\nabc";
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, request);
        using (client)
        {
            using var reader = new StreamReader(stream, Encoding.Latin1);
            return (status, await reader.ReadToEndAsync(Ct));
        }
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task AResponderThatAnswersAndClosesBeforeTheSendEnds_IsStillPassedBack(string method)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (f, gateway) = await StartAsync(closed, holdFlush: closed.Task);
        await using (f)
        await using (gateway)
        {
            var (status, rest) = await SendAsync(gateway, method);
            Assert.Equal("HTTP/1.1 200 OK", status);
            Assert.EndsWith("SIGNED", rest);
            Assert.Contains(f.Log.Read(1), e => e.Kind == GatewayEventKinds.CertCheck && e.Status == 200);
        }
    }

    [Fact]
    public async Task AConnectionThatFailsBeforeTheResponseHead_IsAnswered502()
    {
        var (f, gateway) = await StartAsync(new TaskCompletionSource(), failReads: true);
        await using (f)
        await using (gateway)
        {
            var (status, _) = await SendAsync(gateway, "GET");
            Assert.Equal("HTTP/1.1 502 Bad Gateway", status);
            Assert.Contains(f.Log.Read(1), e => e.Kind == GatewayEventKinds.UpstreamError && e.Status == 502);
        }
    }

    [Fact]
    public async Task ALogThatCannotBeWritten_DoesNotCostTheClientItsAnswer()
    {
        var (f, gateway) = await StartAsync(new TaskCompletionSource());
        await using (f)
        await using (gateway)
        {
            using (var db = new Microsoft.Data.Sqlite.SqliteConnection(f.Db.ConnectionString))
            {
                db.Open();
                using var drop = db.CreateCommand();
                drop.CommandText = "DROP TABLE gateway_events";
                drop.ExecuteNonQuery();
            }
            var (status, rest) = await SendAsync(gateway, "GET");
            Assert.Equal("HTTP/1.1 200 OK", status);
            Assert.EndsWith("SIGNED", rest);
        }
    }
}
