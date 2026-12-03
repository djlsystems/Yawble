using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Email;

namespace Yawble.Core.Tests.Email;

/// <summary>
/// The pure part of a mailbox's send: one bare address per item, the allowed-recipients rules (exact address or @domain) and their
/// matching, the subject, and where an attachment may come from. Each bypass input is here: case, a display name, a
/// lookalike or sub-domain, a second @, a list in one text, CR/LF, ..\, a link, oversize.
/// </summary>
public sealed class MailSendTests
{
    private static readonly string[] Rules = ["releases@djlsystems.com", "@partner.example"];

    // ------------------------------------------------------------------ addresses

    [Theory]
    [InlineData("Releases@DJLSYSTEMS.com", "releases@djlsystems.com")]
    [InlineData("a.b+tag@Partner.Example", "a.b+tag@partner.example")]
    public void AnAddressIsKeptInLowerCase(string given, string kept) =>
        Assert.Equal([kept], MailSend.Addresses(JsonValue.Create(given), "to"));

    [Theory]
    [InlineData("X <evil@x.com>", "give the bare address, without a name")]
    [InlineData("\"Releases\" <releases@djlsystems.com>", "give the bare address, without a name")]
    [InlineData("<releases@djlsystems.com>", "give the bare address, without a name")]
    [InlineData("evil@djlsystems.com@x.com", "it has more than one @")]
    [InlineData("releases@djlsystems.com, evil@x.com", "it is a list; give each address as its own item")]
    [InlineData("releases@djlsystems.com;evil@x.com", "it is a list; give each address as its own item")]
    [InlineData("releases@djlsystems.com\r\nBcc: evil@x.com", "it holds a line break")]
    [InlineData("releases@djlsystems.com\nevil@x.com", "it holds a line break")]
    [InlineData("releases@djlsystems.com ", "give the bare address, without a name")]
    [InlineData("releases@djlsystеms.com", "it has a character outside plain ASCII")] // Cyrillic е
    [InlineData("releases", "it has no @")]
    [InlineData("@djlsystems.com", "the part before @ is not a mailbox name")]
    [InlineData("releases@localhost", "the domain 'localhost' has no dot")]
    [InlineData("releases@djlsystems.com.", "the domain 'djlsystems.com.' is not a domain name")]
    [InlineData("releases@-djl.com", "the domain '-djl.com' is not a domain name")]
    [InlineData("", "it is empty")]
    public void AnythingButOneBareAddressIsRefused_NamingIt(string given, string why)
    {
        var e = Assert.Throws<ArgumentException>(() => MailSend.Addresses(JsonValue.Create(given), "to"));
        Assert.Equal($"to '{MailSend.Shown(given)}' is not one address: {why}", e.Message);
        Assert.DoesNotContain('\r', e.Message);
        Assert.DoesNotContain('\n', e.Message);
    }

    [Fact]
    public void AListOfAddresses_LosesRepeats_AndANonTextItemIsRefused()
    {
        Assert.Equal(["a@x.com", "b@x.com"], MailSend.Addresses(new JsonArray("a@x.com", "B@x.com", "A@X.COM"), "cc"));
        Assert.Empty(MailSend.Addresses(null, "cc"));
        Assert.Equal("'cc' is not text or a list of texts", Assert.Throws<ArgumentException>(() => MailSend.Addresses(new JsonArray("a@x.com", 5), "cc")).Message);
        Assert.Equal("'cc' is not text or a list of texts", Assert.Throws<ArgumentException>(() => MailSend.Addresses(new JsonObject(), "cc")).Message);
    }

    // ------------------------------------------------------------------ rules

    [Theory]
    [InlineData("releases@djlsystems.com", true)]
    [InlineData("RELEASES@djlsystems.COM", true)]
    [InlineData("other@djlsystems.com", false)]
    [InlineData("anyone@partner.example", true)]
    [InlineData("anyone@PARTNER.example", true)]
    [InlineData("anyone@sub.partner.example", false)]
    [InlineData("anyone@partner.example.evil.com", false)]
    [InlineData("anyone@evilpartner.example", false)]
    [InlineData("releases@djlsystems.com.evil.com", false)]
    [InlineData("releases@sub.djlsystems.com", false)]
    public void ARuleAllowsTheSameAddressOrExactlyItsDomain(string address, bool allowed) =>
        Assert.Equal(allowed, MailSend.Allows(Rules, MailSend.Addresses(JsonValue.Create(address), "to")[0]));

    [Theory]
    [InlineData(" Releases@DJLSystems.com ", "releases@djlsystems.com")]
    [InlineData("@Partner.Example", "@partner.example")]
    public void ARuleIsStoredTrimmedInLowerCase(string given, string stored) => Assert.Equal(stored, MailSend.Rule(given));

    [Theory]
    [InlineData("@")]
    [InlineData("@com")]
    [InlineData("@djlsystems.com@x.com")]
    [InlineData("@djlsystems.com, @x.com")]
    [InlineData("X <x@y.com>")]
    [InlineData("@*.x.com")]
    [InlineData("x@y.com\r\nBcc: z@y.com")]
    [InlineData("@djlsystems.com.")]
    [InlineData("djlsystems.com")]
    public void ABadRuleIsRefused_NamingIt(string given)
    {
        var e = Assert.Throws<ArgumentException>(() => MailSend.Rule(given));
        Assert.StartsWith($"'{MailSend.Shown(given.Trim())}' is not an address (name@example.com) or a domain (@example.com): ", e.Message);
    }

    // ------------------------------------------------------------------ subject

    [Theory]
    [InlineData("Release notes\r\nBcc: evil@x.com", "the subject holds a line break")]
    [InlineData("Release\nnotes", "the subject holds a line break")]
    [InlineData("Release\rnotes", "the subject holds a line break")]
    [InlineData("Release\u0000notes", "the subject holds a control character")]
    [InlineData("   ", "the subject is empty")]
    public void ASubjectWithALineBreakOrNothingIsRefused(string subject, string why) => Assert.Equal(why, MailSend.SubjectProblem(subject));

    [Fact]
    public void ASubjectIsAtMost300Characters()
    {
        Assert.Null(MailSend.SubjectProblem(new string('s', 300)));
        Assert.Equal("the subject is longer than 300 characters", MailSend.SubjectProblem(new string('s', 301)));
    }

    // ------------------------------------------------------------------ attachments

    private sealed class Folders : IDisposable
    {
        public string Top { get; } = Directory.CreateTempSubdirectory("yawble-send-").FullName;
        public string Docs => Path.Combine(Top, "docs");
        public string Granted => Path.Combine(Top, "granted");
        public string Outside => Path.Combine(Top, "outside");

        public Folders()
        {
            Directory.CreateDirectory(Docs);
            Directory.CreateDirectory(Granted);
            Directory.CreateDirectory(Outside);
        }

        public string File(string folder, string name, int bytes)
        {
            var p = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(p)!);
            System.IO.File.WriteAllBytes(p, new byte[bytes]);
            return p;
        }

        public IReadOnlyList<string> Roots => [Docs, Granted];

        public void Dispose()
        {
            try { Directory.Delete(Top, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void AFileInTheDocumentsOrAGrantedFolderIsAttached_AndReadOnce()
    {
        using var f = new Folders();
        var a = f.File(f.Docs, "notes/a.txt", 10);
        var b = f.File(f.Granted, "b.pdf", 20);
        var files = MailSend.Attachments([a, b], f.Roots, 30);
        Assert.Equal([("a.txt", 10), ("b.pdf", 20)], files.Select(x => (x.Name, x.Bytes.Length)));
    }

    [Fact]
    public void DotDotOutOfTheFolder_IsNotInIt()
    {
        using var f = new Folders();
        var secret = f.File(f.Outside, "secret.txt", 5);
        var through = f.Docs + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "outside" + Path.DirectorySeparatorChar + "secret.txt";
        Assert.Equal($"attach '{through}' is not in the team's documents or a folder granted to the script or its team",
            Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(through, f.Roots)).Message);
        Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(secret, f.Roots));
        // .. that stays inside is fine
        var inside = f.File(f.Docs, "x.txt", 1);
        Assert.Equal(inside, MailSend.AttachmentPath(Path.Combine(f.Docs, "sub", "..", "x.txt"), f.Roots));
    }

    [Fact]
    public void ARelativePath_AFolder_AMissingFile_AndAPrefixLookalikeFolderAreRefused()
    {
        using var f = new Folders();
        Assert.Equal("attach needs the file's full path, not 'docs\\a.txt'", Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath("docs\\a.txt", f.Roots)).Message);
        Assert.Contains("is a folder, not a file", Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(f.Docs, [f.Top])).Message);
        Assert.StartsWith("there is no file", Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(Path.Combine(f.Docs, "none.txt"), f.Roots)).Message);
        // "docs-old" starts with the text "docs" but is not inside it
        var near = f.File(f.Top + Path.DirectorySeparatorChar + "docs-old", "a.txt", 1);
        Assert.Contains("is not in the team's documents", Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(near, f.Roots)).Message);
        // the root itself is not a file to attach
        Assert.Contains("is not in the team's documents", Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(f.Docs, f.Roots)).Message);
        Assert.Contains("is not in the team's documents", Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(f.File(f.Docs, "a.txt", 1), [])).Message);
    }

    [Fact]
    public void ALinkBelowTheFolderIsNotFollowed()
    {
        using var f = new Folders();
        var linked = Path.Combine(f.Docs, "elsewhere");
        var file = f.File(linked, "secret.txt", 3);
        Yawble.Core.Ops.PathLinks.SeenAsLink.Value = p => string.Equals(p, linked, StringComparison.OrdinalIgnoreCase);
        try
        {
            Assert.Equal($"attach '{file}' goes through a link, which is not followed", Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(file, f.Roots)).Message);
        }
        finally { Yawble.Core.Ops.PathLinks.SeenAsLink.Value = null; }

        // the file itself a link
        var leaf = f.File(f.Docs, "leaf.txt", 3);
        Yawble.Core.Ops.PathLinks.SeenAsLink.Value = p => string.Equals(p, leaf, StringComparison.OrdinalIgnoreCase);
        try { Assert.Contains("goes through a link", Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(leaf, f.Roots)).Message); }
        finally { Yawble.Core.Ops.PathLinks.SeenAsLink.Value = null; }
    }

    [Fact]
    public void ARealLinkToOutsideIsRefused_WhereTheFileSystemMakesOne()
    {
        using var f = new Folders();
        var secret = f.File(f.Outside, "secret.txt", 3);
        var link = Path.Combine(f.Docs, "secret.txt");
        try { File.CreateSymbolicLink(link, secret); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return; // this sandbox cannot make a link: the seam test above covers the check
        }
        Assert.Contains("goes through a link", Assert.Throws<ArgumentException>(() => MailSend.AttachmentPath(link, f.Roots)).Message);
        Assert.Equal(MailSend.RealPath(secret), MailSend.RealPath(link), ignoreCase: OperatingSystem.IsWindows());
    }

    [Fact]
    public void TheSizeCapIsForAllTheFilesTogether_AtTheCapIsFine()
    {
        using var f = new Folders();
        var a = f.File(f.Docs, "a.bin", 600);
        var b = f.File(f.Docs, "b.bin", 400);
        Assert.Equal(2, MailSend.Attachments([a, b], f.Roots, 1000).Count);
        Assert.Equal($"attach '{b}' takes the attachments past 999 bytes, the most a send of this mailbox attaches",
            Assert.Throws<ArgumentException>(() => MailSend.Attachments([a, b], f.Roots, 999)).Message);
        Assert.Contains("past 0 bytes", Assert.Throws<ArgumentException>(() => MailSend.Attachments([a], f.Roots, 0)).Message);
        Assert.Equal("a send attaches at most 10 files, not 11",
            Assert.Throws<ArgumentException>(() => MailSend.Attachments(Enumerable.Repeat(a, 11).ToList(), f.Roots, 1_000_000)).Message);
    }

    // ------------------------------------------------------------------ the message

    [Fact]
    public void TheMessageCarriesTheAddressesSubjectBodiesAndFiles()
    {
        var m = MailSend.Message("pat@example.test", ["a@x.com"], ["b@x.com"], "Release 4.2", "Plain body", "<p>Html</p>",
            [new MailAttachment("notes.txt", "c:\\notes.txt", "hi"u8.ToArray())]);
        Assert.Equal("pat@example.test", m.From.Mailboxes.Single().Address);
        Assert.Equal(["a@x.com"], m.To.Mailboxes.Select(x => x.Address));
        Assert.Equal(["b@x.com"], m.Cc.Mailboxes.Select(x => x.Address));
        Assert.Equal("Release 4.2", m.Subject);
        Assert.Equal("Plain body", m.TextBody?.TrimEnd());
        Assert.Equal("<p>Html</p>", m.HtmlBody?.TrimEnd());
        Assert.Equal(["notes.txt"], m.Attachments.Select(a => a.ContentDisposition?.FileName));
        Assert.EndsWith("@example.test", m.MessageId);
    }
}
