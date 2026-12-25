using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Integrations;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The guarded Remove cleans up as a person's removal does: waiting asks, script waiters, a running MCP client, and the names a renamed entry is called by.</summary>
public class TeamMoveRemoveCleanupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeMcp : IMcpClient
    {
        public bool Disposed;
        public Task<JsonArray> ListToolsAsync(CancellationToken ct) => Task.FromResult(new JsonArray());
        public Task<(string Text, bool IsError)> CallToolAsync(string tool, JsonObject arguments, CancellationToken ct) => Task.FromResult(("", false));
        public string LastError() => "";
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }

    private static async Task<MoveRig> Package(CancellationToken ct)
    {
        var r = await MoveRig.Start(ct);
        var twilio = r.SrcConn("Twilio", "secret", MoveRig.FieldsJson(("region", false, "us"), ("token", true, null)));
        var api = r.SrcApi("Twilio", "https://api.twilio.com", twilio);
        r.SrcAction(api, "GET /Messages", route: "/Messages");
        var gmail = r.SrcConn("Gmail", "email", MoveRig.MailFields());
        r.SrcMailbox("Gmail", gmail);
        r.SrcMcp("files", "npx", "[\"-y\",\"x\"]");
        r.SrcCli("gh");
        return r;
    }

    private static long Ask(MoveRig r, string integration, string who = "Moved/Ada") =>
        MoveRig.Sql(r.TargetDb, "INSERT INTO integration_asks (at, integration, team_id, member, args, reason, deliverable, causation_seq) VALUES ('2026-01-01', $i, $t, $m, '[\"x\"]', 'why', 0, 0)",
            ("$i", integration), ("$t", r.TargetTeam), ("$m", who));

    private static long Pending(MoveRig r, string integration) =>
        r.TargetCount("SELECT count(*) FROM integration_asks WHERE integration = $i AND state = 'pending'", ("$i", integration));

    private static long Cancelled(MoveRig r, string integration) =>
        r.TargetCount("SELECT count(*) FROM integration_calls WHERE integration = $i AND decision = 'cancelled'", ("$i", integration));

    [Fact]
    public async Task AWaitingAsk_IsCancelledAndDeleted_ForAnApiAnMcpServerACliAndAMailbox_AndANewEntryOfTheSameNameCannotGetIt()
    {
        await using var r = await Package(Ct);
        r.Apply();
        var names = new[] { "api:Twilio", "mcp:files", "gh", "email:Gmail" };
        foreach (var n in names) Ask(r, n);
        var joined = Ask(r, "api:Twilio", "Moved/Bo");
        MoveRig.Sql(r.TargetDb, "INSERT INTO integration_ask_joins (ask_id, member, deliverable, causation_seq, at, reason) VALUES ($a, 'Moved/Cy', 0, 0, '2026-01-01', 'r')", ("$a", joined));
        var asked = 0;
        r.TargetIntegrations.AsksChanged += () => asked++;

        var result = r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);

        Assert.Empty(result.Kept);
        foreach (var n in names) { Assert.Equal(0, Pending(r, n)); Assert.True(Cancelled(r, n) > 0, n); }
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM integration_asks"));
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM integration_ask_joins"));
        Assert.Equal(3, Cancelled(r, "api:Twilio")); // the asker, the other asker and the join
        Assert.True(asked > 0);
        // a new entry of the same name finds no ask of the old one
        MoveRig.Sql(r.TargetDb, "INSERT INTO integrations (kind, name, enabled_all, created_at, updated_at) VALUES ('cli', 'gh', 0, '2026-01-01', '2026-01-01')");
        Assert.Equal(0, r.TargetIntegrations.PendingCount(r.TargetTeam));
    }

    private sealed class ThrowsOnce(IMoveRemovalCleanup inner) : IMoveRemovalCleanup
    {
        public int Calls;
        public object? Deleting(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, string type, long id) => inner.Deleting(c, tx, type, id);

        public void Deleted(object? state)
        {
            Calls++;
            inner.Deleted(state);
            if (Calls == 1) throw new InvalidOperationException("secret-value-in-the-message");
        }
    }

    [Fact]
    public async Task ACleanupThatThrowsAfterTheCommit_StillCountsTheEntryAsRemoved_LogsItsNameAndTypeOnly_AndTheNextEntriesAreHandled()
    {
        await using var r = await Package(Ct);
        r.Apply();
        var cleanup = new ThrowsOnce(r.TargetIntegrations);
        var lines = new List<string>();
        var created = new TeamMoveCreated(r.TargetDb.ConnectionString, r.TargetConnections, cleanup: cleanup, log: lines.Add);
        var recorded = created.Rows(MoveRig.MoveId).Count;

        var result = created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);

        Assert.Empty(result.Kept);
        Assert.Equal(recorded, result.Removed.Count);   // the one whose cleanup threw is in the list
        Assert.True(cleanup.Calls >= 2);                // and the entries after it were handled
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM move_created"));
        var line = Assert.Single(lines);
        Assert.Contains(nameof(InvalidOperationException), line);
        Assert.DoesNotContain("secret-value-in-the-message", line);
        Assert.Contains(result.Removed, name => line.Contains(name, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AKeptEntrysAsk_Stays_AndTheOtherIsCancelled()
    {
        await using var r = await Package(Ct);
        r.Apply();
        MoveRig.Sql(r.TargetDb, "UPDATE apis SET base_url = 'https://other.example.com' WHERE name = 'Twilio'");
        Ask(r, "api:Twilio");
        Ask(r, "mcp:files");

        var result = r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);

        Assert.Contains(result.Kept, k => k.Type == TeamLinks.Api);
        Assert.Equal(1, Pending(r, "api:Twilio"));
        Assert.Equal(0, Cancelled(r, "api:Twilio"));
        Assert.Equal(0, Pending(r, "mcp:files"));
    }

    [Fact]
    public async Task ARunningMcpServerIsStopped_AndAScriptCallThatWaitedIsAnswered()
    {
        await using var r = await Package(Ct);
        r.Apply();
        var fake = new FakeMcp();
        r.TargetIntegrations.AdoptMcpClient("files", fake);
        var ask = Ask(r, "mcp:files");
        var waiting = r.TargetIntegrations.WaitScriptAsk(ask);

        r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);

        Assert.True(fake.Disposed);
        Assert.False(r.TargetIntegrations.HasMcpClient("files"));
        var (approved, note) = await waiting.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(approved);
        Assert.Contains("removed", note);
    }

    [Fact]
    public async Task AKeptMcpServer_KeepsItsRunningClient()
    {
        await using var r = await Package(Ct);
        r.Apply();
        MoveRig.Sql(r.TargetDb, "UPDATE mcp_servers SET command = 'node' WHERE name = 'files'");
        var fake = new FakeMcp();
        r.TargetIntegrations.AdoptMcpClient("files", fake);

        r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);

        Assert.False(fake.Disposed);
        Assert.True(r.TargetIntegrations.HasMcpClient("files"));
    }

    [Fact]
    public async Task EmailSends_GoWithTheMailbox_ByTheForeignKey()
    {
        await using var r = await Package(Ct);
        r.Apply();
        var mailbox = r.TargetCount("SELECT id FROM email_integrations WHERE name = 'Gmail'");
        MoveRig.Sql(r.TargetDb, "INSERT INTO email_sends (email_id, team_id, at) VALUES ($e, $t, '2026-01-01')", ("$e", mailbox), ("$t", r.TargetTeam));

        r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);

        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM email_sends"));
    }

    [Fact]
    public async Task APreview_FindsARenamedApiAndARenamedMailbox_ByTheirOldNamesInScriptsAndWatches()
    {
        await using var r = await Package(Ct);
        MoveRig.Sql(r.TargetDb, "INSERT INTO apis (name, base_url, kind, created_at, updated_at) VALUES ('Twilio', 'https://elsewhere.example.com', 'http', '2026-01-01', '2026-01-01')");
        MoveRig.Sql(r.TargetDb, "INSERT INTO email_integrations (name, created_at, updated_at) VALUES ('Gmail', '2026-01-01', '2026-01-01')");
        r.Apply();
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM apis WHERE name = 'Twilio 2'"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM email_integrations WHERE name = 'Gmail (2)'"));
        MoveRig.Sql(r.TargetDb, "INSERT INTO watches (team_id, name, integration, args, key_field, event_name, interval_sec, created_at, updated_at) VALUES ($t, 'sms', 'Twilio', '[]', 'id', 'sms', 60, '2026-01-01', '2026-01-01')", ("$t", r.TargetTeam));
        MoveRig.Sql(r.TargetDb, "INSERT INTO watches (team_id, name, integration, args, key_field, event_name, interval_sec, created_at, updated_at) VALUES ($t, 'mail', 'Gmail', '[]', 'id', 'mail', 60, '2026-01-01', '2026-01-01')", ("$t", r.TargetTeam));

        var items = r.Created.Preview(MoveRig.MoveId, r.TargetTeam, _ => [("daily", "integration('Twilio').call('GET /Messages')"), ("mails", "integration(\"email:Gmail\")")]);

        var api = items.Single(i => i.Type == TeamLinks.Api);
        Assert.Equal(["daily"], api.Scripts);
        Assert.Equal(["sms"], api.Watches);
        var mail = items.Single(i => i.Type == TeamLinks.Email);
        Assert.Equal(["mails"], mail.Scripts);
        Assert.Equal(["mail"], mail.Watches);
        // the trial delete changed nothing: the alias is still there
        Assert.Equal(2, r.TargetCount("SELECT count(*) FROM integration_aliases WHERE target_id IS NOT NULL"));
    }
}
