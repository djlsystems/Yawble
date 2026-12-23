using System.IO.Compression;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui.Routes;

namespace Yawble.Core.Tests.Teams;

/// <summary>"Not carried" in plain words: groups with a one-line why and a count, never a table name. Fakes only.</summary>
public class TeamNotCarriedTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-notcarried-").FullName;
    private readonly List<IDisposable> _later = [];

    public void Dispose()
    {
        for (var i = _later.Count - 1; i >= 0; i--) _later[i].Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private async Task<(BusEngine Engine, TempDb Db, string Root)> NewPc(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10) };
        await engine.StartAsync(Ct);
        _later.Add(db);
        _later.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return (engine, db, root);
    }

    private static void Exec(TempDb db, string sql, params (string, object?)[] args)
    {
        using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
        c.Exec(sql, args);
    }

    /// <summary>A team with one old key and one checklist item, and nothing queued: exported.</summary>
    private async Task<(BusEngine Engine, string File)> TeamWithTwoGroups()
    {
        var (engine, db, _) = await NewPc("home");
        var id = await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        Exec(db, "INSERT INTO team_key_aliases (key, team_id, retired_at) VALUES ('OLDK', $id, 't');", ("$id", id));
        Exec(db, "INSERT INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at) VALUES ($id, 'signIn', 'claude', '', 'f', 'x', 't');", ("$id", id));
        Exec(db, "INSERT INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at) VALUES ($id, 'signIn', 'codex', '', 'f', 'x', 't');", ("$id", id));
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await engine.ExportTeamAsync(id, file, Ct, ExportOptions.Everything);
        return (engine, file);
    }

    private static JsonObject ManifestOf(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        using var s = zip.GetEntry("manifest.json")!.Open();
        return JsonNode.Parse(s)!.AsObject();
    }

    [Fact]
    public void EveryTableThePlanLeavesOut_BelongsToAGroup_ReadFromTheMigratedSchema()
    {
        using var db = new TempDb();
        using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);

        var (_, skipped) = TeamPackageSchema.Plan(c);

        Assert.NotEmpty(skipped);
        var without = skipped.Where(s => TeamNotCarried.GroupOf(s.Table) is null).Select(s => s.Table).ToList();
        Assert.True(without.Count == 0, "Tables not carried that belong to no group of TeamNotCarried: " + string.Join(", ", without));
    }

    [Fact]
    public void TheGroupsSpeakPlainly_NoTableNameInAKeyLabelOrWhy()
    {
        using var db = new TempDb();
        using var c = Yawble.Core.Storage.Db.Open(db.ConnectionString);
        var (_, skipped) = TeamPackageSchema.Plan(c);
        var seen = new Dictionary<string, NotCarriedGroup>();
        foreach (var (table, _) in skipped) seen[TeamNotCarried.GroupOf(table)!.Key] = TeamNotCarried.GroupOf(table)!;

        Assert.NotEmpty(seen);
        foreach (var group in seen.Values)
        {
            Assert.False(string.IsNullOrWhiteSpace(group.Label));
            Assert.False(string.IsNullOrWhiteSpace(group.Why));
            Assert.DoesNotContain('\n', group.Why);
            Assert.DoesNotContain('_', group.Label + group.Why);
            Assert.Null(group.Count);
            foreach (var (table, _) in skipped.Where(s => s.Table.Contains('_')))
                Assert.DoesNotContain(table, group.Label + " " + group.Why, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheExportWritesOnlyTheGroupsWithRowsOfThisTeam_WithTheirCounts_AndNoTableName()
    {
        var (_, file) = await TeamWithTwoGroups();

        var groups = ManifestOf(file)["notCarried"]!.AsArray().Select(n => n!.AsObject()).ToList();

        Assert.Equal(["checklist", "oldKeys"], groups.Select(g => g["key"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        Assert.Equal(2, groups.Single(g => g["key"]!.GetValue<string>() == "checklist")["count"]!.GetValue<long>());
        Assert.Equal(1, groups.Single(g => g["key"]!.GetValue<string>() == "oldKeys")["count"]!.GetValue<long>());
        foreach (var g in groups)
        {
            Assert.Equal(["count", "key", "label", "why"], g.Select(p => p.Key).Order(StringComparer.Ordinal));
            Assert.False(string.IsNullOrWhiteSpace(g["label"]!.GetValue<string>()));
        }
        Assert.DoesNotContain("team_ready_items", string.Join(" ", groups.Select(g => g.ToJsonString())));
    }

    [Fact]
    public async Task ThePreview_AnswersTheGroupsAsKeyLabelWhyCount_AndTheOtherTeamsRowsAreNotCounted()
    {
        var (engine, file) = await TeamWithTwoGroups();
        // A second team's old key is not this team's.
        var (other, db, _) = await NewPc("other");
        var beta = await other.CreateTeamAsync("Beta", ct: Ct);
        Exec(db, "INSERT INTO team_key_aliases (key, team_id, retired_at) VALUES ('BETAOLD', $id, 't');", ("$id", beta));
        _ = engine;

        var json = TeamRoutes.PreviewJson(await other.ImportPreviewAsync(file, null, Ct));

        var notCarried = json["notCarried"]!.AsArray().Select(n => n!.AsObject()).ToList();
        var oldKeys = notCarried.Single(g => g["key"]!.GetValue<string>() == "oldKeys");
        Assert.Equal(1, oldKeys["count"]!.GetValue<long>());
        Assert.Equal(["count", "key", "label", "why"], oldKeys.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal("Old team keys", oldKeys["label"]!.GetValue<string>());
        Assert.All(notCarried, g => Assert.IsType<long>(g["count"]!.GetValue<long>()));
    }

    /// <summary>A team with a hire list of three rows (a count, a ratio, a plain one), exported.</summary>
    private async Task<(BusEngine Engine, string File)> TeamWithHireList()
    {
        var (engine, _, _) = await NewPc("home");
        var id = await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.SetHireListAsync(id,
        [
            new HireListRow("Developer", "codex", "fast", 3),
            new HireListRow("Tester", "claude", null, null, "Developer", 2),
            new HireListRow("Reviewer", "claude", "opus"),
        ], Ct);
        var file = Path.Combine(_dir, "hire.yawble-team");
        await engine.ExportTeamAsync(id, file, Ct, ExportOptions.Everything);
        return (engine, file);
    }

    [Fact]
    public async Task TheHireList_IsCarried_AndArrivesOnASecondComputerWithEveryField()
    {
        var (_, file) = await TeamWithHireList();
        var (other, _, _) = await NewPc("other");

        var result = await other.ImportTeamAsync(file, null, Ct);

        var arrived = await other.HireListAsync(result.TeamId, Ct);
        Assert.Equal(
            [("Developer", "codex", "fast", 3, (string?)null, (int?)null), ("Tester", "claude", null, null, "Developer", 2), ("Reviewer", "claude", "opus", null, null, null)],
            arrived.Select(r => (r.Role, r.Agent, r.Model, r.Count, r.RatioOf, r.RatioEvery)));
    }

    [Fact]
    public async Task TheHireList_IsNotInTheNotCarriedList_OfTheManifestOrThePreview()
    {
        var (_, file) = await TeamWithHireList();
        var (other, _, _) = await NewPc("other");

        var manifest = ManifestOf(file)["notCarried"]!.ToJsonString();
        var preview = TeamRoutes.PreviewJson(await other.ImportPreviewAsync(file, null, Ct))["notCarried"]!.ToJsonString();

        foreach (var text in new[] { manifest, preview })
        {
            Assert.DoesNotContain("\"roles\"", text);
            Assert.DoesNotContain("hire list", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Roles", text);
        }
    }

    [Fact]
    public async Task AnOlderFileNamingTheRolesTable_ShowsTheRolesLabel_AndOneNamingTheHireListTableShowsNoGroup()
    {
        var (_, file) = await TeamWithHireList();
        var older = Path.Combine(_dir, "older-roles.yawble-team");
        File.Copy(file, older);
        using (var zip = ZipFile.Open(older, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            JsonObject manifest;
            using (var s = entry.Open()) manifest = JsonNode.Parse(s)!.AsObject();
            manifest["notCarried"] = new JsonArray(
                new JsonObject { ["table"] = "roles", ["why"] = "shared by the whole computer" },
                new JsonObject { ["table"] = "team_hire_list", ["why"] = "made again there" });
            entry.Delete();
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write(manifest.ToJsonString());
        }
        var (other, _, _) = await NewPc("other");

        var preview = await other.ImportPreviewAsync(older, null, Ct);

        var group = Assert.Single(preview.NotCarried);
        Assert.Equal("roles", group.Key);
        Assert.Equal("The computer's roles", group.Label);
        Assert.DoesNotContain("hire list", group.Label + group.Why, StringComparison.OrdinalIgnoreCase);
        Assert.Null(TeamNotCarried.GroupOf("team_hire_list"));
    }

    [Fact]
    public async Task AFileFromBeforeTheGroups_ListsItsTablesAsGroups_WithANullCount_AndNoTableName()
    {
        var (_, file) = await TeamWithTwoGroups();
        var older = Path.Combine(_dir, "older.yawble-team");
        File.Copy(file, older);
        using (var zip = ZipFile.Open(older, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            JsonObject manifest;
            using (var s = entry.Open()) manifest = JsonNode.Parse(s)!.AsObject();
            manifest["notCarried"] = new JsonArray(
                new JsonObject { ["table"] = "connections", ["why"] = "shared by the whole computer" },
                new JsonObject { ["table"] = "integrations", ["why"] = "shared by the whole computer" },
                new JsonObject { ["table"] = "wakes", ["why"] = "wakes are made again by the target" },
                new JsonObject { ["table"] = "a_table_no_group_knows", ["why"] = "x" });
            entry.Delete();
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write(manifest.ToJsonString());
        }
        var (other, _, _) = await NewPc("other");

        var preview = await other.ImportPreviewAsync(older, null, Ct);

        Assert.Equal(["connections", "queue"], preview.NotCarried.Select(g => g.Key).Order(StringComparer.Ordinal));
        Assert.All(preview.NotCarried, g => Assert.Null(g.Count));
        var json = TeamRoutes.PreviewJson(preview)["notCarried"]!.AsArray();
        Assert.All(json, n => Assert.Null(n!["count"]));
        Assert.DoesNotContain("a_table_no_group_knows", json.ToJsonString());
        Assert.All(json, n => Assert.Equal(["count", "key", "label", "why"], n!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal)));
    }
}
