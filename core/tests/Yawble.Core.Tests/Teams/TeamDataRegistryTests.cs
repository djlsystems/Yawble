using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests;

/// <summary>The registry of tables and file kinds against the migrated schema and a fake folder tree.</summary>
public class TeamDataRegistryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-reg-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private Dictionary<string, List<string>> Schema()
    {
        var cs = $"Data Source={Path.Combine(_dir, "t.db")};Pooling=False";
        SchemaMigrator.Migrate(cs);
        var schema = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using var c = new SqliteConnection(cs);
        c.Open();
        using var list = c.CreateCommand();
        list.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'";
        using (var r = list.ExecuteReader())
            while (r.Read()) schema[r.GetString(0)] = [];
        foreach (var table in schema.Keys.ToList())
        {
            using var cols = c.CreateCommand();
            cols.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
            using var r = cols.ExecuteReader();
            while (r.Read()) schema[table].Add(r.GetString(0));
        }
        return schema;
    }

    [Fact]
    public void EveryTableIsRegisteredAndEveryRegisteredTableExists()
    {
        var schema = Schema();
        Assert.Empty(schema.Keys.Except(TeamDataRegistry.Tables.Select(t => t.Name)).Order(StringComparer.Ordinal));
        Assert.Empty(TeamDataRegistry.Tables.Select(t => t.Name).Except(schema.Keys).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TableNamesAreUnique()
    {
        Assert.Equal(TeamDataRegistry.Tables.Count, TeamDataRegistry.Tables.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void TheGroupsHoldTheTablesTheyShouldAndNoneIsMissing()
    {
        int N(TeamDataGroup g) => TeamDataRegistry.InGroup(g).Count();
        Assert.Equal(1, N(TeamDataGroup.Team));
        Assert.Equal(40, N(TeamDataGroup.TeamId));
        Assert.Equal(8, N(TeamDataGroup.Member));
        Assert.Equal(10, N(TeamDataGroup.TeamName));
        Assert.Equal(18, N(TeamDataGroup.Parent));
        Assert.Equal(4, N(TeamDataGroup.Bus));
        Assert.Equal(15, N(TeamDataGroup.Shared));
        Assert.Equal(13, N(TeamDataGroup.Computer));
        Assert.Equal(109,TeamDataRegistry.Tables.Count);
    }

    [Fact]
    public void EachLinkColumnExistsInItsTable()
    {
        var schema = Schema();
        foreach (var t in TeamDataRegistry.Tables)
        {
            var expected = t.Group switch
            {
                TeamDataGroup.TeamId => "team_id",
                TeamDataGroup.Member => "member_id",
                TeamDataGroup.TeamName => "team",
                _ => null,
            };
            if (expected is not null) Assert.True(t.Link == expected, $"{t.Name}: its link is {t.Link}, a group {t.Group} table links through {expected}");
            if (t.Group is TeamDataGroup.Team or TeamDataGroup.Shared or TeamDataGroup.Computer)
                Assert.True(t.Link.Length == 0, $"{t.Name}: a {t.Group} table has no link column");
            else
                Assert.True(schema[t.Name].Contains(t.Link), $"{t.Name}: the link column {t.Link} is not in the table");
        }
    }

    [Fact]
    public void AParentTableIsRegisteredAndHasTheLinkedColumn()
    {
        var schema = Schema();
        foreach (var t in TeamDataRegistry.Tables.Where(t => t.Parent.Length > 0))
        {
            Assert.Equal(TeamDataGroup.Parent, t.Group);
            Assert.True(TeamDataRegistry.Find(t.Parent) is not null, $"{t.Name}: the parent {t.Parent} is not registered");
            Assert.True(schema.ContainsKey(t.Parent), $"{t.Name}: the parent {t.Parent} is not a table");
        }
    }

    [Fact]
    public void EveryColumnThatNamesATeamMemberDeliverableOrPathIsDeclared()
    {
        var schema = Schema();
        var missing = new List<string>();
        foreach (var (table, columns) in schema)
        {
            var declared = TeamDataRegistry.Find(table)?.DeclaredColumns.ToHashSet(StringComparer.Ordinal) ?? [];
            missing.AddRange(columns.Where(c => TeamDataRegistry.MustBeDeclared(c) && !declared.Contains(c)).Select(c => $"{table}.{c}"));
        }
        Assert.Empty(missing.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryDeclaredColumnExists_SoARenameIsNoticed()
    {
        var schema = Schema();
        var gone = TeamDataRegistry.Tables
            .SelectMany(t => t.DeclaredColumns.Where(c => !schema[t.Name].Contains(c)).Select(c => $"{t.Name}.{c}"))
            .Order(StringComparer.Ordinal);
        Assert.Empty(gone);
    }

    [Fact]
    public void AColumnIsDeclaredOnlyWhereTheNameRequiresIt_OrItIsAMachineOrSecretColumn()
    {
        foreach (var t in TeamDataRegistry.Tables)
            foreach (var (column, role) in t.Columns)
                Assert.True(TeamDataRegistry.MustBeDeclared(column) || role.HasFlag(TeamColumnRole.Machine) || role.HasFlag(TeamColumnRole.Secret),
                    $"{t.Name}.{column} is declared with no reason");
    }

    [Fact]
    public void MachineAndSecretColumnsAreTheOnesTheDesignNames()
    {
        Assert.Equal(["env"], TeamDataRegistry.Find("teams")!.MachineColumns);
        Assert.Equal(["env"], TeamDataRegistry.Find("teams")!.SecretColumns);
        Assert.Equal(["repo_path"], TeamDataRegistry.Find("team_settings")!.MachineColumns);
        Assert.Equal(["repo_path", "log_path"], TeamDataRegistry.Find("host_task_runs")!.MachineColumns);
        Assert.Equal(["store_key"], TeamDataRegistry.Find("connections")!.SecretColumns);
        Assert.Empty(TeamDataRegistry.Find("api_choices")!.MachineColumns); // its path is a command path
    }

    [Fact]
    public void ShownNumbersAreSixAndHaveDistinctLetters()
    {
        var shown = TeamDataRegistry.Tables.Where(t => t.RowKey == TeamRowKey.OwnShown).ToList();
        Assert.Equal(6, shown.Count);
        Assert.Equal(["", "D", "M", "R", "S", "T"], shown.Select(t => t.Shown!).Order(StringComparer.Ordinal));
        Assert.All(TeamDataRegistry.Tables.Where(t => t.RowKey != TeamRowKey.OwnShown), t => Assert.Null(t.Shown));
    }

    [Fact]
    public void AShownTableHasANumberColumnAndAUniqueIndexOnItsTeamAndNumber() => AssertNumbered(TeamRowKey.OwnShown, unique: true);

    [Fact(Skip = "P2b: the 30 hidden kinds")]
    public void AnOwnTableHasANumberColumnAndAnIndexOnIt() => AssertNumbered(TeamRowKey.Own, unique: false, TeamRowKey.OwnTeamRows);

    private void AssertNumbered(TeamRowKey key, bool unique, params TeamRowKey[] more)
    {
        var cs = $"Data Source={Path.Combine(_dir, "n.db")};Pooling=False";
        SchemaMigrator.Migrate(cs);
        using var c = new SqliteConnection(cs);
        c.Open();
        var bad = new List<string>();
        foreach (var t in TeamDataRegistry.Tables.Where(t => t.RowKey == key || more.Contains(t.RowKey)))
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT count(*) FROM pragma_table_info('{t.Name}') WHERE name = 'number'";
            var hasColumn = (long)cmd.ExecuteScalar()! > 0;
            cmd.CommandText = $"SELECT count(*) FROM pragma_index_list('{t.Name}') l JOIN pragma_index_info(l.name) i WHERE i.name = 'number'"
                + (unique ? " AND l.\"unique\" = 1 AND EXISTS (SELECT 1 FROM pragma_index_info(l.name) j WHERE j.name = 'team_id' AND j.seqno = 0)" : "");
            var hasIndex = (long)cmd.ExecuteScalar()! > 0;
            if (!hasColumn || !hasIndex) bad.Add(t.Name);
        }
        Assert.Empty(bad);
    }

    [Fact]
    public void EachFileKindMatchesItsExample_AndTheFirstMatchIsItself()
    {
        Assert.Equal(TeamDataFiles.Kinds.Count, TeamDataFiles.Kinds.Select(k => k.Name).Distinct().Count());
        foreach (var k in TeamDataFiles.Kinds)
        {
            Assert.True(k.Matches(k.Example), $"{k.Name}: its example {k.Example} does not match");
            Assert.Equal(k.Name, TeamDataFiles.Match(k.Example)?.Name);
        }
    }

    [Theory]
    [InlineData("teams/ENG/stray.txt")]
    [InlineData("teams/ENG/members/Ann/stray.txt")]
    [InlineData("data/stray.bin")]
    [InlineData("data/uploads/a/b.part")]
    [InlineData("data/transcripts/ENG/run-1.log")]
    [InlineData("stray.txt")]
    public void APathOfNoKindMatchesNothing(string path) => Assert.Null(TeamDataFiles.Match(path));

    private void Touch(string relative)
    {
        var path = Path.Combine(_dir, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
    }

    [Fact]
    public void UnmatchedFilesUnderTheAppRootAndTheDataFolderAreNamed()
    {
        var app = Path.Combine(_dir, "app");
        foreach (var f in TeamDataFiles.Kinds.Select(k => k.Example)) Touch("app/" + f);
        Touch("app/teams/ENG/stray.txt");
        Touch("app/data/stray.bin");
        Touch("app/teams/ENG/repo/deep/a/b/c.txt");
        Assert.Equal(["data/stray.bin", "teams/ENG/stray.txt"], TeamDataFiles.Unmatched(app, Path.Combine(app, "data")));
    }

    [Fact]
    public void ADataFolderOutsideTheAppRootIsReadAsData()
    {
        var app = Path.Combine(_dir, "app");
        var data = Path.Combine(_dir, "elsewhere");
        Touch("app/teams/ENG/team.json");
        Touch("elsewhere/yawble.db");
        Touch("elsewhere/mystery.dat");
        Touch("elsewhere/logs/x.log");
        Assert.Equal(["data/mystery.dat"], TeamDataFiles.Unmatched(app, data));
    }

    [Fact]
    public void AnEmptyOrMissingFolderHasNoUnmatchedFiles()
    {
        Assert.Empty(TeamDataFiles.Unmatched(Path.Combine(_dir, "none"), Path.Combine(_dir, "none", "data")));
    }
}
