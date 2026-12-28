using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Xunit;
using Yawble.Core.Email;

namespace Yawble.Core.Tests.Email;

/// <summary>The certificate rule as a table: every case runs on any OS, for macOS and for the others.</summary>
public class TlsRuleTests
{
    private const SslPolicyErrors Chain = SslPolicyErrors.RemoteCertificateChainErrors;
    private const X509ChainStatusFlags Unknown = X509ChainStatusFlags.RevocationStatusUnknown;
    private const X509ChainStatusFlags Offline = X509ChainStatusFlags.OfflineRevocation;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NoErrorsIsAccepted(bool mac)
    {
        Assert.Equal(new TlsDecision(true, TlsReason.None), TlsRule.Decide(SslPolicyErrors.None, null, mac));
        Assert.Equal(new TlsDecision(true, TlsReason.None), TlsRule.Decide(SslPolicyErrors.None, X509ChainStatusFlags.NoError, mac));
    }

    [Theory]
    [InlineData(X509ChainStatusFlags.RevocationStatusUnknown)]
    [InlineData(X509ChainStatusFlags.OfflineRevocation)]
    [InlineData(X509ChainStatusFlags.RevocationStatusUnknown | X509ChainStatusFlags.OfflineRevocation)]
    public void OnlyAnUnknownRevocationIsLetThroughOnMacOnly(X509ChainStatusFlags flags)
    {
        Assert.Equal(new TlsDecision(true, TlsReason.RevocationUnknownAccepted), TlsRule.Decide(Chain, flags, isMac: true));
        Assert.Equal(new TlsDecision(false, TlsReason.RevocationUnknown), TlsRule.Decide(Chain, flags, isMac: false));
    }

    public static TheoryData<SslPolicyErrors, X509ChainStatusFlags?, TlsReason> Refused => new()
    {
        { SslPolicyErrors.RemoteCertificateNameMismatch, null, TlsReason.NameMismatch },
        { SslPolicyErrors.RemoteCertificateNotAvailable, null, TlsReason.NoCertificate },
        { Chain, X509ChainStatusFlags.Revoked, TlsReason.Revoked },
        { Chain, X509ChainStatusFlags.NotTimeValid, TlsReason.Expired },
        { Chain, X509ChainStatusFlags.NotTimeNested, TlsReason.Expired },
        { Chain, X509ChainStatusFlags.UntrustedRoot, TlsReason.NotTrusted },
        { Chain, X509ChainStatusFlags.PartialChain, TlsReason.NotTrusted },
        { Chain, X509ChainStatusFlags.NotSignatureValid, TlsReason.NotTrusted },
        { Chain, X509ChainStatusFlags.InvalidBasicConstraints, TlsReason.Other },
        { Chain, X509ChainStatusFlags.CtlNotTimeValid, TlsReason.Other },
        { Chain, X509ChainStatusFlags.HasNotSupportedCriticalExtension, TlsReason.Other },
        // Together with an unknown revocation status nothing is let through, on any OS.
        { Chain, X509ChainStatusFlags.Revoked | Unknown, TlsReason.Revoked },
        { Chain, X509ChainStatusFlags.NotTimeValid | Unknown, TlsReason.Expired },
        { Chain, X509ChainStatusFlags.UntrustedRoot | Offline, TlsReason.NotTrusted },
        { Chain, X509ChainStatusFlags.InvalidBasicConstraints | Unknown, TlsReason.Other },
        { Chain, X509ChainStatusFlags.NotTimeValid | X509ChainStatusFlags.UntrustedRoot, TlsReason.NotTrusted },
        { Chain | SslPolicyErrors.RemoteCertificateNameMismatch, Unknown, TlsReason.NameMismatch },
        { Chain | SslPolicyErrors.RemoteCertificateNotAvailable, Unknown, TlsReason.NoCertificate },
        // Chain errors with no chain, or none to read.
        { Chain, null, TlsReason.Other },
        { Chain, X509ChainStatusFlags.NoError, TlsReason.Other },
        { (SslPolicyErrors)16, Unknown, TlsReason.Other },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void EverythingElseIsRefusedOnEveryOs(SslPolicyErrors errors, X509ChainStatusFlags? flags, TlsReason reason)
    {
        Assert.Equal(new TlsDecision(false, reason), TlsRule.Decide(errors, flags, isMac: true));
        Assert.Equal(new TlsDecision(false, reason), TlsRule.Decide(errors, flags, isMac: false));
    }
}
