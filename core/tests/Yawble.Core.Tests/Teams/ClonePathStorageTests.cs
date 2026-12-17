using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A member's clone path is stored relative to the team's folder with '/', and read back as the same place; a path older
/// versions stored whole is rewritten when the app starts, and a path outside the team's folder is left as it is.
/// </summary>
public class ClonePathStorageTests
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

    [Fact]
    public void AWholeClonePathInTheTeamsFolder_IsRewrittenRelative_AndReadBackAsTheSamePlace()
    {
        using var f = new TeamsFixture();
        var (_, ada, ben) = f.Team();
        var adaClone = Path.Combine(f.Repos.MemberRoot("Alpha", "Ada"), "repo");
        var outside = Path.Combine(f.AppRoot, "elsewhere", "ben-repo");
        Run(f, "INSERT INTO member_clones (member_id, path, branch, created_at) VALUES ($m, $p, 'b', 'now');", ("$m", ada.Id), ("$p", adaClone));
        Run(f, "INSERT INTO member_clones (member_id, path, branch, created_at) VALUES ($m, $p, 'b', 'now');", ("$m", ben.Id), ("$p", outside));
        Run(f, "INSERT INTO member_extra_clones (member_id, repo_name, path, branch, created_at) VALUES ($m, 'docs', $p, 'b', 'now');",
            ("$m", ada.Id), ("$p", Path.Combine(f.Repos.MemberRoot("Alpha", "Ada"), "repos", "docs")));

        var again = new TeamRepos(f.AppRoot, f.Db.ConnectionString);

        Assert.Equal("members/Ada/repo", Raw(f, "SELECT path FROM member_clones WHERE member_id = $m;", ("$m", ada.Id)));
        Assert.Equal("members/Ada/repos/docs", Raw(f, "SELECT path FROM member_extra_clones WHERE member_id = $m;", ("$m", ada.Id)));
        Assert.Equal(outside, Raw(f, "SELECT path FROM member_clones WHERE member_id = $m;", ("$m", ben.Id)));
        Assert.Equal(adaClone, again.Row(ada.Id)!.Path);
        Assert.Equal(outside, again.Row(ben.Id)!.Path);
        Assert.Equal(Path.Combine(f.Repos.MemberRoot("Alpha", "Ada"), "repos", "docs"), again.ExtraRow(ada.Id, "docs")!.Path);
    }

    [Fact]
    public void ARelativeClonePathAlreadyStored_IsReadAgainstTheTeamsFolder_AndStartingTwiceChangesNothing()
    {
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        Run(f, "INSERT INTO member_clones (member_id, path, branch, created_at) VALUES ($m, 'members/Ada/repo', 'b', 'now');", ("$m", ada.Id));

        var again = new TeamRepos(f.AppRoot, f.Db.ConnectionString);
        _ = new TeamRepos(f.AppRoot, f.Db.ConnectionString);

        Assert.Equal("members/Ada/repo", Raw(f, "SELECT path FROM member_clones WHERE member_id = $m;", ("$m", ada.Id)));
        Assert.Equal(Path.Combine(f.Repos.MemberRoot("Alpha", "Ada"), "repo"), again.Row(ada.Id)!.Path);
    }
}
