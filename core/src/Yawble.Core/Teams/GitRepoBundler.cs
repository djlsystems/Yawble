using System.Diagnostics;

namespace Yawble.Core.Teams;

/// <summary>
/// <see cref="ITeamRepoBundler"/> over the git on this computer: <c>git bundle create --all</c> and, on the other side,
/// a clone of the bundle with the team's branches renamed to the new branch part. Every git step is watched: one that uses no
/// processor time and prints nothing (and writes nothing to the bundle file) for <see cref="NoProgressTimeout"/> is stopped
/// with its whole process tree, and a cancel stops it the same way. Tests give a fake starter and clock.
/// </summary>
public sealed class GitRepoBundler : ITeamRepoBundler
{
    /// <summary>How long a git step may show no sign of work before it is stopped.</summary>
    public static readonly TimeSpan DefaultNoProgressTimeout = TimeSpan.FromMinutes(2);

    private readonly IGitChildStarter _starter;
    private readonly Func<TimeSpan> _clock;
    private static readonly Stopwatch Wall = Stopwatch.StartNew();

    /// <summary>The real git, watched for two minutes of no progress.</summary>
    public GitRepoBundler() : this(new ProcessGitChildStarter(), DefaultNoProgressTimeout, null, null) { }

    /// <summary>A bundler over <paramref name="starter"/>; <paramref name="clock"/> is a monotonic time (null: the real one).</summary>
    public GitRepoBundler(IGitChildStarter starter, TimeSpan noProgressTimeout, Func<TimeSpan>? clock, TimeSpan? pollInterval)
    {
        _starter = starter;
        NoProgressTimeout = noProgressTimeout;
        _clock = clock ?? (() => Wall.Elapsed);
        PollInterval = pollInterval ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>How long a step may show no progress. Settable so a test can shorten it.</summary>
    public TimeSpan NoProgressTimeout { get; set; }

    /// <summary>How often a running step is looked at.</summary>
    public TimeSpan PollInterval { get; set; }

    /// <summary>Told one warning line when a step is stopped for no progress.</summary>
    public Action<string>? Warn { get; set; }

    /// <inheritdoc />
    public RepoBundleInfo Bundle(string repoPath, string bundleFile) => Bundle(repoPath, bundleFile, "repo", CancellationToken.None);

    /// <inheritdoc />
    public RepoBundleInfo Bundle(string repoPath, string bundleFile, string repoName, CancellationToken ct) => Bundle(repoPath, bundleFile, repoName, ct, null);

    /// <inheritdoc />
    public RepoBundleInfo Bundle(string repoPath, string bundleFile, string repoName, CancellationToken ct, Action<int>? percent)
    {
        var step = new Step("export", repoName, ct);
        RunWatched(step, repoPath, bundleFile, percent, "bundle", "create", "--progress", bundleFile, "--all");
        Run(step, repoPath, null, "bundle", "verify", bundleFile);
        var heads = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Run(step, repoPath, null, "for-each-ref", "--format=%(refname:short) %(objectname)", "refs/heads").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(' ');
            if (parts.Length == 2) heads[parts[0]] = parts[1];
        }
        string? url = null;
        try { url = Run(step, repoPath, null, "remote", "get-url", "origin").Trim(); } catch (InvalidOperationException e) when (e is not GitStalledException) { }
        // Only the cleaned address leaves the repository: a password in the remote's address never reaches the file.
        return new RepoBundleInfo(heads, RepoAddress.Clean(url));
    }

    /// <inheritdoc />
    public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) =>
        Restore(bundleFile, destPath, fromPart, toPart, "repo", CancellationToken.None);

    /// <inheritdoc />
    public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart, string repoName, CancellationToken ct)
    {
        var step = new Step("import", repoName, ct);
        // No "bundle verify" first: it needs a repository to run in, and the core may be started in any folder. The clone checks the
        // bundle itself: it refuses a damaged one, and one that needs commits it does not hold, and leaves no folder.
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destPath))!);
        Run(step, null, null, "clone", "--progress", "--no-hardlinks", bundleFile, destPath);
        // A clone of a bundle has the bundle's branches as remote branches: make them local, then drop the bundle as the remote.
        foreach (var line in Run(step, destPath, null, "for-each-ref", "--format=%(refname:lstrip=3)", "refs/remotes/origin").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Trim();
            if (name == "HEAD") continue;
            var local = Renamed(name, fromPart, toPart);
            if (Run(step, destPath, null, "branch", "--list", local).Trim().Length == 0) Run(step, destPath, null, "branch", local, "origin/" + name);
        }
        Run(step, destPath, null, "remote", "remove", "origin");
    }

    /// <inheritdoc />
    public void SetOrigin(string repoPath, string url, string repoName, CancellationToken ct)
    {
        var step = new Step("import", repoName, ct);
        Run(step, repoPath, null, "remote", "add", "origin", "--", url);
    }

    /// <summary>The branch name after a change of the team's branch part: team/&lt;from&gt; and members/&lt;from&gt;/... take &lt;to&gt;.</summary>
    internal static string Renamed(string branch, string? fromPart, string? toPart)
    {
        if (fromPart is null || toPart is null || fromPart == toPart) return branch;
        if (branch == "team/" + fromPart) return "team/" + toPart;
        var prefix = "members/" + fromPart + "/";
        return branch.StartsWith(prefix, StringComparison.Ordinal) ? "members/" + toPart + "/" + branch[prefix.Length..] : branch;
    }

    private sealed record Step(string Op, string Repo, CancellationToken Ct);

    private readonly record struct Sign(TimeSpan Cpu, long Chars, long FileBytes);

    /// <summary>The words for the step in the stall message: bundle create is "bundle", bundle verify is "verify".</summary>
    private static string Verb(string[] args) => args[0] == "bundle" && args.Length > 1 ? (args[1] == "create" ? "bundle" : args[1]) : args[0];

    private string Run(Step step, string? cwd, string? watchFile, params string[] args) => RunWatched(step, cwd, watchFile, null, args);

    private string RunWatched(Step step, string? cwd, string? watchFile, Action<int>? percent, params string[] args)
    {
        step.Ct.ThrowIfCancellationRequested();
        using var child = _starter.Start(cwd, args);
        Sign Look() => new(child.CpuTime, child.OutputChars, FileLength(watchFile));
        var last = Look();
        var lastAt = _clock();
        var told = -1;
        try
        {
            while (!child.WaitForExit(PollInterval, step.Ct))
            {
                // Git's own percent is told as it changes; it is no sign of work by itself, the watch below stays as it was.
                if (percent is not null && child.WritingPercent is { } p && p != told)
                {
                    told = p;
                    try { percent(p); }
                    catch (Exception e) when (e is not OperationCanceledException) { /* a listener must not change the step */ }
                }
                var now = Look();
                var at = _clock();
                if (now != last) { last = now; lastAt = at; continue; }
                if (at - lastAt < NoProgressTimeout) continue;
                child.KillTree();
                var message = $"git {Verb(args)} for repository {step.Repo} stopped responding (no progress for {Span(NoProgressTimeout)}); the {step.Op} was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way: please report it with the core log.";
                try { Warn?.Invoke($"git {string.Join(' ', args.Select(a => a.Contains(' ') ? '"' + a + '"' : a))} in {step.Repo}: no progress for {Span(NoProgressTimeout)}, stopped"); }
                catch (Exception) { /* a listener must not change the failure */ }
                throw new GitStalledException(message);
            }
        }
        catch (OperationCanceledException)
        {
            child.KillTree();
            throw;
        }
        if (child.ExitCode != 0) throw new InvalidOperationException($"git {args[0]} failed: {Reason(child.StderrTail)}");
        return child.Stdout;
    }

    private static long FileLength(string? file)
    {
        if (file is null) return 0;
        try { return new FileInfo(file).Length; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static string Span(TimeSpan t) =>
        t >= TimeSpan.FromMinutes(1) ? $"{(int)Math.Round(t.TotalMinutes)} minutes" : $"{(int)Math.Round(t.TotalSeconds)} seconds";

    /// <summary>What git said was wrong: its fatal or error lines, else the last line; progress lines are left out.</summary>
    private static string Reason(string stderr)
    {
        var lines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var bad = lines.Where(l => l.StartsWith("fatal:", StringComparison.Ordinal) || l.StartsWith("error:", StringComparison.Ordinal)).ToList();
        return string.Join(" ", bad.Count > 0 ? bad : lines.TakeLast(1));
    }
}
