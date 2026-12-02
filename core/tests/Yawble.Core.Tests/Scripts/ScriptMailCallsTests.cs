using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Email;
using Yawble.Core.Integrations;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Email;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// A script's integration calls on a mailbox: through the real script calls and the real integration service, against
/// the fake mail server on this computer (no real server, no OS credential store, placeholder credentials only).
/// </summary>
public sealed class ScriptMailCallsTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Me = "pat@example.test";
    private const string Password = "test-password";
    private static readonly DateTimeOffset T0 = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    private readonly TempDb _db = new();
    private readonly FakeMailServer _mail = new(Me, Password);
    private readonly FakeWaits _waits = new();
    private BusEngine _engine = null!;
    private IntegrationService _svc = null!;
    private ScriptStore _store = null!;
    private ScriptCalls _calls = null!;
    private ScriptUse _alpha = null!, _beta = null!;
    private FakeMessage _a = null!, _b = null!;

    public async ValueTask InitializeAsync()
    {
        _mail.Imap.WithMailbox();
        _mail.Imap.Folder("INBOX").UidValidity = 31;
        _a = Put(10, "Quote request");
        _b = Put(20, "Follow up");

        _engine = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        var conns = new ConnectionService(new MemoryCredentialStore(), _db.ConnectionString);
        _svc = new IntegrationService(_db.ConnectionString, _engine, connections: conns, mail: _mail.Factory());
        _engine.Integrations = _svc;
        var alpha = await _engine.CreateTeamAsync("Alpha", ct: Ct);
        var beta = await _engine.CreateTeamAsync("Beta", ct: Ct);

        var conn = (await _svc.DispatchAsync("integrations.connectionSave", new JsonObject
        {
            ["kind"] = "email", ["address"] = Me, ["imapHost"] = "127.0.0.1", ["imapPort"] = _mail.Imap.Port,
            ["smtpHost"] = "127.0.0.1", ["smtpPort"] = _mail.Smtp.Port, ["password"] = Password,
        }, Ct))!;
        await _svc.DispatchAsync("integrations.emailSave", new JsonObject { ["name"] = "Sales inbox", ["connectionId"] = conn["id"]!.GetValue<long>() }, Ct);
        await _svc.DispatchAsync("integrations.emailEnable", new JsonObject { ["name"] = "Sales inbox", ["teamId"] = alpha }, Ct);

        _store = new ScriptStore(_db.ConnectionString);

        Yawble.Core.Tests.Scripts.ScriptTestKit.OffsetUseIds(_db);
        _alpha = ScriptTestKit.Enabled(_store, alpha, "reader", "Mail reader", "", ScriptTestKit.Member(_db, alpha, "Reader"));
        _beta = ScriptTestKit.Enabled(_store, beta, "reader", "Mail reader", "", ScriptTestKit.Member(_db, beta, "Reader"));
        _calls = new ScriptCalls(new NoBus(), _store, new NoApi(), _ => null, () => false, _ => [], mailboxes: new IntegrationTeamMailboxes(_svc));
    }

    public async ValueTask DisposeAsync()
    {
        await _svc.DisposeAsync();
        await _engine.DisposeAsync();
        await _mail.DisposeAsync();
        _db.Dispose();
    }

    private FakeMessage Put(int minutes, string subject)
    {
        var m = new FakeMessage(FakeImapMailbox.Plain("Lee Client <lee@example.test>", Me, subject, $"Body of {subject}."), T0.AddMinutes(minutes));
        _mail.Imap.Folder("INBOX").Put(m);
        return m;
    }

    private ScriptRunContext Run(ScriptUse script, bool test = false)
    {
        var id = _store.StartRun(script.Id, test ? "test" : "trigger:4", null, "c", test, false);
        return new ScriptRunContext(id, _store.Use(script.Id)!, null, [], test, null, null);
    }

    private Task<JsonNode?> Call(ScriptRunContext run, string name, string operation, JsonObject? args = null) =>
        _calls.CallAsync(run, "integration.call", new JsonObject { ["name"] = name, ["operation"] = operation, ["args"] = args ?? [] }, _waits, Ct);

    private async Task<string> Refused(ScriptRunContext run, string name, string operation, JsonObject? args = null) =>
        (await Assert.ThrowsAsync<ScriptRefusal>(() => Call(run, name, operation, args))).Message;

    private List<(string Integration, string Member, string Args, string? Via)> Logged()
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT integration, member, args, via FROM integration_calls WHERE integration LIKE 'email:%' ORDER BY id;";
        using var rd = cmd.ExecuteReader();
        var list = new List<(string, string, string, string?)>();
        while (rd.Read()) list.Add((rd.GetString(0), rd.GetString(1), rd.GetString(2), rd.IsDBNull(3) ? null : rd.GetString(3)));
        return list;
    }

    [Fact]
    public async Task AListIsMadeAsTheScriptsMember_AndGivesTheMessagesAsPlainJson()
    {
        var run = Run(_alpha);
        var list = await Call(run, "sales INBOX", "list", new JsonObject { ["folder"] = "INBOX", ["since"] = "2026-11-20T09:00:00Z", ["max"] = 200 });

        Assert.False(list!["cursorReset"]!.GetValue<bool>());
        var messages = list["messages"]!.AsArray();
        Assert.Equal(["Quote request", "Follow up"], messages.Select(m => (string?)m!["subject"]));
        var first = messages[0]!.AsObject();
        Assert.Equal(["id", "threadId", "messageId", "folder", "from", "to", "cc", "subject", "receivedAt", "snippet", "hasAttachments", "unread"], first.Select(p => p.Key));
        Assert.Equal(("lee@example.test", "Lee Client", "2026-11-20T09:10:00Z", "INBOX", true),
            ((string?)first["from"]!["address"], (string?)first["from"]!["name"], (string?)first["receivedAt"], (string?)first["folder"], (bool)first["unread"]!));
        Assert.EndsWith("31:1", (string?)first["id"]);

        // the poll: after the last id nothing is new, then one more arrives
        var after = (string)messages[^1]!["id"]!;
        Assert.Empty((await Call(run, "Sales inbox", "list", new JsonObject { ["folder"] = "INBOX", ["after"] = after, ["since"] = null }))!["messages"]!.AsArray());
        Put(30, "Third");
        Assert.Equal(["Third"], (await Call(run, "email:Sales inbox", "list", new JsonObject { ["folder"] = "INBOX", ["after"] = after }))!["messages"]!.AsArray().Select(m => (string?)m!["subject"]));

        var logged = Logged();
        Assert.All(logged, l => Assert.Equal(("email:Sales inbox", "Alpha/Reader", "script"), (l.Integration, l.Member, l.Via)));
        Assert.Contains("\"list\"", logged[0].Args);
        Assert.Contains($"script run {run.RunId}", logged[0].Args);
        Assert.DoesNotContain(Password, string.Join('\n', logged.Select(l => l.Args)));

        // a later run's list in the same hour is the same row, which names the first and the last run
        var later = Run(_alpha);
        await Call(later, "Sales inbox", "list", new JsonObject { ["folder"] = "INBOX", ["after"] = after });
        Assert.Contains($"script runs {run.RunId} to {later.RunId}", Assert.Single(Logged()).Args);
    }

    [Fact]
    public async Task GetSearchThreadMarkReadAndMoveGiveTheirOwnJson()
    {
        var run = Run(_alpha);
        var found = (await Call(run, "Sales inbox", "search", new JsonObject { ["folder"] = "INBOX", ["query"] = "quote" }))!.AsArray();
        Assert.Equal("Quote request", (string?)Assert.Single(found)!["subject"]);
        var id = (string)found[0]!["id"]!;
        Assert.Equal("Body of Quote request.", (string?)(await Call(run, "Sales inbox", "get", new JsonObject { ["id"] = id }))!["body"]);
        Assert.Equal("Quote request", (string?)(await Call(run, "Sales inbox", "thread", new JsonObject { ["threadId"] = (string)found[0]!["threadId"]! }))!.AsArray()[0]!["subject"]);
        Assert.False((bool)(await Call(run, "Sales inbox", "markRead", new JsonObject { ["id"] = id }))!["unread"]!);
        Assert.True(_a.Seen);
        Assert.Equal("Archive", (string?)(await Call(run, "Sales inbox", "move", new JsonObject { ["id"] = id, ["folder"] = "Archive" }))!["folder"]);
        Assert.Contains(_mail.Imap.Folder("Archive").Entries(), e => ReferenceEquals(e.Message, _a));
    }

    [Fact]
    public async Task AMailboxNotTurnedOnForTheTeamIsRefused_AndNothingIsOpened()
    {
        Assert.Equal("refused: Sales inbox is not turned on for Beta", await Refused(Run(_beta), "Sales inbox", "list", new JsonObject { ["folder"] = "INBOX" }));
        Assert.Equal("refused: Sales inbox is not turned on for Beta", await Refused(Run(_beta, test: true), "Sales inbox", "markRead", new JsonObject { ["id"] = "31:1" }));
        Assert.Equal("refused: no Email integration named 'email:Nope'", await Refused(Run(_alpha), "email:Nope", "list", new JsonObject { ["folder"] = "INBOX" }));
        Assert.Empty(Logged());
        Assert.Equal(0, _mail.Imap.Connections);

        // offered to every team, Beta reads it
        await _svc.DispatchAsync("integrations.emailEnable", new JsonObject { ["name"] = "Sales inbox", ["all"] = true }, Ct);
        Assert.Equal(2, (await Call(Run(_beta), "Sales inbox", "list", new JsonObject { ["folder"] = "INBOX" }))!["messages"]!.AsArray().Count);
    }

    [Fact]
    public async Task ATestRunReadsForReal_AndDoesNotMakeAChangingCall()
    {
        var run = Run(_alpha, test: true);
        var list = await Call(run, "Sales inbox", "list", new JsonObject { ["folder"] = "INBOX" });
        var id = (string)list!["messages"]![1]!["id"]!;

        Assert.Null(await Call(run, "Sales inbox", "markRead", new JsonObject { ["id"] = id }));
        Assert.Null(await Call(run, "Sales inbox", "move", new JsonObject { ["id"] = id, ["folder"] = "Archive" }));
        Assert.False(_b.Seen);
        Assert.DoesNotContain(_mail.Imap.Lines(), l => l.Contains("STORE", StringComparison.Ordinal) || l.Contains("MOVE", StringComparison.Ordinal));
        Assert.Equal($"[test run] would call Sales inbox markRead {{\"id\":\"{id}\"}}\n[test run] would call Sales inbox move {{\"id\":\"{id}\",\"folder\":\"Archive\"}}\n", _store.Run(run.RunId)!.Log);
        Assert.Single(Logged()); // the list alone
    }

    [Fact]
    public async Task AnOperationAMailboxLacks_ABadArgument_AndAMailFailureAreTheCallsError()
    {
        var run = Run(_alpha);
        Assert.Equal("refused: Sales inbox has no operation 'reply' (a mailbox has list, get, search, thread, markRead, move, send)", await Refused(run, "Sales inbox", "reply"));
        Assert.Equal("Sales inbox list: 'folder' is required", await Refused(run, "Sales inbox", "list"));
        Assert.Equal("Sales inbox list: no argument 'foldr' (it takes folder, since, unreadOnly, max, after)", await Refused(run, "Sales inbox", "list", new JsonObject { ["foldr"] = "INBOX" }));
        Assert.Equal("Sales inbox list: 'max' is not a whole number", await Refused(run, "Sales inbox", "list", new JsonObject { ["folder"] = "INBOX", ["max"] = 2.5 }));
        Assert.Equal("Sales inbox list: 'unreadOnly' is not true or false", await Refused(run, "Sales inbox", "list", new JsonObject { ["folder"] = "INBOX", ["unreadOnly"] = "yes" }));
        Assert.Equal("Sales inbox list: since 'last tuesday' is not a date-time", await Refused(run, "Sales inbox", "list", new JsonObject { ["folder"] = "INBOX", ["since"] = "last tuesday" }));
        Assert.Equal("Sales inbox list: 'folder' is empty", await Refused(run, "Sales inbox", "list", new JsonObject { ["folder"] = " " }));
        Assert.Equal(0, _mail.Imap.Connections);

        Assert.Equal("Sales inbox list: the mailbox has no folder named 'Nowhere'", await Refused(run, "Sales inbox", "list", new JsonObject { ["folder"] = "Nowhere" }));
        Assert.Contains("is not a message id", await Refused(run, "Sales inbox", "list", new JsonObject { ["folder"] = "INBOX", ["after"] = "yesterday" }));
    }

    [Fact]
    public async Task ANameNoMailboxHas_OrWrittenAsAnApi_GoesToTheWebApis()
    {
        Assert.Equal("api: Texting", await Refused(Run(_alpha), "Texting", "send"));
        Assert.Equal("api: api:Sales inbox", await Refused(Run(_alpha), "api:Sales inbox", "list"));
    }

    [Fact]
    public async Task TheSaveCheckKnowsAMailboxsNameAsWellAsAnApis()
    {
        ScriptTestKit.Execute(_db, "INSERT INTO apis (name, base_url, created_at, updated_at) VALUES ('Texting', 'https://api.example.test', '2026-11-28T00:00:00Z', '2026-11-28T00:00:00Z');");
        bool Has(string name) => ScriptChecks.IntegrationExists(_db.ConnectionString, name);
        Assert.True(Has("Sales inbox"));
        Assert.True(Has("sales INBOX"));
        Assert.True(Has("email:Sales inbox"));
        Assert.True(Has("Texting"));
        Assert.True(Has("api:texting"));
        Assert.False(Has("api:Sales inbox"));
        Assert.False(Has("email:Texting"));
        Assert.False(Has("Nope"));
        Assert.False(Has(" "));
        // The names a script.json form offers: every web API and every mailbox, with its kind.
        var names = ScriptChecks.IntegrationNames(_db.ConnectionString);
        Assert.Contains(("Sales inbox", "email"), names);
        Assert.Contains(("Texting", "api"), names);
        Assert.All(names, n => Assert.True(Has(n.Name)));

        var folder = Directory.CreateDirectory(Path.Combine(_db.Dir, "script")).FullName;
        File.WriteAllText(Path.Combine(folder, "script.json"), """{ "name": "Mail reader", "main": "main.js", "integrations": ["Sales inbox", "Texting", "Fax"] }""");
        File.WriteAllText(Path.Combine(folder, "main.js"), "import { integration } from 'yawble';\nawait integration('Sales inbox').call('list', { folder: 'INBOX' });\n");
        Assert.Equal(["Alpha has no integration 'Fax'"], ScriptChecks.Check(folder, "Alpha", Has).Select(p => p.Message));
        await Task.CompletedTask;
    }

    // ------------------------------------------------------------------ fakes

    /// <summary>The web APIs' side: every call is refused, naming what it was asked for.</summary>
    private sealed class NoApi : Yawble.Core.Scripts.IScriptApi
    {
        public Task<ScriptApiResult> CallAsync(ScriptCaller caller, string integration, string action, JsonObject args, CancellationToken ct) =>
            throw new ScriptApiRefusedException("api: " + integration);
    }

    private sealed class NoBus : IScriptTellBus
    {
        public Task<IReadOnlyList<ScriptTellTeam>> TargetsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ScriptTellDelivery> TellAsync(string team, string member, string text, JsonObject extra, CancellationToken ct) => throw new NotSupportedException();
        public Task<ScriptTellOutcome?> OutcomeAsync(long deliverable, string member, CancellationToken ct) => throw new NotSupportedException();
    }
}
