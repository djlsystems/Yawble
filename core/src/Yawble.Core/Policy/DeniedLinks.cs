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
/// A denied path that a link (or a path not in normal form) turns into /, the home, the app root or a grant: the run is
/// refused, as denying that place would shut the run out of it and leaving the path out would leave it open.
/// Each reason names the denied path and where it points. An <see cref="InvalidOperationException"/>, as a compiler
/// invariant's (~/Library/Keychains), so the launcher refuses the run with it.
/// </summary>
public sealed class DeniedPathRefusedException(IReadOnlyList<string> reasons)
    : InvalidOperationException("the run is refused: " + string.Join("; ", reasons))
{
    public IReadOnlyList<string> Reasons { get; } = reasons;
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
/// <item>a loop (more than <see cref="MaxLinks"/> links) or a link that cannot be read: left out, as no form of it exists to deny;</item>
/// <item>a path whose place (a dangling link's would-be target, a valid link's real target, a non-normal path's
/// resolved form) is /, the home, the app root or a grant: the run is refused (<see cref="DeniedPathRefusedException"/>),
/// never dropped and never denied as that place;</item>
/// <item>a dangling link then a ".." of the path as written, whose text (".." collapsed by text) is /, the home, the app
/// root or a parent of one, or a grant or a parent or child of one: the run is refused, naming the denial as written,
/// where the link would lead and that place (card 1037).</item>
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
    /// A kept path is returned exactly as given (a trailing slash is never stripped).
    /// A denied path whose place is /, the home or one of <paramref name="never"/> (the app root, the grants) - a dangling
    /// link's would-be target, a valid link's real target (a link in any component), or a path not in normal form - is
    /// never dropped and never denied as that place: the run is refused (<see cref="DeniedPathRefusedException"/>), with
    /// a reason naming the denied path and where it points. A path given as that place, with no link on the way, is not
    /// this rule's (it is the merger's and the invariants').
    /// </summary>
    public static (List<string> Denied, IReadOnlyList<DeniedPathChange> Changes) Apply(
        IReadOnlyList<string> denied, Func<string, PathEntry> lstat, PolicyPaths paths, IEnumerable<string>? never = null) =>
        Apply(denied, lstat, paths, (never ?? []).Select(n => (n, "the app root or a grant")));

    /// <summary><see cref="Apply(IReadOnlyList{string}, Func{string, PathEntry}, PolicyPaths, IEnumerable{string}?)"/> with
    /// each never place named for the refusal (the root and the home are always in the list).</summary>
    public static (List<string> Denied, IReadOnlyList<DeniedPathChange> Changes) Apply(
        IReadOnlyList<string> denied, Func<string, PathEntry> lstat, PolicyPaths paths, IEnumerable<(string Path, string What)> never)
    {
        var result = new List<string>();
        var changes = new List<DeniedPathChange>();
        var refusals = new List<string>();
        var forbidden = new List<(string Path, string What)> { ("/", "the root"), (paths.Home, "the home") };
        forbidden.AddRange(never);
        foreach (var given in denied)
        {
            var walked = Walk(given, lstat);
            // A dangling link then "..": the OS stops at the missing name, and the path reads by text as another place. When
            // that textual place is /, the home, the app root (or a parent of one) or a grant (or a parent or child of one),
            // the run is refused: which of the two the person meant cannot be told, and either way one is left open.
            if (walked.Dangling is { } dd && TextualHit(dd.Textual, forbidden, paths) is { Path: not null, What: not null } th)
            {
                refusals.Add(DanglingDotDotReason(given, dd.Textual, dd.WouldLead, th.Path, th.What));
                continue;
            }
            var (emitted, why) = (walked.Emitted, walked.Why);
            var place = walked.Place;
            var hit = place is not null && (why is not null || walked.ThroughLink)
                ? forbidden.FirstOrDefault(f => paths.Same(Bare(place), Bare(f.Path)))
                : default;
            if (place is not null && hit.Path is not null)
            {
                var how = why == "a dangling link" ? "is a dangling link onto" : walked.ThroughLink ? "is a link to" : "resolves to";
                refusals.Add($"denied path {given} {how} {Bare(place)} ({hit.What}): denying {Bare(place)} would shut the run out of it and " +
                    $"leaving {given} out would leave it open, so the run is not started; mend or remove the link, or take {given} out of the deny list");
                continue;
            }
            if (why is not null) changes.Add(new DeniedPathChange(given, emitted, why));
            if (emitted is not null && !result.Any(r => paths.Same(r, emitted))) result.Add(emitted);
        }
        if (refusals.Count > 0) throw new DeniedPathRefusedException(refusals);
        return (result, changes);
    }

    private static string Bare(string p) => p.Length > 1 ? p.TrimEnd('/') : p;

    // The textual place against the never places: /, the home and the app root when it is one of them or a parent of one
    // (every path is a child of / and most of the home); a grant also when it is a child of one.
    private static (string? Path, string? What) TextualHit(string textual, IEnumerable<(string Path, string What)> forbidden, PolicyPaths paths)
    {
        var t = Bare(textual);
        foreach (var (path, what) in forbidden)
        {
            var p = Bare(path);
            var grant = what.Contains("grant", StringComparison.Ordinal);
            if (paths.IsWithin(p, t) || (grant && paths.IsWithin(t, p))) return (p, what);
        }
        return (null, null);
    }

    /// <summary>The refusal of a denial through a dangling link then "..": the denial as written, where the link would
    /// lead and the place its text reads as.</summary>
    public static string DanglingDotDotReason(string given, string textual, string wouldLead, string place, string what) =>
        $"denied path {given} goes through a dangling link and then '..': it would lead to {wouldLead}, but by its text it is {Bare(textual)}, " +
        $"which is or holds or lies in {place} ({what}); the place meant cannot be told, so the run is not started; mend or remove the link, " +
        $"or write the denial without '..'";

    /// <summary>
    /// A path whose walk passes a dangling link and then a ".." of the path as written: its textual form (".." collapsed by
    /// text, at / staying /) and where the link would lead (the real folder reached, then the rest collapsed by text, as
    /// <see cref="HostPathCanonicalizer"/> sends it). Null for any other path (a ".." after a real folder, a valid link or
    /// a plain missing name is not this one).
    /// </summary>
    public static (string Textual, string WouldLead)? DanglingThenDotDot(string path, Func<string, PathEntry> lstat) =>
        Walk(path, lstat).Dangling;

    /// <summary>
    /// One path: (the path itself, null) when it is kept; (the would-be target, why) when it is rewritten; (null, why)
    /// when it is left out. Only an absolute Unix path is walked; anything else is kept.
    /// </summary>
    public static (string? Emitted, string? Why) Check(string path, Func<string, PathEntry> lstat)
    {
        var walked = Walk(path, lstat);
        return (walked.Emitted, walked.Why);
    }

    /// <summary>
    /// One walk: what <see cref="Check"/> returns, plus the place the path names on the disk (a real path, or a dangling
    /// link's would-be target; null for a loop, an unreadable link or a missing name followed by "..") and whether a
    /// link was followed on the way. <paramref name="Dangling"/> is set when the walk passed a dangling link and then a
    /// ".." of the path as written (<see cref="DanglingThenDotDot"/>).
    /// </summary>
    private readonly record struct Walked(string? Emitted, string? Why, string? Place, bool ThroughLink,
        (string Textual, string WouldLead)? Dangling = null);

    private static Walked Walk(string path, Func<string, PathEntry> lstat)
    {
        if (!path.StartsWith('/')) return new(path, null, null, false);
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
                    if (++links > MaxLinks) return new(null, $"a link loop (more than {MaxLinks} links on the way)", null, true);
                    if (string.IsNullOrEmpty(entry.Target)) return new(null, $"a link whose target cannot be read ({next})", null, true);
                    if (entry.Target.StartsWith('/')) current = "/";
                    pending.InsertRange(0, Split(entry.Target).Select(n => (n, true)));
                    continue;
                case PathEntryKind.Unreadable:
                    // The person's account cannot look there, and the run uses the same account.
                    if (links > 0) return new(null, $"behind a link that cannot be followed ({next} cannot be read)", null, true);
                    return IsNormal(path) ? new(path, null, path, false)
                        : new(null, $"a path not in normal form behind a folder that cannot be read ({next})", null, false);
                default:
                    // The missing name and every name after it. A ".." after a missing name has no would-be form: the OS
                    // stops at the missing name (ENOENT), so no place exists to deny and the path is left out.
                    var tail = new List<string> { name };
                    tail.AddRange(pending.Select(p => p.Name).Where(n => n != "."));
                    if (tail.Contains(".."))
                    {
                        // A dangling link (the missing name came from a link's target) and then a ".." of the path as
                        // written: where it would lead, and what its text reads as.
                        var dangling = fromLink && pending.Any(p => p.Name == ".." && !p.FromLink)
                            ? (Lexical(path), Lexical(Join(current, tail)))
                            : ((string, string)?)null;
                        return new(null, $"a missing folder followed by .. ({next} is missing)", null, links > 0, dangling);
                    }
                    var wouldBe = Join(current, tail) + slash;
                    // A plain missing path (the missing name not reached through a link): 1.1.0 allows it, kept as given.
                    if (!fromLink) return IsNormal(path) ? new(path, null, wouldBe, links > 0) : new(wouldBe, "a path not in normal form", wouldBe, links > 0);
                    // A dangling link: the real folder reached plus the missing names.
                    return new(wouldBe, "a dangling link", wouldBe, true);
            }
        }
        var resolved = current + (current == "/" ? "" : slash);
        var (emitted, why) = Kept(path, resolved);
        return new(emitted, why, resolved, links > 0);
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

    // "." dropped and ".." collapsed by text (at / it stays /): the path as it reads, not where the disk puts it.
    private static string Lexical(string path)
    {
        var stack = new List<string>();
        foreach (var n in Split(path))
        {
            if (n == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
            else if (n != ".") stack.Add(n);
        }
        return "/" + string.Join('/', stack);
    }

    // ".." of the real folder reached so far; at / it stays / (as the OS does).
    private static string Parent(string folder)
    {
        var i = folder.TrimEnd('/').LastIndexOf('/');
        return i <= 0 ? "/" : folder[..i];
    }
}
