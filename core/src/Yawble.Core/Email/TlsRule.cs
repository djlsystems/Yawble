using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Yawble.Core.Email;

/// <summary>Why a server certificate was refused (or, for <see cref="TlsReason.RevocationUnknownAccepted"/>, let through on macOS).</summary>
public enum TlsReason
{
    /// <summary>The operating system found nothing wrong.</summary>
    None,
    /// <summary>The only problem is that the revocation status is unknown or could not be fetched, and this is macOS: connect.</summary>
    RevocationUnknownAccepted,
    /// <summary>The only problem is an unknown or unreachable revocation status, on an OS that reads revocation lists.</summary>
    RevocationUnknown,
    Revoked,
    NameMismatch,
    Expired,
    NotTrusted,
    NoCertificate,
    /// <summary>Any other chain flag, or chain errors with no chain or no status to read.</summary>
    Other,
}

/// <summary>The outcome of <see cref="TlsRule.Decide"/>.</summary>
public readonly record struct TlsDecision(bool Accept, TlsReason Reason);

/// <summary>
/// The one rule for a mail server's certificate. MailKit's own check accepts a certificate only when the operating system reports no
/// policy error at all; this rule accepts exactly that, and in one case more: on macOS, when the only problem is that the revocation
/// status is unknown or could not be fetched (macOS reads no CRL, so a certificate that names only a CRL always comes out unknown).
/// The revocation check itself stays on, so a certificate macOS knows to be revoked is still refused. Pure: every case runs on any OS.
/// </summary>
public static class TlsRule
{
    private const X509ChainStatusFlags UnknownRevocation = X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation;

    private const X509ChainStatusFlags NotTime = X509ChainStatusFlags.NotTimeValid | X509ChainStatusFlags.NotTimeNested;

    private const X509ChainStatusFlags Untrusted = X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain
        | X509ChainStatusFlags.NotSignatureValid | X509ChainStatusFlags.Cyclic | X509ChainStatusFlags.NotValidForUsage;

    /// <param name="errors">The policy errors the operating system reported.</param>
    /// <param name="chain">All the chain's status flags together; null when there was no chain or no status to read.</param>
    /// <param name="isMac">Whether this is macOS.</param>
    public static TlsDecision Decide(SslPolicyErrors errors, X509ChainStatusFlags? chain, bool isMac)
    {
        if (errors == SslPolicyErrors.None) return new(true, TlsReason.None);
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable)) return new(false, TlsReason.NoCertificate);
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)) return new(false, TlsReason.NameMismatch);
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors) return new(false, TlsReason.Other);
        if (chain is not { } flags || flags == X509ChainStatusFlags.NoError) return new(false, TlsReason.Other);

        var rest = flags & ~UnknownRevocation;
        if (rest == X509ChainStatusFlags.NoError) return isMac ? new(true, TlsReason.RevocationUnknownAccepted) : new(false, TlsReason.RevocationUnknown);
        if (rest.HasFlag(X509ChainStatusFlags.Revoked)) return new(false, TlsReason.Revoked);
        if ((rest & NotTime) != 0 && (rest & ~NotTime) == 0) return new(false, TlsReason.Expired);
        if ((rest & ~Untrusted & ~NotTime) == 0 && (rest & Untrusted) != 0) return new(false, TlsReason.NotTrusted);
        return new(false, TlsReason.Other);
    }
}

/// <summary>
/// What the certificate callback saw during ONE connection attempt, so a failed handshake can say why (the exception itself does not carry
/// the chain flags). One instance per session being opened; never shared.
/// </summary>
internal sealed class TlsWatch(string where, bool isMac, Action<string>? log)
{
    /// <summary>The policy errors seen; null until the server presented a certificate.</summary>
    public SslPolicyErrors? Errors { get; private set; }

    public X509ChainStatusFlags? Chain { get; private set; }

    public TlsDecision? Decision { get; private set; }

    /// <summary>The callback MailKit calls with the server's certificate.</summary>
    public bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        X509ChainStatusFlags? flags = null;
        if (chain is not null && chain.ChainStatus.Length > 0)
        {
            var all = X509ChainStatusFlags.NoError;
            foreach (var s in chain.ChainStatus) all |= s.Status;
            flags = all;
        }
        return Record(errors, flags);
    }

    /// <summary>Keeps what the callback saw for this attempt, logs an unknown revocation let through, and answers.</summary>
    internal bool Record(SslPolicyErrors errors, X509ChainStatusFlags? flags)
    {
        Errors = errors;
        Chain = flags;
        var decision = TlsRule.Decide(errors, flags, isMac);
        Decision = decision;
        if (decision.Reason == TlsReason.RevocationUnknownAccepted)
            log?.Invoke($"mail: {where}: accepted a certificate whose revocation status is unknown (macOS); policy errors {errors}, chain {flags}");
        return decision.Accept;
    }
}
