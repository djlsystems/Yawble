using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Email;
using Yawble.Core.Tests.Scripts;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// A mailbox's send, through the real script calls and the real integration service, against the fake SMTP server (MAIL, RCPT,
/// DATA; no real server, placeholder credentials only): the send policy and its RPCs, every bypass input, the caps at exactly
/// their limit, attachments by real path, ask first through the approvals, the audit row and the run's output, and a Test run.
/// </summary>
public sealed class EmailSendTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Me = "pat@example.test";
    private const string Password = "test-password";
    private const string Body = "The quarterly numbers are attached; keep them private.";

    private readonly TempDb _db = new();
    private readonly FakeMailServer _mail = new(Me, Password);
    private readonly FakeWaits _waits = new();
    private readonly Yawble.Core.Tests.Gateway.FakeClock _clock = new(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
    private readonly string _top = Directory.CreateTempSubdirectory("yawble-send-").FullName;
    private BusEngine _engine = null!;
    private IntegrationService _svc = null!;
    private ScriptStore _store = null!;
    private ScriptCalls _calls = null!;
    private ScriptUse _alpha = null!;
    private long _alphaId;

    private string Docs => Path.Combine(_top, "docs");
    private string Granted => Path.Combine(_top, "granted");
    private string Outside => Path.Combine(_top, "outside");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Docs);
        Directory.CreateDirectory(Granted);
        Directory.CreateDirectory(Outside);
        _engine = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        var conns = new ConnectionService(new MemoryCredentialStore(), _db.ConnectionString);
        _svc = new IntegrationService(_db.ConnectionString, _engine, clock: _clock, connections: conns, mail: _mail.Factory());
        _engine.Integrations = _svc;
        _alphaId = await _engine.CreateTeamAsync("Alpha", ct: Ct);
        var conn = (await _svc.DispatchAsync("integrations.connectionSave", new JsonObject
        {
            ["kind"] = "email", ["address"] = Me, ["imapHost"] = "127.0.0.1", ["imapPort"] = _mail.Imap.Port,
            ["smtpHost"] = "127.0.0.1", ["smtpPort"] = _mail.Smtp.Port, ["password"] = Password,
        }, Ct))!;
        await _svc.DispatchAsync("integrations.emailSave", new JsonObject { ["name"] = "Sales inbox", ["connectionId"] = conn["id"]!.GetValue<long>() }, Ct);
        await _svc.DispatchAsync("integrations.emailEnable", new JsonObject { ["name"] = "Sales inbox", ["teamId"] = _alphaId }, Ct);

        _store = new ScriptStore(_db.ConnectionString);
        ScriptTestKit.OffsetUseIds(_db);
        _alpha = ScriptTestKit.Enabled(_store, _alphaId, "mailer", "Release mailer", "", ScriptTestKit.Member(_db, _alphaId, "Mailer"));
        _calls = new ScriptCalls(new NoBus(), _store, null, _ => null, () => false, _ => [Docs, Granted], clock: _clock, mailboxes: new IntegrationTeamMailboxes(_svc));
    }

    public async ValueTask DisposeAsync()
    {
        await _svc.DisposeAsync();
        await _engine.DisposeAsync();
        await _mail.DisposeAsync();
        _db.Dispose();
        try { Directory.Delete(_top, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ helpers

    private ScriptRunContext Run(bool test = false)
    {
        var id = _store.StartRun(_alpha.Id, test ? "test" : "trigger:4", null, "c", test, false);
        return new ScriptRunContext(id, _store.Use(_alpha.Id)!, null, [], test, null, null);
    }

    private static JsonObject Mail(JsonNode? to, JsonNode? cc = null, string subject = "Release 4.2", JsonNode? attach = null)
    {
        var o = new JsonObject { ["to"] = to, ["subject"] = subject, ["text"] = Body };
        if (cc is not null) o["cc"] = cc;
        if (attach is not null) o["attach"] = attach;
        return o;
    }

    private Task<JsonNode?> Send(ScriptRunContext run, JsonObject args) =>
        _calls.CallAsync(run, "integration.call", new JsonObject { ["name"] = "Sales inbox", ["operation"] = "send", ["args"] = args }, _waits, Ct);

    private async Task<string> Refused(ScriptRunContext run, JsonObject args) =>
        (await Assert.ThrowsAsync<ScriptRefusal>(() => Send(run, args))).Message;

    private async Task<JsonObject> Policy(JsonObject? set = null)
    {
        var p = set ?? [];
        p["name"] = "Sales inbox";
        p["teamId"] = _alphaId;
        return (JsonObject)(await _svc.DispatchAsync(set is null ? "integrations.emailPolicy" : "integrations.emailPolicySet", p, Ct))!;
    }

    private Task<JsonObject> Allow(params string[] rules) => Policy(new JsonObject { ["recipients"] = new JsonArray(rules.Select(r => (JsonNode)r).ToArray()) });

    private long Count(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    private List<(string Args, string Decision, long? Exit, string Member, string? Via)> Rows()
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT args, decision, exit_code, member, via FROM integration_calls WHERE integration = 'email:Sales inbox' ORDER BY id;";
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, long?, string, string?)>();
        while (r.Read()) list.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return list;
    }

    private string File(string folder, string name, int bytes)
    {
        var p = Path.Combine(folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllBytes(p, Enumerable.Range(0, bytes).Select(i => (byte)('a' + i % 26)).ToArray());
        return p;
    }

    // ------------------------------------------------------------------ the policy RPCs

    [Fact]
    public async Task ThePolicyRpc_GivesTheDefaults_SetsWhatIsGiven_AndRefusesABadValueNamingIt()
    {
        var p = await Policy();
        Assert.Equal("""{"name":"Sales inbox","teamId":TEAM,"team":"Alpha","mode":"send","recipients":[],"dailyCap":100,"runCap":20,"maxAttachmentBytes":20971520,"sentLast24h":0}""".Replace("TEAM", _alphaId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            p.ToJsonString());

        p = await Policy(new JsonObject { ["mode"] = "ask", ["recipients"] = new JsonArray(" Releases@DJLSystems.com ", "@Partner.Example", "releases@djlsystems.com", ""), ["dailyCap"] = 5 });
        Assert.Equal(("ask", 5, 20), ((string)p["mode"]!, (int)p["dailyCap"]!, (int)p["runCap"]!));
        Assert.Equal(["releases@djlsystems.com", "@partner.example"], p["recipients"]!.AsArray().Select(r => (string?)r));
        // what is not given stays
        p = await Policy(new JsonObject { ["runCap"] = 2 });
        Assert.Equal(("ask", 5, 2, 2), ((string)p["mode"]!, (int)p["dailyCap"]!, (int)p["runCap"]!, p["recipients"]!.AsArray().Count));
        Assert.Equal(p.ToJsonString(), (await Policy()).ToJsonString());

        async Task<string> Bad(JsonObject set) => (await Assert.ThrowsAsync<RpcException>(() => Policy(set))).Message;
        Assert.Equal("mode is send or ask, not 'sometimes'", await Bad(new JsonObject { ["mode"] = "sometimes" }));
        Assert.Equal("'x <x@y.com>' is not an address (name@example.com) or a domain (@example.com): give the bare address, without a name",
            await Bad(new JsonObject { ["recipients"] = new JsonArray("x <x@y.com>") }));
        Assert.Equal("'@djlsystems.com, @evil.com' is not an address (name@example.com) or a domain (@example.com): the domain 'djlsystems.com, @evil.com' is not a domain name",
            await Bad(new JsonObject { ["recipients"] = new JsonArray("@djlsystems.com, @evil.com") }));
        Assert.Equal("recipients is a list of addresses (name@example.com) and domains (@example.com)", await Bad(new JsonObject { ["recipients"] = "a@b.com" }));
        Assert.Equal("dailyCap is a whole number from 1 to 1000", await Bad(new JsonObject { ["dailyCap"] = 0 }));
        Assert.Equal("dailyCap is a whole number from 1 to 1000", await Bad(new JsonObject { ["dailyCap"] = 1001 }));
        Assert.Equal("runCap is a whole number from 1 to 100", await Bad(new JsonObject { ["runCap"] = 2.5 }));
        Assert.Equal("maxAttachmentBytes is a whole number from 0 to 26214400", await Bad(new JsonObject { ["maxAttachmentBytes"] = -1 }));
        Assert.Equal("a mailbox allows at most 400 recipients and domains per team",
            await Bad(new JsonObject { ["recipients"] = new JsonArray(Enumerable.Range(0, 401).Select(i => (JsonNode)$"a{i}@x.com").ToArray()) }));
        // a refused set wrote nothing
        Assert.Equal(p.ToJsonString(), (await Policy()).ToJsonString());

        Assert.Equal("no Email integration named 'Nope'", (await Assert.ThrowsAsync<RpcException>(() =>
            _svc.DispatchAsync("integrations.emailPolicy", new JsonObject { ["name"] = "Nope", ["teamId"] = _alphaId }, Ct))).Message);
        Assert.Equal("no team 999", (await Assert.ThrowsAsync<RpcException>(() =>
            _svc.DispatchAsync("integrations.emailPolicySet", new JsonObject { ["name"] = "Sales inbox", ["teamId"] = 999, ["mode"] = "send" }, Ct))).Message);
        Assert.Equal("which team (teamId)?", (await Assert.ThrowsAsync<RpcException>(() =>
            _svc.DispatchAsync("integrations.emailPolicy", new JsonObject { ["name"] = "Sales inbox" }, Ct))).Message);
    }

    // ------------------------------------------------------------------ a send

    [Fact]
    public async Task WithNoAllowedRecipients_NothingCanBeSent()
    {
        Assert.Equal("refused: Sales inbox has no allowed recipients for Alpha; set them in Integrations (Sales inbox, Send); nothing was sent",
            await Refused(Run(), Mail("releases@djlsystems.com")));
        await Allow();
        Assert.StartsWith("refused: Sales inbox has no allowed recipients", await Refused(Run(), Mail("releases@djlsystems.com")));
        Assert.Equal(0, _mail.Smtp.Connections);
    }

    [Fact]
    public async Task ASendGoesOverSmtp_AndIsAuditedWithItsRecipientsAndSubject_NeverItsBody()
    {
        await Allow("releases@djlsystems.com", "@partner.example");
        var run = Run();
        var result = await Send(run, Mail("Releases@DJLSYSTEMS.com", new JsonArray("Ann@Partner.example"), "Release 4.2"));

        Assert.True((bool)result!["sent"]!);
        Assert.Equal(["releases@djlsystems.com"], result["to"]!.AsArray().Select(a => (string?)a));
        Assert.Equal(["ann@partner.example"], result["cc"]!.AsArray().Select(a => (string?)a));
        var sent = Assert.Single(_mail.Smtp.Sent);
        Assert.Equal(Me, sent.From);
        Assert.Equal(["releases@djlsystems.com", "ann@partner.example"], sent.Recipients);
        var message = sent.Parse();
        Assert.Equal("Release 4.2", message.Subject);
        Assert.Equal(Body, message.TextBody?.TrimEnd());
        Assert.Equal([Me], message.From.Mailboxes.Select(m => m.Address));
        Assert.Equal((string?)result["messageId"], message.MessageId);

        // the audit row: team, the script's member, the script, the recipients and the subject; never the body or the password
        var row = Assert.Single(Rows());
        Assert.Equal(("allow", 0L, "Alpha/Mailer", "script"), (row.Decision, row.Exit!.Value, row.Member, row.Via));
        Assert.Contains("\"send\"", row.Args);
        Assert.Contains($"script run {run.RunId}", row.Args);
        Assert.Contains("script Release mailer", row.Args);
        Assert.Contains("to releases@djlsystems.com, ann@partner.example", row.Args);
        Assert.Contains("subject: Release 4.2", row.Args);
        Assert.Contains("\"sent\"", row.Args);
        Assert.DoesNotContain("quarterly", row.Args);
        Assert.DoesNotContain(Password, row.Args);
        // the run's output
        Assert.Equal("[yawble] sent mail through Sales inbox to releases@djlsystems.com, ann@partner.example: Release 4.2\n", _store.Run(run.RunId)!.Log);
        Assert.Equal(1, (int)(await Policy())["sentLast24h"]!);
    }

    [Fact]
    public async Task EveryBypassInput_IsRefusedNamingIt_AndNothingIsSent()
    {
        await Allow("releases@djlsystems.com", "@partner.example");
        var run = Run();
        (JsonObject Args, string Error)[] cases =
        [
            (Mail("X <evil@x.com>"), "Sales inbox send: to 'X <evil@x.com>' is not one address: give the bare address, without a name"),
            (Mail("Releases <releases@djlsystems.com>"), "Sales inbox send: to 'Releases <releases@djlsystems.com>' is not one address: give the bare address, without a name"),
            (Mail("releases@djlsystems.com.evil.com"), "refused: releases@djlsystems.com.evil.com (to) is not an allowed recipient of Sales inbox for Alpha; nothing was sent"),
            (Mail("releases@sub.djlsystems.com"), "refused: releases@sub.djlsystems.com (to) is not an allowed recipient of Sales inbox for Alpha; nothing was sent"),
            (Mail("ann@sub.partner.example"), "refused: ann@sub.partner.example (to) is not an allowed recipient of Sales inbox for Alpha; nothing was sent"),
            (Mail("ann@partner.example.evil.com"), "refused: ann@partner.example.evil.com (to) is not an allowed recipient of Sales inbox for Alpha; nothing was sent"),
            (Mail("evil@djlsystems.com@x.com"), "Sales inbox send: to 'evil@djlsystems.com@x.com' is not one address: it has more than one @"),
            (Mail("releases@djlsystems.com, evil@x.com"), "Sales inbox send: to 'releases@djlsystems.com, evil@x.com' is not one address: it is a list; give each address as its own item"),
            (Mail("releases@djlsystems.com;evil@x.com"), "Sales inbox send: to 'releases@djlsystems.com;evil@x.com' is not one address: it is a list; give each address as its own item"),
            (Mail("releases@djlsystems.com\r\nBcc: evil@x.com"), "Sales inbox send: to 'releases@djlsystems.com\\r\\nBcc: evil@x.com' is not one address: it holds a line break"),
            (Mail("releases@djlsystems.com", subject: "Release\r\nBcc: evil@x.com"), "Sales inbox send: the subject holds a line break"),
            (Mail("releases@djlsystems.com", subject: "Release\nX-Injected: 1"), "Sales inbox send: the subject holds a line break"),
            (Mail(new JsonArray()), "Sales inbox send: to is empty: a send needs at least one address"),
            (Mail(""), "Sales inbox send: to '' is not one address: it is empty"),
            (Mail(null), "Sales inbox send: 'to' is required"),
            (Mail("releases@djlsystems.com", new JsonArray("evil@x.com")), "refused: evil@x.com (cc) is not an allowed recipient of Sales inbox for Alpha; nothing was sent"),
            (Mail("releases@djlsystems.com", "ann@partner.example; evil@x.com"), "Sales inbox send: cc 'ann@partner.example; evil@x.com' is not one address: it is a list; give each address as its own item"),
            (Mail(new JsonArray("releases@djlsystems.com", "evil@x.com")), "refused: evil@x.com (to) is not an allowed recipient of Sales inbox for Alpha; nothing was sent"),
            (Mail(new JsonArray("releases@djlsystems.com", 7)), "Sales inbox send: 'to' is not text or a list of texts"),
            (new JsonObject { ["to"] = "releases@djlsystems.com", ["subject"] = "s", ["text"] = "t", ["bcc"] = "evil@x.com" }, "Sales inbox send: no argument 'bcc' (it takes to, cc, subject, text, html, attach)"),
        ];
        foreach (var (args, error) in cases)
            Assert.Equal(error, await Refused(run, args));
        Assert.Equal(0, _mail.Smtp.Connections);
        Assert.Empty(_mail.Smtp.Sent);
        Assert.Equal(0, Count("SELECT count(*) FROM email_sends;"));
        Assert.Empty(Rows());
    }

    [Fact]
    public async Task TheSameCallPath_RefusesTheSameWay_ForACallerThatIsNotAScript()
    {
        // an agent or the Concierge calls CallMailboxAsync, the one way in: the same policy applies
        await Allow("releases@djlsystems.com");
        var caller = new ScriptCaller("Alpha", "Concierge", 0, false);
        var e = await Assert.ThrowsAsync<ScriptApiRefusedException>(() => _svc.CallMailboxAsync(caller, "Sales inbox", "send", Mail("evil@x.com"), Ct));
        Assert.Equal("refused: evil@x.com (to) is not an allowed recipient of Sales inbox for Alpha; nothing was sent", e.Message);
        // with no folder to attach from, no file is attached
        System.IO.File.WriteAllText(Path.Combine(Docs, "a.txt"), "x");
        Assert.Equal("attach: this caller has no folder to attach files from", (await Assert.ThrowsAsync<ArgumentException>(() =>
            _svc.CallMailboxAsync(caller, "Sales inbox", "send", Mail("releases@djlsystems.com", attach: Path.Combine(Docs, "a.txt")), Ct))).Message);
        Assert.Equal(0, _mail.Smtp.Connections);
    }

    // ------------------------------------------------------------------ attachments

    [Fact]
    public async Task AFileFromTheDocumentsIsAttached_AndDotDotALinkOutsideAndOversizeAreRefused()
    {
        await Allow("releases@djlsystems.com");
        await Policy(new JsonObject { ["maxAttachmentBytes"] = 100 });
        var run = Run();
        var notes = File(Docs, "notes.txt", 60);
        var granted = File(Granted, "g.csv", 40);
        await Send(run, Mail("releases@djlsystems.com", attach: new JsonArray(notes, granted))); // exactly at the cap
        var attached = Assert.Single(_mail.Smtp.Sent).Parse().Attachments.OfType<MimeKit.MimePart>().ToList();
        Assert.Equal(["notes.txt", "g.csv"], attached.Select(a => a.FileName));
        using (var bytes = new MemoryStream())
        {
            attached[0].Content!.DecodeTo(bytes, Ct);
            Assert.Equal(System.IO.File.ReadAllBytes(notes), bytes.ToArray());
        }

        var secret = File(Outside, "secret.txt", 5);
        var dotDot = Docs + Path.DirectorySeparatorChar + ".." + Path.DirectorySeparatorChar + "outside" + Path.DirectorySeparatorChar + "secret.txt";
        Assert.Equal($"Sales inbox send: attach '{dotDot}' is not in the team's documents or a folder granted to the script or its team",
            await Refused(run, Mail("releases@djlsystems.com", attach: dotDot)));
        Assert.Equal($"Sales inbox send: attach '{secret}' is not in the team's documents or a folder granted to the script or its team",
            await Refused(run, Mail("releases@djlsystems.com", attach: secret)));
        Assert.Equal("Sales inbox send: attach needs the file's full path, not 'notes.txt'", await Refused(run, Mail("releases@djlsystems.com", attach: "notes.txt")));

        var linkedFolder = Path.Combine(Docs, "shortcut");
        var throughLink = File(linkedFolder, "secret.txt", 5);
        Yawble.Core.Ops.PathLinks.SeenAsLink.Value = p => string.Equals(p, linkedFolder, StringComparison.OrdinalIgnoreCase);
        try
        {
            Assert.Equal($"Sales inbox send: attach '{throughLink}' goes through a link, which is not followed",
                await Refused(run, Mail("releases@djlsystems.com", attach: throughLink)));
        }
        finally { Yawble.Core.Ops.PathLinks.SeenAsLink.Value = null; }

        var big = File(Docs, "big.bin", 101);
        Assert.Equal($"Sales inbox send: attach '{big}' takes the attachments past 100 bytes, the most a send of this mailbox attaches",
            await Refused(run, Mail("releases@djlsystems.com", attach: big)));
        Assert.Single(_mail.Smtp.Sent);
        Assert.Equal(1, Count("SELECT count(*) FROM email_sends;"));
    }

    // ------------------------------------------------------------------ caps

    [Fact]
    public async Task TheDailyCap_SendsUpToExactlyTheLimit_ThenRefuses_AndFreesAfter24Hours()
    {
        await Allow("@partner.example");
        await Policy(new JsonObject { ["dailyCap"] = 3 });
        await Send(Run(), Mail("a@partner.example"));
        await Send(Run(), Mail("b@partner.example"));
        _clock.Advance(TimeSpan.FromHours(1));
        await Send(Run(), Mail("c@partner.example")); // the 3rd: exactly at the cap
        Assert.Equal("refused: the daily send cap of 3 mail in 24 hours is reached: Alpha already sent 3 through Sales inbox; the oldest of them is 24 hours old at 2026-12-03 10:00 UTC, and a place frees then; nothing was sent",
            await Refused(Run(), Mail("d@partner.example")));
        Assert.Equal(3, _mail.Smtp.Sent.Count);
        Assert.Equal(3, (int)(await Policy())["sentLast24h"]!);

        // 24 hours after the first two, two places are free again
        _clock.Advance(TimeSpan.FromHours(23) + TimeSpan.FromSeconds(1));
        Assert.Equal(1, (int)(await Policy())["sentLast24h"]!);
        await Send(Run(), Mail("d@partner.example"));
        await Send(Run(), Mail("e@partner.example"));
        Assert.StartsWith("refused: the daily send cap of 3 mail in 24 hours is reached: Alpha already sent 3 through", await Refused(Run(), Mail("f@partner.example")));

        // rows older than 2 days are deleted by the next send
        _clock.Advance(TimeSpan.FromDays(3));
        await Send(Run(), Mail("g@partner.example"));
        Assert.Equal(1, Count("SELECT count(*) FROM email_sends;"));
    }

    [Fact]
    public async Task TheRunCap_SendsUpToExactlyTheLimit_InOneRun_AndAnotherRunHasItsOwn()
    {
        await Allow("@partner.example");
        await Policy(new JsonObject { ["runCap"] = 2 });
        var run = Run();
        await Send(run, Mail("a@partner.example"));
        await Send(run, Mail("b@partner.example"));
        Assert.Equal("refused: the per-run send cap of 2 mail is reached: this run already sent 2 through Sales inbox; it does not free up in this run, a new run starts with its own 2; nothing was sent", await Refused(run, Mail("c@partner.example")));
        await Send(Run(), Mail("c@partner.example"));
        Assert.Equal(3, _mail.Smtp.Sent.Count);
    }

    [Fact]
    public async Task ASendTheServerRefuses_GivesItsPlaceBack_AndItsRowSaysWhy()
    {
        await Allow("@partner.example");
        await Policy(new JsonObject { ["dailyCap"] = 1 });
        _mail.Smtp.RejectRecipients.Add("gone@partner.example");
        var error = await Refused(Run(), Mail("gone@partner.example"));
        Assert.StartsWith("Sales inbox send: the SMTP server at 127.0.0.1:", error);
        Assert.Contains("did not accept the recipient gone@partner.example (550); nothing was sent", error);
        Assert.Empty(_mail.Smtp.Sent);
        Assert.Equal(0, Count("SELECT count(*) FROM email_sends;"));
        var row = Assert.Single(Rows());
        Assert.Equal(1L, row.Exit);
        Assert.Contains("failed: the SMTP server", row.Args);
        // the place was given back: the one send of the day still goes
        await Send(Run(), Mail("ann@partner.example"));
        Assert.Single(_mail.Smtp.Sent);
    }

    // ------------------------------------------------------------------ a Test run

    [Fact]
    public async Task ATestRunSendsNothing_SaysWhoItWouldSendTo_AndTakesNoPlaceInTheCaps()
    {
        await Allow("releases@djlsystems.com", "@partner.example");
        await Policy(new JsonObject { ["runCap"] = 1 });
        var run = Run(test: true);
        File(Docs, "notes.txt", 10);
        Assert.Null(await Send(run, Mail("Releases@djlsystems.com", new JsonArray("ann@partner.example"), "Release 4.2", attach: Path.Combine(Docs, "notes.txt"))));
        Assert.Null(await Send(run, Mail("releases@djlsystems.com", subject: "Second")));
        Assert.Equal("[test run] would send to releases@djlsystems.com, ann@partner.example: Release 4.2\n[test run] would send to releases@djlsystems.com: Second\n",
            _store.Run(run.RunId)!.Log);
        // the checks still apply
        Assert.Equal("refused: evil@x.com (to) is not an allowed recipient of Sales inbox for Alpha; nothing was sent", await Refused(run, Mail("evil@x.com")));
        Assert.Contains("is not in the team's documents", await Refused(run, Mail("releases@djlsystems.com", attach: File(Outside, "s.txt", 1))));
        Assert.Equal(0, _mail.Smtp.Connections);
        Assert.Equal(0, Count("SELECT count(*) FROM email_sends;"));
        Assert.Empty(Rows());

        await Policy(new JsonObject { ["mode"] = "ask" });
        Assert.Null(await Send(run, Mail("releases@djlsystems.com", subject: "Third")));
        Assert.EndsWith("[test run] would send to releases@djlsystems.com: Third (a live run waits for the person's approval first)\n", _store.Run(run.RunId)!.Log);
        Assert.Empty(_svc.Asks(null, true));
    }

    // ------------------------------------------------------------------ ask first

    private async Task<AskRow> WaitingAskAsync()
    {
        for (var i = 0; i < 500; i++)
        {
            if (_svc.Asks(null, true).FirstOrDefault() is { } ask) return ask;
            await Task.Delay(10, Ct);
        }
        throw new TimeoutException("no request waited for the person");
    }

    [Fact]
    public async Task AskFirst_WaitsForThePersonsApproval_ThenSends()
    {
        await Allow("releases@djlsystems.com");
        await Policy(new JsonObject { ["mode"] = "ask" });
        var run = Run();
        var sending = Send(run, Mail("releases@djlsystems.com"));
        var ask = await WaitingAskAsync();
        Assert.Equal(("email:Sales inbox", "send", "Alpha/Mailer"), (ask.Integration, ask.Action, ask.Member));
        Assert.Equal("send", ask.Args[0]);
        Assert.Contains("releases@djlsystems.com", ask.Args[1]);
        Assert.Contains("Release 4.2", ask.Args[1]);
        Assert.DoesNotContain("quarterly", ask.Args[1]);
        var shown = (await _svc.DispatchAsync("integrations.asks", new JsonObject(), Ct))!.AsArray().Single()!;
        Assert.StartsWith("Sales inbox › send {", (string?)shown["command"]);
        Assert.False((bool)shown["canAlways"]!);
        Assert.Empty(_mail.Smtp.Sent);
        Assert.Equal(1, _waits.Open);

        await _svc.DispatchAsync("integrations.approve", new JsonObject { ["id"] = ask.Id }, Ct);
        Assert.True((bool)(await sending)!["sent"]!);
        Assert.Single(_mail.Smtp.Sent);
        Assert.Contains($"[yawble] Sales inbox's send to releases@djlsystems.com waits for the person's approval in Needs you (request {ask.Id})", _store.Run(run.RunId)!.Log);
        Assert.Equal(["asked", "approved"], Rows().Select(r => r.Decision));
    }

    [Fact]
    public async Task AskFirst_Declined_FailsWithTheNote_AndAPolicyChangedWhileWaitingIsCheckedAgain()
    {
        await Allow("releases@djlsystems.com");
        await Policy(new JsonObject { ["mode"] = "ask" });
        var sending = Send(Run(), Mail("releases@djlsystems.com"));
        var ask = await WaitingAskAsync();
        await _svc.DispatchAsync("integrations.decline", new JsonObject { ["id"] = ask.Id, ["note"] = "not this week" }, Ct);
        Assert.Equal($"declined: the person declined Sales inbox's send to releases@djlsystems.com (request {ask.Id}): not this week; nothing was sent",
            (await Assert.ThrowsAsync<ScriptRefusal>(() => sending)).Message);

        // approved after the recipient was taken off the list: not sent
        sending = Send(Run(), Mail("releases@djlsystems.com"));
        ask = await WaitingAskAsync();
        await Allow("@partner.example");
        await _svc.DispatchAsync("integrations.approve", new JsonObject { ["id"] = ask.Id }, Ct);
        Assert.Equal("refused: releases@djlsystems.com (to) is not an allowed recipient of Sales inbox for Alpha; nothing was sent",
            (await Assert.ThrowsAsync<ScriptRefusal>(() => sending)).Message);
        Assert.Equal(0, _mail.Smtp.Connections);
        Assert.Equal(0, Count("SELECT count(*) FROM email_sends;"));
    }

    // ------------------------------------------------------------------ what deletes the rows

    [Fact]
    public async Task RemovingTheMailbox_OrTheTeam_DeletesItsPolicyAndCountedSends()
    {
        await Allow("@partner.example");
        await Send(Run(), Mail("a@partner.example"));
        Assert.Equal((1, 1), (Count("SELECT count(*) FROM email_send_policies;"), Count("SELECT count(*) FROM email_sends;")));
        _svc.ForgetTeam(_alphaId, "Alpha");
        Assert.Equal((0, 0), (Count("SELECT count(*) FROM email_send_policies;"), Count("SELECT count(*) FROM email_sends;")));

        await _svc.DispatchAsync("integrations.emailEnable", new JsonObject { ["name"] = "Sales inbox", ["teamId"] = _alphaId }, Ct);
        await Allow("@partner.example");
        await Send(Run(), Mail("b@partner.example"));
        await _svc.DispatchAsync("integrations.emailRemove", new JsonObject { ["name"] = "Sales inbox" }, Ct);
        Assert.Equal((0, 0), (Count("SELECT count(*) FROM email_send_policies;"), Count("SELECT count(*) FROM email_sends;")));
    }

    // ------------------------------------------------------------------ fakes

    private sealed class NoBus : IScriptTellBus
    {
        public Task<IReadOnlyList<ScriptTellTeam>> TargetsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ScriptTellDelivery> TellAsync(string team, string member, string text, JsonObject extra, CancellationToken ct) => throw new NotSupportedException();
        public Task<ScriptTellOutcome?> OutcomeAsync(long deliverable, string member, CancellationToken ct) => throw new NotSupportedException();
    }
}
