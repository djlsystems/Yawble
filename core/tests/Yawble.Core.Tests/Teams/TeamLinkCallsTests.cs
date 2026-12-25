using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Integrations;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// After a move, and after a move back, every name a team's scripts use leads to the entry it led to before. Real databases for each computer, the
/// package as the source writes it, and the names read by the resolver the scripts use.
/// </summary>
public sealed class TeamLinkCallsTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Own = "team@example.com", Shared = "shared@example.com";
    private const string OwnApi = "https://own.example.com", SharedApi = "https://shared.example.com";

    private readonly List<Pc> _pcs = [];
    private int _moves;

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _pcs) await p.DisposeAsync();
    }

    private Pc Computer()
    {
        var p = new Pc();
        _pcs.Add(p);
        return p;
    }

    /// <summary>One computer: its database, its Connections, its integrations and the creation of a move.</summary>
    private sealed class Pc : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public readonly BusEngine Engine;
        public readonly IntegrationService Svc;
        public readonly TeamLinkCreate Create;
        private readonly string _dir = Directory.CreateTempSubdirectory("yawble-calls-").FullName;

        public Pc()
        {
            Engine = new BusEngine(new BusStore(Db.ConnectionString) { AppDataRoot = _dir }, new ScriptedRunner(), new BusOptions { IdleOffer = false });
            var connections = new ConnectionService(new MemoryCredentialStore(), Db.ConnectionString);
            Svc = new IntegrationService(Db.ConnectionString, Engine, connections: connections);
            Create = new TeamLinkCreate(Db.ConnectionString, connections, integrations: Svc);
        }

        public Task<long> Team(string name) => Engine.CreateTeamAsync(name, ct: Ct);

        public long Sql(string sql, params (string, object?)[] args) => MoveRig.Sql(Db, sql, args);

        public long Count(string sql, params (string, object?)[] args) => MoveRig.Scalar(Db, sql, args);

        /// <summary>A mailbox with an account; on for <paramref name="team"/>, or for all teams.</summary>
        public long Mailbox(string name, string account, long? team)
        {
            var connection = Sql($"INSERT INTO connections (name, store_key, kind, fields, created_at, updated_at) VALUES ($n, $s, 'email', $f, {MoveRig.At})",
                ("$n", account), ("$s", Guid.NewGuid().ToString("N")), ("$f", MoveRig.MailFields(account)));
            var id = Sql($"INSERT INTO email_integrations (name, connection_id, enabled_all, created_at, updated_at) VALUES ($n, $c, $a, {MoveRig.At})", ("$n", name), ("$c", connection), ("$a", team is null ? 1 : 0));
            if (team is { } t) Sql("INSERT INTO email_integration_teams (email_id, team_id) VALUES ($i, $t)", ("$i", id), ("$t", t));
            return id;
        }

        public long Api(string name, string address, long? team)
        {
            var id = Sql($"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ($n, $b, 'http', $a, {MoveRig.At})", ("$n", name), ("$b", address), ("$a", team is null ? 1 : 0));
            Sql("INSERT INTO api_commands (api_id, path, summary, method, route, params, class, class_source, class_reason, first_seen_at, last_seen_at) VALUES ($a, 'Send', 's', 'POST', '/x', '{\"type\":\"object\"}', 'change', 'method', 'r', '2026-01-01', '2026-01-01')", ("$a", id));
            if (team is { } t) Sql("INSERT INTO api_teams (api_id, team_id) VALUES ($i, $t)", ("$i", id), ("$t", t));
            return id;
        }

        public void Alias(long team, string alias, string kind, long? target, bool removed = false) =>
            Sql("INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, created_at) VALUES ($t, $a, $k, $i, $r, '2026-01-01')",
                ("$t", team), ("$a", alias), ("$k", kind), ("$i", target), ("$r", removed ? 1 : 0));

        /// <summary>What the team's scripts get by this name: the mailbox's account or the API's address; "refused" for a removed entry's name, null when nothing has it.</summary>
        public string? Leads(long team, string name)
        {
            var read = Svc.ScriptNameFor(team, name);
            if (read.Removed) return "refused";
            var api = read.Name.StartsWith("api:", StringComparison.OrdinalIgnoreCase);
            var mail = read.Name.StartsWith("email:", StringComparison.OrdinalIgnoreCase);
            var bare = api ? read.Name[4..] : mail ? read.Name[6..] : read.Name;
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            // as a script's call: a mailbox when one has the name, else an API
            var account = api ? null : c.Query("SELECT c.name FROM email_integrations e JOIN connections c ON c.id = e.connection_id WHERE e.name = $n;", r => r.GetString(0), ("$n", bare)).FirstOrDefault();
            return account ?? (mail ? null : c.Query("SELECT base_url FROM apis WHERE name = $n;", r => r.GetString(0), ("$n", bare)).FirstOrDefault());
        }

        public (byte[] Setup, IReadOnlyList<LinkEntryData> Links) Pack(long team)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return (TeamLinkSetup.Collect(c, team).Bytes, TeamLinkMatch.Parse(TeamLinks.ToFileJson(TeamLinks.Collect(c, team)), out _));
        }

        public async ValueTask DisposeAsync()
        {
            await Svc.DisposeAsync();
            await Engine.DisposeAsync();
            Db.Dispose();
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Moves the team's entries to a new team there; <paramref name="reversed"/>: the package lists them the other way round.</summary>
    private async Task<(long Team, LinkCreateResult Made)> Move(Pc from, long team, Pc to, string name, bool reversed = false, Func<byte[], byte[]>? change = null)
    {
        var (bytes, links) = from.Pack(team);
        var setup = TeamLinkSetup.Read(change is null ? bytes : change(bytes));
        if (reversed) setup = setup with { Entries = [.. setup.Entries.Reverse()] };
        var there = await to.Team(name);
        var made = to.Create.Apply(new LinkCreateRequest("move-calls-" + ++_moves, there, setup, links, null));
        Assert.Empty(made.NotCreated);
        return (there, made);
    }

    private static SetupData Read(Pc pc, long team) => TeamLinkSetup.Read(pc.Pack(team).Setup);

    private static byte[] Json(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>The package as an app before the names were listed wrote it.</summary>
    private static byte[] Older(byte[] setup)
    {
        var root = JsonNode.Parse(setup)!.AsObject();
        root.Remove("refused");
        foreach (var e in root["entries"]!.AsArray()) e!.AsObject().Remove("calls");
        return Json(root.ToJsonString());
    }

    // ---- there and back

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMailbox_ThereAndBackAndOnToAThird_TheTeamsNamesLeadToItsOwnAccount(bool reversed)
    {
        Pc a = Computer(), b = Computer(), third = Computer();
        var alpha = await a.Team("Alpha");
        a.Mailbox("Notes", Own, alpha);
        b.Mailbox("Notes", Shared, null);   // on for all teams

        var (onB, _) = await Move(a, alpha, b, "There", reversed);
        Assert.Equal(Own, b.Leads(onB, "Notes"));
        Assert.Equal(Own, b.Leads(onB, "Notes (2)"));   // a script written there may say the name it has there

        // two entries of the package have the name Notes; only one of them is what the scripts call Notes
        var packed = Read(b, onB).Entries.Where(e => e.Type == TeamLinks.Email).ToList();
        Assert.Equal(["Notes", "Notes"], packed.Select(e => e.Name));
        Assert.Equal([0, 2], packed.Select(e => e.Calls.Count).Order());

        var (back, made) = await Move(b, onB, a, "Back", reversed);
        Assert.Equal(1, a.Count("SELECT count(*) FROM email_integrations WHERE name = 'Notes (2)'"));   // the shared one, made there
        Assert.Equal(Own, a.Leads(back, "Notes"));
        Assert.Equal(Own, a.Leads(back, "email:notes"));
        Assert.Equal(Own, a.Leads(back, "Notes (2)"));
        var line = Assert.Single(made.Renamed, r => r.Type == TeamLinks.Email);
        Assert.Equal(("Notes", "Notes (2)"), (line.Name, line.As));

        var (onThird, _) = await Move(a, back, third, "Third", reversed);
        Assert.Equal(Own, third.Leads(onThird, "Notes"));
        Assert.Equal(Own, third.Leads(onThird, "Notes (2)"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApi_ThereAndBack_ScriptsAndTheAllowReachTheTeamsOwn(bool reversed)
    {
        Pc a = Computer(), b = Computer();
        var alpha = await a.Team("Alpha");
        var own = a.Api("Notes", OwnApi, alpha);
        b.Api("Notes", SharedApi, null);

        var (onB, _) = await Move(a, alpha, b, "There", reversed);
        Assert.Equal(OwnApi, b.Leads(onB, "Notes"));
        Assert.Equal(OwnApi, b.Leads(onB, "api:Notes 2"));
        Assert.Equal("Notes 2", b.Svc.ActionToAllow("There", "Notes", "Send").Api);

        var (back, _) = await Move(b, onB, a, "Back", reversed);
        Assert.Equal(1, a.Count("SELECT count(*) FROM apis WHERE name = 'Notes 2' AND base_url = $u", ("$u", SharedApi)));
        foreach (var name in new[] { "Notes", "api:notes", "Notes 2" })
        {
            Assert.Equal(OwnApi, a.Leads(back, name));
            Assert.Equal("Notes", a.Svc.ActionToAllow("Back", name, "Send").Api);
        }
        Assert.Equal(own, a.Count("SELECT target_id FROM integration_aliases WHERE team_id = $t AND alias = 'Notes 2'", ("$t", back)));
        // the shared one is here, but no name led the scripts to it
        Assert.Equal(1, a.Count("SELECT count(*) FROM integration_aliases WHERE team_id = $t", ("$t", back)));
    }

    [Fact]
    public async Task AnEntryThatStillHasItsFirstName_KeepsIt_WhenAnotherComputerHadNumberedIt()
    {
        Pc a = Computer(), third = Computer();
        var alpha = await a.Team("Alpha");
        a.Alias(alpha, "Notes (2)", "email", a.Mailbox("Notes", Own, alpha));
        var (team, _) = await Move(a, alpha, third, "Third");
        Assert.Equal(1, third.Count("SELECT count(*) FROM email_integrations WHERE name = 'Notes'"));
        Assert.Equal(Own, third.Leads(team, "Notes (2)"));
    }

    // ---- a name without a kind, when a mailbox and an API have it

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnApi_WhoseNameAMailboxHasThere_IsStillWhatTheNameMeans_AfterTheMoveBack(bool reversed)
    {
        Pc a = Computer(), b = Computer();
        var alpha = await a.Team("Alpha");
        a.Api("Twilio", OwnApi, alpha);
        b.Mailbox("Twilio", Shared, null);
        var (onB, _) = await Move(a, alpha, b, "There", reversed);
        Assert.Equal(OwnApi, b.Leads(onB, "Twilio"));
        var (back, _) = await Move(b, onB, a, "Back", reversed);
        Assert.Equal(OwnApi, a.Leads(back, "Twilio"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMailbox_WhoseNameAnApiHasThere_IsStillWhatTheNameMeans_AfterTheMoveBack(bool reversed)
    {
        Pc a = Computer(), b = Computer();
        var alpha = await a.Team("Alpha");
        a.Mailbox("Twilio", Own, alpha);
        b.Api("Twilio", SharedApi, null);
        var (onB, _) = await Move(a, alpha, b, "There", reversed);
        Assert.Equal(Own, b.Leads(onB, "Twilio"));
        Assert.Equal(SharedApi, b.Leads(onB, "api:Twilio"));
        var (back, _) = await Move(b, onB, a, "Back", reversed);
        Assert.Equal(Own, a.Leads(back, "Twilio"));
        Assert.Equal(Own, a.Leads(back, "email:Twilio"));
        Assert.Equal(SharedApi, a.Leads(back, "api:Twilio"));
    }

    // ---- names that lead to nothing

    [Fact]
    public async Task ARemovedEntrysName_IsRefusedThereToo_AndDoesNotFallToAnotherOfThatName()
    {
        Pc a = Computer(), b = Computer();
        var alpha = await a.Team("Alpha");
        a.Api("Twilio", SharedApi, null);   // on for all teams: it has the name, but the team's scripts are refused by it
        a.Alias(alpha, "Twilio", "api", null, removed: true);
        a.Alias(alpha, "Gmail", "email", a.Mailbox("Gmail (2)", Shared, await a.Team("Other")));   // an entry the team cannot use
        b.Mailbox("Gmail", Shared, null);

        var data = Read(a, alpha);
        Assert.Empty(Assert.Single(data.Entries).Calls);
        Assert.Equal([new SetupRefusedName("api", "Twilio"), new SetupRefusedName("email", "Gmail")], data.Refused);

        var (team, _) = await Move(a, alpha, b, "There");
        Assert.Equal(1, b.Count("SELECT count(*) FROM apis WHERE name = 'Twilio'"));
        Assert.Equal("refused", b.Leads(team, "Twilio"));
        Assert.Equal("refused", b.Leads(team, "Gmail"));
        Assert.Contains("'Twilio' was removed", Assert.Throws<ScriptApiRefusedException>(() => b.Svc.ActionToAllow("There", "Twilio", "Send")).Message);
        // another team there reads the name as before
        Assert.Equal(SharedApi, b.Leads(await b.Team("Else"), "Twilio"));
    }

    /// <summary>The package with every entry of this type marked as one that is not created.</summary>
    private static Func<byte[], byte[]> NotMade(string type) => setup =>
    {
        var root = JsonNode.Parse(setup)!.AsObject();
        foreach (var e in root["entries"]!.AsArray().Where(e => e!["type"]!.GetValue<string>() == type)) e!["notCreated"] = "part of its address was a secret; add it by hand";
        return Json(root.ToJsonString());
    };

    private async Task<(long Team, LinkCreateResult Made)> MoveWithout(Pc from, long team, Pc to, string type)
    {
        var (bytes, links) = from.Pack(team);
        var there = await to.Team("There");
        return (there, to.Create.Apply(new LinkCreateRequest("move-calls-" + ++_moves, there, TeamLinkSetup.Read(NotMade(type)(bytes)), links, null)));
    }

    [Theory]
    [InlineData("email", "email")]
    [InlineData("email", "api")]   // a name without a kind reaches the other kind too
    [InlineData("api", "api")]
    [InlineData("api", "email")]
    public async Task TheNameOfAnEntryThatIsNotCreated_IsRefused_WhenAnotherEntryHereHasIt(string kind, string other)
    {
        Pc a = Computer(), b = Computer();
        var alpha = await a.Team("Alpha");
        if (kind == "email") a.Mailbox("Notes", Own, alpha); else a.Api("Notes", OwnApi, alpha);
        if (other == "email") b.Mailbox("notes", Shared, null); else b.Api("notes", SharedApi, null);

        var (team, made) = await MoveWithout(a, alpha, b, kind);
        var not = Assert.Single(made.NotCreated);
        Assert.Equal(["Notes"], not.NamesRefused);
        Assert.Equal("refused", b.Leads(team, "Notes"));
        Assert.Equal("refused", b.Leads(team, kind + ":Notes"));
        Assert.Contains("is called Notes, so this team's scripts are refused that name", Assert.Single(TeamMoveNotes.Lines(SetupData.Empty, made, null).First, l => l.Contains("was not created")));
        // another team reads the name as before, and so does this one once the person takes the refusal away
        Assert.Equal(other == "email" ? Shared : SharedApi, b.Leads(await b.Team("Else"), "Notes"));
        b.Sql("DELETE FROM integration_aliases WHERE team_id = $t", ("$t", team));
        Assert.Equal(other == "email" ? Shared : SharedApi, b.Leads(team, "Notes"));
    }

    [Theory]
    [InlineData("email")]
    [InlineData("api")]
    public async Task TheNameOfAnEntryThatIsNotCreated_GetsNoRow_WhenNothingHereHasIt_AndOneAddedByHandIsUsed(string kind)
    {
        Pc a = Computer(), b = Computer();
        var alpha = await a.Team("Alpha");
        if (kind == "email") a.Mailbox("Notes", Own, alpha); else a.Api("Notes", OwnApi, alpha);
        b.Mailbox("Else", Shared, null);

        var (team, made) = await MoveWithout(a, alpha, b, kind);
        Assert.Empty(Assert.Single(made.NotCreated).NamesRefused);
        Assert.Equal(0, b.Count("SELECT count(*) FROM integration_aliases"));
        Assert.DoesNotContain("refused", Assert.Single(TeamMoveNotes.Lines(SetupData.Empty, made, null).First, l => l.Contains("was not created")));
        const string byHand = "by-hand@example.com";   // the move made the Connection of the first account
        if (kind == "email") b.Mailbox("Notes", byHand, team); else b.Api("Notes", OwnApi, team);
        Assert.Equal(kind == "email" ? byHand : OwnApi, b.Leads(team, "Notes"));
    }

    // ---- the reader

    [Fact]
    public async Task AnOlderPackage_IsCalledByItsNames_AndTheFirstOfTwoKeepsTheName()
    {
        Pc a = Computer(), b = Computer();
        var alpha = await a.Team("Alpha");
        a.Mailbox("Notes", Own, alpha);
        b.Mailbox("Notes", Shared, null);
        var (team, _) = await Move(a, alpha, b, "There", change: Older);
        Assert.Equal(Own, b.Leads(team, "Notes"));

        var two = TeamLinkSetup.Read(Older(b.Pack(team).Setup));
        Assert.Equal(["Notes", "Notes"], two.Entries.Where(e => e.Type == TeamLinks.Email).Select(e => e.Name));
        Assert.Equal(["Notes"], two.Entries.Where(e => e.Type == TeamLinks.Email).First().Calls);
        Assert.Empty(two.Entries.Where(e => e.Type == TeamLinks.Email).Last().Calls);
    }

    [Fact]
    public void HostileCalls_AreReducedToCleanNames_AndANameTwoEntriesClaimIsTheFirstOnes()
    {
        static string Entry(int id, string type, string calls) => $$"""{"key":"{{type}}:{{id}}","type":"{{type}}","name":"E{{id}}","baseUrl":"https://e.example.com","calls":{{calls}}}""";
        var many = "[" + string.Join(',', Enumerable.Range(0, 500).Select(i => $"\"n{i}\"")) + "]";
        var data = TeamLinkSetup.Read(Json($$"""
            {"version":1,"entries":[
              {{Entry(1, "api", "7")}}, {{Entry(2, "api", "null")}}, {{Entry(3, "api", "\"E3\"")}}, {{Entry(4, "api", "{\"0\":\"E4\"}")}},
              {{Entry(5, "api", "[1,null,{},[\"x\"],\"\",\"  \",\" pad\",\"Good\",\"good\",\"Bad\\u202Ename\",\"\\u3164\",\"" + new string('x', 101) + "\"]")}},
              {{Entry(6, "website", "[\"GOOD\",\"Other\"]")}}, {{Entry(7, "email", "[\"Good\"]")}}, {{Entry(8, "api", many)}}
            ],"refused":[7,{"kind":"api","name":"Good"},{"kind":"mcp","name":"M"},{"kind":"api","name":"\u202E"},{"kind":"api","name":"Gone"},{"kind":"api","name":"gone"}]}
            """));
        string[] Calls(int id) => [.. data.Entries.Single(e => e.Name == "E" + id).Calls];
        Assert.All(new[] { 1, 2, 3, 4 }, id => Assert.Empty(Calls(id)));
        Assert.Equal(["Good"], Calls(5));
        Assert.Equal(["Other"], Calls(6));   // a website and an API share their names
        Assert.Equal(["Good"], Calls(7));
        Assert.Equal(TeamLinkSetup.MaxCalls, Calls(8).Length);
        Assert.Equal([new SetupRefusedName("api", "Gone")], data.Refused);
        Assert.Empty(TeamLinkSetup.Read(Json("""{"version":1,"entries":[],"refused":"x"}""")).Refused);
    }

    [Fact]
    public async Task ANameThatHoldsASecret_IsNotInTheFile()
    {
        var a = Computer();
        var alpha = await a.Team("Alpha");
        var secret = "A" + "C" + string.Concat(Enumerable.Repeat("1a", 16));   // token-shaped, built from parts
        a.Alias(alpha, secret, "api", a.Api("Notes", OwnApi, alpha));
        a.Alias(alpha, "gone " + secret, "api", null, removed: true);
        Assert.DoesNotContain(secret, Encoding.UTF8.GetString(a.Pack(alpha).Setup));
        Assert.Equal(["Notes"], Assert.Single(Read(a, alpha).Entries).Calls);
    }
}
