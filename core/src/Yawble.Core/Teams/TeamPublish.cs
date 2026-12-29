using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Yawble.Core.Teams;

/// <summary>What became of one publish.</summary>
public enum TeamPublishResult
{
    /// <summary>The team repository has no origin (the app's own managed repository, or a local-only one).</summary>
    NoRepository,

    /// <summary>Every branch is already on origin.</summary>
    NothingToPublish,

    /// <summary>Branches reached origin (<see cref="TeamPublishReport.Branches"/>).</summary>
    Published,

    /// <summary>git did not publish: an unreachable origin, a refused credential, a timeout. Retryable; the next run
    /// end tries again. <see cref="TeamPublishReport.Branches"/> names what did NOT reach origin.</summary>
    PushFailed,

    /// <summary>Branches were refused: they do not extend origin's copy (amended or rebased after a push), a commit holds
    /// something shaped like a secret (GitHub push protection), another rule of the repository refused them, or a branch on
    /// origin is in their way. <see cref="TeamPublishReport.Reason"/> says which, for each. Trying again does not help;
    /// the others were still pushed (<see cref="TeamPublishReport.Published"/>).</summary>
    Rejected,
}

/// <param name="Reason">One line, set for PushFailed and Rejected. A failure: git's own words, cleaned and shortened. A
/// refusal: each refused branch with its reason (<see cref="PushRefusal.ReasonOf"/>), never git's raw block.</param>
public sealed record TeamPublishReport(TeamPublishResult Result, IReadOnlyList<string> Branches, string? Reason = null, IReadOnlyList<string>? Published = null)
{
    public static readonly TeamPublishReport None = new(TeamPublishResult.NoRepository, []);
    public static readonly TeamPublishReport Nothing = new(TeamPublishResult.NothingToPublish, []);

    /// <summary>
    /// One report for the team's repositories: the primary's, then an extra's (its branches named "&lt;repo&gt;: branch").
    /// The worse result wins (a failed push over a refusal over a publish); every branch and reason is kept.
    /// </summary>
    public static TeamPublishReport Combine(TeamPublishReport primary, string extraName, TeamPublishReport extra)
    {
        if (extra.Result is TeamPublishResult.NoRepository) return primary;
        static int Rank(TeamPublishResult r) => r switch
        {
            TeamPublishResult.PushFailed => 4,
            TeamPublishResult.Rejected => 3,
            TeamPublishResult.Published => 2,
            TeamPublishResult.NothingToPublish => 1,
            _ => 0,
        };
        IEnumerable<string> Named(IEnumerable<string>? bs) => (bs ?? []).Select(b => $"{extraName}: {b}");
        var result = Rank(extra.Result) > Rank(primary.Result) ? extra.Result : primary.Result;
        var reason = string.Join("; ", new[] { primary.Reason, extra.Reason is null ? null : $"{extraName}: {extra.Reason}" }.Where(r => r is not null));
        var published = (primary.Published ?? []).Concat(Named(extra.Published)).ToList();
        return new TeamPublishReport(result, [.. primary.Branches, .. Named(extra.Branches)], reason.Length == 0 ? null : reason,
            published.Count == 0 && primary.Published is null && extra.Published is null ? null : published);
    }
}

/// <summary>
/// The one git command that uses the person's own git setup: <c>git push origin refs/heads/B:refs/heads/B</c> in the
/// TEAM repository (the person's or the app's, never a clone an agent used), so the person's remote and credential
/// helper apply, as for any push they make themselves.
/// No prompt ever opens (GIT_TERMINAL_PROMPT=0, GCM_INTERACTIVE=never): a missing credential is a PushFailed with
/// git's reason. Never forced (no '+', no --force). Every other host git command stays on <see cref="HostGit"/>.
/// </summary>
/// <param name="globalConfig">Tests only: when set, no system config is read and this file is the global one, so the
/// person's own git setup (hooks, credential helpers) never applies to a test's temp repositories.</param>
public sealed class PersonGitPush(TimeSpan? timeout = null, string? globalConfig = null)
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(2);

    /// <summary>Tests only: answers every command in place of git, so a refusal of any wording can be tried without a remote.</summary>
    internal Func<IReadOnlyList<string>, CancellationToken, Task<GitResult>>? Seam { get; set; }

    /// <summary>
    /// Pushes one branch (or, with <paramref name="source"/>, a commit) to origin's refs/heads/<paramref name="branch"/>.
    /// Never forced: the refspec has no '+', and there is no --force anywhere.
    /// </summary>
    public Task<GitResult> PushAsync(string teamRepo, string branch, CancellationToken ct, string? source = null) =>
        RunAsync(teamRepo, ["push", "--porcelain", "--no-verify", "origin", $"{source ?? "refs/heads/" + branch}:refs/heads/{branch}"], ct);

    /// <summary>
    /// Any other git command that must reach origin as the person does (the Git dialog's Fetch). The person's config
    /// applies; prompts are off; askpass is off. Callers pass only network commands against origin. The only pushes here
    /// that replace a commit are the person's own confirmed actions, each with --force-with-lease on the commit shown: a
    /// branch delete, and a member branch's realign to its clone.
    /// </summary>
    public async Task<GitResult> RunAsync(string teamRepo, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (Seam is { } seam) return await seam(args, ct);
        var psi = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = teamRepo,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        // The person's config applies, but nothing from this process's environment steers git.
        foreach (var key in psi.Environment.Keys.ToArray())
            if (key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)) psi.Environment.Remove(key);
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GCM_INTERACTIVE"] = "never";
        psi.Environment["LC_ALL"] = "C";
        if (globalConfig is not null)
        {
            psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            psi.Environment["GIT_CONFIG_GLOBAL"] = globalConfig;
        }
        // --no-verify: a pre-push hook would run on the host, outside every sandbox, often over the members' code
        // (tests, build scripts); the app never runs agent-written code unsandboxed.
        foreach (var a in new[] { "-c", "core.askPass=" }.Concat(args)) psi.ArgumentList.Add(a);
        using var process = GitProgram.Start(psi);
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        // Out of time or cancelled by the caller: git (and its transport helpers) is stopped either way.
        if (!await HostProcess.WaitOrStopAsync(process, _timeout, ct))
            return new GitResult(-1, "", $"git {args[0]} ran out of time after {_timeout.TotalSeconds:0}s and was stopped; the origin may be unreachable");
        return new GitResult(process.ExitCode, (await stdout).ReplaceLineEndings("\n").Trim(), (await stderr).ReplaceLineEndings("\n").Trim());
    }

    /// <summary>Removes a credential git may quote from a remote URL (https://user:token@host).</summary>
    public static string Redact(string text) => Regex.Replace(text, @"(?i)\b([a-z][a-z0-9+.-]*://)[^/\s@]+@", "$1***@");

    /// <summary>Whether origin refused the ref itself (<see cref="PushRefusal.WhyOf"/> says why), as opposed to the transport failing.</summary>
    public static bool IsRefused(string output) =>
        output.Contains("[rejected]", StringComparison.Ordinal) || output.Contains("[remote rejected]", StringComparison.Ordinal)
        || output.Contains("non-fast-forward", StringComparison.Ordinal) || output.Contains("fetch first", StringComparison.Ordinal);
}

/// <summary>
/// Why origin refused a push, in one short line. The remote's text is untrusted: what is taken from it is one line,
/// without control characters or links, with secrets masked and its length limited.
/// </summary>
public static class PushRefusal
{
    public const string Rewritten = "rewritten after it was pushed";
    public const string Unrecognised = "origin refused it without a reason the app recognises";

    /// <summary>How the reason of a push-protection refusal starts: what it is recognised by afterwards (<see cref="SecretRefusals"/>).</summary>
    public const string SecretInCommit = "GitHub refused it because a commit holds something shaped like a secret";

    private const string LaterCommit = "; a later commit does not help";

    private const int PlacesNamed = 3;
    private const int PlaceChars = 120;
    private const int RemoteReasonChars = 200;
    private const int StoredChars = 4000;

    /// <summary>git's output of one refused push as one line. Never the secret's value, never GitHub's unblock link.</summary>
    public static string WhyOf(string output)
    {
        var remote = new List<string>(); // what the server said, without git's "remote:"
        string? status = null; // the words git puts in brackets after "[rejected]" or "[remote rejected]"
        foreach (var raw in output.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("remote:", StringComparison.Ordinal)) remote.Add(line["remote:".Length..].Trim());
            else status ??= StatusOf(line);
        }

        // GH013 is any rule of the repository; only this rule is push protection.
        if (remote.Any(l => l.Contains("Push cannot contain secrets", StringComparison.Ordinal)))
            return SecretInCommit + PlacesOf(remote) + LaterCommit + ", since every commit is checked: the person must sort out that commit";

        if (status is "non-fast-forward" or "fetch first"
            || (status is null && (output.Contains("non-fast-forward", StringComparison.Ordinal) || output.Contains("fetch first", StringComparison.Ordinal))))
            return Rewritten;

        var said = Said(remote);
        var reason = Short(said ?? status ?? "", RemoteReasonChars);
        if (reason.Length == 0) return Unrecognised;
        var rule = remote.Any(l => IsRuleHeader(l) || l.Contains("protected branch", StringComparison.OrdinalIgnoreCase))
            || (status is not null && (status.Contains("protected branch", StringComparison.OrdinalIgnoreCase)
                || status.Contains("rule violations", StringComparison.OrdinalIgnoreCase)));
        return (rule ? "a rule of the repository refused it: " : "origin refused it: ") + reason;
    }

    /// <summary>Whether a force-with-lease push was refused because origin's copy is no longer the commit it was given (git says "stale info").</summary>
    public static bool IsStale(string output) => output.Contains("(stale info)", StringComparison.Ordinal);

    /// <summary>A push that failed without origin refusing the ref (network, sign-in): git's text as one masked line, never a refusal.</summary>
    public static string FailureLine(string output) => OneLine(PersonGitPush.Redact(output), 300).TrimEnd('.', ' ');

    /// <summary>
    /// The refused branches of one repository, each with its own reason; branches refused for the same reason are named
    /// together ("a, b: why"). A null branch is a sentence of the app's own that names its branch, kept as it is.
    /// </summary>
    public static string ReasonOf(IReadOnlyList<(string? Branch, string Why)> refusals) =>
        string.Join("; ", refusals.GroupBy(r => (Own: r.Branch is null, r.Why)).Select(g =>
            (g.Key.Own ? "" : string.Join(", ", g.Select(r => r.Branch)) + ": ") + g.Key.Why.TrimEnd('.')));

    /// <summary>A branch refused because of a secret in a commit. <c>Repo</c>: an added repository's name, null for the main one. <c>Commits</c>: the commits GitHub named (shortened; may be none).</summary>
    public sealed record SecretRefusal(string? Repo, string Branch, IReadOnlyList<string> Commits);

    /// <summary>
    /// The branches of a publish report (<see cref="TeamPublishReport.Branches"/> and its Reason, as <see cref="ReasonOf"/> and
    /// <see cref="TeamPublishReport.Combine"/> wrote them) that were refused because of a secret in a commit. Only branches the
    /// report itself lists: the rest of the reason holds the remote's words.
    /// </summary>
    public static IReadOnlyList<SecretRefusal> SecretRefusals(string? reason, IReadOnlyList<string> branches)
    {
        if (reason is null || !reason.Contains(SecretInCommit, StringComparison.Ordinal)) return [];
        // An added repository's branches are listed as "repo: branch"; in the reason only its first refusal carries the name.
        var repos = branches.Select(b => b.IndexOf(": ", StringComparison.Ordinal) is var at and > 0 ? b[..at] : null).OfType<string>().Distinct().ToList();
        var found = new List<SecretRefusal>();
        foreach (Match m in Regex.Matches(reason, @"(?:^|[;:] )(?<names>[^\s:]+(?:, [^\s:]+)*): " + Regex.Escape(SecretInCommit) + "(?<places>.*?)" + Regex.Escape(LaterCommit)))
        {
            var names = m.Groups["names"];
            string? repo = null;
            var nearest = -1;
            foreach (var r in repos)
            {
                var at = reason.StartsWith(r + ": ", StringComparison.Ordinal) ? 0 : -1;
                var later = reason[..names.Index].LastIndexOf($"; {r}: ", StringComparison.Ordinal);
                if (Math.Max(at, later) is var start && start > nearest) (repo, nearest) = (r, start);
            }
            var commits = Regex.Matches(m.Groups["places"].Value, "(?:^: |, )commit ([0-9a-f]{7,64}) at ").Select(c => c.Groups[1].Value).Distinct().ToList();
            foreach (var name in names.Value.Split(", "))
                if (branches.Contains(repo is null ? name : $"{repo}: {name}")) found.Add(new SecretRefusal(repo, name, commits));
        }
        return found;
    }

    /// <summary>A stored reason as it may be shown, or null when there is none. Older versions stored git's raw output (several lines).</summary>
    public static string? Shown(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        var text = stored.Contains('\n') && PersonGitPush.IsRefused(stored) ? WhyOf(stored) : OneLine(stored, StoredChars);
        return text.TrimEnd('.') is { Length: > 0 } shown ? shown : null;
    }

    /// <summary>Untrusted text as one line: no control or invisible formatting characters, secrets masked, at most <paramref name="max"/> characters.</summary>
    public static string OneLine(string text, int max)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in Regex.Replace(text, @"\x1b\[[0-9;?]*[ -/]*[@-~]", ""))
        {
            var blank = char.IsWhiteSpace(c) || char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format;
            if (!blank) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }
        var line = DeliverableDigest.Mask(sb.ToString().Trim());
        if (line.Length <= max) return line;
        var end = max - 3;
        if (char.IsHighSurrogate(line[end - 1])) end--;
        return line[..end] + "...";
    }

    private static string Short(string text, int max) =>
        OneLine(Regex.Replace(text, @"(?i)\S*(?:https?://|unblock-secret)\S*", ""), max).TrimEnd('.', ' ');

    private static string? StatusOf(string line)
    {
        var at = line.IndexOf("[rejected]", StringComparison.Ordinal);
        if (at < 0) at = line.IndexOf("[remote rejected]", StringComparison.Ordinal);
        if (at < 0) return null;
        // "[rejected] a -> b (why)", or with --porcelain "[rejected] (why)". A branch name has no space.
        var open = line.IndexOf(" (", at, StringComparison.Ordinal);
        return open >= 0 && line.EndsWith(')') ? line[(open + 2)..^1].Trim() : null;
    }

    private static bool IsRuleHeader(string line) => Regex.IsMatch(line, @"^error: GH\d{3}: ");

    /// <summary>What the server gave as its reason: the lines after GitHub's "error: GHnnn:" header, or GitLab's own line.</summary>
    private static string? Said(List<string> remote)
    {
        var header = remote.FindIndex(IsRuleHeader);
        if (header < 0)
            return remote.Find(l => l.StartsWith("GitLab: ", StringComparison.Ordinal))?["GitLab: ".Length..];
        var reasons = remote.Skip(header + 1)
            .Select(l => l.StartsWith("- ", StringComparison.Ordinal) ? l[2..] : l.StartsWith("error: ", StringComparison.Ordinal) ? l["error: ".Length..] : "")
            .Select(l => l.Trim().TrimEnd('.')).Where(l => l.Length > 0).Take(2).ToList();
        return reasons.Count == 0 ? null : string.Join(", ", reasons);
    }

    /// <summary>The places GitHub names ("- commit: ..." then "path: file:line"): the first few, then how many more.</summary>
    private static string PlacesOf(List<string> remote)
    {
        var places = new List<string>();
        string? commit = null;
        foreach (var line in remote)
        {
            if (Regex.Match(line, "^- commit: ([0-9a-f]{7,64})$") is { Success: true } m) commit = m.Groups[1].Value;
            else if (commit is not null && line.StartsWith("path: ", StringComparison.Ordinal))
            {
                places.Add($"commit {commit[..Math.Min(10, commit.Length)]} at {Short(line["path: ".Length..], PlaceChars)}");
                commit = null;
            }
        }
        places = places.Distinct(StringComparer.Ordinal).ToList();
        if (places.Count == 0) return "";
        var more = places.Count - PlacesNamed;
        return ": " + string.Join(", ", places.Take(PlacesNamed)) + (more > 0 ? $" and {more} more" : "");
    }
}
