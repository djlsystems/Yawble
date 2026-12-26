using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Scripts;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// The names a team move changed: Alpha's scripts say "Twilio", and the entry is "Twilio 2" here because this computer has a "Twilio" of
/// its own, turned on for all teams. Through the real script calls and the real integration service.
/// </summary>
public partial class ScriptCallTests
{
    private const string At = "2026-12-01T00:00:00Z";

    private sealed class AliasRig(Rig r) : IAsyncDisposable
    {
        public readonly Rig R = r;
        public long Twilio2, Other;
        public ScriptStore Store = null!;
        public ScriptCalls Calls = null!;
        public ScriptUse Alpha = null!, Beta = null!;

        public static async Task<AliasRig> Make(bool alias = true)
        {
            var a = new AliasRig(await Rig.Make());
            a.Sql("UPDATE apis SET name = 'Twilio 2' WHERE name = 'sms';");
            a.Twilio2 = a.Id("SELECT id FROM apis WHERE name = 'Twilio 2';");
            a.Sql($"INSERT INTO apis (name, base_url, enabled_all, created_at, updated_at) VALUES ('Twilio', 'https://other.example', 1, '{At}', '{At}');");
            a.Other = a.Id("SELECT id FROM apis WHERE name = 'Twilio';");
            if (alias) a.Alias("Twilio", "api", a.Twilio2);
            a.Store = new ScriptStore(a.R.Db.ConnectionString);
            ScriptTestKit.OffsetUseIds(a.R.Db);
            a.Alpha = ScriptTestKit.Enabled(a.Store, a.R.Alpha, "texter", "Texter", "", ScriptTestKit.Member(a.R.Db, a.R.Alpha, "Texter"));
            a.Beta = ScriptTestKit.Enabled(a.Store, a.R.Beta, "texter", "Texter", "", ScriptTestKit.Member(a.R.Db, a.R.Beta, "Texter"));
            a.Calls = new ScriptCalls(new NoTells(), a.Store, new IntegrationScriptApi(a.R.Svc), _ => null, () => false, _ => [],
                mailboxes: new IntegrationTeamMailboxes(a.R.Svc)) { NameFor = a.R.Svc.ScriptNameFor };
            return a;
        }

        public void Sql(string sql) => ScriptTestKit.Execute(R.Db, sql);

        public long Id(string sql)
        {
            using var c = Yawble.Core.Storage.Db.Open(R.Db.ConnectionString);
            return Yawble.Core.Storage.DbCommands.ScalarLong(c, sql);
        }

        public void Alias(string name, string kind, long target, bool kindOnly = false) =>
            Sql($"INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, kind_only, created_at) VALUES ({R.Alpha}, '{name}', '{kind}', {target}, 0, {(kindOnly ? 1 : 0)}, '{At}');");

        public long Mailbox(string name)
        {
            Sql($"INSERT INTO email_integrations (name, enabled_all, created_at, updated_at) VALUES ('{name}', 1, '{At}', '{At}');");
            return Id($"SELECT id FROM email_integrations WHERE name = '{name}';");
        }

        public ScriptRunContext Run(ScriptUse use, bool test = false) =>
            new(Store.StartRun(use.Id, test ? "test" : "trigger:4", null, "c", test, false), Store.Use(use.Id)!, null, [], test, null, null);

        public Task<JsonNode?> Call(ScriptRunContext run, string name, string operation = "ListMessage") =>
            Calls.CallAsync(run, "integration.call", new JsonObject { ["name"] = name, ["operation"] = operation, ["args"] = new JsonObject() }, new FakeWaits(), Ct);

        public async Task<string> Refused(ScriptUse use, string name, string operation = "ListMessage") =>
            (await Assert.ThrowsAsync<ScriptRefusal>(() => Call(Run(use), name, operation))).Message;

        public string Log(ScriptRunContext run) => Store.Run(run.RunId)!.Log;

        public bool Has(string team, string name) => ScriptChecks.IntegrationExists(R.Db.ConnectionString, team, name);

        public ValueTask DisposeAsync() => R.DisposeAsync();
    }

    private sealed class NoTells : IScriptTellBus
    {
        public Task<IReadOnlyList<ScriptTellTeam>> TargetsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ScriptTellDelivery> TellAsync(string team, string member, string text, JsonObject extra, CancellationToken ct) => throw new NotSupportedException();
        public Task<ScriptTellOutcome?> OutcomeAsync(long deliverable, string member, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Alias_TheScriptReachesTheRenamedEntry_NotTheOtherOfItsOldName_AndTheLogSaysSoOnce()
    {
        await using var a = await AliasRig.Make();
        var run = a.Run(a.Alpha);
        foreach (var name in new[] { "Twilio", " twilio ", "api:Twilio", "Twilio 2" }) Assert.Equal(201, (int)(await a.Call(run, name))!["status"]!);
        Assert.Equal(4, a.R.Sent.Count);
        Assert.All(a.R.Sent, s => Assert.StartsWith(Messages, s.Url));
        Assert.Equal("[yawble] Twilio → Twilio 2\n", a.Log(run));

        // Renamed by hand: the row holds the entry, not its name.
        a.Sql($"UPDATE apis SET name = 'Texting' WHERE id = {a.Twilio2};");
        run = a.Run(a.Alpha);
        Assert.Equal(201, (int)(await a.Call(run, "Twilio"))!["status"]!);
        Assert.Equal("[yawble] Twilio → Texting\n", a.Log(run));

        // A Test run says which entry it would call.
        run = a.Run(a.Alpha, test: true);
        Assert.Null(await a.Call(run, "Twilio", "CreateMessage"));
        Assert.Equal("[yawble] Twilio → Texting\n[test run] would call Texting CreateMessage {}\n", a.Log(run));
    }

    [Fact]
    public async Task Alias_OfARemovedEntry_IsRefused_AndNeverFallsBackToAnotherOfThatName()
    {
        await using var a = await AliasRig.Make();
        await a.R.Rpc("integrations.apiRemove", new JsonObject { ["name"] = "Twilio 2" });
        foreach (var name in new[] { "Twilio", "api:twilio" }) Assert.Equal("'Twilio' was removed", await a.Refused(a.Alpha, name));
        Assert.Empty(a.R.Sent);
        Assert.False(a.Has("Alpha", "Twilio"));
        Assert.True(a.Has("Beta", "Twilio"));
        // A mailbox was never meant by "email:Twilio": that name is as written.
        Assert.DoesNotContain("was removed", await a.Refused(a.Alpha, "email:Twilio"));
    }

    [Fact]
    public async Task Alias_IsTheTeamsOwn_AndATeamWithoutOneReadsEveryNameAsWritten()
    {
        await using var a = await AliasRig.Make();
        // Beta's "Twilio" is the entry of that name: it has no such action, and Alpha's entry is not on for Beta.
        Assert.Equal("refused: Twilio has no action 'ListMessage'", await a.Refused(a.Beta, "Twilio"));
        Assert.Equal("refused: Twilio 2 is not turned on for Beta", await a.Refused(a.Beta, "Twilio 2"));
        foreach (var name in new[] { "Twilio", " api:twilio", "email:Twilio", "Fax", "", "api:" })
            Assert.Equal(new ScriptName(name), a.R.Svc.ScriptNameFor(a.R.Beta, name));

        await using var none = await AliasRig.Make(alias: false);
        var run = none.Run(none.Alpha);
        Assert.Equal(201, (int)(await none.Call(run, "Twilio 2"))!["status"]!);
        Assert.Equal("", none.Log(run));
        Assert.Equal("refused: Twilio has no action 'ListMessage'", await none.Refused(none.Alpha, "Twilio"));
        Assert.Equal("refused: no API named 'Fax'", await none.Refused(none.Alpha, "Fax"));
    }

    [Fact]
    public async Task Alias_OfAMailboxComesBeforeAnApis_AndAPrefixLooksAtItsKindOnly()
    {
        await using var a = await AliasRig.Make();
        var mail = a.Mailbox("Twilio mail");
        a.Alias("Twilio", "email", mail);
        Assert.Equal(new ScriptName("email:Twilio mail", "Twilio", "Twilio mail"), a.R.Svc.ScriptNameFor(a.R.Alpha, "twilio"));
        Assert.Equal("email:Twilio mail", a.R.Svc.ScriptNameFor(a.R.Alpha, "EMAIL: Twilio").Name);
        Assert.Equal("api:Twilio 2", a.R.Svc.ScriptNameFor(a.R.Alpha, "api:Twilio").Name);
        Assert.Contains("Twilio mail", await a.Refused(a.Alpha, "Twilio", "list")); // it has no Connection: refused by its present name
        Assert.Equal(201, (int)(await a.Call(a.Run(a.Alpha), "api:Twilio"))!["status"]!);

        // The mailbox removed: the name is not handed on to the API of the same alias.
        a.Sql($"DELETE FROM email_integrations WHERE id = {mail};");
        Assert.Equal("'Twilio' was removed", await a.Refused(a.Alpha, "Twilio"));
        Assert.Equal(201, (int)(await a.Call(a.Run(a.Alpha), "api:Twilio"))!["status"]!);
    }

    [Fact]
    public async Task Alias_OfAMailboxThatNeedsItsKind_LeavesThePlainNameToTheApi_AndIsSaidWithItsKind()
    {
        await using var a = await AliasRig.Make();
        var mail = a.Mailbox("Twilio mail");
        a.Alias("Twilio", "email", mail, kindOnly: true);
        Assert.Equal(new ScriptName("api:Twilio 2", "Twilio", "Twilio 2"), a.R.Svc.ScriptNameFor(a.R.Alpha, "twilio"));
        Assert.Equal(new ScriptName("email:Twilio mail", "email:Twilio", "Twilio mail"), a.R.Svc.ScriptNameFor(a.R.Alpha, "EMAIL: twilio"));

        var run = a.Run(a.Alpha);
        foreach (var name in new[] { "Twilio", "api:Twilio" }) Assert.Equal(201, (int)(await a.Call(run, name))!["status"]!);
        Assert.Contains("Twilio mail", (await Assert.ThrowsAsync<ScriptRefusal>(() => a.Call(run, "email:Twilio", "list"))).Message);   // it has no Connection
        Assert.Equal("[yawble] Twilio → Twilio 2\n[yawble] email:Twilio → Twilio mail\n", a.Log(run));

        var rows = (JsonArray)(await a.R.Rpc("integrations.aliases", new JsonObject { ["teamId"] = a.R.Alpha }))!;
        Assert.Equal(["api Twilio ", "email Twilio true"], rows.Select(x => $"{x!["kind"]} {x["alias"]} {x["kindOnly"]?.ToJsonString()}"));

        // Without the kind the window takes the API's row away, and then nothing: the mailbox's is named with its kind.
        async Task Remove(string name)
        {
            using (Actor.Use(Actor.Window)) await a.R.Rpc("integrations.aliasRemove", new JsonObject { ["name"] = name, ["teamId"] = a.R.Alpha });
        }
        await Remove("Twilio");
        await Remove("Twilio");
        Assert.Equal(new ScriptName("Twilio"), a.R.Svc.ScriptNameFor(a.R.Alpha, "Twilio"));   // it does not become the mailbox's
        Assert.Equal("email:Twilio mail", a.R.Svc.ScriptNameFor(a.R.Alpha, "email:Twilio").Name);

        a.Sql($"DELETE FROM email_integrations WHERE id = {mail};");
        Assert.Equal("'email:Twilio' was removed", await a.Refused(a.Alpha, "email:Twilio"));
        Assert.DoesNotContain("was removed", await a.Refused(a.Alpha, "Twilio"));
        await Remove("email:Twilio");
        Assert.Equal(0, a.Id("SELECT count(*) FROM integration_aliases"));
    }

    [Fact]
    public async Task Alias_IsKnownToTheEditorsChecks_ForItsTeamOnly()
    {
        await using var a = await AliasRig.Make();
        a.Alias("Old texting", "api", a.Twilio2);
        Assert.True(a.Has("alpha", "Old texting"));
        Assert.True(a.Has("Alpha", "api:old texting"));
        Assert.False(a.Has("Alpha", "email:Old texting"));
        Assert.False(a.Has("Beta", "Old texting"));
        Assert.False(a.Has("No such team", "Old texting"));
        Assert.True(a.Has("No such team", "Twilio"));
        Assert.False(a.Has("Alpha", "Fax"));
    }

    [Fact]
    public async Task AliasRemove_DeletesTheRowAScriptReads_AtTheWindowOnly_AndIsSafeToRepeat()
    {
        await using var a = await AliasRig.Make();
        a.Alias("Twilio", "email", a.Mailbox("Twilio mail"));
        a.Sql($"INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, created_at) VALUES ({a.R.Beta}, 'Twilio', 'api', {a.Twilio2}, 0, '{At}');");
        async Task<string?> Remove(Actor? actor, string name, long? team)
        {
            var p = new JsonObject { ["name"] = name };
            if (team is { } t) p["teamId"] = t;
            using (actor is null ? null : Actor.Use(actor)) return (await a.R.Rpc("integrations.aliasRemove", p))?.ToJsonString();
        }
        async Task<string> Code(Actor? actor, string name, long? team) => (await Assert.ThrowsAsync<RpcException>(() => Remove(actor, name, team))).Code;
        long Rows(string where = "1") => a.Id($"SELECT count(*) FROM integration_aliases WHERE {where};");

        foreach (var actor in new Actor?[] { null, Actor.CloudViewer("ann"), Actor.ExternalClient("cli"), new Actor(Actor.Concierge, "ann") })
            Assert.Equal("forbidden", await Code(actor, "Twilio", a.R.Alpha));
        Assert.Equal("bad_params", await Code(Actor.Window, "Twilio", null));
        Assert.Equal("bad_params", await Code(Actor.Window, "api: ", a.R.Alpha));
        Assert.Equal(3, Rows());

        // Without a kind: the mailbox's, which is the one the script reads. With one: that one.
        Assert.Equal("""{"ok":true}""", await Remove(Actor.Window, "twilio", a.R.Alpha));
        Assert.Equal(0, Rows($"team_id = {a.R.Alpha} AND kind = 'email'"));
        Assert.Equal("api:Twilio 2", a.R.Svc.ScriptNameFor(a.R.Alpha, "Twilio").Name);
        Assert.Equal("""{"ok":true}""", await Remove(Actor.Window, "email:Twilio", a.R.Alpha));
        Assert.Equal(2, Rows());
        Assert.Equal("""{"ok":true}""", await Remove(Actor.Window, "api:Twilio", a.R.Alpha));
        Assert.Equal("""{"ok":true}""", await Remove(Actor.Window, "Twilio", a.R.Alpha));
        Assert.Equal(1, Rows($"team_id = {a.R.Beta}"));
        Assert.Equal(1, Rows());
        // The name is read as any other again.
        Assert.Equal("refused: Twilio has no action 'ListMessage'", await a.Refused(a.Alpha, "Twilio"));
    }

    [Fact]
    public async Task Aliases_ListsEveryTeamsOrOnes_WithTheEntrysPresentName_AndNoneForARemovedOne()
    {
        await using var a = await AliasRig.Make(alias: false);
        async Task<JsonArray> List(JsonObject? p = null) => (JsonArray)(await a.R.Rpc("integrations.aliases", p))!;
        async Task<string[]> Rows(JsonObject? p = null) =>
            [.. (await List(p)).Select(x => $"{x!["team"]} {x["kind"]}:{x["alias"]} > {(x.AsObject().ContainsKey("name") ? x["name"] : "none")} {x["removed"]}")];
        Assert.Equal("[]", (await List()).ToJsonString());

        // Written out of order: Beta's before Alpha's, the API's before the mailbox's.
        a.Sql($"INSERT INTO integration_aliases (team_id, alias, kind, target_id, removed, created_at) VALUES ({a.R.Beta}, 'Texts', 'api', {a.Twilio2}, 0, '{At}');");
        a.Alias("Twilio", "email", a.Mailbox("Twilio mail"));
        a.Alias("Twilio", "api", a.Twilio2);
        a.Alias("fax", "api", a.Other);
        string[] alpha = ["Alpha api:fax > Twilio false", "Alpha api:Twilio > Twilio 2 false", "Alpha email:Twilio > Twilio mail false"];
        string[] every = [.. alpha, "Beta api:Texts > Twilio 2 false"];
        Assert.Equal(every, await Rows());
        Assert.Equal(alpha, await Rows(new JsonObject { ["teamId"] = a.R.Alpha }));
        Assert.Equal("[]", (await List(new JsonObject { ["teamId"] = 987654 })).ToJsonString());

        // Renamed again by hand: its present name. Removed: no name, though another entry has the alias as its name.
        a.Sql($"UPDATE apis SET name = 'Texting' WHERE id = {a.Twilio2};");
        await a.R.Rpc("integrations.emailRemove", new JsonObject { ["name"] = "Twilio mail" });
        Assert.Equal(["Alpha api:fax > Twilio false", "Alpha api:Twilio > Texting false", "Alpha email:Twilio > none true", "Beta api:Texts > Texting false"], await Rows());

        // As a screen gets it: the team by its uid.
        var answer = await List();
        Yawble.Core.Ui.Routes.Wire.Of("integrations.aliases", await Yawble.Core.Ui.Routes.Wire.ReadAsync(a.R.Engine, Ct), answer);
        var uid = (await a.R.Engine.TeamKeysAsync(Ct)).Single(k => k.Name == "Alpha").Uid;
        Assert.Equal($$"""{"teamId":"{{uid}}","team":"Alpha","kind":"api","alias":"Twilio","name":"Texting","removed":false}""", answer[1]!.ToJsonString());
        Assert.Equal($$"""{"teamId":"{{uid}}","team":"Alpha","kind":"email","alias":"Twilio","removed":true}""", answer[2]!.ToJsonString());
        TestContext.Current.TestOutputHelper?.WriteLine(answer.ToJsonString());

        // The window takes back exactly the row it shows, by its kind and alias.
        async Task Remove(string name)
        {
            using (Actor.Use(Actor.Window)) await a.R.Rpc("integrations.aliasRemove", new JsonObject { ["name"] = name, ["teamId"] = a.R.Alpha });
        }
        await Remove("api:Twilio");
        Assert.Equal(["Alpha api:fax > Twilio false", "Alpha email:Twilio > none true", "Beta api:Texts > Texting false"], await Rows());
        a.Alias("Twilio", "api", a.Twilio2);
        await Remove("email:Twilio");
        Assert.Equal(["Alpha api:fax > Twilio false", "Alpha api:Twilio > Texting false", "Beta api:Texts > Texting false"], await Rows());
    }

    [Fact]
    public async Task Aliases_LeavesOutOneThatIsTheEntrysPresentName_UntilItIsRenamed_AndAlwaysListsARemovedOne()
    {
        await using var a = await AliasRig.Make(alias: false);
        var mail = a.Mailbox("Twilio mail");
        a.Alias("twilio 2", "api", a.Twilio2);   // the same name but for the case
        a.Alias("Twilio mail", "email", mail, kindOnly: true);
        async Task<string[]> Rows() => [.. ((JsonArray)(await a.R.Rpc("integrations.aliases", new JsonObject()))!).Select(x => $"{x!["kind"]}:{x["alias"]} > {x["name"] ?? "none"}")];
        Assert.Empty(await Rows());
        Assert.Equal(2, a.Id("SELECT count(*) FROM integration_aliases"));   // the scripts still need the rows
        Assert.Equal("api:Twilio 2", a.R.Svc.ScriptNameFor(a.R.Alpha, "Twilio 2").Name);

        a.Sql($"UPDATE apis SET name = 'Texting' WHERE id = {a.Twilio2}; UPDATE email_integrations SET name = 'Post' WHERE id = {mail};");
        Assert.Equal(["api:twilio 2 > Texting", "email:Twilio mail > Post"], await Rows());

        // removed: listed, also when another entry has the name now
        a.Sql($"DELETE FROM apis WHERE id = {a.Twilio2}; UPDATE apis SET name = 'Twilio 2' WHERE id = {a.Other}; DELETE FROM email_integrations;");
        Assert.Equal(["api:twilio 2 > none", "email:Twilio mail > none"], await Rows());
    }

    [Fact]
    public async Task Alias_AWatchRunsItsCli_WhateverIsCalledTheSame_AndSaysARemovedEntryWasRemoved()
    {
        await using var a = await AliasRig.Make();
        a.Sql($"""
            INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'Twilio', 1, '{At}', '{At}');
            INSERT INTO watches (team_id, name, integration, args, key_field, event_name, interval_sec, created_at, updated_at)
            VALUES ({a.R.Alpha}, 'texts', 'Twilio', '["list"]', 'id', 'text.new', 60, '{At}', '{At}');
            """);
        async Task<string?> Look()
        {
            Assert.Equal(0, await a.R.Svc.LookAsync(Assert.Single(a.R.Svc.Watches(a.R.Alpha)), Ct));
            return Assert.Single(a.R.Svc.Watches(a.R.Alpha)).LastReason;
        }
        // The CLI of that name is what the watch looks at (no rule allows its command here), though scripts read the name as the API.
        Assert.Equal("the rules no longer allow its command without asking", await Look());
        a.Sql("DELETE FROM integrations WHERE name = 'Twilio';");
        Assert.Equal("Twilio is no longer enabled for the team", await Look());
        a.Sql($"DELETE FROM apis WHERE id = {a.Twilio2};");
        Assert.Equal("'Twilio' was removed", await Look());
    }
}
