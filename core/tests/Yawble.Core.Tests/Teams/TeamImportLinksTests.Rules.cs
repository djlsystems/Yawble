using System.IO.Compression;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The rest of the import's linking: what a copy keeps of a program's Connection, which targets answer which item, the carried "allow" rules
/// (only after a link, with the rules ticked), an older file's Connections, and the note of a mailbox. Same fake computers as the other tests
/// of this class.
/// </summary>
public partial class TeamImportLinksTests
{
    private const string Pr = "pr view *";

    private static (string Table, string Column) RuleTable(string sort) => sort switch
    {
        "cli" => ("integration_rules", "integration_id"),
        "mcp" => ("mcp_rules", "server_id"),
        _ => ("api_rules", "api_id"),
    };

    private static void AddRule(Pc pc, string sort, long id, long team, string pattern, string decision = "allow")
    {
        var (table, column) = RuleTable(sort);
        pc.Sql($"INSERT INTO {table} ({column}, team_id, pattern, decision, created_at) VALUES ({id}, {team}, '{pattern}', '{decision}', 't')");
    }

    private static void AddOperation(Pc pc, long api, string path) =>
        pc.Sql($"INSERT INTO api_commands (api_id, path, method, route, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ({api}, '{path}', 'GET', '/{path}', 'change', 'method', 'test', 't', 't')");

    private static long RuleCount(Pc pc, string sort, long id, long team)
    {
        var (table, column) = RuleTable(sort);
        return pc.Scalar($"SELECT count(*) FROM {table} WHERE {column} = {id} AND team_id = {team} AND decision = 'allow'");
    }

    private static string PatternOf(string sort) => sort == "api" ? "listInvoices" : Pr;

    private static readonly Dictionary<string, string> RuleMethods = new() { ["cli"] = "integrations.saveRule", ["mcp"] = "integrations.mcpSaveRule", ["api"] = "integrations.saveChecklist" };

    /// <summary>A computer with Alpha offered one integration of the sort, with one allow rule for Alpha; Alpha's file.</summary>
    private async Task<(Pc Pc, long Alpha, string File, long Id)> WithRule(string sort, params string[] extraPatterns)
    {
        var pc = await NewPc("pc");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var id = pc.Add(sort, $"{sort}-one");
        pc.Link(sort, id, alpha);
        foreach (var pattern in new[] { PatternOf(sort) }.Concat(extraPatterns))
        {
            if (sort == "api") AddOperation(pc, id, pattern);
            AddRule(pc, sort, id, alpha, pattern);
        }
        return (pc, alpha, await Export(pc, alpha), id);
    }

    private static ImportLinking ChooseWithRules(string sort, long sourceId, long target, bool withRules) =>
        new([new LinkChoice(Key(sort, sourceId), target, withRules)]);

    // ---- the copy exception compares what runs

    [Theory]
    [InlineData("program = 'other-tool'")]
    [InlineData("args = '[\"--changed\"]'")]
    [InlineData("os_commands = '{\"windows\":{\"program\":\"other\",\"args\":[]}}'")]
    public async Task ACopy_WhoseOriginalNowRunsSomethingElse_HasItsBindingOpen(string change)
    {
        var pc = await NewPc("pc", programs: true);
        var conn = pc.NewConnection("Release keys");
        var alpha = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        pc.AddProgram(alpha, "build", "[" + Pc.Binding("GH", conn, "Release keys") + "]");
        var file = await Export(pc, alpha);
        pc.Sql($"UPDATE host_tasks SET {change} WHERE team_id = {alpha}"); // the original runs another thing than the file's program

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        AssertOpen(Assert.Single(pc.Bindings(copy.TeamId, "build")), "Release keys");
        var (values, problems) = TaskProcess_ReadBindings(pc, copy.TeamId);
        Assert.Empty(values);
        Assert.Contains("no Connection is chosen", Assert.Single(problems));
    }

    private static (IReadOnlyDictionary<string, string> Values, IReadOnlyList<string> Problems) TaskProcess_ReadBindings(Pc pc, long teamId) =>
        Yawble.Core.Tasks.TaskProcess.ReadBindings(pc.Bindings(teamId, "build"), pc.Conns);

    // ---- a target linked for one entry does not answer another entry's item

    private async Task<(Pc Source, long Team, string File, long OneKey, long TwoKey)> TwoApisOfOneAddress()
    {
        var source = await NewPc("source");
        var team = await source.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var one = source.Add("api", "Billing one");
        var two = source.Add("api", "Billing two");
        source.Link("api", one, team);
        source.Link("api", two, team);
        return (source, team, await Export(source, team), one, two);
    }

    private static async Task<List<string>> ApiItemNames(Pc pc, long team) =>
        [.. (await pc.LinkItems(team)).Where(i => i.Link!["type"]!.GetValue<string>() == "api").Select(i => i.Name).Order()];

    [Fact]
    public async Task TwoEntriesOfOneAddressAndNoKnownAccount_LinkedFromTheImport_TheOtherKeepsItsItem()
    {
        var (_, _, file, one, two) = await TwoApisOfOneAddress();
        var target = await NewPc("target");
        var annA = target.Add("api", "Billing one");
        var bobB = target.Add("api", "Billing two");

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ChooseWithRules("api", one, annA, false));

        Assert.True(target.IsLinked("api", annA, imported.TeamId));
        Assert.Equal(["Billing two"], await ApiItemNames(target, imported.TeamId)); // A fits both entries, but it was linked for the first
        await target.Engine.ReadyLinkAsync(imported.TeamId, Key("api", two), bobB, false, Ct);
        Assert.Empty(await ApiItemNames(target, imported.TeamId));
    }

    [Fact]
    public async Task TwoEntriesOfOneAddressAndNoKnownAccount_LinkedFromTheBox_TheOtherKeepsItsItem_AndALinkByHandStillClears()
    {
        var (_, _, file, one, two) = await TwoApisOfOneAddress();
        var target = await NewPc("target");
        var a = target.Add("api", "Billing one");
        var b = target.Add("api", "Billing two");

        var first = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);
        Assert.Equal(["Billing one", "Billing two"], await ApiItemNames(target, first.TeamId));
        await target.Engine.ReadyLinkAsync(first.TeamId, Key("api", one), a, false, Ct);
        Assert.Equal(["Billing two"], await ApiItemNames(target, first.TeamId));
        await target.Engine.ReadyLinkAsync(first.TeamId, Key("api", two), b, false, Ct);
        Assert.Empty(await ApiItemNames(target, first.TeamId));

        // by hand: the person linked what both entries could be, so both are answered
        var second = await target.Engine.ImportTeamAsync(file, "Alpha two", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);
        Assert.Equal(["Billing one", "Billing two"], await ApiItemNames(target, second.TeamId));
        target.Link("api", a, second.TeamId);
        Assert.Empty(await ApiItemNames(target, second.TeamId));
    }

    // ---- the carried rules

    [Theory]
    [InlineData("cli")]
    [InlineData("mcp")]
    [InlineData("api")]
    public async Task AChosenEntryWithRules_GetsItsAllowPatterns_ForTheCopyOnly_WithTheAuditEntryOfAddingThemByHand(string sort)
    {
        var (pc, alpha, file, id) = await WithRule(sort);
        var before = pc.Audited(RuleMethods[sort]);

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ChooseWithRules(sort, id, id, true));

        Assert.True(pc.IsLinked(sort, id, copy.TeamId));
        Assert.Equal(1, RuleCount(pc, sort, id, copy.TeamId));
        Assert.Equal(1, RuleCount(pc, sort, id, alpha)); // the original keeps its own
        var (table, column) = RuleTable(sort);
        Assert.Equal(0, pc.Scalar($"SELECT count(*) FROM {table} WHERE {column} = {id} AND team_id IS NULL"));
        Assert.Equal(before + 1, pc.Audited(RuleMethods[sort]));
        Assert.DoesNotContain(copy.Needs, n => n.StartsWith("Allowed action", StringComparison.Ordinal));
        Assert.Empty(await pc.LinkItems(copy.TeamId));
    }

    [Fact]
    public async Task WithRulesOff_NothingIsAdded_AndNothingIsReported()
    {
        var (pc, _, file, id) = await WithRule("cli");
        var before = pc.Audited("integrations.saveRule");

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ChooseWithRules("cli", id, id, false));

        Assert.True(pc.IsLinked("cli", id, copy.TeamId));
        Assert.Equal(0, RuleCount(pc, "cli", id, copy.TeamId));
        Assert.Equal(before, pc.Audited("integrations.saveRule"));
        Assert.DoesNotContain(copy.Needs, n => n.StartsWith("Allowed action", StringComparison.Ordinal)); // left unticked on a linked entry: not reported
    }

    [Fact]
    public async Task AnIntegrationOfTheSameNameWithNoLink_GetsNoRule_AndTheRulesStayWithItsOpenItem()
    {
        var (_, _, file, _) = await WithRule("cli");
        var target = await NewPc("target");
        var same = target.Add("cli", "cli-one"); // the very name, offered to no team

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);

        Assert.False(target.IsLinked("cli", same, imported.TeamId));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM integration_rules"));
        Assert.DoesNotContain(imported.Needs, n => n.StartsWith("Allowed action", StringComparison.Ordinal)); // they wait with the item
        var item = target.Engine.ReadyChecklist.Stored(imported.TeamId).Single(i => i.Subject == TeamReadyChecklist.LinkSubject);
        Assert.Equal([Pr], TeamReadyChecklist.EntryOf(item.LinkEntry)!.Rules);
    }

    [Fact]
    public async Task AnEntryThatIsReady_GetsNoRule_AndTheImportSaysItWasNotRestored()
    {
        var (_, _, file, _) = await WithRule("cli");
        var target = await NewPc("target");
        target.Add("cli", "cli-one");
        target.Sql("UPDATE integrations SET enabled_all = 1");

        var imported = await target.Engine.ImportTeamAsync(file, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);

        Assert.Equal(0, target.Scalar("SELECT count(*) FROM integration_rules"));
        Assert.Empty(await target.LinkItems(imported.TeamId));
        Assert.Contains(imported.Needs, n => n.StartsWith($"Allowed action '{Pr}' of cli-one was not restored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARuleThatFailsItsCheck_DoesNotUndoTheLink_IsNamedInTheResult_AndIsAuditedAsRefused()
    {
        var (pc, _, file, id) = await WithRule("cli", "auth token"); // a sign-in command is never allowed

        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ChooseWithRules("cli", id, id, true));

        Assert.True(pc.IsLinked("cli", id, copy.TeamId));
        Assert.Equal(1, RuleCount(pc, "cli", id, copy.TeamId)); // the other pattern is still added
        Assert.Contains(copy.Needs, n => n.StartsWith("The allowed action 'auth token' of cli-one was not added", StringComparison.Ordinal));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM audit_log WHERE method = 'integrations.saveRule' AND outcome LIKE 'refused%'"));
    }

    [Fact]
    public async Task ACutPattern_IsNeverWritten_NeverAdded_AndIsReported()
    {
        var longPattern = "pr " + new string('a', 250);
        var (pc, alpha, file, id) = await WithRule("cli", longPattern);

        var entry = (await pc.Engine.ExportLinksAsync(alpha, Ct)).Single(e => e.Type == "cli");
        Assert.Equal([Pr], entry.Rules);
        Assert.Contains("label", entry.Hidden);
        var copy = await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ChooseWithRules("cli", id, id, true));

        Assert.Equal(1, RuleCount(pc, "cli", id, copy.TeamId));
        Assert.Equal(0, pc.Scalar($"SELECT count(*) FROM integration_rules WHERE team_id = {copy.TeamId} AND length(pattern) > 200"));
        Assert.Contains(copy.Needs, n => n.StartsWith("Allowed action 'pr ", StringComparison.Ordinal) && n.Contains("was not restored", StringComparison.Ordinal));
    }

    [Fact]
    public void AFileWithACutOrChangedPattern_KeepsNoRuleOfIt()
    {
        var entry = new JsonObject
        {
            ["key"] = "cli:1", ["type"] = "cli", ["name"] = "gh", ["service"] = new JsonObject { ["command"] = "gh" },
            ["rules"] = new JsonArray(Pr, "pr " + new string('b', 250), "https://user:hunter2@example.test/x *", "ok [hidden] *"),
        };

        var parsed = Assert.Single(TeamLinkMatch.Parse(new JsonArray(entry), out _));

        Assert.Equal([Pr], parsed.Rules);
        Assert.Contains("label", parsed.Hidden);
    }

    [Fact]
    public async Task ReadyLink_WithRules_AddsTheItemsRules_AfterTheLink_AndWithoutThemNone()
    {
        var (pc, _, file, id) = await WithRule("cli");
        var one = await pc.Engine.ImportTeamAsync(file, "Alpha one", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);
        var two = await pc.Engine.ImportTeamAsync(file, "Alpha two", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        await pc.Engine.ReadyLinkAsync(one.TeamId, Key("cli", id), id, true, Ct);
        await pc.Engine.ReadyLinkAsync(two.TeamId, Key("cli", id), id, false, Ct);

        Assert.Equal(1, RuleCount(pc, "cli", id, one.TeamId));
        Assert.Equal(0, RuleCount(pc, "cli", id, two.TeamId));
        Assert.Equal(1, pc.Scalar("SELECT count(*) FROM audit_log WHERE method = 'integrations.saveRule' AND outcome = 'done'"));
        Assert.Empty(await pc.LinkItems(one.TeamId));
    }

    // ---- an older file

    private string Older(string file)
    {
        var older = Path.Combine(_dir, $"{Guid.NewGuid():N}-older.yawble-team");
        File.Copy(file, older);
        using var zip = ZipFile.Open(older, ZipArchiveMode.Update);
        var entry = zip.GetEntry("manifest.json")!;
        JsonObject manifest;
        using (var s = entry.Open()) manifest = JsonNode.Parse(s)!.AsObject();
        manifest.Remove("links");
        entry.Delete();
        using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
        w.Write(manifest.ToJsonString());
        return older;
    }

    [Fact]
    public async Task AnOlderFile_RestoresNoRule_AndReportsEachOne()
    {
        var (pc, _, file, id) = await WithRule("cli");

        var copy = await pc.Engine.ImportTeamAsync(Older(file), "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        Assert.Equal(0, RuleCount(pc, "cli", id, copy.TeamId));
        Assert.Contains(copy.Needs, n => n.StartsWith($"Allowed action '{Pr}' of cli-one was not restored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOlderFile_GivesAnItemForEachConnectionItsProgramsRead_MatchedByName_AndTheItemLinksFromTheBox()
    {
        var (file, _) = await ProgramFile("Release keys", "Deploy keys");
        var older = Older(file);
        var target = await NewPc("target", programs: true);
        target.NewConnection("Filler"); // the numbers of the file mean nothing here
        var release = target.NewConnection("Release keys");
        target.Probe.Connections.Add((1, "Release keys")); // the box does not list them as not working
        target.Probe.Connections.Add((1, "Deploy keys"));

        var imported = await target.Engine.ImportTeamAsync(older, "Alpha", Ct, goAheadAnyway: true, linking: ImportLinking.None);

        var items = await target.LinkItems(imported.TeamId);
        Assert.Equal(["Deploy keys", "Release keys"], items.Select(i => i.Name).Order());
        var release1 = items.Single(i => i.Name == "Release keys");
        Assert.Equal("checkByName", release1.Link!["state"]!.GetValue<string>());
        Assert.Equal(release, release1.Link!["candidates"]!.AsArray().Single()!["id"]!.GetValue<long>());
        Assert.Equal("missing", items.Single(i => i.Name == "Deploy keys").Link!["state"]!.GetValue<string>());
        AssertOpen(target.Bindings(imported.TeamId, "build").Single(b => b.Name == "VAR0"), "Release keys");

        await target.Engine.ReadyLinkAsync(imported.TeamId, release1.Link!["key"]!.GetValue<string>(), release, false, Ct);

        Assert.Equal(release.ToString(), target.Bindings(imported.TeamId, "build").Single(b => b.Name == "VAR0").ConnectionId);
        Assert.Equal(["Deploy keys"], (await target.LinkItems(imported.TeamId)).Select(i => i.Name));
    }

    [Fact]
    public async Task AnOlderFile_LinksAChoiceMadeInTheImport_ByName()
    {
        var (file, _) = await ProgramFile("Release keys");
        var target = await NewPc("target", programs: true);
        target.NewConnection("Filler");
        var release = target.NewConnection("Release keys");

        var imported = await target.Engine.ImportTeamAsync(Older(file), "Alpha", Ct, goAheadAnyway: true,
            linking: new ImportLinking([new LinkChoice("connection:Release keys", release, false)]));

        Assert.Equal(release.ToString(), Assert.Single(target.Bindings(imported.TeamId, "build")).ConnectionId);
        Assert.Empty(await target.LinkItems(imported.TeamId));
    }

    [Fact]
    public async Task AnOlderFilesCopy_KeepsTheComparisonForIntegrations_AndLinkItemsForConnections_NeverBothForOneThing()
    {
        var (pc, alpha, file, _) = await Original();
        var conn = pc.Sql("INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ('Release keys', 'k-1', 'secret', '[{\"key\":\"token\",\"label\":\"Token\",\"secret\":true}]', 't', 't')");
        pc.AddProgram(alpha, "build", "[" + Pc.Binding("GH", conn, "Release keys") + "]");
        var older = Older(await Export(pc, alpha));
        pc.Sql($"UPDATE host_tasks SET env_from_connections = '[{Pc.Binding("GH", conn + 1, "Other keys")}]' WHERE team_id = {alpha}"); // the copy cannot keep the binding
        pc.Probe.Connections.Add((2, "Release keys"));

        var copy = await pc.Engine.ImportTeamAsync(older, "Alpha copy", Ct, goAheadAnyway: true, asCopy: true, linking: ImportLinking.None);

        var all = (await pc.Items(copy.TeamId)).Where(i => i.Kind == "notLinked").ToList();
        Assert.Equal(5, all.Count(i => i.Link is null)); // the comparison of the original, as before
        var links = all.Where(i => i.Link is not null).ToList();
        Assert.Equal(["Release keys"], links.Select(i => i.Name));
        Assert.Equal(all.Count, all.Select(i => i.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    // ---- the note of a mailbox

    [Fact]
    public async Task AMailboxesNote_IsItsConnectionsNoteWhenItsOwnIsEmpty_CleanedLikeAnyNote()
    {
        var pc = await NewPc("pc");
        var team = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        var mailbox = pc.Add("email", "work mail");
        pc.Link("email", mailbox, team);

        // only on the Connection
        pc.Sql($"UPDATE connections SET setup_note = 'Use the app password from the mail settings' WHERE id = (SELECT connection_id FROM email_integrations WHERE id = {mailbox})");
        var onlyConnection = (await pc.Engine.ExportLinksAsync(team, Ct)).Single(e => e.Type == "email");
        Assert.Equal("Use the app password from the mail settings", onlyConnection.Note);
        var inFile = TeamPackageImport.LinksOfFile(await Export(pc, team)).Entries.Single(e => e.Type == "email");
        Assert.Equal(onlyConnection.Note, inFile.Note);

        // a note on both: the mailbox's own
        pc.Sql($"UPDATE email_integrations SET setup_note = 'Its own note' WHERE id = {mailbox}");
        Assert.Equal("Its own note", (await pc.Engine.ExportLinksAsync(team, Ct)).Single(e => e.Type == "email").Note);

        // a secret in the Connection's note is hidden, and the entry says a note had something left out
        pc.Sql($"UPDATE email_integrations SET setup_note = '' WHERE id = {mailbox}");
        pc.Sql($"UPDATE connections SET setup_note = 'login password=Sup3rSecretValue99 here' WHERE id = (SELECT connection_id FROM email_integrations WHERE id = {mailbox})");
        var secret = (await pc.Engine.ExportLinksAsync(team, Ct)).Single(e => e.Type == "email");
        Assert.DoesNotContain("Sup3rSecretValue99", secret.Note);
        Assert.Contains("[hidden]", secret.Note);
        Assert.Contains("note", secret.Hidden);
        var json = TeamLinks.ToExportJson([secret]).ToJsonString();
        Assert.DoesNotContain("Sup3rSecretValue99", json);
    }
}
