namespace Yawble.Core.Policy;

/// <summary>What lstat(2) finds at a path: its last component is not followed (earlier components are, as the OS does).</summary>
public enum PathEntryKind
{
    /// <summary>Nothing there (ENOENT, ENOTDIR).</summary>
    Missing,

    /// <summary>A folder, a file or anything else that is not a link.</summary>
    Present,

    /// <summary>A symbolic link, whatever its target (a dangling link is a link).</summary>
    Link,

    /// <summary>It could not be looked at (EACCES, or the link's target could not be read).</summary>
    Unreadable,
}

/// <summary>One lstat-like answer: the kind, and a link's target as written in the link (relative or absolute).</summary>
public readonly record struct PathEntry(PathEntryKind Kind, string? Target = null)
{
    public static PathEntry Missing => new(PathEntryKind.Missing);
    public static PathEntry Present => new(PathEntryKind.Present);
    public static PathEntry Unreadable => new(PathEntryKind.Unreadable);
    public static PathEntry LinkTo(string target) => new(PathEntryKind.Link, target);
}

/// <summary>
/// A denied path the request does not carry as given. <paramref name="Emitted"/> is what it carries in its place (the
/// dangling link's would-be target), or null when the path is left out (a loop, an unreadable link).
/// <paramref name="Why"/> says why, for the launcher's log.
/// </summary>
public sealed record DeniedPathChange(string Given, string? Emitted, string Why)
{
    /// <summary>One line for the launcher's log: the path given, what was done with it and why.</summary>
    public string Describe() => Emitted is { } e
        ? $"denied path {Given} is {Why}: {e} is denied in its place"
        : $"denied path {Given} is {Why}: it is left out of the request";
}

/// <summary>
/// Linux and macOS: sandbox release 1.1.0 refuses to start when a denied path is a dangling link or a loop (#1531;
/// 1.0.1 masked it). A broken dotfile link (~/.ssh, ~/.claude) would then stop every run. Each denied path is walked
/// with an lstat-like look at the host (a link in ANY component is followed, as realpath(3) does):
/// <list type="bullet">
/// <item>a real folder or file, also through valid links: kept as given;</item>
/// <item>a plain missing path, the missing part not reached through a link: kept as given (1.1.0 allows missing trailing names);</item>
/// <item>a path through a dangling link: its would-be target (the real folder the links lead to plus the missing names)
/// is denied in its place, so that place stays denied if it appears during the run (a trailing slash given is kept);</item>
/// <item>a missing name followed by "..": left out, as the OS stops at the missing name and no form of it exists to deny;</item>
/// <item>a loop (more than <see cref="MaxLinks"/> links) or a link that cannot be read: left out, as no form of it exists to deny.</item>
/// </list>
/// Names are resolved one at a time like realpath(3), never collapsed by text: ".." goes to the parent of the real folder
/// reached (at / it stays /). Every emitted path is absolute and normal (<see cref="IsNormal"/>).
/// The production canonicaliser (<see cref="HostPathCanonicalizer"/>) already sends most dangling links as their targets;
/// this walk is the last word on the list the request carries, whatever canonicaliser ran. Windows is never walked.
/// </summary>
public static class DeniedLinks
{
    /// <summary>The most links followed for one path (the OS's own ELOOP limit, as <see cref="HostPathCanonicalizer"/>).</summary>
    public const int MaxLinks = 40;

    /// <summary>
    /// The list the request carries in place of <paramref name="denied"/> (in order, without duplicates) and each change.
    /// A kept path is returned exactly as given (a trailing slash is never stripped). A rewritten path is never /, the
    /// home or one of <paramref name="never"/> (the app root, the grants): such a rewrite is left out instead.
    /// </summary>
    public static (List<string> Denied, IReadOnlyList<DeniedPathChange> Changes) Apply(
        IReadOnlyList<string> denied, Func<string, PathEntry> lstat, PolicyPaths paths, IEnumerable<string>? never = null)
    {
        var result = new List<string>();
        var changes = new List<DeniedPathChange>();
        var forbidden = new List<string> { "/", paths.Home };
        forbidden.AddRange(never ?? []);
        foreach (var given in denied)
        {
            var (emitted, why) = Check(given, lstat);
            if (why is not null && emitted is { } e && forbidden.Any(f => paths.Same(e.Length > 1 ? e.TrimEnd('/') : e, f.Length > 1 ? f.TrimEnd('/') : f)))
                (emitted, why) = (null, $"{why} whose would-be form {e} is never denied (the root, the home, the app root or a grant)");
            if (why is not null) changes.Add(new DeniedPathChange(given, emitted, why));
            if (emitted is not null && !result.Any(r => paths.Same(r, emitted))) result.Add(emitted);
        }
        return (result, changes);
    }

    /// <summary>
    /// One path: (the path itself, null) when it is kept; (the would-be target, why) when it is rewritten; (null, why)
    /// when it is left out. Only an absolute Unix path is walked; anything else is kept.
    /// </summary>
    public static (string? Emitted, string? Why) Check(string path, Func<string, PathEntry> lstat)
    {
        if (!path.StartsWith('/')) return (path, null);
        // A trailing slash is kept on what is emitted, rewritten or not.
        var slash = path.Length > 1 && path.EndsWith('/') ? "/" : "";
        var current = "/";
        // Each pending name, and whether it came from a link's target (a missing one of those means a dangling link).
        // Names are taken one at a time, as realpath(3) does: "." stays, ".." goes to the parent of the REAL folder
        // reached so far (at / it stays /), and a link puts its target's names in front.
        var pending = Split(path).Select(n => (Name: n, FromLink: false)).ToList();
        var links = 0;
        while (pending.Count > 0)
        {
            var (name, fromLink) = pending[0];
            pending.RemoveAt(0);
            if (name == ".") continue;
            if (name == "..")
            {
                current = Parent(current);
                continue;
            }
            var next = Join(current, [name]);
            var entry = lstat(next);
            switch (entry.Kind)
            {
                case PathEntryKind.Present:
                    current = next;
                    continue;
                case PathEntryKind.Link:
                    if (++links > MaxLinks) return (null, $"a link loop (more than {MaxLinks} links on the way)");
                    if (string.IsNullOrEmpty(entry.Target)) return (null, $"a link whose target cannot be read ({next})");
                    if (entry.Target.StartsWith('/')) current = "/";
                    pending.InsertRange(0, Split(entry.Target).Select(n => (n, true)));
                    continue;
                case PathEntryKind.Unreadable:
                    // The person's account cannot look there, and the run uses the same account.
                    if (links > 0) return (null, $"behind a link that cannot be followed ({next} cannot be read)");
                    return IsNormal(path) ? (path, null) : (null, $"a path not in normal form behind a folder that cannot be read ({next})");
                default:
                    // The missing name and every name after it. A ".." after a missing name has no would-be form: the OS
                    // stops at the missing name (ENOENT), so no place exists to deny and the path is left out.
                    var tail = new List<string> { name };
                    tail.AddRange(pending.Select(p => p.Name).Where(n => n != "."));
                    if (tail.Contains("..")) return (null, $"a missing folder followed by .. ({next} is missing)");
                    var wouldBe = Join(current, tail) + slash;
                    // A plain missing path (the missing name not reached through a link): 1.1.0 allows it, kept as given.
                    if (!fromLink) return IsNormal(path) ? (path, null) : (wouldBe, "a path not in normal form");
                    // A dangling link: the real folder reached plus the missing names.
                    return (wouldBe, "a dangling link");
            }
        }
        return Kept(path, current + (current == "/" ? "" : slash));
    }

    /// <summary>
    /// True when <paramref name="path"/> is absolute and normal: no "." or ".." name and no "//" (one trailing slash is
    /// allowed). Seatbelt and Landlock match the literal path, so every path the request carries must be in this form.
    /// </summary>
    public static bool IsNormal(string path)
    {
        if (!path.StartsWith('/')) return false;
        if (path == "/") return true;
        var body = path.EndsWith('/') ? path[1..^1] : path[1..];
        return body.Split('/').All(n => n.Length > 0 && n != "." && n != "..");
    }

    // A path the walk found real: kept as given when normal, else its resolved form (never the root).
    private static (string? Emitted, string? Why) Kept(string path, string resolved) =>
        IsNormal(path) ? (path, null)
        : resolved == "/" ? (null, "a path not in normal form that resolves to the root")
        : (resolved, "a path not in normal form");

    /// <summary>The real disk's lstat: a link (with its target as written), present, missing or unreadable.</summary>
    public static PathEntry HostLstat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget is { } target) return PathEntry.LinkTo(target);
            return info.Exists || Directory.Exists(path) ? PathEntry.Present : PathEntry.Missing;
        }
        catch (UnauthorizedAccessException) { return PathEntry.Unreadable; }
        catch (IOException) { return PathEntry.Unreadable; }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return PathEntry.Missing; }
    }

    private static string[] Split(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static string Join(string folder, IEnumerable<string> names) => "/" + string.Join('/', Split(folder).Concat(names));

    // ".." of the real folder reached so far; at / it stays / (as the OS does).
    private static string Parent(string folder)
    {
        var i = folder.TrimEnd('/').LastIndexOf('/');
        return i <= 0 ? "/" : folder[..i];
    }
}
