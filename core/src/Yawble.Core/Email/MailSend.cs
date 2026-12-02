using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MailKit;
using MailKit.Net.Smtp;
using MimeKit;
using MimeKit.Utils;

namespace Yawble.Core.Email;

/// <summary>A file a send attaches, read once after its path was checked: its name in the message and its bytes.</summary>
public sealed record MailAttachment(string Name, string FullPath, byte[] Bytes);

/// <summary>
/// The pure part of a mailbox's send: what counts as one recipient address and as one allowed-recipients rule, whether a rule
/// allows an address, where an attached file may come from, and the message as it goes over SMTP.
///
/// An address is one bare address, ASCII only: <c>local@domain</c> with no display name ("X &lt;x@y.com&gt;"), no list
/// ("a@x.com, b@x.com" or with ';'), no second '@', no space, quote, bracket, CR or LF; the domain has at least two labels of
/// letters, digits and '-'. A rule is an exact address or "@domain"; both compare without case. "@example.com" allows
/// name@example.com only: not name@sub.example.com, not name@example.com.evil.test.
/// </summary>
public static class MailSend
{
    /// <summary>The most addresses one send names (to and cc together).</summary>
    public const int MaxRecipients = 50;

    /// <summary>The most files one send attaches.</summary>
    public const int MaxAttachments = 10;

    /// <summary>The longest subject.</summary>
    public const int MaxSubject = 300;

    private const string LocalExtra = ".!#$%&'*+/=?^_`{|}~-";

    /// <summary>What is wrong with <paramref name="address"/> as one bare recipient address; null when it is one.</summary>
    public static string? AddressProblem(string address)
    {
        if (address.Length == 0) return "it is empty";
        if (address.Length > 254) return "it is longer than 254 characters";
        if (address.Any(c => c is '\r' or '\n')) return "it holds a line break";
        if (address.Any(c => c is ',' or ';')) return "it is a list; give each address as its own item";
        if (address.Any(c => c is '<' or '>' or '"' || char.IsWhiteSpace(c))) return "give the bare address, without a name";
        if (address.Any(c => c < 0x21 || c > 0x7E)) return "it has a character outside plain ASCII";
        var at = address.IndexOf('@');
        if (at < 0) return "it has no @";
        if (at != address.LastIndexOf('@')) return "it has more than one @";
        var local = address[..at];
        if (local.Length is 0 or > 64 || local.Any(c => !char.IsAsciiLetterOrDigit(c) && !LocalExtra.Contains(c))
            || local.StartsWith('.') || local.EndsWith('.') || local.Contains("..", StringComparison.Ordinal))
            return "the part before @ is not a mailbox name";
        return DomainProblem(address[(at + 1)..]);
    }

    /// <summary>What is wrong with <paramref name="domain"/> as a mail domain (two labels at least); null when it is one.</summary>
    public static string? DomainProblem(string domain)
    {
        if (domain.Length is 0 or > 253) return "the domain is empty or too long";
        var labels = domain.Split('.');
        if (labels.Length < 2) return $"the domain '{Shown(domain)}' has no dot";
        foreach (var l in labels)
            if (l.Length is 0 or > 63 || l.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') || l.StartsWith('-') || l.EndsWith('-'))
                return $"the domain '{Shown(domain)}' is not a domain name";
        return null;
    }

    /// <summary>
    /// A send's <c>to</c> or <c>cc</c> as addresses: one text or a list of texts, each one bare address (see the class), in lower case,
    /// without repeats. A bad one throws <see cref="ArgumentException"/> naming it and the argument.
    /// </summary>
    public static List<string> Addresses(JsonNode? value, string argument)
    {
        var texts = value switch
        {
            null => [],
            JsonValue v when v.GetValueKind() == JsonValueKind.String => [v.GetValue<string>()],
            JsonArray a => a.Select(i => i is JsonValue iv && iv.GetValueKind() == JsonValueKind.String ? iv.GetValue<string>()
                : throw new ArgumentException($"'{argument}' is not text or a list of texts")).ToList(),
            _ => throw new ArgumentException($"'{argument}' is not text or a list of texts"),
        };
        var list = new List<string>();
        foreach (var t in texts)
        {
            if (AddressProblem(t) is { } problem) throw new ArgumentException($"{argument} '{Shown(t)}' is not one address: {problem}");
            var lower = t.ToLowerInvariant();
            if (!list.Contains(lower, StringComparer.Ordinal)) list.Add(lower);
        }
        return list;
    }

    /// <summary>
    /// One allowed-recipients rule as stored: an exact address or "@domain", trimmed, in lower case. A bad one throws
    /// <see cref="ArgumentException"/> naming it.
    /// </summary>
    public static string Rule(string text)
    {
        var t = (text ?? "").Trim();
        if (t.StartsWith('@'))
        {
            var domain = t[1..];
            if (domain.Any(c => c < 0x21 || c > 0x7E || c is '@' or ',' or ';' or '<' or '>' or '"') || DomainProblem(domain) is not null)
                throw new ArgumentException($"'{Shown(t)}' is not an address (name@example.com) or a domain (@example.com): {DomainProblem(domain) ?? "it is not a domain name"}");
            return t.ToLowerInvariant();
        }
        return AddressProblem(t) is { } problem
            ? throw new ArgumentException($"'{Shown(t)}' is not an address (name@example.com) or a domain (@example.com): {problem}")
            : t.ToLowerInvariant();
    }

    /// <summary>Whether a rule allows the address (both as <see cref="Addresses"/> and <see cref="Rule"/> give them): the same address, or its exact domain.</summary>
    public static bool Allows(IEnumerable<string> rules, string address)
    {
        var a = address.ToLowerInvariant();
        var domain = a[(a.IndexOf('@') + 1)..];
        return rules.Any(r => r.StartsWith('@') ? string.Equals(r[1..], domain, StringComparison.Ordinal) : string.Equals(r, a, StringComparison.Ordinal));
    }

    /// <summary>What is wrong with a subject (a line break, a control character, too long); null when it is fine.</summary>
    public static string? SubjectProblem(string subject) =>
        subject.Trim().Length == 0 ? "the subject is empty"
        : subject.Any(c => c is '\r' or '\n') ? "the subject holds a line break"
        : subject.Any(char.IsControl) ? "the subject holds a control character"
        : subject.Length > MaxSubject ? $"the subject is longer than {MaxSubject} characters"
        : null;

    /// <summary>
    /// The file at <paramref name="file"/> if a send may attach it: a full path, inside one of <paramref name="roots"/> (the team's
    /// documents and the folders granted to the script or its team, as real paths) after "." and ".." are taken out, through no link or
    /// junction below the root (the file itself neither), a file that is there. Throws <see cref="ArgumentException"/> naming the file.
    /// </summary>
    public static string AttachmentPath(string file, IReadOnlyList<string> roots)
    {
        var shown = ShownPath(file);
        if (file.Length == 0 || file.Any(char.IsControl)) throw new ArgumentException($"attach '{shown}' is not a file path");
        if (!Path.IsPathFullyQualified(file)) throw new ArgumentException($"attach needs the file's full path, not '{shown}'");
        string full;
        try { full = Path.GetFullPath(file); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { throw new ArgumentException($"attach '{shown}' is not a file path"); }
        foreach (var r in roots)
        {
            if (string.IsNullOrWhiteSpace(r) || !Path.IsPathFullyQualified(r)) continue;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(r));
            var relative = Path.GetRelativePath(root, full);
            if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative)) continue;
            if (Ops.PathLinks.FirstLink(root, relative) is not null) throw new ArgumentException($"attach '{shown}' goes through a link, which is not followed");
            if (Directory.Exists(full)) throw new ArgumentException($"attach '{shown}' is a folder, not a file");
            if (!File.Exists(full)) throw new ArgumentException($"there is no file {shown} to attach");
            // and by real path: where the file really is must be inside where the folder really is
            var realRoot = RealPath(root);
            var realRelative = Path.GetRelativePath(realRoot, RealPath(full));
            if (realRelative == "." || realRelative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(realRelative))
                throw new ArgumentException($"attach '{shown}' is not really in {root}, which is not followed");
            return full;
        }
        throw new ArgumentException($"attach '{shown}' is not in the team's documents or a folder granted to the script or its team");
    }

    /// <summary>
    /// realpath(3) on any system: the full path with every link or junction in every component followed to its final target ("." and ".."
    /// taken out). A component that does not exist is kept as written.
    /// </summary>
    public static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        var at = root;
        foreach (var part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            at = Path.Combine(at, part);
            FileSystemInfo info = Directory.Exists(at) ? new DirectoryInfo(at) : new FileInfo(at);
            try
            {
                if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                    at = Path.GetFullPath(target.FullName);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* kept as written */ }
        }
        return at;
    }

    /// <summary>
    /// The files a send attaches, each checked by <see cref="AttachmentPath"/> and read once, at most <see cref="MaxAttachments"/>
    /// and <paramref name="maxBytes"/> in all (as read, so a file that grew after the check is still held to it).
    /// </summary>
    public static List<MailAttachment> Attachments(IReadOnlyList<string> files, IReadOnlyList<string> roots, long maxBytes)
    {
        if (files.Count > MaxAttachments) throw new ArgumentException($"a send attaches at most {MaxAttachments} files, not {files.Count}");
        var paths = files.Select(f => AttachmentPath(f, roots)).ToList();
        long total = 0;
        foreach (var (file, full) in files.Zip(paths))
        {
            total += new FileInfo(full).Length;
            if (total > maxBytes) throw new ArgumentException($"attach '{ShownPath(file)}' takes the attachments past {Size(maxBytes)}, the most a send of this mailbox attaches");
        }
        var list = new List<MailAttachment>();
        total = 0;
        foreach (var (file, full) in files.Zip(paths))
        {
            byte[] bytes;
            try
            {
                using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (total + stream.Length > maxBytes) throw new ArgumentException($"attach '{ShownPath(file)}' takes the attachments past {Size(maxBytes)}, the most a send of this mailbox attaches");
                bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new ArgumentException($"attach '{ShownPath(file)}' could not be read: {e.Message}"); }
            total += bytes.Length;
            list.Add(new MailAttachment(Path.GetFileName(full), full, bytes));
        }
        return list;
    }

    /// <summary>The message as it goes over SMTP: from the mailbox's address, to and cc as given, the text (and html) body and the files.</summary>
    public static MimeMessage Message(string from, IReadOnlyList<string> to, IReadOnlyList<string> cc, string subject, string text, string? html, IReadOnlyList<MailAttachment> attachments)
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress("", from));
        foreach (var a in to) m.To.Add(new MailboxAddress("", a));
        foreach (var a in cc) m.Cc.Add(new MailboxAddress("", a));
        m.Subject = subject;
        var at = from.IndexOf('@');
        m.MessageId = MimeUtils.GenerateMessageId(at >= 0 ? from[(at + 1)..] : "localhost");
        var body = new BodyBuilder { TextBody = text, HtmlBody = html };
        foreach (var f in attachments) body.Attachments.Add(f.Name, f.Bytes);
        m.Body = body.ToMessageBody();
        return m;
    }

    /// <summary>Sends the message on a signed-in SMTP session; a refusal by the server throws <see cref="MailException"/> saying what it refused.</summary>
    public static async Task SendAsync(ISmtpSession session, MimeMessage message, string at, CancellationToken ct)
    {
        try { await session.Client.SendAsync(message, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (SmtpCommandException e) when (e.ErrorCode == SmtpErrorCode.RecipientNotAccepted)
        {
            throw new MailException(MailFailure.Protocol, $"the SMTP server at {at} did not accept the recipient {e.Mailbox?.Address} ({(int)e.StatusCode}); nothing was sent", e);
        }
        catch (SmtpCommandException e)
        {
            throw new MailException(MailFailure.Protocol, $"the SMTP server at {at} refused the message ({(int)e.StatusCode} {Shown(e.Message)}); nothing was sent", e);
        }
        catch (Exception e) when (e is IOException or ProtocolException or ServiceNotConnectedException or TimeoutException)
        {
            throw new MailException(MailFailure.Protocol, $"the SMTP server at {at} broke off the send ({e.GetType().Name})", e);
        }
    }

    /// <summary>A size as a person reads it ("10 MB", "512 KB").</summary>
    public static string Size(long bytes) => bytes <= 0 ? $"{bytes} bytes" : bytes % (1024 * 1024) == 0 ? $"{bytes / 1024 / 1024} MB" : bytes % 1024 == 0 ? $"{bytes / 1024} KB" : $"{bytes} bytes";

    /// <summary>A value as a refusal shows it: control characters written as \r, \n or \uXXXX, cut at <paramref name="max"/> characters (a path: 400).</summary>
    public static string Shown(string s, int max = 100)
    {
        var sb = new StringBuilder();
        foreach (var c in s.Length > max ? s[..max] : s)
            sb.Append(c switch { '\r' => "\\r", '\n' => "\\n", _ when char.IsControl(c) => $"\\u{(int)c:x4}", _ => c.ToString() });
        return s.Length > max ? sb.Append('…').ToString() : sb.ToString();
    }

    private static string ShownPath(string s) => Shown(s, 400);
}
