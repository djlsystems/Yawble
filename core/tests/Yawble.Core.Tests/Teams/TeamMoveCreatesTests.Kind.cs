using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The kind of a move (whether it creates Connections) is fixed with the key, on both computers.</summary>
public partial class TeamMoveCreatesTests
{
    private static async Task<string> MoveChangedAsync(Func<Task> act) => (await Assert.ThrowsAsync<MoveRefusal>(act)).Code;

    [Fact]
    public async Task TheTarget_KeepsTheKindWithTheKey_AndShowsTheCodeOfThatKind()
    {
        var m = await NewMove();
        var key = (await m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true, creates: true))["secretsKey"]!.GetValue<string>();
        var shown = Assert.Single(m.In.PendingKeyCodes())["code"]!.GetValue<string>();
        Assert.Equal(TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(key), true), shown);
        Assert.NotEqual(TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(key), false), shown);
        // The same kind again: the same key.
        Assert.Equal(key, (await m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true, creates: true))["secretsKey"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothComputersRows_SayTheKindTheirCodeWasMadeFor_AlsoAfterAMessageOfTheOtherKind(bool creates)
    {
        var m = await NewMove();
        var key = (await m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true, creates: creates))["secretsKey"]!.GetValue<string>();
        await m.Out.KeyCheckAsync(MoveId, key, m.Uid, m.TargetName, Ct, creates);
        async Task AssertRows()
        {
            var code = TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(key), creates);
            foreach (var row in new[] { Assert.Single(m.In.PendingKeyCodes()), Assert.Single(await m.Out.PendingKeyChecksAsync(Ct)) })
                Assert.Equal((code, creates), (row["code"]!.GetValue<string>(), row["creates"]!.GetValue<bool>()));
        }
        await AssertRows();

        Assert.Equal("move_changed", await MoveChangedAsync(() => m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true, creates: !creates)));
        Assert.Equal("move_changed", await MoveChangedAsync(() => m.Out.KeyCheckAsync(MoveId, key, m.Uid, m.TargetName, Ct, !creates)));
        await AssertRows();
    }

    [Fact]
    public async Task TheKindChangedOnTheTarget_IsRefusedAtThePreviewAndTheImport_BeforeAnythingIsDownloadedOrWritten()
    {
        var m = await NewMove();
        var key = (await m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true, creates: true))["secretsKey"]!.GetValue<string>();
        Assert.Equal("move_changed", await MoveChangedAsync(() => m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true)));
        Assert.Equal("move_changed", await MoveChangedAsync(() => m.In.PreviewAsync(m.Uid, null, Ct, MoveId)));
        Assert.Equal("move_changed", await MoveChangedAsync(() => m.In.ImportAsync(MoveId, Convert.ToBase64String(new byte[32]), 10, 1, "x")));
        Assert.Equal("none", m.In.StateOf(MoveId));
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.Empty(m.Cloud.Readies);
        // The key is still the one that was shown, and the move of that kind still starts.
        Assert.True(m.In.HoldsSecretsKey(MoveId));
        Assert.Equal(key, (await m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true, creates: true))["secretsKey"]!.GetValue<string>());
        // A preview of another move, or with no move id, is not held to this key.
        Assert.False((await m.In.PreviewAsync(m.Uid, null, Ct)).ContainsKey("secretsKey"));
    }

    [Fact]
    public async Task TheKindChangedOnThePlainTarget_IsRefusedAtThePreviewAndTheImport()
    {
        var m = await NewMove();
        await m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true);
        Assert.Equal("move_changed", await MoveChangedAsync(() => m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true, creates: true)));
        Assert.Equal("move_changed", await MoveChangedAsync(() => m.In.ImportAsync(MoveId, Convert.ToBase64String(new byte[32]), 10, 1, "x", links: true)));
        Assert.Equal("none", m.In.StateOf(MoveId));
    }

    [Fact]
    public async Task TheKindChangedThroughTheMessages_IsRefusedOnBothSides_WithMoveChanged()
    {
        var m = await NewMove();
        var key = await ConfirmedKey(m);
        Assert.NotNull(key);
        await Freeze(m);
        var frozen = m.Out.StateOf(MoveId);
        // The source confirmed a creating move; the cloud now says it creates nothing.
        var export = await m.ToSource("teams.moveExport", ("secretsKey", key), ("links", false));
        Assert.False(export["ok"]!.GetValue<bool>());
        Assert.Equal("move_changed", export["reason"]!.GetValue<string>());
        Assert.Equal(frozen, m.Out.StateOf(MoveId));
        var check = await m.ToSource("teams.moveKeyCheck", ("secretsKey", key), ("teamUid", m.Uid));
        Assert.Equal("move_changed", check["reason"]!.GetValue<string>());
        // The target holds the creating key; a message of the other kind is refused too.
        var preview = await m.ToTarget("teams.movePreview", ("role", "target"), ("teamUid", m.Uid), ("includeSecrets", true));
        Assert.Equal("move_changed", preview["reason"]!.GetValue<string>());
        var import = await m.ToTarget("teams.moveImport", ("contentKey", Convert.ToBase64String(new byte[32])), ("bytes", 10L), ("parts", 1), ("manifestHash", "x"));
        Assert.Equal("move_changed", import["reason"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnHonestMoveWithSecrets_OfEitherKind_StillWorks(bool links)
    {
        var m = await NewMove();
        await Send(m, secrets: true, links: links);
        var ready = await Receive(m, links);
        Assert.True(ready!.Ok, string.Join(", ", ready.Failed));
    }
}
