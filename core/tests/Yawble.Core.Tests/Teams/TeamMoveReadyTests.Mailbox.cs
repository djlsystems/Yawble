using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The item of a mailbox that no Test has proved on this computer: it follows the status of its email Connection on each read, names what the
/// Connections tab shows, and waits while the Connection's own item asks for the password.
/// </summary>
public partial class TeamMoveReadyTests
{
    private const string MailPasswordValue = "mail-app-value-0071";

    private static void SeedMail(MoveRig r) => r.SrcMailbox("Gmail", r.SrcConn("Gmail", "email", MoveRig.MailFields()));

    private static List<JsonObject> NotTestedOf(List<JsonObject> items) => [.. items.Where(i => i["kind"]!.GetValue<string>() == "notTested")];

    private static string Text(JsonObject item, string key) => item[key]!.GetValue<string>();

    private static Task TypePassword(McpMove g, string connection) => g.R.TargetIntegrations.DispatchAsync("integrations.connectionSave",
        new JsonObject { ["kind"] = "email", ["id"] = ConnectionId(g, connection), ["password"] = MailPasswordValue }, Ct);

    /// <summary>A moved mailbox whose password has been typed: nothing is left but the Test.</summary>
    private static async Task<McpMove> MailStart(Action<MoveRig>? seed = null, string connection = "Gmail")
    {
        var g = await McpStart(seed ?? SeedMail);
        await TypePassword(g, connection);
        return g;
    }

    [Fact]
    public async Task AMailboxWithoutItsPassword_HasOnlyItsConnectionsItem_AndIsNotTestedOnceThePasswordIsTyped()
    {
        await using var g = await McpStart(SeedMail);
        var before = await ReadyNow(g);
        Assert.Equal(["password"], KeysOf(ConnectionItem(before, "Gmail")));
        Assert.Empty(NotTestedOf(before));

        await TypePassword(g, "Gmail");
        var after = await ReadyNow(g);
        Assert.Null(ConnectionItem(after, "Gmail"));
        var item = Assert.Single(NotTestedOf(after));
        Assert.Equal("Gmail", Text(item, "name"));
        Assert.Equal("the mailbox Gmail has not been tested on this computer: scripts that use it may fail", Text(item, "fails"));
        Assert.Equal("press Test on Gmail in Settings > Integrations > Connections", Text(item, "fix"));
        // The detail is the kind of row and its id only.
        Assert.Equal(["kind", "name", "fails", "fix", "what", "id"], item.Select(p => p.Key));
        Assert.Equal(("mailbox", ConnectionId(g, "Gmail")), (Text(item, "what"), item["id"]!.GetValue<long>()));
        Assert.DoesNotContain("example.com", item.ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(MailPasswordValue, item.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheItem_IsStoredUnderAKindTheTableTakes_WithNoWords_AndReadBackAsNotTested()
    {
        await using var g = await McpStart(SeedMail);
        var id = ConnectionId(g, "Gmail");
        Assert.Equal(1, g.R.TargetCount("SELECT count(*) FROM team_ready_items WHERE kind = 'notLinked' AND subject = $s AND fails = '' AND fix = ''", ("$s", $"madeMailbox|{id}")));
        var stored = Assert.Single(g.R.TargetEngine.ReadyChecklist.Stored(g.Team), i => i.Subject == TeamReadyChecklist.MadeMailbox);
        Assert.Equal(TeamReadyChecklist.NotTested, stored.Kind);
    }

    [Fact]
    public async Task TheItem_FollowsTheStatus_AndGoesWhenTheTestWorks()
    {
        await using var g = await MailStart();
        var id = ConnectionId(g, "Gmail");

        g.R.TargetConnections.MarkStatus(id, "needs_reconnect", "the IMAP server refused the user name or password");
        var failed = Assert.Single(NotTestedOf(await ReadyNow(g)));
        Assert.Equal("the last test of the mailbox Gmail failed: the IMAP server refused the user name or password", Text(failed, "fails"));
        Assert.Equal("correct Gmail in Settings > Integrations > Connections, then press Test on it again", Text(failed, "fix"));

        g.R.TargetConnections.MarkStatus(id, "works", "signed in");
        Assert.Empty(NotTestedOf(await ReadyNow(g)));

        // Another password makes it untested again: the item is read from the status, not ticked off.
        await TypePassword(g, "Gmail");
        Assert.Contains("has not been tested", Text(Assert.Single(NotTestedOf(await ReadyNow(g))), "fails"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AFailedTestWithoutAReason_SaysOnlyThatItFailed(string? reason)
    {
        await using var g = await MailStart();
        g.R.Target("UPDATE connections SET status = 'needs_reconnect', status_reason = $r", ("$r", reason));
        Assert.Equal("the last test of the mailbox Gmail failed", Text(Assert.Single(NotTestedOf(await ReadyNow(g))), "fails"));
    }

    [Fact]
    public async Task ALongReasonWithOddText_IsGivenWholeAsItIsStored()
    {
        await using var g = await MailStart();
        var reason = "<b>no</b> \"quoted\"\nsecond line " + new string('x', 4000);
        g.R.Target("UPDATE connections SET status = 'needs_reconnect', status_reason = $r", ("$r", reason));
        Assert.Equal("the last test of the mailbox Gmail failed: " + reason, Text(Assert.Single(NotTestedOf(await ReadyNow(g))), "fails"));
    }

    [Fact]
    public async Task TheItem_GoesWithItsConnection()
    {
        await using var g = await MailStart();
        Assert.Single(NotTestedOf(await ReadyNow(g)));
        g.R.Target("UPDATE email_integrations SET connection_id = NULL");
        g.R.Target("DELETE FROM connections WHERE id = $i", ("$i", ConnectionId(g, "Gmail")));
        Assert.Empty(NotTestedOf(await ReadyNow(g)));
    }

    [Fact]
    public async Task AMailboxAndItsConnectionWithDifferentNames_NamesTheConnection_AlsoAfterARename()
    {
        await using var g = await MailStart(r => r.SrcMailbox("support", r.SrcConn("Work account", "email", MoveRig.MailFields())), "Work account");
        var item = Assert.Single(NotTestedOf(await ReadyNow(g)));
        Assert.Equal("Work account", Text(item, "name"));
        Assert.Equal("press Test on Work account in Settings > Integrations > Connections", Text(item, "fix"));
        Assert.DoesNotContain("support", item.ToJsonString(), StringComparison.Ordinal);

        g.R.Target("UPDATE connections SET name = 'Helpdesk'");
        var renamed = Assert.Single(NotTestedOf(await ReadyNow(g)));
        Assert.Equal(("Helpdesk", item["id"]!.GetValue<long>()), (Text(renamed, "name"), renamed["id"]!.GetValue<long>()));
        Assert.DoesNotContain("Work account", renamed.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARenamedConnectionThatLacksItsPassword_StillHasOneItem()
    {
        await using var g = await McpStart(SeedMail);
        g.R.Target("UPDATE connections SET name = 'Helpdesk'");
        var items = await ReadyNow(g);
        Assert.NotNull(ConnectionItem(items, "Helpdesk"));
        Assert.Empty(NotTestedOf(items));
    }

    [Fact]
    public async Task TwoMailboxes_EachHaveTheirOwnItem_AndTwoOnOneConnectionHaveOne()
    {
        await using var g = await McpStart(r =>
        {
            SeedMail(r);
            var shared = r.SrcConn("Shared", "email", MoveRig.MailFields("shared@example.com"));
            r.SrcMailbox("sales", shared);
            r.SrcMailbox("billing", shared);
        });
        // One still lacks its password: only the other can be tested.
        await TypePassword(g, "Shared");
        var items = await ReadyNow(g);
        Assert.Equal(["Shared"], NotTestedOf(items).Select(i => Text(i, "name")));
        Assert.NotNull(ConnectionItem(items, "Gmail"));

        await TypePassword(g, "Gmail");
        Assert.Equal(["Gmail", "Shared"], NotTestedOf(await ReadyNow(g)).Select(i => Text(i, "name")).Order(StringComparer.Ordinal));

        g.R.TargetConnections.MarkStatus(ConnectionId(g, "Gmail"), "works", null);
        Assert.Equal(["Shared"], NotTestedOf(await ReadyNow(g)).Select(i => Text(i, "name")));
    }

    [Theory]
    [InlineData("io")]
    [InlineData("store")]
    [InlineData("access")]
    public async Task WhileTheCredentialStoreFails_OnlyTheConnectionsItemIsShown_AndTheMailboxIsBackWhenItAnswers(string how)
    {
        await using var g = await MailStart();
        var probe = new FakeDependencyProbe();
        probe.Connections.Add((g.Team, "Gmail"));
        g.R.TargetEngine.ReadyChecklist.Probe = probe;
        Assert.Single(NotTestedOf(await ReadyNow(g)));

        probe.StoreFails = _ => FakeDependencyProbe.StoreFailure(how);
        var now = await ReadyNow(g);
        Assert.Single(now, i => i["unchecked"]?.GetValue<bool>() == true && Text(i, "name") == "Gmail");
        Assert.Empty(NotTestedOf(now));

        probe.StoreFails = null;
        Assert.Single(NotTestedOf(await ReadyNow(g)));
    }

    [Fact]
    public async Task AStatusThatCannotBeRead_SaysThatItCouldNotBeChecked()
    {
        await using var g = await MailStart();
        var probe = new FakeDependencyProbe();
        probe.Connections.Add((g.Team, "Gmail"));
        g.R.TargetEngine.ReadyChecklist.Probe = probe;

        g.R.Target("ALTER TABLE connections RENAME COLUMN status_reason TO reason_away");
        AssertNotChecked(Assert.Single(await g.R.TargetEngine.ReadyChecklistAsync(g.Team, Ct), i => i.Kind == TeamReadyChecklist.NotTested));

        g.R.Target("ALTER TABLE connections RENAME COLUMN reason_away TO status_reason");
        Assert.Contains("has not been tested", Text(Assert.Single(NotTestedOf(await ReadyNow(g))), "fails"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AMailboxMadeWithoutAConnection_HasNoItem()
    {
        await using var g = await McpStart(r => r.SrcMailbox("Loose"));
        Assert.Empty(NotTestedOf(await ReadyNow(g)));
    }
}
