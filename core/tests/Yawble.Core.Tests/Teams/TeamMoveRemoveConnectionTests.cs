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

    // ---- a Connection that signs in through a provider

    private static readonly (string Key, string Value)[] SignInFields =
    [
        ("client_id", "client-1"), ("authorize_endpoint", "https://login.example.com/authorize"), ("token_endpoint", "https://login.example.com/token"), ("resource", "https://drive.example.com/"),
    ];

    /// <summary>One API with such a Connection; with <paramref name="oldForm"/> the record holds only its name and kind, written out here on purpose.</summary>
    private static async Task<MoveRig> SignInMoved(bool oldForm)
    {
        var r = await MoveRig.Start(Ct);
        r.SrcApi("Files", "https://drive.example.com", r.SrcConn("Drive", "oauth", MoveRig.FieldsJson([.. SignInFields.Select(f => (f.Key, false, (string?)f.Value))])));
        r.Apply();
        var old = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("[\"connections\",\"Drive\",\"oauth\"]"))).ToLowerInvariant();
        Assert.Equal(0, r.TargetCount("SELECT count(*) FROM move_created WHERE fingerprint = $f", ("$f", old)));
        if (oldForm) r.Target("UPDATE move_created SET fingerprint = $f WHERE type = 'connection'", ("$f", old));
        return r;
    }

    [Theory]
    [InlineData("untouched", false, false)]
    [InlineData("refreshed", false, false)]
    [InlineData("signed in", false, true)]
    [InlineData("client_id", false, true)]
    [InlineData("authorize_endpoint", false, true)]
    [InlineData("token_endpoint", false, true)]
    [InlineData("resource", false, true)]
    [InlineData("untouched", true, false)]
    [InlineData("refreshed", true, false)]
    [InlineData("signed in", true, true)]
    [InlineData("client_id", true, false)]   // the old form cannot show it
    public async Task AProviderSignIn_IsKeptWhenThePersonTookItOverOrItLeadsElsewhere_NotForARefresh(string what, bool oldForm, bool kept)
    {
        await using var r = await SignInMoved(oldForm);
        var id = r.TargetCount("SELECT id FROM connections WHERE name = 'Drive'");
        // As the move made them: the plain fields a refresh and an edit find in the row.
        var made = r.TargetConnections.Get(id)!.Fields.Where(f => !f.Secret).Select(f => new Yawble.Core.Connections.ConnectionField(f.Key, f.Label, false, f.Shown)).ToList();
        Assert.Equal("client-1", made.Single(f => f.Key == "client_id").Value);
        Assert.Equal("", made.Single(f => f.Key == "token_endpoint").Value);   // dropped by the cleaning, so it is an open field here
        void Tokens(bool takeOver) => r.TargetConnections.Save(id, "Drive",
            [new("access_token", "Access token", true, null), .. made, new("granted_scopes", "Granted scopes", false, "files"), new("expires_at", "Expires at", false, "later")],
            new Dictionary<string, string> { ["access_token"] = "access-value-0014" }, "oauth", keepStatus: true, takeOver: takeOver);
        switch (what)
        {
            case "untouched": break;
            case "refreshed": Tokens(takeOver: false); r.TargetConnections.MarkStatus(id, "works", null); break;
            case "signed in": Tokens(takeOver: true); break;
            // The mark stays on: what keeps it is the field.
            default: r.TargetConnections.Save(id, "Drive", [.. made.Select(f => f.Key == what ? f with { Value = "https://other.example.com/x" } : f)], new Dictionary<string, string>()); break;
        }
        Assert.Equal(kept ? TeamMoveCreated.KeptChanged : null, Keep(r, TeamLinks.Connection, "Drive"));

        var result = r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);

        Assert.Contains("Files", result.Removed);
        Assert.Equal(kept ? [("Drive", TeamMoveCreated.KeptChanged)] : [], result.Kept.Select(k => (k.Name, k.Why)));
        Assert.Equal(kept ? 1 : 0, r.TargetCount("SELECT count(*) FROM connections"));
        Assert.Equal(what == "signed in" ? 1 : 0, r.TargetStore.Keys.Count());
    }

    [Fact]
    public async Task ASecretTypedIntoAnotherKindOfConnection_DoesNotKeepItFromRemove()
    {
        await using var r = await Moved();
        var id = r.TargetCount("SELECT id FROM connections WHERE name = 'Key'");
        r.TargetConnections.Save(id, "Key", [new("token", "token", true, null)], new Dictionary<string, string> { ["token"] = "key-value-0015" }, takeOver: true);

        var result = r.Created.Remove(MoveRig.MoveId, r.TargetTeam, DateTimeOffset.UtcNow);

        Assert.Empty(result.Kept);
        Assert.Empty(r.TargetStore.Keys);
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
