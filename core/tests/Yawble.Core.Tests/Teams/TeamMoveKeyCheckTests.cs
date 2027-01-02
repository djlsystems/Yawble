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
/// The key check of a move with secrets, on the source, against a cloud that lies: it leaves the check out, swaps the key, says
/// the other end is older, asks again and again. Whatever it does, nothing is sealed to a key the person did not confirm.
/// </summary>
public class TeamMoveKeyCheckTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string MoveId = "move0123456789abcdef0123456789ab";
    private static readonly string K1 = SecretSeal.NewRecipient().PublicKey;
    private static readonly string K2 = SecretSeal.NewRecipient().PublicKey;

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "keycheck-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly List<Func<ValueTask>> _later = [];

    public void Dispose()
    {
        foreach (var close in Enumerable.Reverse(_later)) close().AsTask().GetAwaiter().GetResult();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 24, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeCloud : ITeamMoveCloud
    {
        public List<(string MoveId, bool Same)> Answers { get; } = [];
        public List<string> Transfers { get; } = [];
        public bool RefuseTransfer { get; set; }
        public MoveUploaded? Told { get; private set; }

        /// <summary>Set: the upload waits here until it is completed.</summary>
        public TaskCompletionSource? HoldTransfer { get; set; }
        public TaskCompletionSource Transferring { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<int>> BeginTransferAsync(string moveId, long storedBytes, int parts, CancellationToken ct)
        {
            Transfers.Add(moveId);
            if (RefuseTransfer) throw new MoveRefusal("too_large", "the cloud refused");
            Transferring.TrySetResult();
            if (HoldTransfer is { } hold) await hold.Task.WaitAsync(ct);
            return [.. Enumerable.Range(1, parts)];
        }

        public Task PutPartAsync(string moveId, int n, byte[] stored, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<int>> SealAsync(string moveId, CancellationToken ct) => Task.FromResult<IReadOnlyList<int>>([]);
        public void Progress(string moveId, string state, long done, long total, string? note) { }
        public void Uploaded(MoveUploaded uploaded) => Told = uploaded;
        public void KeyAnswered(string moveId, bool same) => Answers.Add((moveId, same));
        public void PairAnswered(string moveId, bool confirmed) { }
    }

    private sealed class Rig
    {
        public required TempDb Db { get; init; }
        public required BusEngine Engine { get; init; }
        public required string StateDir { get; init; }
        public required string Alpha { get; init; }
        public required string Beta { get; init; }
        public FakeCloud Cloud { get; } = new();
        public ManualClock Clock { get; } = new();
        public List<string> Log { get; } = [];
        public TeamMoveSource Source { get; private set; } = null!;
        public TeamMoveLink Link { get; private set; } = null!;

        /// <summary>A new process over the same files.</summary>
        public void Restart()
        {
            Source = new TeamMoveSource(Engine, Cloud, StateDir) { ProgressInterval = TimeSpan.Zero, Clock = Clock };
            Link = new TeamMoveLink(Source, () => true, Log.Add, null, () => true);
            Engine.MovesOut = Source;
        }

        /// <summary>One message of the cloud, answered: "ok", or the reason it was refused.</summary>
        public async Task<string> Ask(string type, JsonObject? more = null, string moveId = MoveId)
        {
            var message = new JsonObject { ["type"] = type, ["id"] = moveId + "|x", ["moveId"] = moveId };
            foreach (var (k, v) in more ?? []) message[k] = v?.DeepClone();
            var answer = await Link.HandleAsync(message, Ct);
            Assert.Equal(type + ".result", answer["type"]!.GetValue<string>());
            return answer["ok"]!.GetValue<bool>() ? "ok" : answer["reason"]!.GetValue<string>();
        }

        public Task<string> Check(string key, string moveId = MoveId, string? team = null, string target = "Birch", bool links = false)
        {
            var more = new JsonObject { ["secretsKey"] = key, ["teamUid"] = team ?? Alpha, ["target"] = target };
            if (links) more["links"] = true;
            return Ask(TeamMoveLink.KeyCheckType, more, moveId);
        }

        public Task<string> Begin(bool? secrets, string? team = null, JsonObject? claims = null)
        {
            var more = claims?.DeepClone().AsObject() ?? [];
            more["teamUid"] = team ?? Alpha;
            more["targetName"] = "Birch";
            if (secrets is { } s) more["secrets"] = s;
            return Ask(TeamMoveLink.BeginType, more);
        }

        public Task<string> Export(string? key, JsonObject? claims = null)
        {
            var more = claims?.DeepClone().AsObject() ?? [];
            if (key is not null) more["secretsKey"] = key;
            return Ask(TeamMoveLink.ExportType, more);
        }

        public async Task<string> CodeShown(string moveId = MoveId) =>
            (await Source.PendingKeyChecksAsync(Ct)).Single(r => r["moveId"]!.GetValue<string>() == moveId)["code"]!.GetValue<string>();

        public async Task Same(string moveId = MoveId) => Source.AnswerKeyCheck(moveId, true, await CodeShown(moveId));

        public async Task Freeze(bool? secrets = null)
        {
            for (var i = 0; i < 300 && Source.StateOf(MoveId) != TeamMoveSource.Frozen; i++)
            {
                Assert.Equal("ok", await Begin(secrets));
                await Task.Delay(10, Ct);
            }
            Assert.Equal(TeamMoveSource.Frozen, Source.StateOf(MoveId));
        }

        public async Task<bool> Paused() => (await Engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Paused;

        public string[] KeyFiles() => Directory.Exists(StateDir) ? Directory.GetFiles(StateDir, "*.keycheck*") : [];

        public void NothingSealed()
        {
            Assert.Empty(Cloud.Transfers);
            Assert.Null(Cloud.Told);
            Assert.True(!Directory.Exists(StateDir) || Directory.GetFiles(StateDir, "*.package").Length == 0);
        }
    }

    private async Task<Rig> NewRig()
    {
        var db = new TempDb();
        var root = Path.Combine(_dir, "pc");
        Directory.CreateDirectory(root);
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false }) { DrainPoll = TimeSpan.FromMilliseconds(10) };
        engine.Audit = new AuditLog(db.ConnectionString);
        _later.Add(() => { db.Dispose(); return ValueTask.CompletedTask; });
        _later.Add(engine.DisposeAsync);
        // A computer that can carry secrets: an export with the confirmed key really seals.
        var store = new Connections.MemoryCredentialStore();
        engine.UseSecretStores(new TeamEnvVault(store), new Yawble.Core.Connections.ConnectionService(store, db.ConnectionString));
        await engine.StartAsync(Ct);
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.CreateTeamAsync("Beta", ct: Ct);
        var keys = await engine.TeamKeysAsync(Ct);
        var rig = new Rig
        {
            Db = db, Engine = engine, StateDir = Path.Combine(root, "data", "moves"),
            Alpha = keys.Single(k => k.Name == "Alpha").Uid!, Beta = keys.Single(k => k.Name == "Beta").Uid!,
        };
        rig.Restart();
        return rig;
    }

    private static MoveRefusal Refused(Action act) => Assert.Throws<MoveRefusal>(act);

    /// <summary>What a cloud that was taken over may say about versions; no message is read for it.</summary>
    public static TheoryData<string> Claims => new()
    {
        "{}",
        """{"version":"2026.1.1.1","sourceVersion":"2026.1.1.1","targetVersion":"2026.1.1.1","caps":["teamMoves"],"teamMovesCheck":false,"links":false,"older":true}""",
    };

    // ------------------------------------------------------------------ a cloud that lies

    [Theory]
    [MemberData(nameof(Claims))]
    public async Task TheCheckLeftOut_ABeginWithSecrets_IsRefusedBeforeThePause(string claims)
    {
        var rig = await NewRig();
        Assert.Equal("key_not_confirmed", await rig.Begin(secrets: true, claims: JsonNode.Parse(claims)!.AsObject()));
        Assert.False(await rig.Paused());
        Assert.Equal("none", rig.Source.StateOf(MoveId));

        // Shown and not answered is not confirmed.
        Assert.Equal("ok", await rig.Check(K1));
        Assert.Equal("key_not_confirmed", await rig.Begin(secrets: true, claims: JsonNode.Parse(claims)!.AsObject()));
        Assert.False(await rig.Paused());
        rig.NothingSealed();
    }

    [Theory]
    [MemberData(nameof(Claims))]
    public async Task TheCheckLeftOut_AnExportWithTheCloudsKey_IsRefused_NothingIsSealed_AndTheCancelPutsTheTeamBack(string claims)
    {
        var rig = await NewRig();
        await rig.Freeze(secrets: null); // the cloud keeps quiet about the tick
        Assert.Equal("key_not_confirmed", await rig.Export(K1, JsonNode.Parse(claims)!.AsObject()));
        Assert.Equal(TeamMoveSource.Frozen, rig.Source.StateOf(MoveId));
        await rig.Source.WaitAsync(MoveId);
        rig.NothingSealed();
        Assert.Contains(rig.Engine.Audit!.Recent(50), r => r.Method == "teams.moveFailed" && r.Outcome.Contains("key code is compared"));

        Assert.Equal("ok", await rig.Ask(TeamMoveLink.CancelType, new JsonObject { ["reason"] = "key_not_confirmed" }));
        Assert.False(await rig.Paused());
    }

    [Theory]
    [MemberData(nameof(Claims))]
    public async Task OneKeyConfirmed_AnExportWithAnother_IsRefused_AndTheConfirmedOneStillGoes(string claims)
    {
        var rig = await NewRig();
        Assert.Equal("ok", await rig.Check(K1));
        await rig.Same();
        await rig.Freeze(secrets: true);

        Assert.Equal("key_not_confirmed", await rig.Export(K2, JsonNode.Parse(claims)!.AsObject()));
        Assert.Equal(TeamMoveSource.Frozen, rig.Source.StateOf(MoveId));
        rig.NothingSealed();

        Assert.Equal("ok", await rig.Export(K1));
        // The same export again is accepted; one with another key is not, also while it runs and after it.
        Assert.Equal("key_not_confirmed", await rig.Export(K2));
        await rig.Source.WaitAsync(MoveId);
        Assert.Equal(TeamMoveSource.Uploaded, rig.Source.StateOf(MoveId));
        Assert.Equal("ok", await rig.Export(K1));
        Assert.Equal("key_not_confirmed", await rig.Export(K2));
    }

    [Fact]
    public async Task AnotherKey_WhileTheExportRunsAndAfterItIsUploaded_IsRefused_AndTheMoveGoesOn()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        await rig.Same();
        await rig.Freeze(secrets: true);
        rig.Cloud.HoldTransfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal("ok", await rig.Export(K1));
        await rig.Cloud.Transferring.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        const string text = "Another key for the secrets was refused. The move goes on with the confirmed key.";
        async Task Refuse(string state, int lines)
        {
            Assert.Equal(state, rig.Source.StateOf(MoveId));
            var key = await File.ReadAllTextAsync(Assert.Single(rig.KeyFiles()), Ct);
            var refused = await Assert.ThrowsAsync<MoveRefusal>(() => rig.Source.ExportAsync(MoveId, Ct, K2));
            Assert.Equal(("key_not_confirmed", text), (refused.Code, refused.Message));
            Assert.Equal(state, rig.Source.StateOf(MoveId));
            Assert.Equal(key, await File.ReadAllTextAsync(Assert.Single(rig.KeyFiles()), Ct));
            var audit = rig.Engine.Audit!.Recent(50);
            Assert.DoesNotContain(audit, r => r.Method == "teams.moveFailed" || r.Outcome.Contains("Nothing was sent"));
            Assert.Equal(Enumerable.Repeat("move to Birch: " + text, lines), audit.Where(r => r.Method == "teams.moveKeyRefused").Select(r => r.Outcome));
        }
        await Refuse(TeamMoveSource.Uploading, 1);

        rig.Cloud.HoldTransfer.SetResult();
        await rig.Source.WaitAsync(MoveId);
        Assert.NotNull(rig.Cloud.Told);
        await Refuse(TeamMoveSource.Uploaded, 2);
        Assert.Single(rig.Cloud.Transfers);
        Assert.Equal([(MoveId, true)], rig.Cloud.Answers);
        Assert.Equal("ok", await rig.Export(K1));
    }

    [Fact]
    public async Task AKeyThatComesOnceAMoveWithoutSecretsIsUploaded_IsRefused_AndNoConfirmedKeyIsClaimed()
    {
        var rig = await NewRig();
        await rig.Freeze(secrets: false);
        Assert.Equal("ok", await rig.Export(null));
        await rig.Source.WaitAsync(MoveId);
        var refused = await Assert.ThrowsAsync<MoveRefusal>(() => rig.Source.ExportAsync(MoveId, Ct, K1));
        Assert.Equal(("key_not_confirmed", "Another key for the secrets was refused. The move goes on as it was started."), (refused.Code, refused.Message));
        Assert.Equal(TeamMoveSource.Uploaded, rig.Source.StateOf(MoveId));
        Assert.DoesNotContain(rig.Engine.Audit!.Recent(50), r => r.Method == "teams.moveFailed");
    }

    [Fact]
    public async Task AMoveWithoutSecrets_NeedsNoCheck()
    {
        var rig = await NewRig();
        await rig.Freeze(secrets: false);
        Assert.Equal("ok", await rig.Export(null));
        await rig.Source.WaitAsync(MoveId);
        Assert.Equal(TeamMoveSource.Uploaded, rig.Source.StateOf(MoveId));
        Assert.Empty(rig.Cloud.Answers);
    }

    [Fact]
    public async Task ASecondKey_IsRefused_BeforeAndAfterTheAnswer_AndTheFirstStaysTheOneShown()
    {
        var rig = await NewRig();
        Assert.Equal("ok", await rig.Check(K1));
        var code = await rig.CodeShown();
        Assert.Equal("key_changed", await rig.Check(K2));
        Assert.Equal(code, await rig.CodeShown());
        await rig.Same();
        Assert.Equal("key_changed", await rig.Check(K2));
        // The refused key was never shown to be answered, and the confirmed one still counts.
        Assert.Empty(await rig.Source.PendingKeyChecksAsync(Ct));
        Assert.Equal([(MoveId, true)], rig.Cloud.Answers);
        await rig.Freeze(secrets: true);
    }

    // ------------------------------------------------------------------ the kind of the move

    private static readonly JsonObject Creates = new() { ["links"] = true };

    [Fact]
    public async Task TwoSidesToldDifferentKinds_GiveDifferentCodes()
    {
        var rig = await NewRig();
        Assert.Equal("ok", await rig.Check(K1, links: true));
        var creating = await rig.CodeShown();
        Assert.Equal(TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(K1), true), creating);
        Assert.NotEqual(TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(K1), false), creating);
        // The person comparing it with the plain code of the other computer is told "not the same": nothing is confirmed.
        Assert.Equal("key_changed", Refused(() => rig.Source.AnswerKeyCheck(MoveId, true, TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(K1), false))).Code);
        Assert.Empty(rig.Cloud.Answers);
    }

    [Fact]
    public async Task TheKindChangedBetweenKeyCheckAndKeyCheck_IsRefused_BeforeAndAfterTheAnswer()
    {
        var rig = await NewRig();
        Assert.Equal("ok", await rig.Check(K1));
        var code = await rig.CodeShown();
        Assert.Equal("move_changed", await rig.Check(K1, links: true));
        Assert.Equal(code, await rig.CodeShown());
        await rig.Same();
        Assert.Equal("move_changed", await rig.Check(K1, links: true));
        Assert.Equal("ok", await rig.Check(K1));
        Assert.Equal([(MoveId, true), (MoveId, true)], rig.Cloud.Answers);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task TheKindChangedBetweenKeyCheckAndExport_IsRefused_BeforeTheStateChanges_AndNothingIsSealed(bool checkedAs, bool exportedAs)
    {
        {
            var rig = await NewRig();
            Assert.Equal("ok", await rig.Check(K1, links: checkedAs));
            await rig.Same();
            await rig.Freeze(secrets: true);
            Assert.Equal("move_changed", await rig.Export(K1, exportedAs ? Creates : null));
            Assert.Equal(TeamMoveSource.Frozen, rig.Source.StateOf(MoveId));
            await rig.Source.WaitAsync(MoveId);
            rig.NothingSealed();
            Assert.Contains(rig.Engine.Audit!.Recent(50), r => r.Method == "teams.moveFailed");
        }
    }

    [Fact]
    public async Task TheKindChangedWhileTheExportRuns_IsRefused_AndTheMoveGoesOnAsItWas()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        await rig.Same();
        await rig.Freeze(secrets: true);
        rig.Cloud.HoldTransfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.Equal("ok", await rig.Export(K1));
        await rig.Cloud.Transferring.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var state = rig.Source.StateOf(MoveId);
        Assert.Equal("move_changed", await rig.Export(K1, Creates));
        Assert.Equal(state, rig.Source.StateOf(MoveId));
        Assert.DoesNotContain(rig.Engine.Audit!.Recent(50), r => r.Method == "teams.moveFailed");
        rig.Cloud.HoldTransfer.SetResult();
        await rig.Source.WaitAsync(MoveId);
        Assert.Equal(TeamMoveSource.Uploaded, rig.Source.StateOf(MoveId));
        Assert.Equal("move_changed", await rig.Export(K1, Creates));
        Assert.Equal("ok", await rig.Export(K1));
    }

    [Fact]
    public async Task TheKindOfAConfirmedKey_SurvivesARestart_AndAFileWithoutOneIsNotConfirmed()
    {
        var rig = await NewRig();
        await rig.Check(K1, links: true);
        await rig.Same();
        rig.Restart();
        Assert.Equal("move_changed", await rig.Check(K1));
        Assert.Equal("ok", await rig.Check(K1, links: true));
        // A file of an older form has no kind: its key is not confirmed.
        var file = Assert.Single(rig.KeyFiles());
        var o = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))!.AsObject();
        Assert.Equal("creates", o["kind"]!.GetValue<string>());
        o.Remove("kind");
        await File.WriteAllTextAsync(file, o.ToJsonString(), Ct);
        rig.Restart();
        Assert.Equal("key_not_confirmed", await rig.Begin(secrets: true));
        Assert.Empty(rig.KeyFiles());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMoveWithSecrets_OfEitherKind_StillBegins(bool creates)
    {
        {
            var rig = await NewRig();
            Assert.Equal("ok", await rig.Check(K1, links: creates));
            await rig.Same();
            await rig.Freeze(secrets: true);
        }
    }

    [Fact]
    public async Task AnswersWithAnotherCode_AreRefused_AndConfirmNothing()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        var other = TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(K2), false);
        foreach (var same in new[] { true, false })
        {
            Assert.Equal("key_changed", Refused(() => rig.Source.AnswerKeyCheck(MoveId, same, other)).Code);
            Assert.Equal("key_changed", Refused(() => rig.Source.AnswerKeyCheck(MoveId, same, "")).Code);
        }
        Assert.Empty(rig.Cloud.Answers);
        Assert.Single(await rig.Source.PendingKeyChecksAsync(Ct));
        Assert.Equal("key_not_confirmed", await rig.Begin(secrets: true));
        Assert.Equal("not_found", Refused(() => rig.Source.AnswerKeyCheck("other0123456789", true, other)).Code);
        Assert.Equal("bad_request", Refused(() => rig.Source.AnswerKeyCheck("../x", true, other)).Code);
    }

    [Fact]
    public async Task TheSameKeyAgain_ChangesNothing_AndOnceConfirmedTheCloudIsToldAgain()
    {
        var rig = await NewRig();
        Assert.Equal("ok", await rig.Check(K1));
        var code = await rig.CodeShown();
        rig.Clock.Now += TimeSpan.FromMinutes(6);
        Assert.Equal("ok", await rig.Check(K1));
        Assert.Equal("ok", await rig.Check(K1));
        Assert.Equal(code, await rig.CodeShown());
        Assert.Empty(rig.Cloud.Answers);
        // Asked every few seconds: only the first is a line in the log.
        Assert.Single(rig.Log);

        await rig.Same();
        Assert.Equal([(MoveId, true)], rig.Cloud.Answers);
        Assert.Equal("ok", await rig.Check(K1));
        Assert.Equal([(MoveId, true), (MoveId, true)], rig.Cloud.Answers);
        Assert.Empty(await rig.Source.PendingKeyChecksAsync(Ct));
    }

    [Fact]
    public async Task AskingAgain_DoesNotMakeAnUnansweredCheckLastLonger()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        var code = await rig.CodeShown();
        rig.Clock.Now += TimeSpan.FromMinutes(9);
        await rig.Check(K1);
        Assert.Single(await rig.Source.PendingKeyChecksAsync(Ct));
        rig.Clock.Now += TimeSpan.FromMinutes(1);
        Assert.Empty(await rig.Source.PendingKeyChecksAsync(Ct));
        Assert.Equal("not_found", Refused(() => rig.Source.AnswerKeyCheck(MoveId, true, code)).Code);
        Assert.Empty(rig.KeyFiles());

        // Asked after that, it is a new comparison: an old window's code does not answer another key.
        Assert.Equal("ok", await rig.Check(K2));
        Assert.Equal("key_changed", Refused(() => rig.Source.AnswerKeyCheck(MoveId, true, code)).Code);
        Assert.Empty(rig.Cloud.Answers);
    }

    [Fact]
    public async Task NotTheSame_EndsTheCheck_AlsoAfterSame_AndTheCloudIsTold()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        var code = await rig.CodeShown();
        rig.Source.AnswerKeyCheck(MoveId, false, code);
        Assert.Equal([(MoveId, false)], rig.Cloud.Answers);
        Assert.Empty(rig.KeyFiles());
        Assert.Equal("key_not_confirmed", await rig.Begin(secrets: true));

        await rig.Check(K1);
        await rig.Same();
        rig.Source.AnswerKeyCheck(MoveId, false, code);
        Assert.Equal((MoveId, false), rig.Cloud.Answers[^1]);
        Assert.Equal("key_not_confirmed", await rig.Begin(secrets: true));
        Assert.False(await rig.Paused());
    }

    [Fact]
    public async Task NotTheSame_AfterSame_StillCounts_WhileTheTeamIsFrozenAndTheExportHasNotStarted()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        var code = await rig.CodeShown();
        await rig.Same();
        await rig.Freeze(secrets: true);
        rig.Source.AnswerKeyCheck(MoveId, false, code);
        Assert.Equal((MoveId, false), rig.Cloud.Answers[^1]);
        Assert.Empty(rig.KeyFiles());
        Assert.Equal("key_not_confirmed", await rig.Export(K1));
        rig.NothingSealed();
    }

    [Theory]
    [InlineData(TeamMoveSource.Exporting)]
    [InlineData(TeamMoveSource.Uploading)]
    [InlineData(TeamMoveSource.Uploaded)]
    public async Task OnceTheExportStarted_AnAnswerIsRefused_ChangesNothingAndSendsNothing(string state)
    {
        var rig = await NewRig();
        await rig.Check(K1);
        var code = await rig.CodeShown();
        await rig.Same();
        await rig.Freeze(secrets: true);
        var file = Path.Combine(rig.StateDir, MoveId + ".json");
        var record = JsonNode.Parse(await File.ReadAllTextAsync(file, Ct))!;
        record["state"] = state;
        await File.WriteAllTextAsync(file, record.ToJsonString(), Ct);
        var key = await File.ReadAllTextAsync(Assert.Single(rig.KeyFiles()), Ct);

        foreach (var same in new[] { false, true })
        {
            var refused = Refused(() => rig.Source.AnswerKeyCheck(MoveId, same, code));
            Assert.Equal(("not_legal", "The secrets may already be on their way. Cancel the move."), (refused.Code, refused.Message));
        }
        Assert.Equal([(MoveId, true)], rig.Cloud.Answers);
        Assert.Equal(key, await File.ReadAllTextAsync(Assert.Single(rig.KeyFiles()), Ct));
        Assert.Equal(state, rig.Source.StateOf(MoveId));
    }

    [Fact]
    public async Task NotTheSame_RightAfterTheExportWasAccepted_IsTooLate_AndTheExportGoesOn()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        var code = await rig.CodeShown();
        await rig.Same();
        await rig.Freeze(secrets: true);
        Assert.Equal("ok", await rig.Export(K1));
        Assert.Equal("not_legal", Refused(() => rig.Source.AnswerKeyCheck(MoveId, false, code)).Code);
        await rig.Source.WaitAsync(MoveId);
        Assert.Equal("not_legal", Refused(() => rig.Source.AnswerKeyCheck(MoveId, false, code)).Code);
        Assert.Equal(TeamMoveSource.Uploaded, rig.Source.StateOf(MoveId));
        Assert.Equal([(MoveId, true)], rig.Cloud.Answers);
    }

    [Fact]
    public async Task ARestart_KeepsTheConfirmedKey_AndDropsTheUnansweredOne()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        await rig.Same();
        await rig.Check(K2, "waiting0123456789");
        Assert.Equal(2, rig.KeyFiles().Length);

        rig.Restart();
        Assert.Empty(await rig.Source.PendingKeyChecksAsync(Ct));
        Assert.Single(rig.KeyFiles());
        Assert.Equal("key_changed", await rig.Check(K2));
        Assert.Equal("ok", await rig.Check(K1));
        Assert.Equal(2, rig.Cloud.Answers.Count);
        await rig.Freeze(secrets: true);
        rig.Restart();
        Assert.Equal("key_not_confirmed", await rig.Export(K2));
        Assert.Equal("ok", await rig.Export(K1));
        await rig.Source.WaitAsync(MoveId);
        Assert.Equal(TeamMoveSource.Uploaded, rig.Source.StateOf(MoveId));
    }

    [Fact]
    public async Task ADamagedKeyFile_ConfirmsNothing()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        await rig.Same();
        File.WriteAllText(Assert.Single(rig.KeyFiles()), "{ not json");
        rig.Restart();
        Assert.Equal("key_not_confirmed", await rig.Begin(secrets: true));
    }

    [Fact]
    public async Task ANinthUnansweredCheck_IsRefused_AndTheOldestStays()
    {
        var rig = await NewRig();
        for (var i = 1; i <= 8; i++)
        {
            Assert.Equal("ok", await rig.Check(K1, $"check00{i}"));
            rig.Clock.Now += TimeSpan.FromSeconds(1);
        }
        Assert.Equal("too_many_key_checks", await rig.Check(K1, "check009"));
        var waiting = (await rig.Source.PendingKeyChecksAsync(Ct)).Select(r => r["moveId"]!.GetValue<string>());
        Assert.Equal(Enumerable.Range(1, 8).Select(i => $"check00{i}"), waiting);
        Assert.Equal("key_changed", await rig.Check(K2, "check001"));
        Assert.Equal("ok", await rig.Check(K1, "check001"));

        // A confirmed one waits no more, so its place is free.
        await rig.Same("check001");
        Assert.Equal("ok", await rig.Check(K1, "check009"));
        Assert.Equal("too_many_key_checks", await rig.Check(K1, "check010"));
    }

    [Fact]
    public async Task AConfirmedKey_LastsADay_WhenItsMoveNeverBegins_AndAsLongAsItsMoveIsOpen()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        await rig.Same();
        rig.Clock.Now += TimeSpan.FromHours(24) - TimeSpan.FromSeconds(1);
        await rig.Freeze(secrets: true);
        rig.Clock.Now += TimeSpan.FromDays(2);
        Assert.Equal("ok", await rig.Begin(secrets: true));

        await rig.Check(K1, "never0123456789");
        await rig.Same("never0123456789");
        rig.Clock.Now += TimeSpan.FromHours(24);
        await rig.Source.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.Equal(MoveId + ".keycheck", Path.GetFileName(Assert.Single(rig.KeyFiles())));
    }

    [Fact]
    public async Task AClockSetBack_EndsAnUnansweredCheck_AndAConfirmedKeyWhoseMoveIsNotOpen()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        var code = await rig.CodeShown();
        await rig.Check(K1, "confirmed0123456");
        await rig.Same("confirmed0123456");

        // Set back by 5 minutes: nothing changes.
        rig.Clock.Now -= TimeSpan.FromMinutes(5);
        Assert.Equal(code, await rig.CodeShown());
        Assert.Equal("key_changed", await rig.Check(K2));
        Assert.Equal("key_changed", await rig.Check(K2, "confirmed0123456"));
        Assert.Equal(2, rig.KeyFiles().Length);

        // By more: both have run out, and the person compares again.
        rig.Clock.Now -= TimeSpan.FromSeconds(1);
        Assert.Empty(await rig.Source.PendingKeyChecksAsync(Ct));
        Assert.Empty(rig.KeyFiles());
        Assert.Equal("not_found", Refused(() => rig.Source.AnswerKeyCheck(MoveId, true, code)).Code);
        Assert.Equal("key_not_confirmed", await rig.Begin(secrets: true));
        Assert.Equal("ok", await rig.Check(K2));
        Assert.Equal("ok", await rig.Check(K2, "confirmed0123456"));
        Assert.Equal(2, (await rig.Source.PendingKeyChecksAsync(Ct)).Count);
    }

    [Fact]
    public async Task AClockSetBack_KeepsTheConfirmedKeyOfAnOpenMove_AlsoAfterARestart()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        await rig.Same();
        await rig.Freeze(secrets: true);
        rig.Clock.Now -= TimeSpan.FromDays(400);
        Assert.Equal("ok", await rig.Begin(secrets: true));
        rig.Restart();
        Assert.Equal("ok", await rig.Export(K1));
        await rig.Source.WaitAsync(MoveId);
        Assert.Equal(TeamMoveSource.Uploaded, rig.Source.StateOf(MoveId));
    }

    [Theory]
    [InlineData("finished")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("cancelled before it began")]
    public async Task AConfirmedKey_GoesWhenItsMoveEnds(string how)
    {
        var rig = await NewRig();
        await rig.Check(K1);
        await rig.Same();
        Assert.Single(rig.KeyFiles());
        if (how != "cancelled before it began") await rig.Freeze(secrets: true);
        if (how is "finished" or "failed")
        {
            rig.Cloud.RefuseTransfer = how == "failed";
            Assert.Equal("ok", await rig.Export(K1));
            await rig.Source.WaitAsync(MoveId);
        }
        if (how == "finished") Assert.Equal("ok", await rig.Ask(TeamMoveLink.FinishType));
        if (how.StartsWith("cancelled", StringComparison.Ordinal)) Assert.Equal("ok", await rig.Ask(TeamMoveLink.CancelType));
        Assert.Empty(rig.KeyFiles());
        Assert.Empty(await rig.Source.PendingKeyChecksAsync(Ct));
        // A late question about a move that ended here opens no new comparison.
        if (how != "cancelled before it began") Assert.Equal("not_legal", await rig.Check(K1));
    }

    [Fact]
    public async Task AnotherTeamThanTheOneOfTheCheck_IsRefused_WithSecretsAndWithout()
    {
        var rig = await NewRig();
        Assert.Equal("not_found", await rig.Check(K1, team: Guid.NewGuid().ToString("D")));
        Assert.Equal("bad_request", await rig.Check(K1, team: "Alpha"));
        Assert.Empty(rig.KeyFiles());

        await rig.Check(K1);
        Assert.Equal("key_changed", await rig.Check(K1, team: rig.Beta));
        await rig.Same();
        Assert.Equal("key_changed", await rig.Begin(secrets: true, team: rig.Beta));
        Assert.Equal("key_changed", await rig.Begin(secrets: false, team: rig.Beta));
        Assert.All(await rig.Engine.TeamsAsync(Ct), t => Assert.False(t.Paused));
        Assert.Equal("none", rig.Source.StateOf(MoveId));
    }

    [Fact]
    public async Task AnExport_OfAnotherTeamThanTheOneOfTheCheck_IsRefused()
    {
        var rig = await NewRig();
        await rig.Freeze(); // Alpha, begun without a check
        Assert.Equal("ok", await rig.Check(K1, team: rig.Beta));
        await rig.Same();
        Assert.Equal("key_changed", await rig.Export(K1));
        Assert.Equal("key_changed", await rig.Export(null));
        rig.NothingSealed();
    }

    [Fact]
    public async Task AMoveIdThatDiffersInLetterCaseOnly_IsNotTheSameMove()
    {
        var rig = await NewRig();
        await rig.Check(K1);
        await rig.Same();
        Assert.Equal("key_changed", await rig.Check(K2, MoveId.ToUpperInvariant()));
        Assert.Equal("ok", await rig.Check(K1));
    }

    [Fact]
    public async Task ABadKeyOrMoveId_IsRefused_AndWithTeamMovesOffNothingIsShown()
    {
        var rig = await NewRig();
        Assert.Equal("bad_request", await rig.Check("not a key"));
        Assert.Equal("bad_request", await rig.Ask(TeamMoveLink.KeyCheckType, new JsonObject { ["teamUid"] = rig.Alpha, ["secretsKey"] = 7 }));
        Assert.Equal("bad_request", await rig.Check(K1, "../../evil"));
        Assert.Empty(rig.KeyFiles());
        var off = await new TeamMoveLink(rig.Source, () => false).HandleAsync(
            new JsonObject { ["type"] = "teams.moveKeyCheck", ["id"] = "1", ["moveId"] = MoveId, ["secretsKey"] = K1, ["teamUid"] = rig.Alpha }, Ct);
        Assert.Equal("not_allowed", off["reason"]!.GetValue<string>());
        Assert.Empty(await rig.Source.PendingKeyChecksAsync(Ct));
        Assert.True(TeamMoveLink.IsSiteMessage("teams.moveKeyCheck"));
    }

    [Fact]
    public async Task AKeyWhosePointIsNotOnTheCurve_IsABadRequest_AndNothingIsShown()
    {
        var rig = await NewRig();
        var off = Convert.FromBase64String(K1);
        off[^1] ^= 1;
        Assert.Equal("bad_request", await rig.Check(Convert.ToBase64String(off)));
        Assert.Empty(rig.KeyFiles());
    }

    [Fact]
    public void TheAnswersOnTheWire_CarryTheMoveIdOnly()
    {
        var sent = new List<string>();
        var cloud = new HttpTeamMoveCloud(new HttpClient(), () => null, m => sent.Add(m.ToJsonString()));
        cloud.KeyAnswered(MoveId, true);
        cloud.KeyAnswered(MoveId, false);
        Assert.Equal([$$"""{"type":"move.keyConfirmed","moveId":"{{MoveId}}"}""", $$"""{"type":"move.keyRefused","moveId":"{{MoveId}}"}"""], sent);
    }

    [Fact]
    public void TheHello_OffersTheCheck_WhileTeamMovesIsOn()
    {
        static List<string> Caps(JsonObject hello) => [.. hello["caps"]!.AsArray().Select(c => c!.GetValue<string>())];
        Assert.Contains("teamMovesCheck", Caps(CloudLink.Hello(teamMoves: true)));
        Assert.DoesNotContain("teamMovesCheck", Caps(CloudLink.Hello()));
    }

    // ------------------------------------------------------------------ the window

    private static RpcDispatcher Rpc(Rig rig)
    {
        var terminals = new TerminalHub(new AppEvents());
        var win = OperatingSystem.IsWindows();
        var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString),
            new MemberLayouts(win ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data", win ? @"C:\Program Files\Yawble" : "/opt/yawble", win ? @"C:\Users\pat" : "/home/pat"),
            new FakeModelCredentials(), new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
        return new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui, audit: rig.Engine.Audit);
    }

    [Fact]
    public async Task TheWindow_ReadsTheCodeWithItsOwnTeamName_AndAnswersIt()
    {
        var rig = await NewRig();
        var rpc = Rpc(rig);
        async Task<string> Pending() => (await rpc.DispatchAsAsync(Actor.Window, "teams.moveKeyPending", [], Ct))!.ToJsonString();
        Assert.Equal("[]", await Pending());

        Assert.Equal("ok", await rig.Ask(TeamMoveLink.KeyCheckType,
            new JsonObject { ["secretsKey"] = K1, ["teamUid"] = rig.Alpha, ["target"] = "Birch", ["teamName"] = "Not its name", ["code"] = "AAAAAAAAAAAAAAAAAAAA" }));
        var code = TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(K1), false);
        Assert.Equal($$"""[{"moveId":"{{MoveId}}","team":"Alpha","target":"Birch","code":"{{code}}","creates":false}]""", await Pending());

        Task<JsonNode?> Answer(JsonObject p) => rpc.DispatchAsAsync(Actor.Window, "teams.moveKeyAnswer", p, Ct);
        await Assert.ThrowsAsync<RpcException>(() => Answer(new JsonObject { ["moveId"] = MoveId, ["code"] = code })); // without same nothing is assumed
        var wrong = await Assert.ThrowsAsync<RpcException>(() => Answer(new JsonObject { ["moveId"] = MoveId, ["same"] = true, ["code"] = "AAAAAAAAAAAAAAAAAAAA" }));
        Assert.Equal("key_changed", wrong.Code);
        Assert.Empty(rig.Cloud.Answers);
        Assert.Equal("""{"ok":true}""", (await Answer(new JsonObject { ["moveId"] = MoveId, ["same"] = true, ["code"] = code }))!.ToJsonString());
        Assert.Equal([(MoveId, true)], rig.Cloud.Answers);
        Assert.Equal("[]", await Pending());
    }

    [Fact]
    public async Task NobodyButTheWindow_ReadsOrAnswers()
    {
        var rig = await NewRig();
        var rpc = Rpc(rig);
        await rig.Check(K1);
        var answer = new JsonObject { ["moveId"] = MoveId, ["same"] = true, ["code"] = await rig.CodeShown() };
        foreach (var actor in new[] { Actor.CloudViewer("ann"), Actor.CloudViewer("vera", RemoteAccess.Read), Actor.ExternalClient("cli"), new Actor(Actor.Concierge, "ann") })
        {
            Assert.Equal("forbidden", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsAsync(actor, "teams.moveKeyPending", [], Ct))).Code);
            Assert.Equal("forbidden", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsAsync(actor, "teams.moveKeyAnswer", answer.DeepClone().AsObject(), Ct))).Code);
        }
        Assert.Empty(rig.Cloud.Answers);
        Assert.Equal("key_not_confirmed", await rig.Begin(secrets: true));
    }

    [Fact]
    public async Task NoCodeAndNoKey_InALogAnAuditLineAnErrorOrAFile()
    {
        var rig = await NewRig();
        var rpc = Rpc(rig);
        var said = new List<string>();
        await rig.Check(K1);
        await rig.Check(K2);
        var code = await rig.CodeShown();
        var other = TeamMoveCheck.KeyCode(MoveId, Convert.FromBase64String(K2), false);
        foreach (var c in new[] { other, code })
            try { await rpc.DispatchAsAsync(Actor.Window, "teams.moveKeyAnswer", new JsonObject { ["moveId"] = MoveId, ["same"] = true, ["code"] = c }, Ct); }
            catch (RpcException e) { said.Add(e.ToString()); }
        await rig.Freeze(secrets: true);
        await rig.Export(K2);
        await rig.Export("bad");
        said.AddRange(rig.Log);
        said.AddRange(rig.Engine.Audit!.Recent(200).Select(r => $"{r.Method} {r.Target} {r.Outcome}"));
        said.AddRange(rig.KeyFiles().Select(File.ReadAllText));
        Assert.Contains(said, l => l.Contains("teams.moveKeyAnswer"));
        var all = string.Join("\n", said);
        foreach (var hidden in new[] { code, other, K1, K2 }) Assert.DoesNotContain(hidden, all);
    }
}
