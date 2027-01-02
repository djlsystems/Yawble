using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Tests.Tasks;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The comparison of the two computers' keys and the send question, on two computers that hear only what a cloud passes on:
/// Harbor, which holds the team Alpha, and Lantern. The cloud's messages go through each computer's real link.
/// </summary>
public class TeamMovePairTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string First = "move-first-0123456789";
    private const string Later = "move-later-0123456789";

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "movepair-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly List<Func<ValueTask>> _later = [];
    private readonly ManualClock _clock = new();

    public void Dispose()
    {
        foreach (var close in Enumerable.Reverse(_later)) close().AsTask().GetAwaiter().GetResult();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2027, 1, 12, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Cloud : ITeamMoveCloud, ITeamMoveTargetCloud
    {
        public List<(string MoveId, bool Confirmed)> Pairs { get; } = [];
        public List<(string MoveId, bool Same)> Keys { get; } = [];
        public List<MoveReady> Readies { get; } = [];

        public Task<IReadOnlyList<int>> BeginTransferAsync(string moveId, long storedBytes, int parts, CancellationToken ct) => throw new NotSupportedException();
        public Task PutPartAsync(string moveId, int n, byte[] stored, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<int>> SealAsync(string moveId, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> GetPartAsync(string moveId, int n, CancellationToken ct) => throw new NotSupportedException();
        public void Progress(string moveId, string state, long done, long total, string? note) { }
        public void Uploaded(MoveUploaded uploaded) { }
        public void KeyAnswered(string moveId, bool same) => Keys.Add((moveId, same));
        public void PairAnswered(string moveId, bool confirmed) => Pairs.Add((moveId, confirmed));
        public void Ready(MoveReady ready) => Readies.Add(ready);
    }

    private sealed class Pc
    {
        public required string Name { get; init; }
        public required TempDb Db { get; init; }
        public required BusEngine Engine { get; init; }
        public required string Root { get; init; }
        public required ManualClock Clock { get; init; }
        public Connections.MemoryCredentialStore Store { get; } = new();
        public Cloud Cloud { get; } = new();
        public List<string> Log { get; } = [];
        public TeamMoveIdentity Identity { get; private set; } = null!;
        public TeamMoveSource Source { get; private set; } = null!;
        public TeamMoveTarget Target { get; private set; } = null!;
        public TeamMoveLink Link { get; private set; } = null!;

        public string OutDir => Path.Combine(Root, "data", "team-moves");
        public string InDir => Path.Combine(Root, "data", "team-moves-in");

        /// <summary>A new process over the same files and the same store.</summary>
        public void Restart()
        {
            Identity = new TeamMoveIdentity(Store, Path.Combine(Root, "data"), Clock, () => Name, Log.Add);
            Source = new TeamMoveSource(Engine, Cloud, OutDir, Identity) { ProgressInterval = TimeSpan.Zero, Clock = Clock, ComputerName = Name };
            Target = new TeamMoveTarget(Engine, Cloud, InDir, null, Log.Add, Identity) { ProgressInterval = TimeSpan.Zero, Clock = Clock };
            Link = new TeamMoveLink(Source, () => true, Log.Add, Target, () => true);
            Engine.MovesOut = Source;
            Engine.MovesIn = Target;
        }

        public string Key => Convert.ToBase64String(Identity.Key().PublicKey);

        public async Task<JsonObject> Send(string type, string moveId, JsonObject? more = null)
        {
            var message = new JsonObject { ["type"] = type, ["id"] = "m", ["moveId"] = moveId };
            foreach (var (k, v) in more ?? []) message[k] = v?.DeepClone();
            return await Link.HandleAsync(message, Ct);
        }

        public async Task<List<JsonObject>> SourceRows() =>
            [.. await Source.PendingPairChecksAsync(Ct), .. await Source.PendingKeyChecksAsync(Ct)];

        public List<JsonObject> TargetRows() => [.. Target.PendingPairChecks(), .. Target.PendingKeyCodes()];
    }

    private async Task<Pc> NewPc(string name, bool team)
    {
        var db = new TempDb();
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false }) { DrainPoll = TimeSpan.FromMilliseconds(10) };
        engine.Audit = new AuditLog(db.ConnectionString);
        _later.Add(() => { db.Dispose(); return ValueTask.CompletedTask; });
        _later.Add(engine.DisposeAsync);
        var pc = new Pc { Name = name, Db = db, Engine = engine, Root = root, Clock = _clock };
        engine.UseSecretStores(new TeamEnvVault(pc.Store), new Yawble.Core.Connections.ConnectionService(pc.Store, db.ConnectionString));
        await engine.StartAsync(Ct);
        if (team) await engine.CreateTeamAsync("Alpha", ct: Ct);
        pc.Restart();
        return pc;
    }

    private async Task<(Pc Harbor, Pc Lantern, string Uid)> Computers()
    {
        var harbor = await NewPc("Harbor", team: true);
        var lantern = await NewPc("Lantern", team: false);
        return (harbor, lantern, (await harbor.Engine.TeamKeysAsync(Ct)).Single().Uid!);
    }

    private static bool Ok(JsonObject answer) => answer["ok"]!.GetValue<bool>();
    private static string Reason(JsonObject answer) => Ok(answer) ? "ok" : answer["reason"]!.GetValue<string>();
    private static string? Text(JsonObject o, string field) => o[field]?.GetValue<string>();

    // ------------------------------------------------------------------ what the cloud passes on

    private static Task<JsonObject> Keys(Pc harbor, string uid, string moveId) =>
        harbor.Send(TeamMoveLink.KeysType, moveId, new JsonObject { ["teamUid"] = uid });

    private static Task<JsonObject> Preview(Pc lantern, string uid, string moveId, string? sourceKey, string? commit, bool secrets = false) =>
        lantern.Send(TeamMoveLink.PreviewType, moveId, new JsonObject
        {
            ["role"] = "target", ["teamUid"] = uid, ["includeSecrets"] = secrets, ["sourceKey"] = sourceKey, ["sourceCommit"] = commit,
            ["sourceId"] = "harbor-id", ["sourceName"] = "Harbor", ["teamName"] = "Alpha",
        });

    private static JsonObject PairMessage(string uid, JsonObject preview, bool secrets = false) => new()
    {
        ["teamUid"] = uid, ["targetName"] = "Lantern", ["targetId"] = "lantern-id", ["targetKey"] = Text(preview, "moveKey"),
        ["challenge"] = Text(preview, "challenge"), ["targetPaired"] = preview["paired"]!.GetValue<bool>(), ["secrets"] = secrets,
    };

    private static Task<JsonObject> PairCheck(Pc lantern, string moveId, JsonObject pair) =>
        lantern.Send(TeamMoveLink.PairCheckType, moveId, new JsonObject { ["sourceRandom"] = Text(pair, "sourceRandom") });

    private sealed record Steps(JsonObject Keys, JsonObject Preview, JsonObject Pair);

    /// <summary>Steps 1 to 4, as a cloud sends them.</summary>
    private static async Task<Steps> Run(Pc harbor, Pc lantern, string uid, string moveId, bool secrets = false)
    {
        var keys = await Keys(harbor, uid, moveId);
        Assert.Equal("ok", Reason(keys));
        var preview = await Preview(lantern, uid, moveId, Text(keys, "moveKey"), Text(keys, "commit"), secrets);
        Assert.Equal("ok", Reason(preview));
        var pair = await harbor.Send(TeamMoveLink.PairType, moveId, PairMessage(uid, preview, secrets));
        Assert.Equal("ok", Reason(pair));
        if (pair["sourceRandom"] is not null) Assert.Equal("ok", Reason(await PairCheck(lantern, moveId, pair)));
        return new Steps(keys, preview, pair);
    }

    private static async Task<JsonObject> Row(Pc pc, string moveId, bool source) =>
        (source ? await pc.SourceRows() : pc.TargetRows()).Single(r => Text(r, "moveId") == moveId);

    private static async Task SameOnHarbor(Pc harbor, string moveId) =>
        Assert.True(await harbor.Source.AnswerPairAsync(moveId, true, Text(await Row(harbor, moveId, true), "code")!, Ct));

    private static async Task SameOnLantern(Pc lantern, string moveId) =>
        Assert.True(lantern.Target.AnswerPair(moveId, true, Text(await Row(lantern, moveId, false), "code")!));

    private static async Task SameOnBoth(Pc harbor, Pc lantern, string moveId)
    {
        await SameOnHarbor(harbor, moveId);
        await SameOnLantern(lantern, moveId);
    }

    private static Task<JsonObject> KeyCheck(Pc harbor, string uid, string moveId, JsonObject preview, string? signature = null, string? key = null) =>
        harbor.Send(TeamMoveLink.KeyCheckType, moveId, new JsonObject
        {
            ["secretsKey"] = key ?? Text(preview, "secretsKey"), ["secretsKeySignature"] = signature ?? Text(preview, "secretsKeySignature"),
            ["teamUid"] = uid, ["target"] = "Lantern",
        });

    private static Task<JsonObject> Begin(Pc harbor, string uid, string moveId, bool secrets = false) =>
        harbor.Send(TeamMoveLink.BeginType, moveId, new JsonObject { ["teamUid"] = uid, ["targetName"] = "Lantern", ["secrets"] = secrets });

    private static Task<JsonObject> Cancel(Pc pc, string moveId, string reason = "cancelled") =>
        pc.Send(TeamMoveLink.CancelType, moveId, new JsonObject { ["reason"] = reason });

    // ------------------------------------------------------------------ the first comparison

    [Fact]
    public async Task TheFirstMove_ShowsOneCodeInBothWindows_AndNothingBeginsBeforeSame()
    {
        var (harbor, lantern, uid) = await Computers();
        var steps = await Run(harbor, lantern, uid, First);
        Assert.False(steps.Preview["paired"]!.GetValue<bool>());
        Assert.False(steps.Pair["paired"]!.GetValue<bool>());

        var here = await Row(harbor, First, true);
        var there = await Row(lantern, First, false);
        Assert.Equal(Text(here, "code"), Text(there, "code"));
        Assert.Equal(("Alpha", "Lantern", lantern.Identity.Key().DeviceId, harbor.Identity.Key().DeviceId),
            (Text(here, "team"), Text(here, "target"), Text(here, "deviceId"), Text(here, "ownDeviceId")));
        Assert.Equal(("Alpha", "Harbor", harbor.Identity.Key().DeviceId, lantern.Identity.Key().DeviceId),
            (Text(there, "team"), Text(there, "source"), Text(there, "deviceId"), Text(there, "ownDeviceId")));
        foreach (var row in new[] { here, there })
        {
            Assert.True(row["pair"]!.GetValue<bool>());
            Assert.False(row["keyChanged"]!.GetValue<bool>() || row["otherAsks"]!.GetValue<bool>() || row["compareHint"]!.GetValue<bool>());
            Assert.Null(row["comparedBefore"]);
            Assert.Null(row["cloudName"]);
        }
        Assert.False(here["secrets"]!.GetValue<bool>());
        Assert.Null(there["secrets"]);

        Assert.Equal("pair_not_confirmed", Reason(await Begin(harbor, uid, First)));
        Assert.Equal("none", harbor.Source.StateOf(First));
        Assert.Equal("pair_changed",
            (await Assert.ThrowsAsync<MoveRefusal>(() => harbor.Source.AnswerPairAsync(First, true, "AAAAAAAAAAAAAAAAAAAA", Ct))).Code);
        Assert.Empty(harbor.Cloud.Pairs);

        await SameOnBoth(harbor, lantern, First);
        Assert.Equal([(First, true)], harbor.Cloud.Pairs);
        Assert.Equal([(First, true)], lantern.Cloud.Pairs);
        Assert.Equal("Lantern", Assert.Single(harbor.Identity.Peers()).Name);
        Assert.Equal("Harbor", Assert.Single(lantern.Identity.Peers()).Name);
        Assert.Empty(await harbor.SourceRows());
        Assert.Empty(lantern.TargetRows());

        // Asked again: the same values, and the answer again.
        var again = await harbor.Send(TeamMoveLink.PairType, First, PairMessage(uid, steps.Preview));
        Assert.Equal(Text(steps.Pair, "sourceRandom"), Text(again, "sourceRandom"));
        Assert.Equal("ok", Reason(await PairCheck(lantern, First, steps.Pair)));
        Assert.Equal(2, harbor.Cloud.Pairs.Count);
        Assert.Equal(2, lantern.Cloud.Pairs.Count);
        Assert.Equal("ok", Reason(await Begin(harbor, uid, First)));
        Assert.True(Assert.Single(harbor.Identity.Peers()).Used);
    }

    [Fact]
    public async Task ARepeat_AlsoAfterARestart_AnswersTheSame_AndOtherValuesAreRefused()
    {
        var (harbor, lantern, uid) = await Computers();
        var steps = await Run(harbor, lantern, uid, First);
        var code = Text(await Row(harbor, First, true), "code");
        harbor.Restart();
        lantern.Restart();

        var keys = await Keys(harbor, uid, First);
        Assert.Equal((Text(steps.Keys, "moveKey"), Text(steps.Keys, "commit")), (Text(keys, "moveKey"), Text(keys, "commit")));
        var preview = await Preview(lantern, uid, First, Text(keys, "moveKey"), Text(keys, "commit"));
        Assert.Equal(Text(steps.Preview, "challenge"), Text(preview, "challenge"));
        Assert.Equal(code, Text(await Row(harbor, First, true), "code"));
        Assert.Equal(code, Text(await Row(lantern, First, false), "code"));

        var other = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var changed = PairMessage(uid, steps.Preview);
        changed["challenge"] = other;
        Assert.Equal("pair_changed", Reason(await harbor.Send(TeamMoveLink.PairType, First, changed)));
        changed = PairMessage(uid, steps.Preview);
        changed["secrets"] = true;
        Assert.Equal("pair_changed", Reason(await harbor.Send(TeamMoveLink.PairType, First, changed)));
        changed["secrets"] = "yes";
        Assert.Equal("bad_request", Reason(await harbor.Send(TeamMoveLink.PairType, First, changed)));
        Assert.Equal("pair_changed", Reason(await Preview(lantern, uid, First, Text(keys, "moveKey"), other)));
        Assert.Equal("pair_changed", Reason(await Preview(lantern, uid, First, NewKey(), Text(keys, "commit"))));
    }

    private static string NewKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public async Task ARandomValueThatIsNotTheCommittedOne_ShowsNoCode()
    {
        var (harbor, lantern, uid) = await Computers();
        var keys = await Keys(harbor, uid, First);
        await Preview(lantern, uid, First, Text(keys, "moveKey"), Text(keys, "commit"));
        var other = new JsonObject { ["sourceRandom"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
        Assert.Equal("pair_changed", Reason(await lantern.Send(TeamMoveLink.PairCheckType, First, other)));
        Assert.Empty(lantern.TargetRows());
        Assert.Equal("bad_request", Reason(await lantern.Send(TeamMoveLink.PairCheckType, First, new JsonObject { ["sourceRandom"] = "short" })));
    }

    [Fact]
    public async Task ThisComputersOwnKey_IsRefused_AndSoIsAKeyThatIsNone()
    {
        var (harbor, lantern, uid) = await Computers();
        var keys = await Keys(harbor, uid, First);
        Assert.Equal("same_key", Reason(await Preview(lantern, uid, First, lantern.Key, Text(keys, "commit"))));
        Assert.Equal("bad_request", Reason(await Preview(lantern, uid, First, "nonsense", Text(keys, "commit"))));
        var mine = new JsonObject
        {
            ["teamUid"] = uid, ["targetName"] = "Lantern", ["targetId"] = "lantern-id", ["targetKey"] = harbor.Key,
            ["challenge"] = Convert.ToBase64String(new byte[32]),
        };
        Assert.Equal("same_key", Reason(await harbor.Send(TeamMoveLink.PairType, First, mine)));
    }

    [Fact]
    public async Task TheDialogsPreview_SaysTheKeyAndWhetherItIsKnown_AndRecordsNothing()
    {
        var (harbor, lantern, uid) = await Computers();
        var source = await harbor.Send(TeamMoveLink.PreviewType, "", new JsonObject { ["role"] = "source", ["teamUid"] = uid });
        Assert.Equal(harbor.Key, Text(source, "moveKey"));
        var target = await lantern.Send(TeamMoveLink.PreviewType, "", new JsonObject { ["role"] = "target", ["teamUid"] = uid, ["sourceKey"] = Text(source, "moveKey") });
        Assert.False(target["paired"]!.GetValue<bool>());
        Assert.Null(target["challenge"]);
        Assert.False(Directory.Exists(lantern.InDir) && Directory.GetFiles(lantern.InDir, "*.expect").Length > 0);
        lantern.Identity.Confirm(harbor.Identity.Key().PublicKey, "Harbor", "harbor-id", First);
        target = await lantern.Send(TeamMoveLink.PreviewType, "", new JsonObject { ["role"] = "target", ["teamUid"] = uid, ["sourceKey"] = Text(source, "moveKey") });
        Assert.True(target["paired"]!.GetValue<bool>());
    }

    // ------------------------------------------------------------------ later moves

    [Fact]
    public async Task ALaterMove_ShowsNothingOnEitherComputer()
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        await SameOnBoth(harbor, lantern, First);
        await Cancel(harbor, First);
        await Cancel(lantern, First);

        var later = await Run(harbor, lantern, uid, Later);
        Assert.True(later.Preview["paired"]!.GetValue<bool>());
        Assert.True(later.Pair["paired"]!.GetValue<bool>());
        Assert.Null(later.Pair["sourceRandom"]);
        Assert.Empty(await harbor.SourceRows());
        Assert.Empty(lantern.TargetRows());
        Assert.Equal("ok", Reason(await Begin(harbor, uid, Later)));
    }

    [Fact]
    public async Task ALaterMoveWithSecrets_AsksOnceOnTheOldComputer_AndShowsNoCode()
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        await SameOnBoth(harbor, lantern, First);

        var later = await Run(harbor, lantern, uid, Later, secrets: true);
        Assert.Equal("ok", Reason(await KeyCheck(harbor, uid, Later, later.Preview)));
        var row = Assert.Single(await harbor.SourceRows());
        Assert.Equal((Later, "Alpha", "Lantern", lantern.Identity.Key().DeviceId), (Text(row, "moveId"), Text(row, "team"), Text(row, "target"), Text(row, "deviceId")));
        Assert.True(row["sendSecrets"]!.GetValue<bool>());
        Assert.Null(row["code"]);
        Assert.NotNull(row["comparedBefore"]);
        Assert.Empty(lantern.TargetRows());
        Assert.Empty(harbor.Cloud.Keys);
        Assert.Equal("key_not_confirmed", Reason(await Begin(harbor, uid, Later, secrets: true)));

        await harbor.Source.AnswerSecretsAsync(Later, true, Ct);
        Assert.Equal([(Later, true)], harbor.Cloud.Keys);
        Assert.Empty(await harbor.SourceRows());
        Assert.Equal("ok", Reason(await KeyCheck(harbor, uid, Later, later.Preview)));
        Assert.Equal(2, harbor.Cloud.Keys.Count);
        Assert.Equal("ok", Reason(await Begin(harbor, uid, Later, secrets: true)));
        Assert.Contains(harbor.Engine.Audit!.Recent(50), r => r.Method == "teams.moveSecretsAnswered" && r.Outcome == "the secrets for Lantern: send");
    }

    [Fact]
    public async Task TheFirstMoveWithSecrets_NeedsOnlySame()
    {
        var (harbor, lantern, uid) = await Computers();
        var steps = await Run(harbor, lantern, uid, First, secrets: true);
        Assert.True((await Row(harbor, First, true))["secrets"]!.GetValue<bool>());
        // No key code beside the comparison, on either computer.
        Assert.Single(await harbor.SourceRows());
        Assert.Single(lantern.TargetRows());
        await SameOnBoth(harbor, lantern, First);
        Assert.Equal("ok", Reason(await KeyCheck(harbor, uid, First, steps.Preview)));
        Assert.Equal([(First, true)], harbor.Cloud.Keys);
        Assert.Empty(await harbor.SourceRows());
        Assert.Empty(lantern.TargetRows());
    }

    [Fact]
    public async Task SameInANoticeThatSaidNothingOfSecrets_StillAsks()
    {
        var (harbor, lantern, uid) = await Computers();
        var keys = await Keys(harbor, uid, First);
        var preview = await Preview(lantern, uid, First, Text(keys, "moveKey"), Text(keys, "commit"), secrets: true);
        var pair = await harbor.Send(TeamMoveLink.PairType, First, PairMessage(uid, preview, secrets: false));
        await PairCheck(lantern, First, pair);
        await SameOnBoth(harbor, lantern, First);
        Assert.Equal("ok", Reason(await KeyCheck(harbor, uid, First, preview)));
        Assert.True(Assert.Single(await harbor.SourceRows())["sendSecrets"]!.GetValue<bool>());
        Assert.Empty(harbor.Cloud.Keys);
    }

    [Fact]
    public async Task AOneTimeKeyTheComparedComputerDidNotSign_IsRefused_AndNothingIsAsked()
    {
        var (harbor, lantern, uid) = await Computers();
        var steps = await Run(harbor, lantern, uid, First, secrets: true);
        await SameOnBoth(harbor, lantern, First);
        var others = SecretSeal.NewRecipient().PublicKey;
        Assert.Equal("secrets_key_signature", Reason(await KeyCheck(harbor, uid, First, steps.Preview, key: others)));
        Assert.Equal("secrets_key_signature", Reason(await KeyCheck(harbor, uid, First, steps.Preview, signature: "")));
        Assert.Equal("secrets_key_signature", Reason(await KeyCheck(harbor, uid, First, steps.Preview, signature: Convert.ToBase64String(new byte[64]))));
        Assert.Empty(await harbor.SourceRows());
        Assert.Empty(harbor.Cloud.Keys);
        Assert.Equal("key_not_confirmed", Reason(await Begin(harbor, uid, First, secrets: true)));
    }

    [Fact]
    public async Task DontSend_IsFinalForTheMove_AlsoAfterTheCancelAndARestart_AndKeepsTheRecord()
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        await SameOnBoth(harbor, lantern, First);
        var later = await Run(harbor, lantern, uid, Later, secrets: true);
        await KeyCheck(harbor, uid, Later, later.Preview);

        await harbor.Source.AnswerSecretsAsync(Later, false, Ct);
        Assert.Equal([(Later, false)], harbor.Cloud.Keys);
        Assert.Equal("not_found", (await Assert.ThrowsAsync<MoveRefusal>(() => harbor.Source.AnswerSecretsAsync(Later, true, Ct))).Code);
        await Cancel(harbor, Later);
        harbor.Restart();
        Assert.Equal("ok", Reason(await KeyCheck(harbor, uid, Later, later.Preview)));
        Assert.Equal([(Later, false), (Later, false)], harbor.Cloud.Keys);
        Assert.Empty(await harbor.SourceRows());
        Assert.Single(harbor.Identity.Peers());
    }

    [Fact]
    public async Task AnUnansweredSendQuestion_IsAskedAgainAfterARestart_AndRunsOutAfterTenMinutes()
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        await SameOnBoth(harbor, lantern, First);
        var later = await Run(harbor, lantern, uid, Later, secrets: true);
        await KeyCheck(harbor, uid, Later, later.Preview);
        harbor.Restart();
        Assert.Empty(await harbor.SourceRows());
        await KeyCheck(harbor, uid, Later, later.Preview);
        Assert.Single(await harbor.SourceRows());
        _clock.Now += TimeSpan.FromMinutes(10);
        Assert.Equal("not_found", (await Assert.ThrowsAsync<MoveRefusal>(() => harbor.Source.AnswerSecretsAsync(Later, true, Ct))).Code);
    }

    // ------------------------------------------------------------------ Not the same, and what removes a record

    [Fact]
    public async Task NotTheSame_IsFinalForTheMove_AndTheOtherForgetsWhatItJustRecorded()
    {
        var (harbor, lantern, uid) = await Computers();
        var steps = await Run(harbor, lantern, uid, First);
        await SameOnLantern(lantern, First);
        Assert.True(await harbor.Source.AnswerPairAsync(First, false, Text(await Row(harbor, First, true), "code")!, Ct));
        Assert.Equal([(First, false)], harbor.Cloud.Pairs);
        Assert.Empty(harbor.Identity.Peers());
        Assert.Equal("pair_not_confirmed", Reason(await Begin(harbor, uid, First)));
        await harbor.Send(TeamMoveLink.PairType, First, PairMessage(uid, steps.Preview));
        Assert.Equal((First, false), harbor.Cloud.Pairs[^1]);

        await Cancel(lantern, First, "pair_refused");
        Assert.Empty(lantern.Identity.Peers());
        Assert.True(lantern.Identity.ComparedBefore);
    }

    [Fact]
    public async Task NotTheSame_RemovesNoOlderRecord()
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        await SameOnBoth(harbor, lantern, First);
        harbor.Identity.ForgetAll();
        await Run(harbor, lantern, uid, Later);
        Assert.False((await Row(harbor, Later, true))["compareHint"]!.GetValue<bool>());
        var there = await Row(lantern, Later, false);
        Assert.True(there["otherAsks"]!.GetValue<bool>());
        Assert.True(lantern.Target.AnswerPair(Later, false, Text(there, "code")!));
        Assert.Equal(First, Assert.Single(lantern.Identity.Peers()).ByMove);
    }

    [Theory]
    [InlineData("in time", 0)]
    [InlineData("after ten minutes", 1)]
    [InlineData("after the begin", 1)]
    public async Task ACancelWithPairRefused_RemovesTheNewRecordOnlyInTimeAndBeforeTheBegin(string when, int kept)
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        await SameOnHarbor(harbor, First);
        if (when == "after ten minutes") _clock.Now += TimeSpan.FromMinutes(10);
        if (when == "after the begin") Assert.Equal("ok", Reason(await Begin(harbor, uid, First)));
        await Cancel(harbor, First, "pair_refused");
        Assert.Equal(kept, harbor.Identity.Peers().Count);
    }

    // ------------------------------------------------------------------ times, limits, restarts

    [Fact]
    public async Task AnUnansweredCode_SurvivesARestart_AndGoesAfterTenMinutes_AndNothingBegins()
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        var code = Text(await Row(harbor, First, true), "code")!;
        var theirs = Text(await Row(lantern, First, false), "code")!;
        _clock.Now += TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1);
        harbor.Restart();
        Assert.Single(await harbor.SourceRows());
        _clock.Now += TimeSpan.FromSeconds(1);
        Assert.Empty(await harbor.SourceRows());
        Assert.Empty(lantern.TargetRows());
        Assert.False(await harbor.Source.AnswerPairAsync(First, true, code, Ct));
        Assert.False(lantern.Target.AnswerPair(First, true, theirs));
        Assert.Equal("pair_not_confirmed", Reason(await Begin(harbor, uid, First)));
    }

    [Fact]
    public async Task AnAnswerGiven_OutlastsTheTenMinutes_AndItsFileGoesAfterTwoDays()
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        await SameOnBoth(harbor, lantern, First);
        var file = Path.Combine(harbor.OutDir, First + ".pair");
        _clock.Now += TimeSpan.FromDays(2) - TimeSpan.FromSeconds(1);
        Assert.Empty(await harbor.SourceRows());
        Assert.True(File.Exists(file));
        _clock.Now += TimeSpan.FromSeconds(1);
        Assert.Empty(await harbor.SourceRows());
        Assert.False(File.Exists(file));
        Assert.Single(harbor.Identity.Peers());
    }

    [Fact]
    public async Task ANinthWaitingComparison_IsRefused_OnEitherComputer()
    {
        var (harbor, lantern, uid) = await Computers();
        for (var i = 1; i <= 8; i++)
        {
            var keys = await Keys(harbor, uid, $"move-waiting-{i}");
            Assert.Equal("ok", Reason(await Preview(lantern, uid, $"move-waiting-{i}", Text(keys, "moveKey"), Text(keys, "commit"))));
        }
        Assert.Equal("too_many_pair_checks", Reason(await Keys(harbor, uid, "move-waiting-9")));
        Assert.Equal("too_many_pair_checks",
            Reason(await Preview(lantern, uid, "move-waiting-9", harbor.Key, Convert.ToBase64String(new byte[32]))));
    }

    // ------------------------------------------------------------------ the new computer's cancel and import

    [Fact]
    public async Task ACancelBeforeTheImport_ReachesTheNewComputer_ThroughTheLink()
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        Assert.True(lantern.Target.ExpectsMove(First));
        var answer = await Cancel(lantern, First);
        Assert.Equal(("ok", "restored"), (Reason(answer), Text(answer, "state")));
        Assert.False(lantern.Target.ExpectsMove(First));
        Assert.Empty(lantern.TargetRows());
    }

    [Theory]
    [InlineData("unanswered")]
    [InlineData("not the same")]
    public async Task AnImport_WithoutTheSameHere_IsRefused_BeforeAnythingIsDownloaded(string how)
    {
        var (harbor, lantern, uid) = await Computers();
        await Run(harbor, lantern, uid, First);
        if (how == "not the same") lantern.Target.AnswerPair(First, false, Text(await Row(lantern, First, false), "code")!);
        await lantern.Target.ImportAsync(First, Convert.ToBase64String(new byte[32]), 1, 1, "00", "Harbor");
        await lantern.Target.WaitAsync(First);
        var ready = Assert.Single(lantern.Cloud.Readies);
        Assert.Equal((false, "pair_not_confirmed_import"), (ready.Ok, ready.Reason));
        Assert.Equal(how == "not the same", lantern.Target.ExpectsMove(First));
        Assert.Empty(lantern.TargetRows());
    }

    // ------------------------------------------------------------------ the window

    private static RpcDispatcher Rpc(Pc pc)
    {
        var terminals = new TerminalHub(new AppEvents());
        var win = OperatingSystem.IsWindows();
        var ui = new UiRpc(pc.Engine, new PolicyStore(pc.Db.ConnectionString),
            new MemberLayouts(win ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data", win ? @"C:\Program Files\Yawble" : "/opt/yawble", win ? @"C:\Users\pat" : "/home/pat"),
            new FakeModelCredentials(), new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, pc.Engine), terminals, 16_384);
        return new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui, audit: pc.Engine.Audit);
    }

    [Fact]
    public async Task TheWindow_ListsAndForgetsTheComparedComputers_AndNobodyElseDoes()
    {
        var (harbor, lantern, uid) = await Computers();
        var rpc = Rpc(harbor);
        await Run(harbor, lantern, uid, First, secrets: true);
        var code = Text(await Row(harbor, First, true), "code")!;
        Assert.Contains(code, (await rpc.DispatchAsAsync(Actor.Window, "teams.moveKeyPending", [], Ct))!.ToJsonString());
        await rpc.DispatchAsAsync(Actor.Window, "teams.moveKeyAnswer", new JsonObject { ["moveId"] = First, ["same"] = true, ["code"] = code }, Ct);

        var listed = (await rpc.DispatchAsAsync(Actor.Window, "teams.movePeers", [], Ct))!;
        Assert.Equal(harbor.Identity.Key().DeviceId, listed["deviceId"]!.GetValue<string>());
        var peer = Assert.Single(listed["peers"]!.AsArray())!.AsObject();
        Assert.Equal(("Lantern", lantern.Identity.Key().DeviceId, lantern.Identity.Key().Fingerprint),
            (Text(peer, "name"), Text(peer, "deviceId"), Text(peer, "fingerprint")));

        var forget = new JsonObject { ["fingerprint"] = Text(peer, "fingerprint") };
        var send = new JsonObject { ["moveId"] = First, ["send"] = true };
        foreach (var actor in new[] { Actor.CloudViewer("ann"), Actor.CloudViewer("vera", RemoteAccess.Read), Actor.ExternalClient("cli"), new Actor(Actor.Concierge, "ann") })
        {
            foreach (var (method, p) in new[] { ("teams.movePeers", new JsonObject()), ("teams.movePeerForget", forget), ("teams.moveSecretsAnswer", send) })
                Assert.Equal("forbidden", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsAsync(actor, method, p.DeepClone().AsObject(), Ct))).Code);
        }
        Assert.Single(harbor.Identity.Peers());
        for (var i = 0; i < 2; i++)
            Assert.Equal("""{"ok":true}""", (await rpc.DispatchAsAsync(Actor.Window, "teams.movePeerForget", forget.DeepClone().AsObject(), Ct))!.ToJsonString());
        Assert.Empty(harbor.Identity.Peers());
        Assert.Equal("not_found",
            (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsAsync(Actor.Window, "teams.moveSecretsAnswer", send.DeepClone().AsObject(), Ct))).Code);
    }

    [Fact]
    public async Task NoKeyRandomCodeOrSignature_InALogOrAnAuditLine()
    {
        var (harbor, lantern, uid) = await Computers();
        var steps = await Run(harbor, lantern, uid, First, secrets: true);
        var code = Text(await Row(harbor, First, true), "code")!;
        await SameOnBoth(harbor, lantern, First);
        await KeyCheck(harbor, uid, First, steps.Preview);
        var said = new[] { harbor, lantern }.SelectMany(pc => pc.Log.Concat(pc.Engine.Audit!.Recent(200).Select(r => $"{r.Method} {r.Target} {r.Outcome}")));
        var all = string.Join("\n", said);
        Assert.Contains("teams.movePairAnswered", all);
        foreach (var hidden in new[]
        {
            code, harbor.Key, lantern.Key, Text(steps.Keys, "commit")!, Text(steps.Preview, "challenge")!, Text(steps.Preview, "secretsKey")!,
            Text(steps.Preview, "secretsKeySignature")!, Text(steps.Pair, "sourceRandom")!,
        }) Assert.DoesNotContain(hidden, all);
    }

    [Fact]
    public void TheAnswersOnTheWire_CarryTheMoveIdOnly()
    {
        var sent = new List<string>();
        var cloud = new HttpTeamMoveCloud(new HttpClient(), () => null, m => sent.Add(m.ToJsonString()));
        cloud.PairAnswered(First, true);
        cloud.PairAnswered(First, false);
        Assert.Equal([$$"""{"type":"move.pairConfirmed","moveId":"{{First}}"}""", $$"""{"type":"move.pairRefused","moveId":"{{First}}"}"""], sent);
        foreach (var type in new[] { "teams.moveKeys", "teams.movePair", "teams.movePairCheck" }) Assert.True(TeamMoveLink.IsSiteMessage(type));
        Assert.DoesNotContain("teamMovesSigned", CloudLink.Hello(teamMoves: true).ToJsonString());
    }
}
