using System.Net;
using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace Yawble.Core.Email;

/// <summary>
/// <see cref="IMailClientFactory"/> on MailKit (Windows, macOS and Linux alike). Security by port: 993 (IMAP) and 465 (SMTP) are TLS from
/// the first byte; any other port must upgrade with STARTTLS, so a password is never sent in the clear. Only a server on this computer
/// (localhost, 127.0.0.1, ::1) may go without TLS when it offers none. Certificates are checked as the operating system checks them.
/// No protocol log is kept, so no sign-in reaches a log.
/// </summary>
/// <param name="connect">How the byte stream to a server is opened; null (the app): a TCP connection by MailKit itself. Tests pass an
/// in-memory one to reach the fake server without binding a port.</param>
/// <param name="log">Where a TLS failure, and an unknown revocation status let through on macOS, are written (never a password or an address); null: nowhere.</param>
/// <param name="macOs">Whether to apply the macOS rule; null: whatever this computer is. Tests set it to run both rules on any OS.</param>
public sealed class MailKitClientFactory(TimeSpan? timeout = null, MailConnector? connect = null, Action<string>? log = null, bool? macOs = null) : IMailClientFactory
{
    private bool IsMac => macOs ?? OperatingSystem.IsMacOS();

    /// <summary>How long one network step may take before the session fails as <see cref="MailFailure.Connect"/>.</summary>
    public TimeSpan Timeout { get; } = timeout ?? TimeSpan.FromSeconds(30);

    /// <summary>The TLS choice for a host and port (see the class summary). Pure.</summary>
    public static SecureSocketOptions SecurityFor(string host, int port) =>
        port is 993 or 465 ? SecureSocketOptions.SslOnConnect
        : IsThisComputer(host) ? SecureSocketOptions.StartTlsWhenAvailable
        : SecureSocketOptions.StartTls;

    public static bool IsThisComputer(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip);

    public async Task<IImapSession> OpenImapAsync(EmailAccount account, CancellationToken ct)
    {
        var s = account.Settings;
        var tls = new TlsWatch($"IMAP {s.ImapHost}:{s.ImapPort}", IsMac, log);
        var client = new ImapClient { Timeout = (int)Timeout.TotalMilliseconds, ServerCertificateValidationCallback = tls.Validate };
        try
        {
            await Guard("IMAP", s.ImapHost, s.ImapPort, async () =>
            {
                if (connect is null) await client.ConnectAsync(s.ImapHost, s.ImapPort, SecurityFor(s.ImapHost, s.ImapPort), ct);
                else await client.ConnectAsync(await connect(s.ImapHost, s.ImapPort, ct), s.ImapHost, s.ImapPort, SecurityFor(s.ImapHost, s.ImapPort), ct);
                await client.AuthenticateAsync(s.User, account.Password, ct);
            }, ct, tls, log);
            return new ImapSession(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<ISmtpSession> OpenSmtpAsync(EmailAccount account, CancellationToken ct)
    {
        var s = account.Settings;
        var tls = new TlsWatch($"SMTP {s.SmtpHost}:{s.SmtpPort}", IsMac, log);
        var client = new SmtpClient { Timeout = (int)Timeout.TotalMilliseconds, ServerCertificateValidationCallback = tls.Validate };
        try
        {
            await Guard("SMTP", s.SmtpHost, s.SmtpPort, async () =>
            {
                if (connect is null) await client.ConnectAsync(s.SmtpHost, s.SmtpPort, SecurityFor(s.SmtpHost, s.SmtpPort), ct);
                else await client.ConnectAsync(await connect(s.SmtpHost, s.SmtpPort, ct), s.SmtpHost, s.SmtpPort, SecurityFor(s.SmtpHost, s.SmtpPort), ct);
                if (!client.Capabilities.Contains(SmtpCapability.Authentication))
                    throw new MailException(MailFailure.Protocol, $"the SMTP server at {s.SmtpHost}:{s.SmtpPort} does not offer a sign-in");
                await client.AuthenticateAsync(s.User, account.Password, ct);
            }, ct, tls, log);
            return new SmtpSession(client);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Runs a connect and sign-in, turning MailKit's and the socket's failures into a <see cref="MailException"/> the person can read.</summary>
    internal static async Task Guard(string protocol, string host, int port, Func<Task> step, CancellationToken ct, TlsWatch? tls = null, Action<string>? log = null)
    {
        var at = $"{host}:{port}";
        try { await step(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (MailException) { throw; }
        catch (AuthenticationException e) { throw new MailException(MailFailure.SignIn, $"the {protocol} server at {at} refused the user name or password", e); }
        catch (SslHandshakeException e)
        {
            log?.Invoke(TlsLogLine(protocol, at, tls, e));
            throw new MailException(MailFailure.Connect, TlsWords(protocol, at, tls), e);
        }
        catch (NotSupportedException e) { throw new MailException(MailFailure.Connect, $"the {protocol} server at {at} does not offer a secure connection (STARTTLS); use its TLS port", e); }
        catch (SocketException e) { throw new MailException(MailFailure.Connect, $"could not reach the {protocol} server at {at} ({Words(e.SocketErrorCode)})", e); }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException) { throw new MailException(MailFailure.Connect, $"the {protocol} server at {at} did not answer in time", e); }
        catch (Exception e) when (e is IOException or ProtocolException or CommandException or ImapCommandException)
        {
            throw new MailException(MailFailure.Protocol, $"the {protocol} server at {at} broke off the sign-in ({e.GetType().Name})", e);
        }
    }

    /// <summary>The person's sentence for a failed TLS handshake: the real reason when the certificate callback saw one. Reads well after "&lt;mailbox&gt; list: ".</summary>
    internal static string TlsWords(string protocol, string at, TlsWatch? tls)
    {
        if (tls?.Decision is not { } d) return $"no TLS connection could be started with the {protocol} server at {at}; it may not speak TLS on this port, or only a version this computer refuses";
        return d.Reason switch
        {
            TlsReason.RevocationUnknown => $"the certificate of the {protocol} server at {at} could not be checked for revocation (this computer could not read its revocation status)",
            TlsReason.Revoked => $"the certificate of the {protocol} server at {at} has been revoked",
            TlsReason.NameMismatch => $"the certificate of the {protocol} server at {at} is for another name; check the server name",
            TlsReason.Expired => $"the certificate of the {protocol} server at {at} has expired or is not valid yet; check this computer's date too",
            TlsReason.NotTrusted => $"the certificate of the {protocol} server at {at} is not trusted by this computer",
            TlsReason.NoCertificate => $"the {protocol} server at {at} sent no certificate",
            TlsReason.Other => $"the certificate of the {protocol} server at {at} could not be verified",
            _ => $"no secure connection could be made to the {protocol} server at {at} (the TLS handshake failed)",
        };
    }

    /// <summary>The log line for a failed TLS handshake: server, protocol, what the callback saw, the inner exception. Never a password, user name or address.</summary>
    internal static string TlsLogLine(string protocol, string at, TlsWatch? tls, Exception e)
    {
        var inner = e.InnerException ?? e;
        var line = $"mail: TLS failed for {protocol} {at}: policy errors {(tls?.Errors is { } p ? p.ToString() : "none seen")}, chain {(tls?.Chain is { } c ? c.ToString() : "none")}, " +
            $"decision {(tls?.Decision is { } d ? d.Reason.ToString() : "none")}, inner {inner.GetType().Name}: {inner.Message}";
        return line.Replace('\r', ' ').Replace('\n', ' ');
    }

    private static string Words(SocketError code) => code switch
    {
        SocketError.ConnectionRefused => "connection refused",
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => "no such host",
        SocketError.TimedOut => "timed out",
        SocketError.NetworkUnreachable or SocketError.HostUnreachable => "network unreachable",
        _ => code.ToString(),
    };

    private sealed class ImapSession(ImapClient client) : IImapSession
    {
        public IImapClient Client => client;

        public bool IsGmail => client.Capabilities.Contains(ImapCapability.GMailExt1);

        public async Task<IReadOnlyList<string>> ListFoldersAsync(CancellationToken ct)
        {
            var ns = client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace('/', "");
            IList<IMailFolder> folders;
            try { folders = await client.GetFoldersAsync(ns, cancellationToken: ct); }
            catch (Exception e) when (e is IOException or ProtocolException or CommandException or ImapCommandException)
            {
                throw new MailException(MailFailure.Protocol, $"the IMAP server did not list its folders ({e.GetType().Name})", e);
            }
            return folders.Select(f => f.FullName).Where(n => n.Length > 0)
                .OrderBy(n => string.Equals(n, "INBOX", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            try { if (client.IsConnected) await client.DisconnectAsync(true, CancellationToken.None); }
            catch (Exception) { /* the server went first: nothing to sign out of */ }
            client.Dispose();
        }
    }

    private sealed class SmtpSession(SmtpClient client) : ISmtpSession
    {
        public ISmtpClient Client => client;

        public async ValueTask DisposeAsync()
        {
            try { if (client.IsConnected) await client.DisconnectAsync(true, CancellationToken.None); }
            catch (Exception) { /* the server went first */ }
            client.Dispose();
        }
    }
}
