using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;
using Yawble.Core.Email;
using Yawble.Core.Tests.Gateway;

namespace Yawble.Core.Tests.Email;

/// <summary>What the person reads and what is logged when a mail server's certificate is refused, and that IMAP and SMTP both use the rule.</summary>
public class TlsFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Host = "mail.example.test";
    private const SslPolicyErrors Chain = SslPolicyErrors.RemoteCertificateChainErrors;

    private static TlsWatch Seen(SslPolicyErrors errors, X509ChainStatusFlags? flags, bool mac = false, Action<string>? log = null)
    {
        var w = new TlsWatch("IMAP " + Host + ":993", mac, log);
        w.Record(errors, flags);
        return w;
    }

    [Theory]
    [InlineData(Chain, X509ChainStatusFlags.RevocationStatusUnknown, "could not be checked for revocation")]
    [InlineData(Chain, X509ChainStatusFlags.OfflineRevocation, "could not be checked for revocation")]
    [InlineData(Chain, X509ChainStatusFlags.Revoked, "has been revoked")]
    [InlineData(SslPolicyErrors.RemoteCertificateNameMismatch, null, "is for another name")]
    [InlineData(Chain, X509ChainStatusFlags.NotTimeValid, "has expired or is not valid yet")]
    [InlineData(Chain, X509ChainStatusFlags.UntrustedRoot, "is not trusted by this computer")]
    [InlineData(SslPolicyErrors.RemoteCertificateNotAvailable, null, "sent no certificate")]
    [InlineData(Chain, X509ChainStatusFlags.InvalidBasicConstraints, "could not be verified")]
    public void EachReasonHasItsOwnSentence(SslPolicyErrors errors, X509ChainStatusFlags? flags, string words)
    {
        var text = MailKitClientFactory.TlsWords("IMAP", Host + ":993", Seen(errors, flags));
        Assert.Contains(words, text);
        Assert.Contains("IMAP server at " + Host + ":993", text);
        Assert.True(text.Length < 240, text);
        Assert.StartsWith("the ", text);
    }

    [Fact]
    public void NoCertificateSeenSaysOnlyThatNoTlsConnectionStarted()
    {
        var text = MailKitClientFactory.TlsWords("SMTP", Host + ":25", new TlsWatch("SMTP", false, null));
        Assert.Contains("no TLS connection could be started with the SMTP server at " + Host + ":25", text);
        Assert.Contains("it may not speak TLS on this port, or only a version this computer refuses", text);
        Assert.True(text.Length < 240, text);
        Assert.Equal(text, MailKitClientFactory.TlsWords("SMTP", Host + ":25", null));
    }

    /// <summary>A server that answers plain text where TLS is expected, so the handshake fails with no certificate seen.</summary>
    private static MailConnector PlainTextServer(List<Task> servers) => (host, port, ct) =>
    {
        var (client, server) = DuplexPipeStream.CreatePair();
        servers.Add(Task.Run(async () =>
        {
            try
            {
                await server.WriteAsync("220 hello\r\n"u8.ToArray(), CancellationToken.None);
                await server.FlushAsync(CancellationToken.None);
                await server.ReadExactlyAsync(new byte[1], CancellationToken.None);
            }
            catch (Exception) { /* the client walked away: that is the test */ }
        }));
        return Task.FromResult<Stream>(client);
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APlainTextServerOnATlsPortGivesTheNoTlsSentence(bool smtp)
    {
        var servers = new List<Task>();
        var log = new List<string>();
        var factory = new MailKitClientFactory(TimeSpan.FromSeconds(10), PlainTextServer(servers), log.Add, false);
        var account = new EmailAccount(new EmailSettings(FakeMailServer.User, Host, 993, Host, 465, FakeMailServer.User), FakeMailServer.Password);

        var e = await Assert.ThrowsAsync<MailException>(async () =>
        {
            if (smtp) await using (await factory.OpenSmtpAsync(account, Ct)) { }
            else await using (await factory.OpenImapAsync(account, Ct)) { }
        });

        Assert.Equal(MailFailure.Connect, e.Failure);
        Assert.Equal(MailKitClientFactory.TlsWords(smtp ? "SMTP" : "IMAP", Host + (smtp ? ":465" : ":993"), null), e.Message);
        Assert.Contains("no TLS connection could be started", e.Message);
        Assert.True(e.Message.Length < 240, e.Message);
        Assert.Single(log);
    }

    [Fact]
    public void AnUnknownRevocationLetThroughOnMacIsLoggedWithTheServer()
    {
        var log = new List<string>();
        var accepted = Seen(Chain, X509ChainStatusFlags.RevocationStatusUnknown, mac: true, log.Add);
        Assert.True(accepted.Decision!.Value.Accept);
        var line = Assert.Single(log);
        Assert.Contains("IMAP " + Host + ":993", line);
        Assert.Contains("RevocationStatusUnknown", line);

        log.Clear();
        Seen(Chain, X509ChainStatusFlags.RevocationStatusUnknown, mac: false, log.Add);
        Seen(Chain, X509ChainStatusFlags.Revoked | X509ChainStatusFlags.RevocationStatusUnknown, mac: true, log.Add);
        Assert.Empty(log);
    }

    /// <summary>A server that speaks TLS from the first byte with a certificate for <see cref="Host"/> that no computer trusts.</summary>
    private static MailConnector SelfSignedServer(List<Task> servers)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=" + Host, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Host);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var made = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var cert = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
        return (host, port, ct) =>
        {
            var (client, server) = DuplexPipeStream.CreatePair();
            servers.Add(Task.Run(async () =>
            {
                try
                {
                    await using var tls = new SslStream(server);
                    await tls.AuthenticateAsServerAsync(cert, false, false);
                    await tls.ReadExactlyAsync(new byte[1], CancellationToken.None);
                }
                catch (Exception) { /* the client walked away: that is the test */ }
            }));
            return Task.FromResult<Stream>(client);
        };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ImapAndSmtpBothRefuseAnUntrustedCertificateWithTheRealReasonAndLogIt(bool mac, bool smtp)
    {
        var servers = new List<Task>();
        var log = new List<string>();
        var factory = new MailKitClientFactory(TimeSpan.FromSeconds(10), SelfSignedServer(servers), log.Add, mac);
        var account = new EmailAccount(new EmailSettings(FakeMailServer.User, Host, 993, Host, 465, FakeMailServer.User), FakeMailServer.Password);

        var e = await Assert.ThrowsAsync<MailException>(async () =>
        {
            if (smtp) await using (await factory.OpenSmtpAsync(account, Ct)) { }
            else await using (await factory.OpenImapAsync(account, Ct)) { }
        });

        Assert.Equal(MailFailure.Connect, e.Failure);
        Assert.Contains("is not trusted by this computer", e.Message);
        Assert.Contains(Host + (smtp ? ":465" : ":993"), e.Message);
        Assert.True(e.Message.Length < 240, e.Message);
        var line = Assert.Single(log);
        Assert.Contains(smtp ? "SMTP" : "IMAP", line);
        Assert.Contains(Host, line);
        Assert.Contains("UntrustedRoot", line);
        Assert.Contains("RemoteCertificateChainErrors", line);
        Assert.DoesNotContain(FakeMailServer.Password, line);
        Assert.DoesNotContain(FakeMailServer.User, line);
        Assert.DoesNotContain("pat", line);
        await Task.WhenAll(servers).WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }
}
