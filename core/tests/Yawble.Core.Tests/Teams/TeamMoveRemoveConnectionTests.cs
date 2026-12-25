using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Which Connection an API uses is part of what Remove compares: another one chosen by the person keeps the API, a sign-in, a refresh, a test or a
/// CLI that was looked for does not, and a record of the form without the Connection still counts as unchanged.
/// </summary>
public class TeamMoveRemoveConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<MoveRig> Moved()
    {
        var r = await MoveRig.Start(Ct);
        r.SrcApi("Orders", "https://orders.example.com", r.SrcConn("Key", "secret", MoveRig.FieldsJson(("token", true, null))));
        r.SrcApi("Portal", "https://portal.example.com/app", r.SrcConn("Login", "website"), kind: "website");
        r.SrcApi("Bare", "https://bare.example.com");
        var drive = r.SrcConn("Drive", "oauth", MoveRig.FieldsJson(("client_id", false, "client-1")));
        r.SrcApi("Files", "https://files.example.com", drive);
        r.SrcApi("Sheets", "https://sheets.example.com", drive);
        r.SrcCli("gh");
        r.Apply();
        return r;
    }

    private static string? Keep(MoveRig r, string type, string name) => r.Created.Preview(MoveRig.MoveId, r.TargetTeam).Single(i => i.Type == type && i.Name == name).Keep;

    private static Task Save(MoveRig r, string method, params (string, JsonNode?)[] p) =>
        r.TargetIntegrations.DispatchAsync("integrations." + method, new JsonObject(p.Select(x => KeyValuePair.Create(x.Item1, x.Item2))), Ct);

    [Theory]
    [InlineData("another")]
    [InlineData("none")]
    [InlineData("a first one")]
    [InlineData("deleted")]
    [InlineData("website")]
    public async Task AnotherConnectionChosenByThePerson_KeepsTheApi(string what)
    {
        await using var r = await Moved();
        var (type, name) = what switch { "website" => (TeamLinks.Website, "Portal"), "a first one" => (TeamLinks.Api, "Bare"), _ => (TeamLinks.Api, "Orders") };
        // A save of the same settings is no edit, so what keeps the entry below is its Connection.
        if (type == TeamLinks.Website) await Save(r, "apiSave", ("name", name), ("kind", "website"));
        Assert.Null(Keep(r, type, name));
        switch (what)
        {
            case "another": await Save(r, "apiSave", ("name", name), ("connectionId", r.Conn(r.TargetDb, "Mine"))); break;
            case "none": await Save(r, "apiSave", ("name", name), ("connectionId", null)); break;
            case "a first one": await Save(r, "apiSave", ("name", name), ("connectionId", r.Conn(r.TargetDb, "Mine"))); break;
            case "deleted": r.TargetConnections.Remove(r.TargetCount("SELECT id FROM connections WHERE name = 'Key'")); break;
            default: await Save(r, "apiSave", ("name", name), ("kind", "website"), ("connectionId", r.Conn(r.TargetDb, "Mine", "website"))); break;
        }
        Assert.Equal(TeamMoveCreated.KeptChanged, Keep(r, type, name));

        var result = r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);
        Assert.Equal((type, name, TeamMoveCreated.KeptChanged), Assert.Single(result.Kept.Select(k => (k.Type, k.Name, k.Why))));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM apis"));
    }

    [Fact]
    public async Task WhatIsNoEdit_KeepsNothing_ASaveOfTheSame_ASignInWithANewConnection_AndACliThatWasFound()
    {
        await using var r = await Moved();
        await Save(r, "apiSave", ("name", "Orders"), ("connectionId", r.TargetCount("SELECT connection_id FROM apis WHERE name = 'Orders'")));
        // Two APIs share the sign-in, so signing one of them in again makes a Connection of its own and puts it in the place of the shared one.
        var own = r.Conn(r.TargetDb, "Files sign-in", "oauth");
        r.Target("UPDATE apis SET connection_id = $c, updated_at = 'later' WHERE name = 'Files'", ("$c", own));
        r.Target("UPDATE integrations SET path = $p, version = '2', status = 'signed in', manifest = 'help' WHERE name = 'gh'", ("$p", "/usr/bin/gh"));

        var result = r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);

        Assert.Empty(result.Kept);
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM apis") + r.TargetCount("SELECT count(*) FROM integrations"));
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM connections WHERE id = $i", ("$i", own)));   // the person's own stays
        Assert.Equal(1, r.TargetCount("SELECT count(*) FROM connections"));
    }

    // ---- a record made before the Connection was part of the fingerprint

    /// <summary>The form a record had then, written out here on purpose: [table, name, kind, address, docs, sign-in, hash of the actions].</summary>
    private static string OldForm(string name, string kind, string url)
    {
        static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return Hash($"[\"apis\",\"{name}\",\"{kind}\",\"{url}\",null,null,\"{Hash("[]")}\"]");
    }

    private static async Task<MoveRig> MovedBefore()
    {
        var r = await Moved();
        foreach (var (name, kind, url) in new[] { ("Orders", "http", "https://orders.example.com"), ("Portal", "website", "https://portal.example.com/app"), ("Bare", "http", "https://bare.example.com"),
                     ("Files", "http", "https://files.example.com"), ("Sheets", "http", "https://sheets.example.com") })
        {
            var old = OldForm(name, kind, url);
            Assert.Equal(0, r.TargetCount("SELECT count(*) FROM move_created WHERE fingerprint = $f", ("$f", old)));
            r.Target("UPDATE move_created SET fingerprint = $f WHERE name = $n AND type IN ('api', 'website')", ("$f", old), ("$n", name));
        }
        return r;
    }

    [Fact]
    public async Task ARecordOfTheOldForm_IsNotTakenForAnEdit_AndEverythingIsRemoved()
    {
        await using var r = await MovedBefore();
        Assert.All(r.Created.Preview(MoveRig.MoveId, r.TargetTeam), i => Assert.Null(i.Keep));
        var result = r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);
        Assert.Empty(result.Kept);
        Assert.Equal(0, r.TargetCount("SELECT (SELECT count(*) FROM apis) + (SELECT count(*) FROM connections) + (SELECT count(*) FROM move_created)"));
    }

    [Fact]
    public async Task ARecordOfTheOldForm_StillShowsAnEditedAddress_ButNotAnotherConnection()
    {
        await using var r = await MovedBefore();
        r.Target("UPDATE apis SET connection_id = NULL WHERE name = 'Orders'");
        Assert.Null(Keep(r, TeamLinks.Api, "Orders"));
        r.Target("UPDATE apis SET base_url = 'https://edited.example.com' WHERE name = 'Orders'");
        Assert.Equal(TeamMoveCreated.KeptChanged, Keep(r, TeamLinks.Api, "Orders"));
    }
}
