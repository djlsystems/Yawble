using System.Text.Json.Nodes;

namespace Yawble.Core.Teams;

/// <summary>One repository of a new team's list: an address the app clones with the person's git, or a folder on this computer.</summary>
public sealed record NewTeamRepo(string? Url, string? Path)
{
    /// <summary>The address or folder as given, for the person's messages.</summary>
    public string Text => Url is { } u ? PersonGitPush.Redact(u) : Path ?? "";
}

/// <summary>One repository's check: ok, or the reason it is refused. <paramref name="Empty"/>: an empty folder the app makes a repository in.</summary>
public sealed record NewTeamRepoCheck(bool Ok, string? Reason, bool Empty = false);

/// <summary>
/// The New team dialog's Repositories list (teams.create, teams.checkRepos): the first is the team's main repository,
/// the rest are added as its other repositories (writable). Every item is checked before anything is made: an address
/// must answer <c>git ls-remote</c> with the person's own git and sign-in, a folder must be a git repository or empty.
/// </summary>
public static class NewTeamRepos
{
    /// <summary>What a team with neither a repository nor "No repository" is refused with.</summary>
    public const string NoneGiven = "Add a repository or choose No repository.";

    /// <summary>How long one address's <c>git ls-remote</c> may take.</summary>
    public static TimeSpan ReachTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The list from <c>repos: [{url} | {path}]</c>, or else the older <c>repoUrl</c> / <c>repoPath</c> as a one-item list.
    /// Blank items are left out; an item with both or neither is refused (ArgumentException).
    /// </summary>
    public static IReadOnlyList<NewTeamRepo> Parse(JsonNode? repos, string? repoPath = null, string? repoUrl = null)
    {
        var list = new List<NewTeamRepo>();
        if (repos is JsonArray items)
        {
            foreach (var item in items)
            {
                if (item is not JsonObject o) throw new ArgumentException("each repository is {url} or {path}");
                var url = Str(o, "url");
                var path = Str(o, "path");
                if (url is not null && path is not null) throw new ArgumentException("a repository is an address or a folder, not both");
                if (url is null && path is null) continue;
                list.Add(new NewTeamRepo(url, path));
            }
            return list;
        }
        if (repos is not null) throw new ArgumentException("repos is a list of {url} or {path}");
        if (!string.IsNullOrWhiteSpace(repoUrl)) list.Add(new NewTeamRepo(repoUrl.Trim(), null));
        else if (!string.IsNullOrWhiteSpace(repoPath)) list.Add(new NewTeamRepo(null, repoPath.Trim()));
        return list;
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    /// <summary>The short name an added (not main) repository gets: its folder's or address's last part.</summary>
    public static string NameOf(NewTeamRepo repo) => TeamRepos.SuggestRepoName(repo.Url ?? repo.Path ?? "");

    /// <summary>
    /// Checks every item, in order (one result each). <paramref name="team"/> (when known) also refuses an address whose
    /// clone folder is already there; <paramref name="host"/> (the app's data folder) also refuses a folder inside the
    /// app's own folders. Nothing is changed. <paramref name="folder"/>: the new team's folder name as chosen before
    /// anything is made (<see cref="Bus.BusEngine.PickNewTeamFolderAsync"/>), where its clones would go; null: the
    /// team's stored folder, or its name when it has none.
    /// </summary>
    public static async Task<IReadOnlyList<NewTeamRepoCheck>> CheckAsync(IReadOnlyList<NewTeamRepo> repos, string? team, TeamRepos? host, CancellationToken ct,
        PersonGitPush? git = null, string? folder = null)
    {
        var cloneFolder = folder ?? (host is not null && !string.IsNullOrWhiteSpace(team) ? host.FolderOf(team.Trim()) : null);
        var results = new NewTeamRepoCheck[repos.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reaches = new List<Task>();
        for (var i = 0; i < repos.Count; i++)
        {
            var repo = repos[i];
            if (!seen.Add(Key(repo))) { results[i] = Refused($"{repo.Text} is in the list twice"); continue; }
            if (i > 0)
            {
                var name = NameOf(repo);
                if (!names.Add(name)) { results[i] = Refused($"another repository in the list is also called {name}: each added one needs its own name"); continue; }
            }
            if (repo.Url is { } url)
            {
                if (!TeamRepos.IsAddress(url)) { results[i] = Refused($"{repo.Text}: {TeamRepos.NotAnAddress}"); continue; }
                if (host is not null && cloneFolder is not null)
                {
                    var target = i == 0 ? host.ClonePathForFolder(cloneFolder) : host.ExtraClonePathForFolder(cloneFolder, NameOf(repo));
                    if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
                    {
                        results[i] = Refused($"{repo.Text}: its clone would go to {target}, which is already there; choose that folder instead, or remove it first");
                        continue;
                    }
                }
                var at = i;
                reaches.Add(Task.Run(async () => results[at] = await ReachAsync(url, git, ct), ct));
            }
            else
            {
                results[i] = await FolderAsync(repo.Path!, host, ct);
            }
        }
        await Task.WhenAll(reaches);
        return results;
    }

    private static NewTeamRepoCheck Refused(string reason) => new(false, reason);

    private static string Key(NewTeamRepo repo)
    {
        if (repo.Path is { } p)
        {
            try { return "path:" + System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(p)); }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return "path:" + p; }
        }
        var u = repo.Url!.Trim().TrimEnd('/');
        return "url:" + (u.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? u[..^4] : u);
    }

    /// <summary>
    /// Tests only: stands in for <c>git ls-remote</c> (git's local transport cannot run in a sandbox), with the URL; it
    /// flows with the async context, so it reaches only the test that sets it.
    /// </summary>
    internal static readonly AsyncLocal<Func<string, CancellationToken, Task<NewTeamRepoCheck>>?> ReachSeam = new();

    /// <summary>An address answers <c>git ls-remote</c> with the person's own git and sign-in (no prompt).</summary>
    internal static async Task<NewTeamRepoCheck> ReachAsync(string url, PersonGitPush? git, CancellationToken ct)
    {
        if (ReachSeam.Value is { } seam) return await seam(url, ct);
        var r =await (git ?? new PersonGitPush(ReachTimeout)).RunAsync(System.IO.Path.GetTempPath(), ["ls-remote", "--heads", "--", url], ct);
        if (r.ExitCode == 0) return new NewTeamRepoCheck(true, null);
        var why = PersonGitPush.Redact(string.Join(' ', r.Stderr, r.Stdout).Trim());
        return Refused($"git could not reach {PersonGitPush.Redact(url)}: {(why.Length > 0 ? why : "no answer")} " +
                       "(check the address; if it needs a sign-in, clone it once in your own terminal so git remembers it)");
    }

    /// <summary>A folder must be there and be a git repository or empty (the app then makes a repository in it).</summary>
    private static async Task<NewTeamRepoCheck> FolderAsync(string path, TeamRepos? host, CancellationToken ct)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return Refused($"{path} is not a folder's path"); }
        if (!Directory.Exists(full)) return Refused($"there is no folder {full}");
        if (host is not null)
        {
            var why = await host.CheckNewTeamFolderAsync(full, ct);
            if (why is not null) return why == TeamRepos.EmptyFolder ? new NewTeamRepoCheck(true, null, Empty: true) : Refused(why);
            return new NewTeamRepoCheck(true, null);
        }
        if (Directory.Exists(System.IO.Path.Combine(full, ".git")) || File.Exists(System.IO.Path.Combine(full, ".git"))) return new NewTeamRepoCheck(true, null);
        if (!Directory.EnumerateFileSystemEntries(full).Any()) return new NewTeamRepoCheck(true, null, Empty: true);
        return Refused($"{full} is not a git repository: choose a repository's folder, or an empty one");
    }

    /// <summary>
    /// Makes a repository in a picked folder whose check found it empty (teams.create, backlog.dispatchNew); does nothing
    /// for any other folder. The .git it makes is listed in <paramref name="inited"/> first, so a team that is then not
    /// made removes it again with <see cref="TeamRepos.RemoveMade"/> (the folder was empty, so the .git is the app's).
    /// </summary>
    public static async Task InitIfEmptyAsync(string team, string path, NewTeamRepoCheck check, TeamRepos repos, List<string> inited, CancellationToken ct)
    {
        if (!check.Empty) return;
        var full = System.IO.Path.GetFullPath(path);
        inited.Add(System.IO.Path.Combine(full, ".git"));
        await repos.InitEmptyFolderAsync(team, full, ct);
    }

    /// <summary>The checks as teams.checkRepos answers them: {results: [{ok, reason?}]}.</summary>
    public static JsonObject Json(IReadOnlyList<NewTeamRepoCheck> checks) => new()
    {
        ["results"] = new JsonArray(checks.Select(c =>
        {
            var o = new JsonObject { ["ok"] = c.Ok };
            if (c.Reason is { } r) o["reason"] = r;
            return (JsonNode?)o;
        }).ToArray()),
    };
}

public sealed partial class TeamRepos
{
    /// <summary><see cref="CheckNewTeamFolderAsync"/>'s answer for an empty folder (allowed: a repository is made in it).</summary>
    internal const string EmptyFolder = "\0empty";

    /// <summary>
    /// A folder for a new team's list: null when it is a git repository, <see cref="EmptyFolder"/> when it is empty,
    /// else the reason it is refused (inside the app's own folders, or neither).
    /// </summary>
    internal async Task<string?> CheckNewTeamFolderAsync(string full, CancellationToken ct)
    {
        try { await CheckPickedAsync("new", full, ct); return null; }
        catch (ArgumentException e) when (e.Message.Contains("app's own", StringComparison.Ordinal)) { return e.Message; }
        catch (ArgumentException)
        {
            return Directory.EnumerateFileSystemEntries(full).Any() ? $"{full} is not a git repository: choose a repository's folder, or an empty one" : EmptyFolder;
        }
    }

    /// <summary>Makes a repository in an empty folder the person chose for a new team: main, with one empty commit (as the app's own).</summary>
    public async Task InitEmptyFolderAsync(string team, string path, CancellationToken ct = default)
    {
        await Git.RunAsync(null, ct, "init", "-q", "-b", "main", path);
        await Git.RunAsync(path, ct, "-c", "user.name=" + ManagedIdentityName, "-c", "user.email=" + ManagedIdentityEmail,
            "commit", "-q", "--allow-empty", "-m", $"Team repository for {team}");
        _log?.Invoke($"team {team}: made a repository in the empty folder {path}");
    }

    /// <summary>Removes a folder a failed team creation made (a clone, or the .git it made in an empty folder); what stays is listed.</summary>
    public static void RemoveMade(string folder, List<string> left) => DeleteTreeQuietly(folder, left);
}
