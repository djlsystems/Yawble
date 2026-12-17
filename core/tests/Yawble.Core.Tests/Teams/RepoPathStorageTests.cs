using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team repository's path (the app-made main one and the extra ones) is stored relative to the team's folder with '/',
/// and read back as the same place; a path older versions stored whole is rewritten when the app starts, and a path
/// outside the team's folder (a folder the person picked) is left as it is.
/// </summary>
public class RepoPathStorageTests
{
    private static string Raw(TeamsFixture f, string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(f.Db.ConnectionString);
        return c.ScalarString(sql, args) ?? "";
    }

    private static void Run(TeamsFixture f, string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(f.Db.ConnectionString);
        c.Exec(sql, args);
    }

    private static long TeamId(TeamsFixture f) => long.Parse(Raw(f, "SELECT id FROM teams WHERE name = 'Alpha';"));

    [Fact]
    public void WholeRepoPathsInTheTeamsFolder_AreRewrittenRelative_AndReadBackAsTheSamePlace()
    {
        using var f = new TeamsFixture();
        f.Team();
        var t = TeamId(f);
        var root = f.Repos.TeamRoot("Alpha");
        var outside = Path.Combine(f.AppRoot, "elsewhere", "picked");
        Run(f, "INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($t, $p, 1, 'main', 'now');", ("$t", t), ("$p", Path.Combine(root, "repo")));
        Run(f, "INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, created_at) VALUES ($t, 'docs', $p, 1, 'main', 'now');",
            ("$t", t), ("$p", Path.Combine(root, "repos", "docs")));
        Run(f, "INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, created_at) VALUES ($t, 'ref', $p, 0, 'main', 'now');",
            ("$t", t), ("$p", outside));

        var again = new TeamRepos(f.AppRoot, f.Db.ConnectionString);
        _ = new TeamRepos(f.AppRoot, f.Db.ConnectionString);

        Assert.Equal("repo", Raw(f, "SELECT path FROM team_repos WHERE team_id = $t;", ("$t", t)));
        Assert.Equal("repos/docs", Raw(f, "SELECT path FROM team_extra_repos WHERE name = 'docs';"));
        Assert.Equal(outside, Raw(f, "SELECT path FROM team_extra_repos WHERE name = 'ref';"));
        Assert.Equal(Path.Combine(root, "repo"), again.RepoOf(t)!.Path);
        var extras = again.ExtrasOf(t).ToDictionary(e => e.Name, e => e.Path);
        Assert.Equal(Path.Combine(root, "repos", "docs"), extras["docs"]);
        Assert.Equal(outside, extras["ref"]);
    }

    [Fact]
    public void APickedMainRepository_IsLeftAsItIs_EvenInsideTheTeamsFolder()
    {
        using var f = new TeamsFixture();
        f.Team();
        var t = TeamId(f);
        var picked = Path.Combine(f.Repos.TeamRoot("Alpha"), "repo");
        Run(f, "INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($t, $p, 0, 'main', 'now');", ("$t", t), ("$p", picked));

        var again = new TeamRepos(f.AppRoot, f.Db.ConnectionString);

        Assert.Equal(picked, Raw(f, "SELECT path FROM team_repos WHERE team_id = $t;", ("$t", t)));
        Assert.Equal(picked, again.RepoOf(t)!.Path);
    }

    [Fact]
    public void ARelativeRepoPathAlreadyStored_IsReadAgainstTheTeamsFolder_AndStartingTwiceChangesNothing()
    {
        using var f = new TeamsFixture();
        f.Team();
        var t = TeamId(f);
        Run(f, "INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($t, 'repo', 1, 'main', 'now');", ("$t", t));
        Run(f, "INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, created_at) VALUES ($t, 'docs', 'repos/docs', 1, 'main', 'now');", ("$t", t));

        var again = new TeamRepos(f.AppRoot, f.Db.ConnectionString);
        _ = new TeamRepos(f.AppRoot, f.Db.ConnectionString);

        Assert.Equal("repo", Raw(f, "SELECT path FROM team_repos WHERE team_id = $t;", ("$t", t)));
        Assert.Equal("repos/docs", Raw(f, "SELECT path FROM team_extra_repos WHERE name = 'docs';"));
        Assert.Equal(Path.Combine(f.Repos.TeamRoot("Alpha"), "repo"), again.RepoOf(t)!.Path);
        Assert.Equal(Path.Combine(f.Repos.TeamRoot("Alpha"), "repos", "docs"), again.ExtrasOf(t).Single().Path);
    }
}
