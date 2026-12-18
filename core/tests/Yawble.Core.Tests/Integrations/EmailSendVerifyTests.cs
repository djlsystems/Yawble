using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Email;
using Yawble.Core.Integrations;
using Yawble.Core.Ipc;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Connections;
using Yawble.Core.Tests.Email;
using Yawble.Core.Tests.Scripts;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// Verify of a mailbox's send policy, against the fake SMTP server in memory (placeholder credentials only): the Done-when
/// through a Gmail-like connection (an allowed address sends with no approval, anyone else is refused with the reason, ask first waits,
/// the daily and per-run caps hold also for sends waiting in ask mode, the audit rows and the ask carry no body, a Test run sends nothing
/// and says "would send to", a caller that is not a script goes through the same policy), and the bypass inputs on the rule and on a
/// send's address: display names, lists, CR/LF and a bare LF, non-ASCII, IDN and homoglyph domains, upper case and spaces, look-alike
/// and sub domains, a trailing dot, a second @, quoted local parts, empty; 200/201 rules and 50/51 addresses; caps over the wire as
/// parsed JSON (0, 1001, 101, 2.5, strings, negative, true, lists); a policy for a team the mailbox is not turned on for, and for
/// another team's id. Temp folders under TestTemp.
/// </summary>
public sealed class EmailSendVerifyTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Me = "yawble.release.bot@gmail.com";
    private const string Password = "placeholder-app-pass";
    private const string Body = "BODY-MARKER-7731 the private release notes";
    private const string Html = "<p>HTML-MARKER-4410</p>";
    private const string Box = "Releases";

    private readonly TempDb _db = new();
    private readonly FakeMailServer _mail = new(Me, Password);
    private readonly FakeWaits _waits = new();
    private readonly Yawble.Core.Tests.Gateway.FakeClock _clock = new(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
    private readonly string _top = Directory.CreateTempSubdirectory("yawble-sendv-").FullName;
    private BusEngine _engine = null!;
    private IntegrationService _svc = null!;
    private ScriptStore _store = null!;
    private ScriptCalls _calls = null!;
    private ScriptUse _alpha = null!;
    private long _alphaId, _betaId;

    public async ValueTask InitializeAsync()
    {
        _mail.Imap.Capabilities.Add("X-GM-EXT-1"); // Gmail-like
        _engine = new BusEngine(_db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        var conns = new ConnectionService(new MemoryCredentialStore(), _db.ConnectionString);
        _svc = new IntegrationService(_db.ConnectionString, _engine, clock: _clock, connections: conns, mail: _mail.Factory());
        _engine.Integrations = _svc;
        _alphaId = await _engine.CreateTeamAsync("Alpha", ct: Ct);
        _betaId = await _engine.CreateTeamAsync("Beta", ct: Ct);
        var conn = (await _svc.DispatchAsync("integrations.connectionSave", new JsonObject
        {
            // a Gmail address and IMAP's X-GM-EXT-1; the host is loopback because a remote host must offer TLS, which the fake does not
            ["kind"] = "email", ["address"] = Me, ["imapHost"] = "127.0.0.1", ["imapPort"] = _mail.Imap.Port,
            ["smtpHost"] = "127.0.0.1", ["smtpPort"] = _mail.Smtp.Port, ["password"] = Password,
        }, Ct))!;
        await _svc.DispatchAsync("integrations.emailSave", new JsonObject { ["name"] = Box, ["connectionId"] = conn["id"]!.GetValue<long>() }, Ct);
        await _svc.DispatchAsync("integrations.emailEnable", new JsonObject { ["name"] = Box, ["teamId"] = _alphaId }, Ct);

        _store = new ScriptStore(_db.ConnectionString);
        ScriptTestKit.OffsetUseIds(_db);
        _alpha = ScriptTestKit.Enabled(_store, _alphaId, "mailer", "Release mailer", "", ScriptTestKit.Member(_db, _alphaId, "Mailer"));
        _calls = new ScriptCalls(new NoBus(), _store, null, _ => null, () => false, _ => [_top], clock: _clock, mailboxes: new IntegrationTeamMailboxes(_svc));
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

    private static JsonObject Mail(JsonNode? to, JsonNode? cc = null, string subject = "Release 5.0")
    {
        var o = new JsonObject { ["to"] = to, ["subject"] = subject, ["text"] = Body, ["html"] = Html };
        if (cc is not null) o["cc"] = cc;
        return o;
    }

    private Task<JsonNode?> Send(ScriptRunContext run, JsonObject args) =>
        _calls.CallAsync(run, "integration.call", new JsonObject { ["name"] = Box, ["operation"] = "send", ["args"] = args }, _waits, Ct);

    private async Task<string> Refused(ScriptRunContext run, JsonObject args) =>
        (await Assert.ThrowsAsync<ScriptRefusal>(() => Send(run, args))).Message;

    /// <summary>integrations.emailPolicySet with params parsed from wire JSON (as the shell's call arrives).</summary>
    private async Task<JsonObject> SetWire(string json, long? teamId = null)
    {
        var p = (JsonObject)JsonNode.Parse(json)!;
        p["name"] ??= Box;
        if (!p.ContainsKey("teamId")) p["teamId"] = teamId ?? _alphaId;
        return (JsonObject)(await _svc.DispatchAsync("integrations.emailPolicySet", p, Ct))!;
    }

    private async Task<JsonObject> Policy(long? teamId = null) =>
        (JsonObject)(await _svc.DispatchAsync("integrations.emailPolicy", new JsonObject { ["name"] = Box, ["teamId"] = teamId ?? _alphaId }, Ct))!;

    private Task<JsonObject> Allow(params string[] rules) =>
        SetWire(new JsonObject { ["recipients"] = new JsonArray(rules.Select(r => (JsonNode)r).ToArray()) }.ToJsonString());

    private long Count(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }

    private List<string> AllText(string sql)
    {
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
            for (var i = 0; i < r.FieldCount; i++)
                list.Add(r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "");
        return list;
    }

    private List<string> Decisions() => AllText($"SELECT decision FROM integration_calls WHERE integration = 'email:{Box}' ORDER BY id;");

    private async Task<AskRow> WaitingAskAsync(int count = 1)
    {
        for (var i = 0; i < 500; i++)
        {
            var asks = _svc.Asks(null, true).ToList();
            if (asks.Count >= count) return asks[count - 1];
            await Task.Delay(10, Ct);
        }
        throw new TimeoutException("no request waited for the person");
    }

    // ------------------------------------------------------------------ the Done-when

    [Fact]
    public async Task DoneWhen1_AnAllowedAddress_SendsThroughAGmailLikeConnection_WithNoApproval()
    {
        await Allow("releases@djlsystems.com");
        var run = Run();
        var result = await Send(run, Mail("releases@djlsystems.com"));
        Assert.True((bool)result!["sent"]!);
        var sent = Assert.Single(_mail.Smtp.Sent);
        Assert.Equal(Me, sent.From);
        Assert.Equal(["releases@djlsystems.com"], sent.Recipients);
        Assert.Equal("Release 5.0", sent.Parse().Subject);
        Assert.Empty(_svc.Asks(null, true));
        Assert.Equal(0, _waits.Open);
        Assert.Equal(["allow"], Decisions());
    }

    [Fact]
    public async Task DoneWhen2_AnyoneElse_IsRefused_WithTheReason_AndNothingIsOpened()
    {
        await Allow("releases@djlsystems.com");
        Assert.Equal("refused: someone@djlsystems.com (to) is not an allowed recipient of Releases for Alpha; nothing was sent",
            await Refused(Run(), Mail("someone@djlsystems.com")));
        Assert.Equal("refused: ann@gmail.com (cc) is not an allowed recipient of Releases for Alpha; nothing was sent",
            await Refused(Run(), Mail("releases@djlsystems.com", new JsonArray("ann@gmail.com"))));
        // an allowed address next to a refused one: nothing goes to either
        Assert.StartsWith("refused: x@evil.test (to)", await Refused(Run(), Mail(new JsonArray("releases@djlsystems.com", "x@evil.test"))));
        Assert.Equal(0, _mail.Smtp.Connections);
        Assert.Equal(0, Count("SELECT count(*) FROM email_sends;"));
    }

    [Fact]
    public async Task DoneWhen3_AskFirst_WaitsWithNoSmtp_UntilApproved()
    {
        await Allow("releases@djlsystems.com");
        await SetWire("""{"mode":"ask"}""");
        var sending = Send(Run(), Mail("releases@djlsystems.com"));
        var ask = await WaitingAskAsync();
        await Task.Delay(100, Ct);
        Assert.False(sending.IsCompleted);
        Assert.Equal(0, _mail.Smtp.Connections);
        await _svc.DispatchAsync("integrations.approve", new JsonObject { ["id"] = ask.Id }, Ct);
        Assert.True((bool)(await sending)!["sent"]!);
        Assert.Single(_mail.Smtp.Sent);
        Assert.Equal(["asked", "approved"], Decisions());
    }

    [Fact]
    public async Task DoneWhen4_TheRunCap_HoldsForSendsWaitingTogetherInAskMode()
    {
        // two sends of one run wait at once with one place left: both pass the first check, only one goes after approval
        await Allow("@djlsystems.com");
        await SetWire("""{"mode":"ask","runCap":1}""");
        var run = Run();
        var first = Send(run, Mail("a@djlsystems.com"));
        var a1 = await WaitingAskAsync(1);
        var second = Send(run, Mail("b@djlsystems.com"));
        var a2 = await WaitingAskAsync(2);
        await _svc.DispatchAsync("integrations.approve", new JsonObject { ["id"] = a1.Id }, Ct);
        await _svc.DispatchAsync("integrations.approve", new JsonObject { ["id"] = a2.Id }, Ct);
        // both waits resume together: which one takes the last place is a race, but only one may go
        await OneSentOneRefused(first, "a@djlsystems.com", second, "b@djlsystems.com",
            "refused: the per-run send cap of 1 mail is reached: this run already sent 1 through Releases; it does not free up in this run, a new run starts with its own 1; nothing was sent");
    }

    // Exactly one of two sends approved together is sent (to its own address) and the other is refused with the
    // exact cap text; the SMTP fake saw exactly one mail. Either order is right; two sent is a cap failure.
    private async Task OneSentOneRefused(Task<JsonNode?> first, string firstTo, Task<JsonNode?> second, string secondTo, string refusal)
    {
        async Task<(bool Sent, string? Refusal)> Outcome(Task<JsonNode?> send)
        {
            try { return ((bool)(await send)!["sent"]!, null); }
            catch (ScriptRefusal e) { return (false, e.Message); }
        }
        var one = await Outcome(first);
        var two = await Outcome(second);
        Assert.True(one.Sent ^ two.Sent, $"exactly one send must go: first sent={one.Sent} ({one.Refusal}), second sent={two.Sent} ({two.Refusal})");
        Assert.Equal(refusal, one.Sent ? two.Refusal : one.Refusal);
        var sent = Assert.Single(_mail.Smtp.Sent);
        Assert.Equal([one.Sent ? firstTo : secondTo], sent.Recipients);
    }

    [Fact]
    public async Task DoneWhen4_TheDailyCap_HoldsForSendsWaitingTogetherInAskMode_AndAcrossRuns()
    {
        await Allow("@djlsystems.com");
        await SetWire("""{"mode":"ask","dailyCap":1}""");
        var first = Send(Run(), Mail("a@djlsystems.com"));
        var a1 = await WaitingAskAsync(1);
        var second = Send(Run(), Mail("b@djlsystems.com"));
        var a2 = await WaitingAskAsync(2);
        await _svc.DispatchAsync("integrations.approve", new JsonObject { ["id"] = a2.Id }, Ct);
        await _svc.DispatchAsync("integrations.approve", new JsonObject { ["id"] = a1.Id }, Ct);
        await OneSentOneRefused(first, "a@djlsystems.com", second, "b@djlsystems.com",
            "refused: the daily send cap of 1 mail in 24 hours is reached: Alpha already sent 1 through Releases; the oldest of them is 24 hours old at 2026-12-03 10:00 UTC, and a place frees then; nothing was sent");
        // a new run of the same team is under the same daily cap
        await SetWire("""{"mode":"send"}""");
        Assert.StartsWith("refused: the daily send cap of 1 mail in 24 hours is reached: Alpha already sent 1 through", await Refused(Run(), Mail("c@djlsystems.com")));
    }

    [Fact]
    public async Task DoneWhen4_TheCapsAreTheTeams_AnotherTeamHasItsOwn()
    {
        await _svc.DispatchAsync("integrations.emailEnable", new JsonObject { ["name"] = Box, ["teamId"] = _betaId }, Ct);
        await Allow("@djlsystems.com");
        await SetWire("""{"recipients":["@djlsystems.com"],"dailyCap":1}""", _betaId);
        await SetWire("""{"dailyCap":1}""");
        await Send(Run(), Mail("a@djlsystems.com"));
        Assert.StartsWith("refused: the daily send cap of 1 mail in 24 hours is reached: Alpha already sent 1 through", await Refused(Run(), Mail("b@djlsystems.com")));
        var beta = new ScriptCaller("Beta", "Concierge", 0, false);
        Assert.True((await _svc.CallMailboxAsync(beta, Box, "send", Mail("b@djlsystems.com"), Ct)).Sent);
        Assert.Equal((1, 1), ((int)(await Policy(_betaId))["sentLast24h"]!, (int)(await Policy())["sentLast24h"]!));
    }

    [Fact]
    public async Task DoneWhen5_TheAuditRowsAndTheAsk_HoldNoBody_SentFailedOrAsked()
    {
        await Allow("@djlsystems.com");
        await Send(Run(), Mail("a@djlsystems.com"));
        _mail.Smtp.RejectRecipients.Add("gone@djlsystems.com");
        await Refused(Run(), Mail("gone@djlsystems.com"));
        await SetWire("""{"mode":"ask"}""");
        var sending = Send(Run(), Mail("c@djlsystems.com"));
        var ask = await WaitingAskAsync();
        await _svc.DispatchAsync("integrations.approve", new JsonObject { ["id"] = ask.Id }, Ct);
        await sending;

        Assert.Equal(["allow", "allow", "asked", "approved"], Decisions());
        var calls = string.Join("\n", AllText("SELECT * FROM integration_calls;"));
        var asks = string.Join("\n", AllText("SELECT * FROM integration_asks;"));
        var sends = string.Join("\n", AllText("SELECT * FROM email_sends;"));
        var shown = (await _svc.DispatchAsync("integrations.calls", new JsonObject(), Ct))!.ToJsonString();
        foreach (var where in new[] { calls, asks, sends, shown })
        {
            Assert.DoesNotContain("BODY-MARKER", where);
            Assert.DoesNotContain("HTML-MARKER", where);
            Assert.DoesNotContain(Password, where);
        }
        Assert.Contains("to a@djlsystems.com", calls);
        Assert.Contains("subject: Release 5.0", calls);
        Assert.Contains("failed: the SMTP server", calls);
        Assert.DoesNotContain("djlsystems", sends); // the caps' rows: no address either
        foreach (var run in AllText("SELECT log FROM script_runs;"))
        {
            Assert.DoesNotContain("BODY-MARKER", run);
            Assert.DoesNotContain("HTML-MARKER", run);
        }
    }

    [Fact]
    public async Task DoneWhen6_ATestRun_SendsNothing_SaysWouldSendTo_EvenPastTheCaps()
    {
        await Allow("releases@djlsystems.com");
        await SetWire("""{"dailyCap":1}""");
        await Send(Run(), Mail("releases@djlsystems.com")); // the cap is now full
        var connections = _mail.Smtp.Connections;
        var test = Run(test: true);
        Assert.Null(await Send(test, Mail("RELEASES@djlsystems.com", subject: "Dry")));
        Assert.Equal("[test run] would send to releases@djlsystems.com: Dry\n", _store.Run(test.RunId)!.Log);
        Assert.Equal(connections, _mail.Smtp.Connections);
        Assert.Single(_mail.Smtp.Sent);
        Assert.Equal(1, Count("SELECT count(*) FROM email_sends;"));
        // a Test run still refuses who the policy does not allow
        Assert.StartsWith("refused: x@evil.test (to)", await Refused(test, Mail("x@evil.test")));
    }

    [Fact]
    public async Task DoneWhen7_ACallerThatIsNotAScript_IsUnderTheSamePolicyCapsAndLog()
    {
        await Allow("releases@djlsystems.com");
        await SetWire("""{"runCap":1}""");
        var concierge = new ScriptCaller("Alpha", "Concierge", 0, false);
        Assert.Equal("refused: x@evil.test (to) is not an allowed recipient of Releases for Alpha; nothing was sent",
            (await Assert.ThrowsAsync<ScriptApiRefusedException>(() => _svc.CallMailboxAsync(concierge, Box, "send", Mail("x@evil.test"), Ct))).Message);
        Assert.Contains("is not one address", (await Assert.ThrowsAsync<ArgumentException>(() =>
            _svc.CallMailboxAsync(concierge, Box, "send", Mail("A <x@evil.test>"), Ct))).Message);
        Assert.True((await _svc.CallMailboxAsync(concierge, Box, "send", Mail("releases@djlsystems.com"), Ct)).Sent);
        Assert.StartsWith("refused: the per-run send cap of 1 mail is reached: this run already sent 1 through", (await Assert.ThrowsAsync<ScriptApiRefusedException>(() =>
            _svc.CallMailboxAsync(concierge, Box, "send", Mail("releases@djlsystems.com"), Ct))).Message);
        Assert.Equal(["allow"], Decisions());
        // a team the mailbox is not turned on for cannot send, even with a policy of its own
        await SetWire("""{"recipients":["releases@djlsystems.com"]}""", _betaId);
        Assert.Equal("refused: Releases is not turned on for Beta", (await Assert.ThrowsAsync<ScriptApiRefusedException>(() =>
            _svc.CallMailboxAsync(new ScriptCaller("Beta", "Concierge", 0, false), Box, "send", Mail("releases@djlsystems.com"), Ct))).Message);
        Assert.Single(_mail.Smtp.Sent);
    }

    // ------------------------------------------------------------------ bypass inputs: the rule

    public static TheoryData<string> BadRules() =>
    [
        "A <x@y.com>", "<x@y.com>", "\"A\" x@y.com", "a@x.com,b@x.com", "a@x.com, b@x.com", "a@x.com;b@x.com", "@x.com,@y.com", "@x.com;y.com",
        "a@x.com\r\nBcc: e@evil.test", "a@x.com\nb@evil.test", "a\n@x.com", "@x.com\nb", "@x\r.com",
        // non-ASCII, IDN, homoglyphs (Cyrillic o and e), zero-width space, BOM, ideographic and full-width dots, NUL, NEL
        "ü@x.com", "a@exämple.com", "@exämple.com", "a@djlsystems.cоm", "@djlsystеms.com", "a@djlsystems.com​", "﻿a@x.com",
        "@djlsystems.com。", "a@djlsystems．com", "a\u0000@x.com", "@x.com\u0085evil",
        "@djlsystems.com.", "a@djlsystems.com.", "@.djlsystems.com", "@djlsystems..com", "@-djlsystems.com", "@com", "@",
        "a@b@x.com", "@a@x.com", "@@x.com", "\"a\"@x.com", "\"a@b\"@x.com", "a\"b@x.com", "a b@x.com", "a@x .com", "a@x.com x@y.com",
        "", "   ", "a@", "@x", "x.com", "a..b@x.com", ".a@x.com", "a.@x.com", "a(b)@x.com", "a@[127.0.0.1]", "a@x_y.com",
    ];

    [Theory]
    [MemberData(nameof(BadRules))]
    public async Task ABypassRule_IsRefusedByTheCore_AsBadParams_AndNothingIsWritten(string rule)
    {
        await Allow("releases@djlsystems.com");
        var before = (await Policy()).ToJsonString();
        if (rule.Trim().Length == 0)
        {
            // blank items are skipped: the list becomes empty, nothing wider is allowed
            Assert.Empty((await SetWire(new JsonObject { ["recipients"] = new JsonArray(rule) }.ToJsonString()))["recipients"]!.AsArray());
            return;
        }
        Assert.Throws<ArgumentException>(() => MailSend.Rule(rule));
        var e = await Assert.ThrowsAsync<RpcException>(() => SetWire(new JsonObject { ["recipients"] = new JsonArray("@ok.example", rule) }.ToJsonString()));
        Assert.Equal("bad_params", e.Code);
        Assert.Contains("is not an address (name@example.com) or a domain (@example.com)", e.Message);
        Assert.Equal(before, (await Policy()).ToJsonString());
    }

    [Theory]
    [InlineData(" RELEASES@DJLSystems.COM ", "releases@djlsystems.com")]
    [InlineData("\tReleases@djlsystems.com\t", "releases@djlsystems.com")]
    [InlineData("@DJLSYSTEMS.COM", "@djlsystems.com")]
    [InlineData("  @DjlSystems.Com  ", "@djlsystems.com")]
    [InlineData("@xn--djlsystems-abc.com", "@xn--djlsystems-abc.com")]
    [InlineData("@DJLsystems.com\n", "@djlsystems.com")]
    [InlineData("\r\nreleases@djlsystems.com\r\n", "releases@djlsystems.com")]
    public async Task UpperCaseAndSpaces_Normalise_AndRepeatsCollapse(string given, string stored)
    {
        Assert.Equal(stored, MailSend.Rule(given));
        var p = await SetWire(new JsonObject { ["recipients"] = new JsonArray(given, stored, given.ToLowerInvariant()) }.ToJsonString());
        Assert.Equal([stored], p["recipients"]!.AsArray().Select(r => (string?)r));
    }

    [Theory]
    [InlineData("x@djlsystems.com", true)]
    [InlineData("X@DJLSYSTEMS.COM", true)]
    [InlineData("x@djlsystems.com.evil.com", false)]
    [InlineData("x@sub.djlsystems.com", false)]
    [InlineData("x@evildjlsystems.com", false)]
    [InlineData("x@djlsystems.co", false)]
    [InlineData("x@xn--djlsystems-abc.com", false)]
    [InlineData("djlsystems.com@evil.com", false)]
    public void ADomainRule_AllowsItsExactDomainOnly(string address, bool allowed) =>
        Assert.Equal(allowed, MailSend.Allows(["@djlsystems.com"], address));

    [Theory]
    [InlineData("releases@djlsystems.com", true)]
    [InlineData("Releases@DJLsystems.com", true)]
    [InlineData("releases+x@djlsystems.com", false)]
    [InlineData("releases@djlsystems.com.evil.com", false)]
    [InlineData("other@djlsystems.com", false)]
    [InlineData("releases@sub.djlsystems.com", false)]
    public void AnAddressRule_AllowsThatAddressOnly(string address, bool allowed) =>
        Assert.Equal(allowed, MailSend.Allows(["releases@djlsystems.com"], address));

    // ------------------------------------------------------------------ bypass inputs: a send's address

    public static TheoryData<string> BadAddresses() =>
    [
        "Releases <releases@djlsystems.com>", "<releases@djlsystems.com>", "\"Releases\" <releases@djlsystems.com>",
        "releases@djlsystems.com,x@evil.test", "releases@djlsystems.com;x@evil.test", "releases@djlsystems.com, x@evil.test",
        "releases@djlsystems.com\r\nRCPT TO:<x@evil.test>", "releases@djlsystems.com\nx@evil.test", "releases@djlsystems.com\r",
        "rëleases@djlsystems.com", "releases@djlsystems.cоm", "releases@djlsystеms.com", "releases@djlsystems.com​",
        "releases@djlsystems．com", "releases\u0000@djlsystems.com", "﻿releases@djlsystems.com",
        " releases@djlsystems.com", "releases@djlsystems.com ", "\treleases@djlsystems.com",
        "releases@djlsystems.com.", "x@evil.test@djlsystems.com", "releases@djlsystems.com@evil.test",
        "\"x@evil.test\"@djlsystems.com", "\"releases\"@djlsystems.com", "releases(x@evil.test)@djlsystems.com",
        "", "@djlsystems.com", "releases@", "releases@[1.2.3.4]",
    ];

    [Theory]
    [MemberData(nameof(BadAddresses))]
    public async Task ABypassAddress_InToOrCc_IsRefused_AndNothingIsSent(string address)
    {
        await Allow("releases@djlsystems.com", "@djlsystems.com");
        var run = Run();
        var toError = await Refused(run, Mail(address));
        Assert.StartsWith("Releases send: to '", toError);
        Assert.Contains("is not one address", toError);
        Assert.Contains("is not one address", await Refused(run, Mail("releases@djlsystems.com", new JsonArray(address))));
        Assert.Contains("is not one address", await Refused(run, Mail(new JsonArray("releases@djlsystems.com", address))));
        Assert.Equal(0, _mail.Smtp.Connections);
        Assert.Equal(0, Count("SELECT count(*) FROM email_sends;"));
        Assert.Empty(Decisions());
    }

    [Fact]
    public async Task UpperCaseInASendAddress_Normalises_AndIsStillHeldToTheRule()
    {
        await Allow("releases@djlsystems.com");
        var result = await Send(Run(), Mail("RELEASES@DJLSYSTEMS.COM", new JsonArray("Releases@djlsystems.com")));
        Assert.Equal(["releases@djlsystems.com"], result!["to"]!.AsArray().Select(a => (string?)a));
        Assert.Empty(result["cc"]!.AsArray()); // the cc repeat of to is dropped
        Assert.Equal(["releases@djlsystems.com"], Assert.Single(_mail.Smtp.Sent).Recipients);
        Assert.StartsWith("refused: other@djlsystems.com", await Refused(Run(), Mail("OTHER@DJLSYSTEMS.COM")));
    }

    [Fact]
    public async Task FourHundredRulesAreKept_401AreRefused_AndRepeatsDoNotCount()
    {
        var two = Enumerable.Range(0, 400).Select(i => (JsonNode)$"a{i}@x.com").ToArray();
        Assert.Equal(400, (await SetWire(new JsonObject { ["recipients"] = new JsonArray(two) }.ToJsonString()))["recipients"]!.AsArray().Count);
        var withRepeat = Enumerable.Range(0, 400).Select(i => (JsonNode)$"A{i}@X.com").Append("a0@x.com").ToArray();
        Assert.Equal(400, (await SetWire(new JsonObject { ["recipients"] = new JsonArray(withRepeat) }.ToJsonString()))["recipients"]!.AsArray().Count);
        var e = await Assert.ThrowsAsync<RpcException>(() => SetWire(new JsonObject
            { ["recipients"] = new JsonArray(Enumerable.Range(0, 401).Select(i => (JsonNode)$"b{i}@x.com").ToArray()) }.ToJsonString()));
        Assert.Equal(("bad_params", "a mailbox allows at most 400 recipients and domains per team"), (e.Code, e.Message));
        Assert.Equal("a0@x.com", (string?)(await Policy())["recipients"]![0]);
    }

    [Fact]
    public async Task FiftyAddressesInOneSendGo_51AreRefused()
    {
        await Allow("@djlsystems.com");
        var fifty = Enumerable.Range(0, 50).Select(i => (JsonNode)$"a{i}@djlsystems.com").ToArray();
        await Send(Run(), Mail(new JsonArray(fifty.Take(30).Select(n => n!.DeepClone()).ToArray()), new JsonArray(fifty.Skip(30).Select(n => n!.DeepClone()).ToArray())));
        Assert.Equal(50, Assert.Single(_mail.Smtp.Sent).Recipients.Count);
        var fiftyOne = Enumerable.Range(0, 51).Select(i => (JsonNode)$"b{i}@djlsystems.com").ToArray();
        Assert.Equal("Releases send: a send names at most 50 addresses in to and cc", await Refused(Run(), Mail(new JsonArray(fiftyOne))));
    }

    // ------------------------------------------------------------------ caps and mode over the wire

    [Theory]
    [InlineData("""{"dailyCap":0}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":1001}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":-5}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":2.5}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":"5"}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":"five"}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":true}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":[5]}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":{}}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":1e400}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"dailyCap":4294967297}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"runCap":0}""", "runCap is a whole number from 1 to 100")]
    [InlineData("""{"runCap":101}""", "runCap is a whole number from 1 to 100")]
    [InlineData("""{"runCap":-1}""", "runCap is a whole number from 1 to 100")]
    [InlineData("""{"runCap":2.5}""", "runCap is a whole number from 1 to 100")]
    [InlineData("""{"runCap":"10"}""", "runCap is a whole number from 1 to 100")]
    [InlineData("""{"maxAttachmentBytes":-1}""", "maxAttachmentBytes is a whole number from 0 to 26214400")]
    [InlineData("""{"maxAttachmentBytes":26214401}""", "maxAttachmentBytes is a whole number from 0 to 26214400")]
    [InlineData("""{"maxAttachmentBytes":"1"}""", "maxAttachmentBytes is a whole number from 0 to 26214400")]
    [InlineData("""{"mode":"ASK"}""", "mode is send or ask, not 'ASK'")]
    [InlineData("""{"mode":"always"}""", "mode is send or ask, not 'always'")]
    [InlineData("""{"mode":1}""", "mode is send or ask, not ''")]
    [InlineData("""{"mode":""}""", "mode is send or ask, not ''")]
    [InlineData("""{"recipients":"releases@djlsystems.com"}""", "recipients is a list of addresses (name@example.com) and domains (@example.com)")]
    [InlineData("""{"recipients":{"a":"b@x.com"}}""", "recipients is a list of addresses (name@example.com) and domains (@example.com)")]
    [InlineData("""{"recipients":[5]}""", "recipients is a list of addresses (name@example.com) and domains (@example.com)")]
    [InlineData("""{"recipients":[null]}""", "recipients is a list of addresses (name@example.com) and domains (@example.com)")]
    [InlineData("""{"recipients":[["@x.com"]]}""", "recipients is a list of addresses (name@example.com) and domains (@example.com)")]
    [InlineData("""{"runCap":5,"dailyCap":0}""", "dailyCap is a whole number from 1 to 1000")]
    [InlineData("""{"recipients":["@x.com"],"runCap":101}""", "runCap is a whole number from 1 to 100")]
    public async Task ABadValueOverTheWire_IsBadParams_NamingIt_AndWritesNothing(string json, string error)
    {
        await Allow("releases@djlsystems.com");
        var before = (await Policy()).ToJsonString();
        var e = await Assert.ThrowsAsync<RpcException>(() => SetWire(json));
        Assert.Equal(("bad_params", error), (e.Code, e.Message));
        Assert.Equal(before, (await Policy()).ToJsonString());
    }

    [Theory]
    [InlineData("""{"dailyCap":1,"runCap":1}""", 1, 1)]
    [InlineData("""{"dailyCap":1000,"runCap":100}""", 1000, 100)]
    [InlineData("""{"dailyCap":7.0,"runCap":3}""", 7, 3)]
    [InlineData("""{"dailyCap":null,"runCap":null}""", 100, 20)]
    public async Task TheCapsBoundaries_AreKept(string json, int daily, int perRun)
    {
        var p = await SetWire(json);
        Assert.Equal((daily, perRun), ((int)p["dailyCap"]!, (int)p["runCap"]!));
    }

    // ------------------------------------------------------------------ which team and mailbox

    [Fact]
    public async Task APolicyForATeamTheMailboxIsNotTurnedOnFor_IsKept_ButGivesThatTeamNoSend()
    {
        // pinned as found: emailPolicySet does not check the mailbox is turned on for the team; the send does
        var p = await SetWire("""{"recipients":["@djlsystems.com"]}""", _betaId);
        Assert.Equal(("Beta", 1), ((string)p["team"]!, p["recipients"]!.AsArray().Count));
        Assert.Equal("refused: Releases is not turned on for Beta", (await Assert.ThrowsAsync<ScriptApiRefusedException>(() =>
            _svc.CallMailboxAsync(new ScriptCaller("Beta", "Mailer", 9, false), Box, "send", Mail("a@djlsystems.com"), Ct))).Message);
        Assert.Equal(0, _mail.Smtp.Connections);
    }

    [Fact]
    public async Task AnotherTeamsPolicy_IsNotThisTeams_AndABadTeamIdIsRefused()
    {
        await _svc.DispatchAsync("integrations.emailEnable", new JsonObject { ["name"] = Box, ["teamId"] = _betaId }, Ct);
        await SetWire("""{"recipients":["@evil.test"]}""", _betaId);
        // Alpha's policy is untouched (no recipients): Beta's rule does not let Alpha send there
        Assert.Empty((await Policy())["recipients"]!.AsArray());
        Assert.StartsWith("refused: Releases has no allowed recipients for Alpha", await Refused(Run(), Mail("x@evil.test")));
        await Allow("releases@djlsystems.com");
        Assert.StartsWith("refused: x@evil.test (to)", await Refused(Run(), Mail("x@evil.test")));

        foreach (var (json, code, message) in new[]
        {
            ("""{"teamId":999999,"mode":"send"}""", "bad_params", "no team 999999"),
            ("""{"teamId":-1,"mode":"send"}""", "bad_params", "no team -1"),
            ("""{"teamId":null,"mode":"send"}""", "bad_params", "which team (teamId)?"),
            ("""{"teamId":"x","mode":"send"}""", "invalid_params", "teamId names no team: send the team's uid, or null for every team"),
            ("""{"teamId":1.5,"mode":"send"}""", "invalid_params", "teamId names no team: send the team's uid, or null for every team"),
            ("""{"name":"Nope","mode":"send"}""", "bad_params", "no Email integration named 'Nope'"),
        })
        {
            var e = await Assert.ThrowsAsync<RpcException>(() => SetWire(json));
            Assert.Equal((code, message), (e.Code, e.Message));
        }
        Assert.Equal(1, Count("SELECT count(*) FROM email_send_policies WHERE team_id = " + _alphaId));
        Assert.Equal(1, Count("SELECT count(*) FROM email_send_policies WHERE team_id = " + _betaId));
        Assert.Equal(2, Count("SELECT count(*) FROM email_send_policies;"));
    }

    // ------------------------------------------------------------------ fakes

    private sealed class NoBus : IScriptTellBus
    {
        public Task<IReadOnlyList<ScriptTellTeam>> TargetsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ScriptTellDelivery> TellAsync(string team, string member, string text, JsonObject extra, CancellationToken ct) => throw new NotSupportedException();
        public Task<ScriptTellOutcome?> OutcomeAsync(long deliverable, string member, CancellationToken ct) => throw new NotSupportedException();
    }
}
