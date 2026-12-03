using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Yawble.Core.Credentials;
using Yawble.Core.Gateway;
using Yawble.Core.Tests.Connections;
using Xunit;

namespace Yawble.Core.Tests.Gateway;

/// <summary>Test certificates: a stand-in "public" root that fake sites' certificates chain to, and site certificates.</summary>
internal static class TestCerts
{
    public static X509Certificate2 Root(string name = "CN=Yawble Tests Public Root")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    /// <summary>A server certificate for <paramref name="host"/>, signed by <paramref name="issuer"/> (self-signed when null).</summary>
    public static X509Certificate2 Site(string host, X509Certificate2? issuer)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        if (issuer is not null)
            request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, true, false));
        X509Certificate2 made;
        if (issuer is null)
        {
            made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        }
        else
        {
            using var signed = request.Create(issuer, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30), RandomNumberGenerator.GetBytes(12));
            made = signed.CopyWithPrivateKey(key);
        }
        using (made) return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
    }

    /// <summary>Chain and name check against <paramref name="root"/> only.</summary>
    public static bool Trusts(X509Certificate2 root, X509Certificate? cert, SslPolicyErrors errors)
    {
        if (cert is null || (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain.Build(cert as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(cert.GetRawCertData()));
    }
}

/// <summary>
/// Fake https sites behind the gateway, in memory: each connection is a TLS server whose certificate is chosen by the
/// name the gateway asks for (SNI), signed by <see cref="Root"/>, or self-signed for a host in <see cref="BadCertHosts"/>.
/// Paths: /redirect (302 to https://inside.example.com/), /big (5000 bytes chunked, no length), /biglen (5000 bytes
/// with a length), anything else "hello". Every request head it reads is kept in <see cref="Seen"/>.
/// </summary>
internal sealed class FakeSites
{
    public X509Certificate2 Root { get; } = TestCerts.Root();
    private readonly ConcurrentDictionary<string, X509Certificate2> _certs = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<(string? Host, WireRequest Head)> Seen { get; } = new();
    public ConcurrentBag<string> BadCertHosts { get; } = [];

    private X509Certificate2 CertFor(string host) =>
        _certs.GetOrAdd(host, h => TestCerts.Site(h, BadCertHosts.Contains(h) ? null : Root));

    public async Task ServeAsync(Stream s)
    {
        try
        {
            await using var tls = new SslStream(s, leaveInnerStreamOpen: true);
            string? sni = null;
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateSelectionCallback = (_, name) =>
                {
                    sni = name;
                    return CertFor(name ?? "unknown.example.com");
                },
                ApplicationProtocols = [SslApplicationProtocol.Http11],
            });
            while (true)
            {
                var head = await HttpWire.ReadHeadAsync(tls, CancellationToken.None);
                if (head is null) return;
                Seen.Enqueue((sni, head));
                var path = head.Target.Split('?')[0];
                string response = path switch
                {
                    "/redirect" => "HTTP/1.1 302 Found\r\nLocation: https://inside.example.com/\r\nContent-Length: 0\r\n\r\n",
                    "/big" => "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n" + string.Concat(Enumerable.Repeat("3E8\r\n" + new string('a', 1000) + "\r\n", 5)) + "0\r\n\r\n",
                    "/biglen" => "HTTP/1.1 200 OK\r\nContent-Length: 5000\r\n\r\n" + new string('b', 5000),
                    _ => "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 5\r\n\r\nhello",
                };
                if (head.Method == "HEAD" && path is not "/redirect")
                    response = response[..(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)];
                await tls.WriteAsync(Encoding.ASCII.GetBytes(response));
                await tls.FlushAsync();
            }
        }
        catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException or ObjectDisposedException or WireException
                                      or OperationCanceledException)
        {
        }
    }
}

/// <summary>
/// The gateway's dialer in the Read the web tests: each name answers from a list in turn (the last one repeats), so a
/// test can make a name change between lookups (rebinding); every connection reaches <see cref="Server"/> in memory.
/// </summary>
internal sealed class ReadWebDialer(FakeSites sites) : IConnectDialer
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<IPAddress[]>> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, IPAddress[]> _last = new(StringComparer.OrdinalIgnoreCase);

    public ConcurrentQueue<string> Resolved { get; } = new();
    public ConcurrentQueue<string> Dialed { get; } = new();

    /// <summary>What a connection reaches: the fake TLS sites unless a test sets another server (an echo, for a plain tunnel).</summary>
    public Func<Stream, Task>? Server { get; set; }

    public static readonly IPAddress Public = IPAddress.Parse("93.184.216.34");

    public void Name(string host, params IPAddress[][] answers)
    {
        var q = new ConcurrentQueue<IPAddress[]>();
        foreach (var a in answers) q.Enqueue(a);
        _names[host] = q;
    }

    public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
    {
        Resolved.Enqueue(host);
        if (_names.TryGetValue(host, out var q))
        {
            if (q.TryDequeue(out var next)) _last[host] = next;
            if (_last.TryGetValue(host, out var answer)) return Task.FromResult(answer);
        }
        throw new SocketException((int)SocketError.HostNotFound);
    }

    public Task<Stream> ConnectAsync(IPAddress[] addresses, int port, CancellationToken ct)
    {
        Dialed.Enqueue(string.Join(",", addresses.Select(a => a.ToString())) + ":" + port);
        var (client, server) = DuplexPipeStream.CreatePair();
        var serve = Server ?? sites.ServeAsync;
        _ = Task.Run(async () =>
        {
            await using (server) await serve(server);
        }, CancellationToken.None);
        return Task.FromResult<Stream>(client);
    }

    public static async Task EchoAsync(Stream s)
    {
        var buf = new byte[256];
        int n;
        try
        {
            while ((n = await s.ReadAsync(buf)) > 0) await s.WriteAsync(buf.AsMemory(0, n));
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Counts the network asks the gateway raises.</summary>
internal sealed class CountingRefusals : IHostRefusals
{
    public ConcurrentQueue<(string Member, string Host, string Method, string? Path)> Calls { get; } = new();

    public HostAskOutcome Refused(string member, string host, string method, string? path)
    {
        Calls.Enqueue((member, host, method, path));
        return HostAskOutcome.Asked;
    }
}

/// <summary>A gateway host with Read the web wired to fakes: sites, dialer, a CA in a memory store, the asks counted.</summary>
internal sealed class ReadWebFixture : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public GatewayFixture Base { get; private set; } = null!;
    public FakeSites Sites { get; } = new();
    public ReadWebDialer Dialer { get; private set; } = null!;
    public MemoryCredentialStore Store { get; } = new();
    public ReadWebCa Ca { get; private set; } = null!;
    public GatewayHost Host { get; private set; } = null!;
    public CountingRefusals Refusals { get; } = new();
    private readonly List<RunGateway> _runs = [];

    public static async Task<ReadWebFixture> StartAsync(long maxResponse = 20L * 1024 * 1024, long maxRun = 200L * 1024 * 1024)
    {
        var f = new ReadWebFixture();
        f.Base = await GatewayFixture.StartAsync();
        f.Dialer = new ReadWebDialer(f.Sites);
        f.Dialer.Name("docs.example.com", [ReadWebDialer.Public]);
        f.Dialer.Name("badcert.example.com", [ReadWebDialer.Public]);
        f.Sites.BadCertHosts.Add("badcert.example.com");
        f.Ca = new ReadWebCa(f.Store);
        f.Host = new GatewayHost(new GatewayCredentials(f.Base.Credentials, f.Base.GrokHome, null, f.Base.Clock), f.Base.Log, f.Base.Tokens, new GatewayHostOptions
        {
            Upstreams = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase) { [Vhosts.Model] = f.Base.Upstream.BaseUri },
            Listener = () => new InMemoryGatewayListener(),
            UpstreamHandler = f.Base.Upstream.Handler,
            ConnectDialer = f.Dialer,
            ReadWebUpstreamRoots = [f.Sites.Root],
            ReadWebMaxResponseBytes = maxResponse,
            ReadWebMaxRunBytes = maxRun,
            RequestHeadTimeout = TimeSpan.FromSeconds(20),
        })
        {
            ReadWebCa = f.Ca,
            Refusals = f.Refusals,
        };
        return f;
    }

    /// <summary>A run of team Alpha; <paramref name="readWeb"/> null = the team has Read the web off.</summary>
    public RunGateway Run(long runId, ReadWebTeamSetting? readWeb, IReadOnlyList<string>? allowHosts = null, IReadOnlyList<string>? neverConnect = null)
    {
        var run = Host.Start(new RunGatewaySpec(runId, $"Alpha/m{runId}", GatewayFixture.AllModelVhosts, allowHosts ?? [], TimeSpan.FromHours(1))
            { RunKey = $"run-{runId}", ReadWeb = readWeb, NeverConnect = neverConnect ?? [] }, new NoBus());
        _runs.Add(run);
        return run;
    }

    public static readonly ReadWebTeamSetting On = new(true, []);

    /// <summary>CONNECT host:443; the status line, and the raw stream positioned after the response head.</summary>
    public static async Task<(string Status, Stream Stream, IDisposable Client)> ConnectAsync(RunGateway gateway, string host)
    {
        var (status, stream, client) = await ProxyClient.RawAsync(gateway, $"CONNECT {host}:443 HTTP/1.1\r\nHost: {host}:443\r\n\r\n");
        if (status.Contains(" 200 ", StringComparison.Ordinal))
        {
            // The rest of the head: one empty line.
            var one = new byte[1];
            while (await stream.ReadAsync(one, Ct) == 1 && one[0] != '\n') { }
        }
        return (status, stream, client);
    }

    /// <summary>The client's TLS over a tunnel, trusting only <paramref name="ca"/> (what a run is given).</summary>
    public static async Task<SslStream> TlsAsync(Stream raw, string host, X509Certificate2 ca)
    {
        var tls = new SslStream(raw, leaveInnerStreamOpen: true);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            RemoteCertificateValidationCallback = (_, cert, _, errors) => TestCerts.Trusts(ca, cert, errors),
            ApplicationProtocols = [SslApplicationProtocol.Http11],
        }, Ct);
        return tls;
    }

    /// <summary>Sends <paramref name="request"/> and reads until the gateway closes (or 10 s pass).</summary>
    public static async Task<string> ExchangeAsync(Stream s, string request)
    {
        await s.WriteAsync(Encoding.Latin1.GetBytes(request), Ct);
        await s.FlushAsync(Ct);
        return await ReadToCloseAsync(s);
    }

    public static async Task<string> ReadToCloseAsync(Stream s)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timer.CancelAfter(TimeSpan.FromSeconds(10));
        var all = new MemoryStream();
        var buf = new byte[4096];
        try
        {
            int n;
            while ((n = await s.ReadAsync(buf, timer.Token)) > 0) all.Write(buf, 0, n);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
        catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
        {
            Assert.Fail("the gateway did not close the tunnel within 10 s; read so far: " + Encoding.Latin1.GetString(all.ToArray()));
        }
        return Encoding.Latin1.GetString(all.ToArray());
    }

    /// <summary>One request read through a fresh tunnel to <paramref name="host"/>: the whole response as text.</summary>
    public async Task<string> ReadAsync(RunGateway gateway, string host, string request)
    {
        var (status, stream, client) = await ConnectAsync(gateway, host);
        using (client)
        {
            Assert.Contains(" 200 ", status);
            var tls = await TlsAsync(stream, host, Ca.PublicCertificate());
            try
            {
                return await ExchangeAsync(tls, request);
            }
            finally
            {
                await CloseAsync(tls);
            }
        }
    }

    /// <summary>Disposes a client's TLS stream whose peer (the gateway) may already have closed: its close alert then has nowhere to go.</summary>
    public static async Task CloseAsync(SslStream tls)
    {
        try
        {
            await tls.DisposeAsync();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
    }

    public static string Get(string host, string target, string extra = "") =>
        $"GET {target} HTTP/1.1\r\nHost: {host}\r\n{extra}Connection: close\r\n\r\n";

    public async ValueTask DisposeAsync()
    {
        foreach (var r in _runs) await r.DisposeAsync();
        Host.Dispose();
        await Base.DisposeAsync();
    }
}
