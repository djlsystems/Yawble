using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Connections;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A Connection of the move that the person has taken over (a key typed, an open field filled in, a sign-in) before the move is put back: it stays with its
/// secret, and so does the entry of the move that uses it. What nobody touched goes.
/// </summary>
public partial class TeamMoveCreatesTests
{
    /// <summary>A staged move without secrets; the Connection "Twilio account" has a field "account" that came without a value.</summary>
    private async Task<Move> ArrivedWithAnOpenField()
    {
        var m = await NewMove();
        m.Source.Sql("UPDATE connections SET fields = $f WHERE name = 'Twilio account'",
            ("$f", MoveRig.FieldsJson(("region", false, "us"), ("account", false, ""), ("token", true, null))));
        await Send(m, secrets: false);
        var ready = await Receive(m);
        Assert.True(ready!.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        Assert.Equal((1, 2, 1, 3, 6), Here(m));
        return m;
    }

    private static long IdOf(Move m, string connection) => m.Target.Connections.List().Single(c => c.Name == connection).Id;

    /// <summary>The save of the window's Connection form.</summary>
    private static Task SaveTwilio(Move m, string account, string? token)
    {
        static JsonObject Field(string key, bool secret, string? value) => new() { ["key"] = key, ["label"] = key, ["secret"] = secret, ["value"] = value };
        return m.Target.Integrations.DispatchAsync("integrations.connectionSave", new JsonObject
        {
            ["id"] = IdOf(m, "Twilio account"), ["name"] = "Twilio account",
            ["fields"] = new JsonArray(Field("region", false, "us"), Field("account", false, account), Field("token", true, null)),
            ["secrets"] = token is null ? new JsonObject() : new JsonObject { ["token"] = token },
        }, Ct);
    }

    /// <summary>What a completed sign-in saves, into the move's Connection or (null) a new one.</summary>
    private static long SignIn(Move m, long? into, string name) =>
        m.Target.Connections.Save(into, name, [new ConnectionField("access_token", "Access token", true, null), new ConnectionField("client_id", "Client id", false, "client-1")],
            new Dictionary<string, string> { ["access_token"] = TokenHere }, "oauth", takeOver: true).Id;

    /// <summary>The move is put back: by the cloud's cancel, or at the connect after a stop in the middle of it.</summary>
    private static async Task PutBack(Move m, bool cloudCancels)
    {
        if (cloudCancels) Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
        else
        {
            ChangeRecord(m, r => r["state"] = "importing");
            Restart(m);
            await Connect(m, MoveId);
        }
        Assert.Equal("restored", m.In.StateOf(MoveId));
    }

    [Theory]
    [InlineData("key", false)]
    [InlineData("key", true)]
    [InlineData("open field", false)]
    [InlineData("open field", true)]
    [InlineData("sign-in", false)]
    [InlineData("sign-in", true)]
    [InlineData("mailbox password", false)]
    [InlineData("mailbox password", true)]
    public async Task AConnectionThePersonTookOver_IsKeptWithItsSecretAndTheEntryThatUsesIt_AndNamed_AndTheRestGoes(string what, bool cloudCancels)
    {
        var m = await ArrivedWithAnOpenField();
        var (entry, connection) = what switch { "sign-in" => ("Calendar", "Calendar account"), "mailbox password" => ("Gmail", "Gmail"), _ => ("Twilio", "Twilio account") };
        switch (what)
        {
            case "key": await SaveTwilio(m, "", TokenHere); break;
            case "open field": await SaveTwilio(m, "account-7", null); break;
            case "sign-in": SignIn(m, IdOf(m, connection), connection); break;
            default: m.Target.Connections.Save(IdOf(m, connection), connection, MailFields(), new Dictionary<string, string> { ["password"] = TokenHere }, takeOver: true); break;
        }

        await PutBack(m, cloudCancels);

        void AssertKept()
        {
            Assert.Equal(what == "mailbox password" ? (0, 0, 1, 1, 0) : (0, 1, 0, 1, 0), Here(m));
            var table = what == "mailbox password" ? "email_integrations" : "apis";
            Assert.Equal(1, m.Target.Count($"SELECT count(*) FROM {table} e JOIN connections k ON k.id = e.connection_id WHERE e.name = $e AND k.name = $k", ("$e", entry), ("$k", connection)));
            if (what == "open field")
                Assert.Equal("account-7", Assert.Single(m.Target.Connections.List()).Fields.Single(f => f.Key == "account").Shown);
            else
                Assert.Equal(TokenHere, m.Target.SecretOf(connection, what switch { "sign-in" => "access_token", "mailbox password" => "password", _ => "token" }));
            Assert.Single(Audited(m.Target, "teams.moveTakenBack"),
                a => a.Outcome.StartsWith($"kept: {entry} (it was changed since the move), {connection} (it was changed since the move); removed: ", StringComparison.Ordinal));
        }
        AssertKept();
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.Contains($"{connection}: changed since the move: kept", StringComparison.Ordinal));
        AssertNoValue(m.Target.AllLog);

        // It is the person's now: the next connect does not come back to it.
        await Connect(m);
        AssertKept();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASignInThatMadeAConnectionOfItsOwn_KeepsTheApiItWasPutInto_AndTheMovesUnusedOneGoes(bool cloudCancels)
    {
        var m = await ArrivedWithAnOpenField();
        var own = SignIn(m, null, "Calendar sign-in");
        m.Target.Sql("UPDATE apis SET connection_id = $c WHERE name = 'Calendar'", ("$c", own));

        await PutBack(m, cloudCancels);

        Assert.Equal((0, 1, 0, 1, 0), Here(m));
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM apis WHERE name = 'Calendar' AND connection_id = $c", ("$c", own)));
        Assert.Equal(TokenHere, m.Target.SecretOf("Calendar sign-in", "access_token"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenNothingWasTouched_EverythingTheMoveMadeGoes(bool cloudCancels)
    {
        var m = await Arrived();
        // A test and a refresh are not the person's.
        m.Target.Connections.MarkStatus(IdOf(m, "Twilio account"), "works", null);
        m.Target.Connections.Save(IdOf(m, "Calendar account"), "Calendar account", [new ConnectionField("access_token", "Token", true, null), new ConnectionField("expires_at", "Expires at", false, "later")],
            new Dictionary<string, string> { ["access_token"] = TokenHere }, keepStatus: true);

        await PutBack(m, cloudCancels);

        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.DoesNotContain(Audited(m.Target, "teams.moveTakenBack"), a => a.Outcome.Contains("kept", StringComparison.Ordinal));
    }
}
