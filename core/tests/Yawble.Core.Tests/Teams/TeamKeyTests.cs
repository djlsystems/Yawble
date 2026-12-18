using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team's uid and key (0098): the rule, the suggestion from a name, the migration's keys for the teams already there
/// (a number added on a clash), teams.create with and without a key, teams.setKey (the rule, another team's key or old
/// key refused, the team's own old key taken back, the old key kept), the uid (a UUIDv7 that never changes), the org's
/// reservation hook and the one-time notice. Over the real UiRpc dispatcher; fakes only (a temp SQLite file).
/// </summary>
public class TeamKeyTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ------------------------------------------------------------------ the rule

    [Theory]
    [InlineData("ENG", "ENG")]
    [InlineData("eng", "ENG")]
    [InlineData("  Web2 ", "WEB2")]
    [InlineData("AB", "AB")]
    [InlineData("ABCDEFGHIJ", "ABCDEFGHIJ")]
    [InlineData("x9", "X9")]
    [InlineData("BX12", "BX12")]
    [InlineData("BE", "BE")]
    [InlineData("TEAMS", "TEAMS")]
    [InlineData("RUN1", "RUN1")]
    public void TheRule_AllowsTheseKeys_StoredUpperCase(string typed, string stored)
    {
        Assert.Equal(stored, TeamKeys.Normalize(typed, out var problem));
        Assert.Null(problem);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("A")]                // too short
    [InlineData("ABCDEFGHIJK")]      // too long
    [InlineData("1AB")]              // a digit first
    [InlineData("EN-G")]
    [InlineData("EN G")]
    [InlineData("ENG_")]
    [InlineData("ÉNG")]              // not A-Z
    [InlineData("ıT")]               // a dotless i is not I, though it upper-cases to it
    [InlineData("\u212AEY")]         // the Kelvin sign is not K
    [InlineData("ＥＮＧ")]           // full-width letters
    [InlineData("B1")]               // a backlog label
    [InlineData("b42")]
    [InlineData("B000000000")]
    [InlineData("TEAM")]
    [InlineData("card")]
    [InlineData("Run")]
    [InlineData("NEW")]
    public void TheRule_RefusesTheseKeys_WithAReason(string? typed)
    {
        Assert.Null(TeamKeys.Normalize(typed, out var problem));
        Assert.False(string.IsNullOrWhiteSpace(problem));
        Assert.False(TeamKeys.IsValid(typed));
    }

    [Fact]
    public void TheRefusals_SayWhy()
    {
        TeamKeys.Normalize("b12", out var backlog);
        Assert.Equal("B12 reads as a backlog item (B and a number). Choose another key.", backlog);
        TeamKeys.Normalize("Card", out var reserved);
        Assert.Equal("CARD is a reserved word. Choose another key.", reserved);
        TeamKeys.Normalize("e", out var shape);
        Assert.Equal(TeamKeys.RuleText + " \"e\" is not.", shape);
        TeamKeys.Normalize(" ", out var blank);
        Assert.Equal(TeamKeys.RuleText, blank);
    }

    // ------------------------------------------------------------------ the suggestion

    [Theory]
    [InlineData("Engineering", "ENG")]                 // one word: its first 3 letters
    [InlineData("Yawble Engineering Team", "YET")]     // initials
    [InlineData("Web Platform", "WP")]
    [InlineData("web-platform", "WP")]                 // punctuation separates words
    [InlineData("  data   science  ", "DS")]
    [InlineData("A B C D E F G H I J K L", "ABCDEFGHIJ")] // at most 10
    [InlineData("Go", "GO")]                           // a short word is the whole word
    [InlineData("Team 2", "T2")]                       // a digit word adds its digit
    [InlineData("2nd Line Support", "LS")]             // never starting with a digit
    [InlineData("42", "TM")]                           // no letter at all
    [InlineData("R2D2", "R2D")]
    [InlineData("Équipe Données", "ED")]               // accents dropped
    [InlineData("Ærø", "R")]                           // letters with no Latin base are left out
    [InlineData("開発チーム", "TM")]                    // no Latin letter
    [InlineData("Команда", "TM")]
    [InlineData("Dev 開発", "DEV")]                     // the one Latin word
    [InlineData("", "TM")]
    [InlineData("Q", "Q")]                             // one letter: the suggestion adds a number
    [InlineData("B 12", "BX1")]                        // B and digits would read as a backlog label
    [InlineData("B2", "BX2")]
    [InlineData("B", "BX")]
    public void TheBase_FromTheName(string name, string stem) => Assert.Equal(stem, TeamKeys.Base(name));

    [Theory]
    [InlineData("Engineering", "ENG")]
    [InlineData("Run", "RUN2")]                        // a reserved word gets a number
    [InlineData("Team", "TEA")]
    [InlineData("New", "NEW2")]
    [InlineData("Card", "CAR")]
    [InlineData("Q", "Q2")]
    [InlineData("B", "BX")]
    public void TheSuggestion_WithNothingTaken(string name, string key) => Assert.Equal(key, TeamKeys.Suggest(name, _ => false));

    [Fact]
    public void ClashesAddTheSmallestFreeNumber_OneTwoAndThreeDigits_AskingIgnoringCase()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "eng" };
        Assert.Equal("ENG2", TeamKeys.Suggest("Engineering", taken.Contains));
        for (var n = 2; n <= 9; n++) taken.Add($"ENG{n}");
        Assert.Equal("ENG10", TeamKeys.Suggest("Engineering", taken.Contains));     // two digits
        for (var n = 10; n <= 99; n++) taken.Add($"ENG{n}");
        Assert.Equal("ENG100", TeamKeys.Suggest("Engineering", taken.Contains));    // three digits
        taken.Remove("ENG57");
        Assert.Equal("ENG57", TeamKeys.Suggest("Engineering", taken.Contains));     // the smallest free one

        // A 10-letter base is cut to make room for the number: never longer than 10.
        var ten = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "ABCDEFGHIJ" };
        Assert.Equal("ABCDEFGHI2", TeamKeys.Suggest("A B C D E F G H I J", ten.Contains));
        for (var n = 2; n <= 9; n++) ten.Add($"ABCDEFGHI{n}");
        Assert.Equal("ABCDEFGH10", TeamKeys.Suggest("A B C D E F G H I J", ten.Contains));
        for (var n = 10; n <= 99; n++) ten.Add($"ABCDEFGH{n}");
        Assert.Equal("ABCDEFG100", TeamKeys.Suggest("A B C D E F G H I J", ten.Contains));
        Assert.All(new[] { "ENG100", "ABCDEFG100" }, k => Assert.True(TeamKeys.IsValid(k)));
    }

    // ------------------------------------------------------------------ the uid

    [Fact]
    public void TheUid_IsAVersion7Uuid_OfTheCreationTime_KeptAsItsBigEndianBytes()
    {
        var at = new DateTimeOffset(2025, 3, 4, 5, 6, 7, 890, TimeSpan.Zero);
        var uid = TeamKeys.NewUid(at);
        Assert.Equal(7, uid.Version);
        var bytes = TeamKeys.UidBytes(uid);
        Assert.Equal(16, bytes.Length);
        Assert.Equal(uid, TeamKeys.UidOf(bytes));
        Assert.Equal(uid.ToString("N")[..12], Convert.ToHexString(bytes)[..12].ToLowerInvariant()); // the text's order
        var ms = bytes.Take(6).Aggregate(0L, (acc, b) => (acc << 8) | b);
        Assert.Equal(at.ToUnixTimeMilliseconds(), ms);
        Assert.NotEqual(uid, TeamKeys.NewUid(at)); // random bytes after the time
    }

    // ------------------------------------------------------------------ the migration

    /// <summary>A database as the app left it before 0098, with these teams; then brought up to date.</summary>
    private static TempDb MigratedFrom(params (long Id, string Name, string CreatedAt)[] teams)
    {
        var db = new TempDb();
        using (var c = new SqliteConnection(db.ConnectionString))
        {
            c.Open();
            // Back to the schema before the migration: no uid, key or key_confirmed, no aliases, not applied.
            Exec(c, """
                DROP INDEX ux_teams_uid; DROP INDEX ux_teams_key; DROP TABLE team_key_aliases;
                ALTER TABLE teams DROP COLUMN uid; ALTER TABLE teams DROP COLUMN key; ALTER TABLE teams DROP COLUMN key_confirmed;
                DELETE FROM schema_migrations WHERE name = '0098_team_keys';
                """);
            foreach (var t in teams)
                c.Exec("INSERT INTO teams (id, name, created_at) VALUES ($i, $n, $t);", ("$i", t.Id), ("$n", t.Name), ("$t", t.CreatedAt));
        }
        Assert.Contains("0098_team_keys", SchemaMigrator.Migrate(db.ConnectionString));
        return db;
    }

    [Fact]
    public void TheMigration_GivesEveryTeamAKeyByTheRule_ANumberOnAClash_AndAUidFromItsCreationTime()
    {
        using var db = MigratedFrom(
            (1, "Engineering", "2025-01-02T03:04:05.0000000+00:00"),
            (2, "Web Platform", "2025-02-02T00:00:00.0000000+00:00"),
            (3, "Eng", "2025-03-02T00:00:00.0000000+00:00"),        // ENG is taken: ENG2
            (5, "English News Group", "2025-04-02T00:00:00Z"),       // ENG and ENG2 taken: ENG3
            (7, "Run", "then"),                                      // a reserved word; created_at unreadable: now
            (8, "開発", "2025-05-02T00:00:00Z"));
        using var store = new BusStore(db.ConnectionString);
        var keys = store.TeamKeys();
        Assert.Equal(["ENG", "WP", "ENG2", "ENG3", "RUN2", "TM"], keys.Select(k => k.Key));
        Assert.All(keys, k => Assert.False(k.KeyConfirmed));
        Assert.All(keys, k => Assert.Empty(k.Aliases));

        var uids = keys.Select(k => Guid.Parse(k.Uid)).ToList();
        Assert.All(uids, u => Assert.Equal(7, u.Version));
        Assert.Equal(uids.Count, uids.Distinct().Count());
        Assert.Equal(DateTimeOffset.Parse("2025-01-02T03:04:05Z").ToUnixTimeMilliseconds(), TimeOf(uids[0]));
        Assert.True(TimeOf(uids[4]) > DateTimeOffset.Parse("2026-01-01T00:00:00Z").ToUnixTimeMilliseconds()); // "then": the migration's time

        // The notice lists the teams given a key; the schema holds the rule's shape and uniqueness.
        Assert.Equal([1L, 2, 3, 5, 7, 8], store.TeamKeyNotice().Select(k => k.TeamId));
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE teams SET key = 'eng' WHERE id = 2;"));      // stored upper case
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE teams SET key = 'ENG' WHERE id = 2;"));      // unique
        Assert.Throws<SqliteException>(() => Exec(c, "INSERT INTO team_key_aliases (key, team_id, retired_at) VALUES ('eng2', 1, 't');"));
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE teams SET uid = (SELECT uid FROM teams WHERE id = 1) WHERE id = 2;"));
        Assert.Throws<SqliteException>(() => Exec(c, "UPDATE teams SET uid = x'00' WHERE id = 2;"));

        // Already applied: nothing runs again, so the uids stay the same.
        SchemaMigrator.Migrate(db.ConnectionString);
        Assert.Equal(keys.Select(k => k.Uid), store.TeamKeys().Select(k => k.Uid));
    }

    [Fact]
    public void TheMigration_OnADatabaseWithNoTeams_LeavesNoNotice()
    {
        using var db = MigratedFrom();
        using var store = new BusStore(db.ConnectionString);
        Assert.Empty(store.TeamKeys());
        Assert.Empty(store.TeamKeyNotice());
        Assert.Null(store.AppDefault(TeamKeys.NoticeKey));
    }

    private static long TimeOf(Guid uid) => TeamKeys.UidBytes(uid).Take(6).Aggregate(0L, (acc, b) => (acc << 8) | b);

    // ------------------------------------------------------------------ the RPCs

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher Rpc { get; private set; } = null!;
        public AuditLog Audit { get; private set; } = null!;

        public static async Task<Rig> StartAsync(ITeamKeyReservations? reservations = null)
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString), new ScriptedRunner(),
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
            if (reservations is not null) rig.Engine.KeyReservations = reservations;
            await rig.Engine.StartAsync(Ct);
            var terminals = new TerminalHub(new AppEvents());
            var policies = new PolicyStore(rig.Db.ConnectionString);
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, policies, new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
            rig.Audit = new AuditLog(rig.Db.ConnectionString);
            rig.Rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui, audit: rig.Audit);
            return rig;
        }

        public async Task<JsonNode?> Call(string method, object? args = null, Actor? actor = null) =>
            await WireId.WithTeamNumberAsync(Engine, method, Rpc.DispatchAsAsync(actor ?? Actor.Window, method, args is null ? null : System.Text.Json.JsonSerializer.SerializeToNode(args)!.AsObject(), Ct));

        public async Task<RpcException> Refused(string method, object? args = null) =>
            await Assert.ThrowsAsync<RpcException>(() => Call(method, args));

        public async Task<long> Create(string name, string? key = null) =>
            (await Call("teams.create", key is null
                ? new { noRepo = true, name, managerCli = "claude", members = Array.Empty<object>() }
                : (object)new { noRepo = true, name, managerCli = "claude", members = Array.Empty<object>(), key }))!["teamId"]!.GetValue<long>();

        public async Task<JsonObject> Key(long teamId)
        {
            var uid = (await Engine.TeamKeysAsync(Ct)).Single(k => k.TeamId == teamId).Uid;
            return (await Call("teams.keys"))!["teams"]!.AsArray().Select(t => t!.AsObject()).Single(t => t["uid"]!.GetValue<string>() == uid);
        }

        public async Task<string[]> Aliases(long teamId) => (await Key(teamId))["aliases"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray();

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task ANewTeam_GetsAUidAndTheSuggestedKey_OrTheKeyGiven_InAnyCase()
    {
        await using var rig = await Rig.StartAsync();
        var eng = await rig.Create("Engineering");
        var web = await rig.Create("Web Platform", "  web ");
        var eng2 = await rig.Create("Eng");
        var blank = await rig.Create("Data Science", "   "); // blank: the suggestion

        Assert.Equal("ENG", (await rig.Key(eng))["key"]!.GetValue<string>());
        Assert.Equal("WEB", (await rig.Key(web))["key"]!.GetValue<string>());
        Assert.Equal("ENG2", (await rig.Key(eng2))["key"]!.GetValue<string>());
        Assert.Equal("DS", (await rig.Key(blank))["key"]!.GetValue<string>());
        var created = (await rig.Call("teams.create", new { noRepo = true, name = "Ops", managerCli = "claude", members = Array.Empty<object>(), key = "OPS" }))!;
        Assert.Equal("OPS", created["key"]!.GetValue<string>());
        foreach (var id in new[] { eng, web, eng2, blank })
        {
            var k = await rig.Key(id);
            Assert.Equal(7, Guid.Parse(k["uid"]!.GetValue<string>()).Version);
            Assert.False(k["keyConfirmed"]!.GetValue<bool>()); // no org on this computer
            Assert.Empty(k["aliases"]!.AsArray());
        }
        // A team made in the app is not in the update's notice.
        Assert.Empty((await rig.Call("teams.keyNotice"))!["teams"]!.AsArray());
    }

    [Theory]
    [InlineData("E", "bad_key")]
    [InlineData("B12", "bad_key")]
    [InlineData("team", "bad_key")]
    [InlineData("eng", "key_taken")]  // another team's key, any case
    public async Task ANewTeamsKey_IsRefusedBeforeAnythingIsMade(string key, string code)
    {
        await using var rig = await Rig.StartAsync();
        await rig.Create("Engineering");
        var e = await rig.Refused("teams.create", new { noRepo = true, name = "Other", managerCli = "claude", members = Array.Empty<object>(), key });
        Assert.Equal(code, e.Code);
        Assert.DoesNotContain(await rig.Engine.TeamsAsync(Ct), t => t.Name == "Other");
    }

    [Fact]
    public async Task ATeamIsNamedByItsUid_TheListAndTheKeysSendNoIntegerId_AndTheOldTeamIdStillWorks()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.Create("Engineering");
        var key = await rig.Key(id);
        var uid = key["uid"]!.GetValue<string>();
        Assert.False(key.ContainsKey("teamId"));

        var listed = (await rig.Call("teams.list"))!.AsArray().Single()!.AsObject();
        Assert.False(listed.ContainsKey("id"));
        Assert.Equal(uid, listed["uid"]!.GetValue<string>());
        Assert.Equal("ENG", listed["key"]!.GetValue<string>());

        Assert.Equal("CORE", (await rig.Call("teams.setKey", new { team = uid, key = "core" }))!["key"]!.GetValue<string>());
        Assert.Equal("CORE", (await rig.Call("teams.setKey", new { teamId = uid, key = "CORE" }))!["key"]!.GetValue<string>());
        Assert.Equal("CORE2", (await rig.Call("teams.setKey", new { teamId = id, key = "core2" }))!["key"]!.GetValue<string>());
        Assert.Equal("no_such_team", (await rig.Refused("teams.setKey", new { team = Guid.NewGuid().ToString(), key = "ABC" })).Code);
        Assert.Equal("bad_params", (await rig.Refused("teams.setKey", new { key = "ABC" })).Code);
    }

    [Fact]
    public async Task SetKey_ChangesTheKey_KeepsTheOldOneAsAnAlias_AndTheUidStays()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.Create("Engineering");
        var uid = (await rig.Key(id))["uid"]!.GetValue<string>();

        var set = (await rig.Call("teams.setKey", new { teamId = id, key = "core" }))!.AsObject();
        Assert.Equal("CORE", set["key"]!.GetValue<string>());
        Assert.Equal(["ENG"], set["aliases"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Equal(uid, set["uid"]!.GetValue<string>());
        Assert.False(set["keyConfirmed"]!.GetValue<bool>());

        await rig.Call("teams.setKey", new { teamId = id, key = "PLAT" });
        Assert.Equal(["ENG", "CORE"], await rig.Aliases(id));
        Assert.Equal(uid, (await rig.Key(id))["uid"]!.GetValue<string>());

        // The same key in another case changes nothing and keeps no alias.
        await rig.Call("teams.setKey", new { teamId = id, key = "plat" });
        Assert.Equal("PLAT", (await rig.Key(id))["key"]!.GetValue<string>());
        Assert.Equal(["ENG", "CORE"], await rig.Aliases(id));

        // A suggestion steers clear of the old keys too.
        Assert.Equal("ENG2", (await rig.Call("teams.suggestKey", new { name = "Engineering" }))!["key"]!.GetValue<string>());
    }

    [Fact]
    public async Task SetKey_TakesTheTeamsOwnOldKeyBack()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.Create("Engineering");
        await rig.Call("teams.setKey", new { teamId = id, key = "CORE" });
        var back = (await rig.Call("teams.setKey", new { teamId = id, key = "eng" }))!.AsObject();
        Assert.Equal("ENG", back["key"]!.GetValue<string>());
        Assert.Equal(["CORE"], back["aliases"]!.AsArray().Select(a => a!.GetValue<string>()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("E")]
    [InlineData("ENGINEERING")]
    [InlineData("1ENG")]
    [InlineData("B7")]
    [InlineData("NEW")]
    [InlineData("EN G")]
    public async Task SetKey_RefusesAKeyTheRuleDoesNotAllow_AndChangesNothing(string? key)
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.Create("Engineering");
        var e = await rig.Refused("teams.setKey", new { teamId = id, key });
        Assert.Equal("bad_key", e.Code);
        Assert.Equal("ENG", (await rig.Key(id))["key"]!.GetValue<string>());
        Assert.Empty(await rig.Aliases(id));
    }

    [Fact]
    public async Task SetKey_RefusesAnotherTeamsKey_AndAnotherTeamsOldKey()
    {
        await using var rig = await Rig.StartAsync();
        var eng = await rig.Create("Engineering");
        var web = await rig.Create("Web Platform");
        await rig.Call("teams.setKey", new { teamId = eng, key = "CORE" }); // ENG is Engineering's old key now

        var key = await rig.Refused("teams.setKey", new { teamId = web, key = "core" });
        Assert.Equal(("key_taken", "CORE is the key of the team Engineering. Choose another key."), (key.Code, key.Message));
        var alias = await rig.Refused("teams.setKey", new { teamId = web, key = "Eng" });
        Assert.Equal(("key_taken", "ENG is an old key of the team Engineering and stays reserved for it. Choose another key."), (alias.Code, alias.Message));
        Assert.Equal("WP", (await rig.Key(web))["key"]!.GetValue<string>());
        Assert.Empty(await rig.Aliases(web));

        // A new team may not take an old key either.
        Assert.Equal("key_taken", (await rig.Refused("teams.create", new { noRepo = true, name = "English", managerCli = "claude", members = Array.Empty<object>(), key = "ENG" })).Code);
        Assert.Equal("no_such_team", (await rig.Refused("teams.setKey", new { teamId = 999, key = "ABC" })).Code);
    }

    [Fact]
    public async Task DeletingATeam_FreesItsKeyAndOldKeys()
    {
        await using var rig = await Rig.StartAsync();
        var eng = await rig.Create("Engineering");
        await rig.Call("teams.setKey", new { teamId = eng, key = "CORE" });
        await rig.Call("teams.delete", new { teamId = eng, confirm = "Engineering" });
        var web = await rig.Create("Web Platform");
        await rig.Call("teams.setKey", new { teamId = web, key = "ENG" });
        await rig.Call("teams.setKey", new { teamId = web, key = "CORE" });
        Assert.Equal(["WP", "ENG"], await rig.Aliases(web));
    }

    [Fact]
    public async Task SetKey_IsAudited_ReadsAreNot_AndAVisitorMayNotSetIt()
    {
        await using var rig = await Rig.StartAsync();
        var id = await rig.Create("Engineering");
        await rig.Call("teams.keys");
        await rig.Call("teams.suggestKey", new { name = "x" });
        await rig.Call("teams.keyNotice");
        await rig.Call("teams.setKey", new { teamId = id, key = "CORE" });
        var rows = rig.Audit.Recent().Where(r => r.Method.StartsWith("teams.", StringComparison.Ordinal) && r.Method != "teams.create").ToList();
        var row = Assert.Single(rows);
        Assert.Equal(("teams.setKey", "done"), (row.Method, row.Outcome));
        Assert.Contains("team=Engineering", row.Target);
        Assert.NotNull(RemoteAccess.Refusal("teams.setKey", new JsonObject { ["teamId"] = id, ["key"] = "X1" }, RemoteAccess.Read));
    }

    [Fact]
    public async Task TheOrgsReservation_ConfirmsAKey_OrRefusesIt_BeforeItIsSaved()
    {
        var org = new FakeOrg();
        await using var rig = await Rig.StartAsync(org);
        var id = await rig.Create("Engineering", "ENG");
        Assert.True((await rig.Key(id))["keyConfirmed"]!.GetValue<bool>());
        Assert.Equal(new[] { ("ENG", Guid.Parse((await rig.Key(id))["uid"]!.GetValue<string>())) }, org.Asked);

        org.Refuse = "OPS";
        var e = await rig.Refused("teams.setKey", new { teamId = id, key = "ops" });
        Assert.Equal(("key_taken", "OPS is used by another team in the organization."), (e.Code, e.Message));
        Assert.Equal("ENG", (await rig.Key(id))["key"]!.GetValue<string>());
        Assert.Equal("key_taken", (await rig.Refused("teams.create", new { noRepo = true, name = "Ops", managerCli = "claude", members = Array.Empty<object>(), key = "OPS" })).Code);
        Assert.DoesNotContain(await rig.Engine.TeamsAsync(Ct), t => t.Name == "Ops");

        org.Confirm = false; // offline: saved unconfirmed
        var later = (await rig.Call("teams.setKey", new { teamId = id, key = "CORE" }))!;
        Assert.False(later["keyConfirmed"]!.GetValue<bool>());
    }

    [Fact]
    public async Task KeyClashes_AreReadOverTheRoute_AndReleaseKeyIsAuditedAndKeepsTheKeyOffline()
    {
        await using var rig = await Rig.StartAsync(new FakeOrg { Confirm = false });
        var id = await rig.Create("Engineering", "ENG");
        await rig.Call("teams.setKey", new { teamId = id, key = "CORE" });
        Assert.Empty((await rig.Call("teams.keyClashes"))!["clashes"]!.AsArray());

        var uid = (await rig.Key(id))["uid"]!.GetValue<string>();
        await rig.Engine.RecordToldKeyClashAsync(uid, new TeamKeyClash("key_taken", "key", "CORE", Guid.NewGuid().ToString("D"), "key", "Other PC"), Ct);
        var clash = Assert.Single((await rig.Call("teams.keyClashes"))!["clashes"]!.AsArray())!.AsObject();
        Assert.Equal(("CORE", "key", uid), (clash["value"]!.GetValue<string>(), clash["kind"]!.GetValue<string>(), clash["uid"]!.GetValue<string>()));

        // Not answered by the org: refused, the old key stays.
        Assert.Equal("offline", (await rig.Refused("teams.releaseKey", new { team = uid, key = "ENG" })).Code);
        Assert.Equal(["ENG"], (await rig.Key(id))["aliases"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Contains(rig.Audit.Recent(), r => r.Method == "teams.releaseKey");
        Assert.NotNull(RemoteAccess.Refusal("teams.releaseKey", new JsonObject { ["teamId"] = id, ["key"] = "ENG" }, RemoteAccess.Read));
    }

    [Fact]
    public async Task TheNotice_ListsTheKeysTheUpdateGave_UntilDismissed_AndDoesNotComeBack()
    {
        await using var rig = await Rig.StartAsync();
        var eng = await rig.Create("Engineering");
        var web = await rig.Create("Web Platform");
        // As the migration leaves it: these teams were given their keys by the update.
        using (var store = rig.Db.OpenStore()) store.SetAppDefault(TeamKeys.NoticeKey, $"[{eng},{web},999]");
        await rig.Call("teams.setKey", new { teamId = web, key = "WEB" });

        var notice = (await rig.Call("teams.keyNotice"))!["teams"]!.AsArray();
        Assert.Equal(new[] { ("Engineering", "ENG"), ("Web Platform", "WEB") }, notice.Select(t => (t!["name"]!.GetValue<string>(), t["key"]!.GetValue<string>()))); // today's keys; a deleted team left out

        Assert.True((await rig.Call("teams.dismissKeyNotice"))!["ok"]!.GetValue<bool>());
        Assert.Empty((await rig.Call("teams.keyNotice"))!["teams"]!.AsArray());
        await rig.Create("Data Science");
        Assert.Empty((await rig.Call("teams.keyNotice"))!["teams"]!.AsArray());
        Assert.Contains(rig.Audit.Recent(), r => r.Method == "teams.dismissKeyNotice");
    }

    private sealed class FakeOrg : ITeamKeyReservations
    {
        public List<(string Key, Guid Uid)> Asked { get; } = [];
        public string? Refuse { get; set; }
        public bool Confirm { get; set; } = true;

        public Task<bool> ReserveAsync(Guid teamUid, string key, CancellationToken ct)
        {
            if (key == Refuse) throw new TeamKeyRefusedException(key, $"{key} is used by another team in the organization.");
            Asked.Add((key, teamUid));
            return Task.FromResult(Confirm);
        }
    }

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
