using System.Diagnostics;

namespace Yawble.Core.Teams;

/// <summary>
/// <see cref="ITeamRepoBundler"/> over the git on this computer: <c>git bundle create --all</c> and, on the other side,
/// a clone of the bundle with the team's branches renamed to the new branch part. Tests use a fake instead.
/// </summary>
public sealed class GitRepoBundler : ITeamRepoBundler
{
    /// <inheritdoc />
    public RepoBundleInfo Bundle(string repoPath, string bundleFile)
    {
        Run(repoPath, "bundle", "create", bundleFile, "--all");
        Run(repoPath, "bundle", "verify", bundleFile);
        var heads = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Run(repoPath, "for-each-ref", "--format=%(refname:short) %(objectname)", "refs/heads").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(' ');
            if (parts.Length == 2) heads[parts[0]] = parts[1];
        }
        string? url = null;
        try { url = Run(repoPath, "remote", "get-url", "origin").Trim(); } catch (InvalidOperationException) { }
        return new RepoBundleInfo(heads, string.IsNullOrEmpty(url) ? null : url);
    }

    /// <inheritdoc />
    public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart)
    {
        Run(null, "bundle", "verify", bundleFile);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destPath))!);
        Run(null, "clone", "--no-hardlinks", bundleFile, destPath);
        // A clone of a bundle has the bundle's branches as remote branches: make them local, then drop the bundle as the remote.
        foreach (var line in Run(destPath, "for-each-ref", "--format=%(refname:short)", "refs/remotes/origin").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = line.Trim()["origin/".Length..];
            if (name == "HEAD") continue;
            var local = Renamed(name, fromPart, toPart);
            if (Run(destPath, "branch", "--list", local).Trim().Length == 0) Run(destPath, "branch", local, "origin/" + name);
        }
        Run(destPath, "remote", "remove", "origin");
    }

    /// <summary>The branch name after a change of the team's branch part: team/&lt;from&gt; and members/&lt;from&gt;/... take &lt;to&gt;.</summary>
    internal static string Renamed(string branch, string? fromPart, string? toPart)
    {
        if (fromPart is null || toPart is null || fromPart == toPart) return branch;
        if (branch == "team/" + fromPart) return "team/" + toPart;
        var prefix = "members/" + fromPart + "/";
        return branch.StartsWith(prefix, StringComparison.Ordinal) ? "members/" + toPart + "/" + branch[prefix.Length..] : branch;
    }

    private static string Run(string? cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        if (cwd is not null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = GitProgram.Start(psi);
        var err = p.StandardError.ReadToEndAsync();
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {args[0]} failed: {err.Result.Trim()}");
        return output;
    }
}
