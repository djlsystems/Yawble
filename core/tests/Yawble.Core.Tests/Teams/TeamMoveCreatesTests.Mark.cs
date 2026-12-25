using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>A move never writes a secret by name into a Connection that another move made and the person has not taken over.</summary>
public partial class TeamMoveCreatesTests
{
    private const string Tail = "0123456789abcdef0123456789ab";

    /// <summary>A second (or third) computer sending to the SAME new computer: its own team, Connections and values, its own move.</summary>
    private async Task<Move> NewMoveOn(Pc target, string id, string targetName, string pcName, string valueSuffix)
    {
        var (source, team, uid) = await Source(pcName, valueSuffix);
        var cloud = new Cloud();
        var moveOut = new TeamMoveSource(source.Engine, cloud, Path.Combine(source.Root, "data", "moves")) { ProgressInterval = TimeSpan.Zero };
        var moveIn = NewTargetMove(target, cloud);
        Move m = null!;
        m = new Move
        {
            Source = source, Target = target, TeamId = team, Uid = uid, Cloud = cloud, Id = id, TargetName = targetName, Out = moveOut, In = moveIn,
            SourceLink = new TeamMoveLink(moveOut, () => true, l => m.LinkLog.Add(l), null, () => m.SourceConfirmed),
            TargetLink = TargetLinkOf(target, cloud, moveIn, () => m),
        };
        return m;
    }

    private static readonly string[] Planted = ["Calendar account", "Gmail", "Twilio account"];

    private static void AssertHoldNoSecret(Pc target)
    {
        foreach (var name in Planted)
        {
            var view = target.Connections.List().Single(c => c.Name == name);
            Assert.Empty(target.Connections.Secrets(view.Id));
            Assert.All(view.Fields.Where(f => f.Secret), f => Assert.False(f.Set));
        }
    }

    [Fact]
    public async Task AHostileCreatingImportPlantsAConnection_AndNoLaterPlainMoveWithSecretsWritesIntoIt()
    {
        var target = await NewPc("target");

        // the hostile creating import: it makes Connections with the names the real team uses, empty
        var plant = await NewMoveOn(target, "plnt" + Tail, "Planted", "source", "");
        await Send(plant, secrets: false, links: true);
        Assert.True((await Receive(plant, links: true))!.Ok);
        foreach (var name in Planted) Assert.True(target.Connections.MadeByMove(target.Connections.List().Single(c => c.Name == name).Id));
        AssertHoldNoSecret(target);

        // the real move with Include secrets, `links: false` to both sides: the key code and the package code match
        var real = await NewMoveOn(target, "real" + Tail, "Birch", "source2", "-real");
        await Send(real, secrets: true, links: false);
        var ready = await Receive(real, links: false);
        Assert.True(ready!.Ok, string.Join(", ", ready.Failed));
        AssertHoldNoSecret(target);
        Assert.True(ready.SecretsSetAgain >= 3, "Twilio account, Gmail and the sign-in of Calendar account are listed to set again");
        var listed = ReadyNames(target);
        Assert.All(Planted, n => Assert.Contains(listed, l => l.Contains(n, StringComparison.Ordinal)));
        AssertNoValue(target.AllLog, real.Source.AllLog, string.Join("\n", real.LinkLog), string.Join("\n", real.Cloud.Notes));

        // again, with other values on the old computer
        var again = await NewMoveOn(target, "rea2" + Tail, "Birch two", "source3", "-again");
        await Send(again, secrets: true, links: false);
        var second = await Receive(again, links: false);
        Assert.True(second!.Ok, string.Join(", ", second.Failed));
        AssertHoldNoSecret(target);
        Assert.Equal(ready.SecretsSetAgain, second.SecretsSetAgain);

        // the person opens one of them and saves it: the next move of the same name writes into it, and into no other
        var twilio = target.Connections.List().Single(c => c.Name == "Twilio account");
        target.Connections.Save(twilio.Id, twilio.Name, twilio.Fields.Select(f => new Yawble.Core.Connections.ConnectionField(f.Key, f.Label, f.Secret, f.Secret ? null : f.Shown)).ToList(),
            new Dictionary<string, string>(), takeOver: true);
        var third = await NewMoveOn(target, "rea3" + Tail, "Birch three", "source4", "-third");
        await Send(third, secrets: true, links: false);
        Assert.True((await Receive(third, links: false))!.Ok);
        Assert.Equal(TwilioToken + "-third", target.SecretOf("Twilio account", "token"));
        Assert.Null(target.SecretOf("Gmail", "password"));
        Assert.Null(target.SecretOf("Calendar account", "access_token"));
    }

    private static List<string> ReadyNames(Pc pc)
    {
        using var c = Yawble.Core.Storage.Db.Open(pc.Db.ConnectionString);
        return c.Query("SELECT name FROM team_ready_items WHERE kind = 'secret' AND subject = 'connection';", r => r.GetString(0));
    }
}
