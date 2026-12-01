using System.Security.Cryptography;
using System.Text;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Updates;
using Xunit;

namespace Yawble.Core.Tests.Updates;

/// <summary>
/// The publisher's signature on a release's checksum file: with publisher keys, the Linux update is downloaded only
/// when SHA256SUMS-linux.sig is a signature of SHA256SUMS-linux by one of them; with none, no signature is asked for.
/// The keys are made here for each test and kept nowhere; the feed is a fake, so nothing reaches the network.
/// </summary>
public sealed class ReleaseSignatureTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Version = "2026.11.20.1";
    private const string Base = UpdateService.ReleasesUrl + "/download/v2026.11.20.1/";
    private const string Sums = "SHA256SUMS-linux";
    private static readonly string Tarball = $"yawble-{Version}-linux-x64.tar.gz";
    private static readonly byte[] Bytes = Encoding.UTF8.GetBytes("a made-up tarball");
    private readonly TempDb _db = new();
    private readonly ECDsa _publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public void Dispose()
    {
        _publisher.Dispose();
        _db.Dispose();
    }

    private sealed class Feed : IReleaseFeed
    {
        public ReleaseInfo? Latest { get; set; }
        public Dictionary<string, byte[]> Files { get; } = [];
        public List<string> Downloads { get; } = [];
        public Task<ReleaseInfo?> LatestAsync(CancellationToken ct) => Task.FromResult(Latest);
        public Task<string> ReadTextAsync(string url, CancellationToken ct) => Task.FromResult(Encoding.UTF8.GetString(Files[url]));
        public async Task DownloadAsync(string url, string file, Action<long>? progress, CancellationToken ct)
        {
            Downloads.Add(url);
            await File.WriteAllBytesAsync(file, Files[url], ct);
        }
    }

    /// <summary>Any file is a sound tarball here: what is tested is the signature.</summary>
    private sealed class Sound : IInstallerCheck
    {
        public string? Problem(string file) => null;
        public bool ChecksPublisher => false;
    }

    private static string PublicKey(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());

    /// <summary>What the release step writes: the DER signature over the file's bytes with SHA-256, as base64.</summary>
    private static string Sign(ECDsa key, string text) =>
        Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)) + "\n";

    private static string SumsText => $"{Convert.ToHexString(SHA256.HashData(Bytes)).ToLowerInvariant()}  {Tarball}\n";

    /// <summary>A Linux release with its checksum file and, when given, the signature file.</summary>
    private (Feed Feed, UpdateService Service) Release(string? signature, IReadOnlyList<string>? keys, string? sums = null, string? signatureUrl = null)
    {
        var feed = new Feed();
        feed.Files[Base + Tarball] = Bytes;
        feed.Files[Base + Sums] = Encoding.UTF8.GetBytes(sums ?? SumsText);
        var assets = new List<ReleaseAsset> { new(Tarball, Base + Tarball, Bytes.Length), new(Sums, Base + Sums, 100) };
        if (signature is not null)
        {
            var url = signatureUrl ?? Base + Sums + ".sig";
            feed.Files[url] = Encoding.UTF8.GetBytes(signature);
            assets.Add(new ReleaseAsset(Sums + ".sig", url, 100));
        }
        feed.Latest = new ReleaseInfo(Version, "v" + Version, UpdateService.ReleasesUrl + "/tag/v" + Version, assets);
        return (feed, new UpdateService(_db.Dir, _db.ConnectionString, "2026.11.12.1", feed, new Sound(), canInstall: true, "x64", os: "linux", sumsKeys: keys));
    }

    [Fact]
    public async Task WithThePublishersKey_ASignedChecksumFile_MakesTheUpdateReady()
    {
        var (feed, updates) = Release(Sign(_publisher, SumsText), [PublicKey(_publisher)]);
        var s = await updates.CheckAsync(download: true, Ct);
        Assert.Equal("ready", s["state"]!.GetValue<string>());
        Assert.True(s["checksPublisher"]!.GetValue<bool>());
        Assert.Equal([Base + Tarball], feed.Downloads);
        Assert.Equal(Path.Combine(updates.Folder, Tarball), updates.InstallerToRun());
    }

    [Fact]
    public async Task WithThePublishersKey_AReleaseWithoutTheSignatureFile_IsRefused_AndNothingIsDownloaded()
    {
        var (feed, updates) = Release(signature: null, [PublicKey(_publisher)]);
        var s = await updates.CheckAsync(download: true, Ct);
        Assert.Equal("error", s["state"]!.GetValue<string>());
        Assert.Contains("has no SHA256SUMS-linux.sig", s["error"]!.GetValue<string>());
        Assert.Empty(feed.Downloads);
        Assert.Throws<InvalidOperationException>(() => updates.InstallerToRun());
    }

    [Fact]
    public async Task WithThePublishersKey_ASignatureBySomeoneElse_IsRefused_AndNothingIsDownloaded()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (feed, updates) = Release(Sign(other, SumsText), [PublicKey(_publisher)]);
        var s = await updates.CheckAsync(download: true, Ct);
        Assert.Equal("error", s["state"]!.GetValue<string>());
        Assert.Contains("SHA256SUMS-linux is not signed by the publisher", s["error"]!.GetValue<string>());
        Assert.Empty(feed.Downloads);
    }

    [Fact]
    public async Task WithThePublishersKey_AChecksumFileChangedAfterSigning_IsRefused()
    {
        // Whoever can publish a release lists another tarball's hash: the publisher's signature is of the file as it was.
        var changed = $"{new string('a', 64)}  {Tarball}\n";
        var (feed, updates) = Release(Sign(_publisher, SumsText), [PublicKey(_publisher)], sums: changed);
        var s = await updates.CheckAsync(download: true, Ct);
        Assert.Equal("error", s["state"]!.GetValue<string>());
        Assert.Contains("is not signed by the publisher", s["error"]!.GetValue<string>());
        Assert.Empty(feed.Downloads);
    }

    [Fact]
    public async Task WithThePublishersKey_ASignatureFileFromAnotherPlace_IsRefused()
    {
        var (feed, updates) = Release(Sign(_publisher, SumsText), [PublicKey(_publisher)], signatureUrl: "https://example.invalid/SHA256SUMS-linux.sig");
        var s = await updates.CheckAsync(download: true, Ct);
        Assert.Equal("error", s["state"]!.GetValue<string>());
        Assert.Contains("not on this app's GitHub Releases", s["error"]!.GetValue<string>());
        Assert.Empty(feed.Downloads);
    }

    [Fact]
    public async Task WithTwoKeys_ASignatureByEither_IsAccepted()
    {
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (_, updates) = Release(Sign(next, SumsText), [PublicKey(_publisher), PublicKey(next)]);
        var s = await updates.CheckAsync(download: true, Ct);
        Assert.Equal("ready", s["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithNoKey_NoSignatureIsAskedFor_AndASignatureFileIsIgnored()
    {
        var (_, plain) = Release(signature: null, keys: []);
        var a = await plain.CheckAsync(download: true, Ct);
        Assert.Equal("ready", a["state"]!.GetValue<string>());
        Assert.False(a["checksPublisher"]!.GetValue<bool>());
        Assert.False(plain.ChecksSumsSignature);

        var (_, withFile) = Release(signature: "not a signature\n", keys: null);
        Assert.Equal("ready", (await withFile.CheckAsync(download: true, Ct))["state"]!.GetValue<string>());
    }

    [Fact]
    public void Valid_AcceptsOnlyThePublishersSignatureOfTheseExactBytes()
    {
        var keys = new[] { PublicKey(_publisher) };
        var signature = Sign(_publisher, SumsText);
        Assert.True(ReleaseSignature.Valid(SumsText, signature, keys));
        Assert.True(ReleaseSignature.Valid(SumsText, "  " + signature.Trim() + "\r\n", keys));
        Assert.False(ReleaseSignature.Valid(SumsText + " ", signature, keys));
        Assert.False(ReleaseSignature.Valid(SumsText, "", keys));
        Assert.False(ReleaseSignature.Valid(SumsText, "not base64!", keys));
        Assert.False(ReleaseSignature.Valid(SumsText, Convert.ToBase64String([1, 2, 3]), keys));
        Assert.False(ReleaseSignature.Valid(SumsText, signature, []));
        Assert.False(ReleaseSignature.Valid(SumsText, signature, ["not a key"]));
        // A key that is no key is passed over; the publisher's key after it still accepts.
        Assert.True(ReleaseSignature.Valid(SumsText, signature, ["AAAA", PublicKey(_publisher)]));
    }

    [Fact]
    public void PinnedKeys_HoldTheLinuxReleaseKey_WhichAcceptsItsKnownSignature()
    {
        // A signature the holder of the Linux release key made of this text, to show the pinned key is that key.
        const string signed = "yawble signing test\n";
        const string signature = "MEYCIQD4sHkt/D8VVkVgQmwu3LSyKH0L1faLT13uDSPUqbeqDwIhAIasmzWPmTVLHtiKMLdVp3oW8CN6OkTmUFgqYhoY5LUZ";
        Assert.Single(ReleaseSignature.PinnedKeys);
        Assert.True(ReleaseSignature.Valid(signed, signature, ReleaseSignature.PinnedKeys));
        Assert.False(ReleaseSignature.Valid(signed + " ", signature, ReleaseSignature.PinnedKeys));
    }

    [Fact]
    public void Valid_RefusesAKeyOfAnotherCurve()
    {
        using var big = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var signature = Convert.ToBase64String(big.SignData(Encoding.UTF8.GetBytes(SumsText), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        Assert.False(ReleaseSignature.Valid(SumsText, signature, [PublicKey(big)]));
    }
}
