using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The groups the person at this computer allows for Cloud Link viewers (Settings > Cloud Link): each group's calls are
/// refused with the group's sentence while it is off and pass for a full viewer while it is on; a Visitor only reads
/// whatever is allowed; the link's own settings and the companion's pairing stay on the computer with everything allowed.
/// The settings are kept in cloud-link.json (host terminals under its existing name), and a relayed call runs as a viewer
/// that carries them. Fakes only: the link's call handler is driven directly with a fake dispatcher (no socket, no network).
/// </summary>
public class CloudAllowsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>One call per group that needs it, with what makes it need it.</summary>
    public static TheoryData<string, string, string?> GroupCalls() => new()
    {
        { nameof(CloudGroup.HostPrograms), "hostTerminal.start", null },
        { nameof(CloudGroup.HostPrograms), "tasks.save", null },
        { nameof(CloudGroup.HostPrograms), "agentProfiles.update", null },
        { nameof(CloudGroup.ConciergeActions), "companion.decideAction", """{"id":"c1","approve":true}""" },
        { nameof(CloudGroup.Installs), "tools.install", """{"id":1}""" },
        { nameof(CloudGroup.Installs), "git.install", null },
        { nameof(CloudGroup.Installs), "agents.install", """{"cli":"claude"}""" },
        { nameof(CloudGroup.Installs), "agents.update", """{"cli":"yawble-agent"}""" },
        { nameof(CloudGroup.Installs), "updates.download", null },
        { nameof(CloudGroup.Installs), "ops.doctorFix", null },
        { nameof(CloudGroup.Credentials), "credentials.setAnthropicApiKey", null },
        { nameof(CloudGroup.Credentials), "integrations.connectionSave", null },
        { nameof(CloudGroup.Credentials), "integrations.oauthSignIn", null },
        { nameof(CloudGroup.Credentials), "integrations.openLogin", null },
        { nameof(CloudGroup.Credentials), "integrations.apiSave", null },
        { nameof(CloudGroup.Backups), "ops.backupNow", null },
        { nameof(CloudGroup.Backups), "ops.restore", null },
        { nameof(CloudGroup.Logs), "logs.prune", null },
        { nameof(CloudGroup.Logs), "logs.setRetention", null },
        { nameof(CloudGroup.AgentTerminals), "agents.test", null },
        { nameof(CloudGroup.AgentTerminals), "terminal.input", """{"channel":"agent-test:claude"}""" },
        { nameof(CloudGroup.AgentTerminals), "scripts.debugStart", null },
    };

    [Theory]
    [MemberData(nameof(GroupCalls))]
    public void EachGroupsCall_IsRefusedWhileOff_AndPassesWhileOn_ForAFullViewerOnly(string groupName, string method, string? json)
    {
        var group = Enum.Parse<CloudGroup>(groupName);
        JsonObject? P() => json is null ? null : JsonNode.Parse(json)!.AsObject();
        var everyOther = CloudAllows.All.With(group, false);
        Assert.Equal(CloudAllows.Refusal(group), RemoteAccess.Refusal(method, P(), everyOther, RemoteAccess.Full));
        Assert.Equal(CloudAllows.Refusal(group), RemoteAccess.Refusal(method, P(), CloudAllows.None, RemoteAccess.Full));
        Assert.Null(RemoteAccess.Refusal(method, P(), CloudAllows.None.With(group, true), RemoteAccess.Full));
        Assert.Equal(RemoteAccess.ReadOnlyRefusal, RemoteAccess.Refusal(method, P(), CloudAllows.All, RemoteAccess.Read));
        Assert.Equal(group, RemoteAccess.GroupOf(method, P()));
    }

    [Fact]
    public void TheRefusal_NamesTheGroupAndWhereToTurnItOn()
    {
        Assert.Equal("This can only be done on the computer. Turn on 'Installs and updates' in Settings › Cloud Link on the computer to allow it here.",
            CloudAllows.Refusal(CloudGroup.Installs));
        Assert.Equal(["Host terminals and programs", "Concierge actions", "Installs and updates", "Credentials, connections and sign-ins",
            "Backups and restore", "Logs clean-up", "Agent terminals and Debug runs", "Work statistics"], CloudAllows.Groups.Select(CloudAllows.Label));
    }

    [Theory]
    [InlineData("link.setAllows")]
    [InlineData("link.setAllowHostTerminals")]
    [InlineData("link.forget")]
    [InlineData("companion.decidePairing")]
    [InlineData("companion.revoke")]
    [InlineData("companion.status")]
    public void TheLinksSettingsAndTheCompanionsPairing_StayOnTheComputer_WithEverythingAllowed(string method) =>
        Assert.NotNull(RemoteAccess.Refusal(method, new JsonObject { ["id"] = "p1", ["approve"] = true }, CloudAllows.All, RemoteAccess.Full));

    [Theory]
    [InlineData("ops.doctor")]
    [InlineData("agentProfiles.list")]
    [InlineData("companion.list")]
    [InlineData("updates.status")]
    public void TheReadsBehindTheGroups_PassForEveryViewer(string method) =>
        Assert.Null(RemoteAccess.Refusal(method, null, CloudAllows.None, RemoteAccess.Read));

    [Fact]
    public void Health_LeavesOutTheCloudLinkCheck_AndConnectionsUnlessCredentialsAreAllowed()
    {
        JsonObject Health() => new()
        {
            ["checks"] = new JsonArray(
                new JsonObject { ["id"] = "disk" }, new JsonObject { ["id"] = "cloudLink" }, new JsonObject { ["id"] = "connections" }),
        };
        string[] Ids(JsonObject h) => [.. h["checks"]!.AsArray().Select(c => c!["id"]!.GetValue<string>())];
        var off = Health();
        RemoteAccess.ShapeResult("ops.doctor", off, showCode: true, RemoteAccess.Full, CloudAllows.None);
        Assert.Equal(["disk"], Ids(off));
        var on = Health();
        RemoteAccess.ShapeResult("ops.doctor", on, showCode: true, RemoteAccess.Full, new CloudAllows(Credentials: true));
        Assert.Equal(["disk", "connections"], Ids(on));
        var visitor = Health();
        RemoteAccess.ShapeResult("ops.doctor", visitor, showCode: true, RemoteAccess.Read, CloudAllows.All);
        Assert.Equal(["disk"], Ids(visitor));
    }

    [Fact]
    public void Permit_IsTheWindow_OrAFullCloudViewerUnderTheGroup()
    {
        Assert.True(CloudAllows.Permit(Actor.Window, CloudGroup.Backups));
        Assert.True(CloudAllows.Permit(Actor.CloudViewer("o", allows: new CloudAllows(Backups: true)), CloudGroup.Backups));
        Assert.False(CloudAllows.Permit(Actor.CloudViewer("o", allows: new CloudAllows(Logs: true)), CloudGroup.Backups));
        Assert.False(CloudAllows.Permit(Actor.CloudViewer("v", "read", allows: CloudAllows.All), CloudGroup.Backups));
        Assert.False(CloudAllows.Permit(new Actor(Actor.Agent, "a/b"), CloudGroup.Backups));
        Assert.False(CloudAllows.Permit(null, CloudGroup.Backups));
    }

    [Fact]
    public void TheSettings_KeepHostTerminalsUnderItsName_AndEveryOtherGroupButWorkStatisticsOffUntilTurnedOn()
    {
        var old = JsonSerializer.Deserialize<LinkSettings>("""{"url":"https://s.test","instanceId":"i","secret":"s","allowHostTerminals":true}""",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(new CloudAllows(HostPrograms: true, WorkStats: true), old.Allows);
        Assert.True(old.ShowCode);
        var all = old.WithAllows(CloudAllows.All);
        Assert.Equal(CloudAllows.All, all.Allows);
        Assert.True(all.AllowHostTerminals);
    }

    [Fact]
    public async Task SetAllows_ChangesTheNamedGroups_IsKept_AndShownInTheStatus()
    {
        using var dir = new TempDb();
        Attach(dir.Dir, new CloudAllows(HostPrograms: true));
        await using (var link = new CloudLink(dir.Dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents()))
        {
            link.SetAllows(new JsonObject { ["backups"] = true, ["logs"] = true, ["hostPrograms"] = false, ["unknown"] = true });
            Assert.Equal(new CloudAllows(Backups: true, Logs: true), link.Allows);
            var status = link.Status();
            Assert.False(status["allowHostTerminals"]!.GetValue<bool>());
            Assert.True(status["allows"]!["backups"]!.GetValue<bool>());
            Assert.False(status["allows"]!["installs"]!.GetValue<bool>());
        }
        await using var again = new CloudLink(dir.Dir, (_, _, _) => Task.FromResult<JsonNode?>(null), new AppEvents());
        Assert.Equal(new CloudAllows(Backups: true, Logs: true), again.Allows);
    }

    [Fact]
    public async Task ARelayedCall_RunsAsAViewerCarryingTheGroups()
    {
        using var dir = new TempDb();
        Attach(dir.Dir, new CloudAllows(Installs: true));
        Actor? seen = null;
        await using var link = new CloudLink(dir.Dir, (_, _, _) => { seen = Actor.Current; return Task.FromResult<JsonNode?>(new JsonObject()); }, new AppEvents());
        var reply = await AnswerAsync(link, "git.install", null, "full");
        Assert.Null(reply["error"]);
        Assert.Equal(Actor.Cloud, seen!.Via);
        Assert.Equal(new CloudAllows(Installs: true), seen.CloudAllows);
        var refused = await AnswerAsync(link, "ops.backupNow", null, "full");
        Assert.Equal(CloudAllows.Refusal(CloudGroup.Backups), refused["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheOverview_TellsAFullViewerWhichGroupsAreAllowed_AndAVisitorNone()
    {
        using var dir = new TempDb();
        Attach(dir.Dir, new CloudAllows(HostPrograms: true, Backups: true));
        await using var link = new CloudLink(dir.Dir, (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject { ["needsYou"] = 0 }), new AppEvents());
        var full = (await AnswerAsync(link, "app.overview", null, "full"))["result"]!["cloudAllows"]!;
        Assert.Equal(CloudAllows.Groups.Select(CloudAllows.Key), full.AsObject().Select(kv => kv.Key));
        Assert.True(full["hostPrograms"]!.GetValue<bool>());
        Assert.True(full["backups"]!.GetValue<bool>());
        Assert.False(full["installs"]!.GetValue<bool>());
        var visitor = (await AnswerAsync(link, "app.overview", null, "read"))["result"]!["cloudAllows"]!;
        Assert.All(visitor.AsObject(), kv => Assert.False(kv.Value!.GetValue<bool>()));
        Assert.Null((await AnswerAsync(link, "board.list", null, "full"))["result"]!["cloudAllows"]);
    }

    [Fact]
    public async Task ASecretTypedInTheCloud_NeverReachesTheAuditLog()
    {
        using var dir = new TempDb();
        Attach(dir.Dir, new CloudAllows(Credentials: true));
        const string secret = "sk-ant-test-0123456789-very-secret";
        var logged = new List<string>();
        await using var link = new CloudLink(dir.Dir, (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true }), new AppEvents(), logged.Add);
        await AnswerAsync(link, "credentials.setAnthropicApiKey", new JsonObject { ["key"] = secret }, "full");
        await AnswerAsync(link, "integrations.connectionSave", new JsonObject { ["name"] = "gh", ["secrets"] = new JsonObject { ["token"] = secret } }, "full");
        var audit = await File.ReadAllTextAsync(link.AuditFile, Ct);
        Assert.Contains("credentials.setAnthropicApiKey\tdone", audit);
        Assert.DoesNotContain(secret, audit);
        Assert.All(logged, l => Assert.DoesNotContain(secret, l));
    }

    private static void Attach(string dir, CloudAllows allows) =>
        File.WriteAllText(Path.Combine(dir, "cloud-link.json"), JsonSerializer.Serialize(
            new LinkSettings("https://site.test", "i1", "s1", "pc", "org", "wg").WithAllows(allows), new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    private static async Task<JsonObject> AnswerAsync(CloudLink link, string method, JsonObject? p, string access)
    {
        JsonObject? sent = null;
        var call = new JsonObject { ["type"] = "call", ["session"] = "s1", ["id"] = 1, ["method"] = method, ["params"] = p, ["user"] = "owner@example.test", ["access"] = access };
        await link.AnswerAsync(call, m => { sent = m; return Task.CompletedTask; }, Ct);
        return sent!;
    }
}
