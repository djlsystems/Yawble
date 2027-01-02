using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Whole moves from Harbor, which holds the team Alpha, to Lantern, through each computer's real link: the signature over the
/// package, what the new computer checks before it unpacks, the question for a move without a check and the failed check.
/// </summary>
public class TeamMovePackageCheckTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string First = "move-first-0123456789";
    private const string Later = "move-later-0123456789";

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "movecheck-" + Guid.NewGuid().ToString("N")[..8])).FullName;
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

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new NotSupportedException();
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new NotSupportedException();
    }

    private sealed class Cloud : ITeamMoveCloud, ITeamMoveTargetCloud
    {
        public Dictionary<int, byte[]> Parts { get; } = [];
        public Dictionary<int, byte[]> Download { get; set; } = [];
        public List<MoveUploaded> Uploads { get; } = [];
        public List<MoveReady> Readies { get; } = [];
        public int Gets { get; private set; }

        public Task<IReadOnlyList<int>> BeginTransferAsync(string moveId, long storedBytes, int parts, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<int>>([.. Enumerable.Range(1, parts)]);
        public Task PutPartAsync(string moveId, int n, byte[] stored, CancellationToken ct) { Parts[n] = stored; return Task.CompletedTask; }
        public Task<IReadOnlyList<int>> SealAsync(string moveId, CancellationToken ct) => Task.FromResult<IReadOnlyList<int>>([]);
        public Task<byte[]> GetPartAsync(string moveId, int n, CancellationToken ct) { Gets++; return Task.FromResult(Download[n]); }
        public void Progress(string moveId, string state, long done, long total, string? note) { }
        public void Uploaded(MoveUploaded uploaded) => Uploads.Add(uploaded);
        public void KeyAnswered(string moveId, bool same) { }
        public void PairAnswered(string moveId, bool confirmed) { }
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
            Target = new TeamMoveTarget(Engine, Cloud, InDir, null, Log.Add, Identity)
            { ProgressInterval = TimeSpan.Zero, Clock = Clock, UncheckedPoll = TimeSpan.FromMilliseconds(10) };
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
    }

    private async Task<Pc> NewPc(string name, bool team)
    {
        var db = new TempDb(pooled: true);
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new FakeBundler() };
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

    private static string Reason(JsonObject answer) => answer["ok"]!.GetValue<bool>() ? "ok" : answer["reason"]!.GetValue<string>();
    private static string? Text(JsonObject o, string field) => o[field]?.GetValue<string>();

    // ------------------------------------------------------------------ what the cloud passes on

    private static async Task<JsonObject> Preview(Pc lantern, string uid, string moveId, string? sourceKey = null, string? commit = null, string sourceName = "Harbor",
        string sourceId = "harbor-id")
    {
        var message = new JsonObject { ["role"] = "target", ["teamUid"] = uid, ["sourceId"] = sourceId, ["sourceName"] = sourceName, ["teamName"] = "Alpha" };
        if (sourceKey is not null) { message["sourceKey"] = sourceKey; message["sourceCommit"] = commit; }
        return await lantern.Send(TeamMoveLink.PreviewType, moveId, message);
    }

    /// <summary>Steps 1 to 4 as a cloud sends them, and "Same" wherever a code is shown.</summary>
    private static async Task Compare(Pc harbor, Pc lantern, string uid, string moveId)
    {
        var keys = await harbor.Send(TeamMoveLink.KeysType, moveId, new JsonObject { ["teamUid"] = uid });
        var preview = await Preview(lantern, uid, moveId, Text(keys, "moveKey"), Text(keys, "commit"));
        Assert.Equal("ok", Reason(preview));
        var pair = await harbor.Send(TeamMoveLink.PairType, moveId, new JsonObject
        {
            ["teamUid"] = uid, ["targetName"] = "Lantern", ["targetId"] = "lantern-id", ["targetKey"] = Text(preview, "moveKey"),
            ["challenge"] = Text(preview, "challenge"), ["targetPaired"] = preview["paired"]!.GetValue<bool>(),
        });
        Assert.Equal("ok", Reason(pair));
        if (pair["sourceRandom"] is null) return;
        Assert.Equal("ok", Reason(await lantern.Send(TeamMoveLink.PairCheckType, moveId, new JsonObject { ["sourceRandom"] = Text(pair, "sourceRandom") })));
        if ((await harbor.Source.PendingPairChecksAsync(Ct)).SingleOrDefault(r => Text(r, "moveId") == moveId) is { } here)
            Assert.True(await harbor.Source.AnswerPairAsync(moveId, true, Text(here, "code")!, Ct));
        if (lantern.Target.PendingPairChecks().SingleOrDefault(r => Text(r, "moveId") == moveId) is { } there)
            Assert.True(lantern.Target.AnswerPair(moveId, true, Text(there, "code")!));
    }

    /// <summary>Two computers that compared before; that move was then cancelled.</summary>
    private async Task<(Pc Harbor, Pc Lantern, string Uid)> Compared()
    {
        var (harbor, lantern, uid) = await Computers();
        await Compare(harbor, lantern, uid, First);
        await harbor.Send(TeamMoveLink.CancelType, First, new JsonObject { ["reason"] = "cancelled" });
        await lantern.Send(TeamMoveLink.CancelType, First, new JsonObject { ["reason"] = "cancelled" });
        return (harbor, lantern, uid);
    }

    private sealed record Package(string MoveId, Dictionary<int, byte[]> Parts, string ContentKey, long Bytes, string Hash, string? Signature);

    private static async Task<Package> Export(Pc harbor, string uid, string moveId)
    {
        JsonObject begun;
        do
        {
            begun = await harbor.Send(TeamMoveLink.BeginType, moveId, new JsonObject { ["teamUid"] = uid, ["targetName"] = "Lantern" });
            Assert.Equal("ok", Reason(begun));
        } while (Text(begun, "state") != "frozen");
        harbor.Cloud.Parts.Clear();
        Assert.Equal("ok", Reason(await harbor.Send(TeamMoveLink.ExportType, moveId)));
        await harbor.Source.WaitAsync(moveId);
        Assert.Equal(TeamMoveSource.Uploaded, harbor.Source.StateOf(moveId));
        var told = harbor.Cloud.Uploads.Last();
        return new Package(moveId, new(harbor.Cloud.Parts), told.ContentKey, told.Bytes, told.ManifestHash, told.Signature);
    }

    /// <summary>What a cloud that holds the content key can do: open the package, change it, and seal it again with a hash that matches.</summary>
    private static Package Resealed(Package p, string? moveId = null, Action<byte[]>? change = null, byte[]? newKey = null)
    {
        var key = Convert.FromBase64String(p.ContentKey);
        var plain = Enumerable.Range(1, p.Parts.Count).SelectMany(n => TeamMoveParts.Open(key, p.MoveId, n, p.Parts.Count, p.Parts[n])).ToArray();
        change?.Invoke(plain);
        var id = moveId ?? p.MoveId;
        var with = newKey ?? key;
        var parts = new Dictionary<int, byte[]>();
        for (var n = 1; n <= p.Parts.Count; n++)
            parts[n] = TeamMoveParts.Seal(with, id, n, p.Parts.Count,
                plain.AsSpan((n - 1) * TeamMoveParts.PartSize, TeamMoveParts.StoredSize(plain.Length, n) - TeamMoveParts.Overhead));
        return p with { MoveId = id, Parts = parts, ContentKey = Convert.ToBase64String(with), Hash = Convert.ToHexString(SHA256.HashData(plain)).ToLowerInvariant() };
    }

    private static async Task<JsonObject> SendImport(Pc lantern, Package p, string sourceName = "Harbor")
    {
        lantern.Cloud.Download = p.Parts;
        var message = new JsonObject
        {
            ["contentKey"] = p.ContentKey, ["bytes"] = p.Bytes, ["parts"] = p.Parts.Count, ["manifestHash"] = p.Hash, ["sourceName"] = sourceName,
            ["goAheadAnyway"] = true,
        };
        if (p.Signature is not null) message["signature"] = p.Signature;
        return await lantern.Send(TeamMoveLink.ImportType, p.MoveId, message);
    }

    private static async Task<MoveReady> Import(Pc lantern, Package p, string sourceName = "Harbor")
    {
        Assert.Equal("ok", Reason(await SendImport(lantern, p, sourceName)));
        await lantern.Target.WaitAsync(p.MoveId);
        return lantern.Cloud.Readies.Last(r => r.MoveId == p.MoveId);
    }

    private static JsonObject Record(Pc lantern, string moveId) => JsonNode.Parse(File.ReadAllText(Path.Combine(lantern.InDir, "in-" + moveId + ".json")))!.AsObject();

    private static async Task NothingLanded(Pc lantern)
    {
        Assert.Empty(await lantern.Engine.TeamKeysAsync(Ct));
        var teams = Path.Combine(lantern.Root, "teams");
        Assert.True(!Directory.Exists(teams) || !Directory.EnumerateFileSystemEntries(teams).Any());
    }

    /// <summary>The refusal as the cloud hears it, nothing here, and the old computer's roll-back puts its team back.</summary>
    private static async Task Refused(Pc harbor, Pc lantern, MoveReady ready, string reason)
    {
        Assert.False(ready.Ok);
        Assert.Equal(reason, ready.Reason);
        await NothingLanded(lantern);
        await harbor.Send(TeamMoveLink.CancelType, harbor.Cloud.Uploads.Last().MoveId, new JsonObject { ["reason"] = reason });
        Assert.False(Assert.Single(await harbor.Engine.TeamsAsync(Ct)).Paused);
    }

    // ------------------------------------------------------------------ a checked move

    [Fact]
    public async Task ASignedMove_LandsChecked_WithoutAPackageCode()
    {
        var (harbor, lantern, uid) = await Computers();
        await Compare(harbor, lantern, uid, First);
        var package = await Export(harbor, uid, First);
        Assert.NotNull(package.Signature);
        var kept = JsonNode.Parse(File.ReadAllText(Path.Combine(harbor.OutDir, First + ".pair")))!;
        Assert.Equal(Convert.ToBase64String(Convert.FromHexString(package.Hash)), kept["packageSha256"]!.GetValue<string>());

        var ready = await Import(lantern, package);
        Assert.True(ready.Ok, string.Join(", ", ready.Failed));
        var record = Record(lantern, First);
        Assert.True(record["checked"]!.GetValue<bool>());
        Assert.Null(record["checkCode"]);
        Assert.Equal("Alpha", record["teamName"]!.GetValue<string>());
        Assert.Empty(lantern.Target.PendingUnchecked());
        Assert.DoesNotContain(lantern.Log.Concat(harbor.Log), l => l.Contains(package.Signature!, StringComparison.Ordinal));

        // A repeat, also after a restart, imports nothing a second time.
        var gets = lantern.Cloud.Gets;
        Assert.Equal("ok", Reason(await SendImport(lantern, package)));
        lantern.Restart();
        Assert.Equal("ok", Reason(await SendImport(lantern, package)));
        await lantern.Target.WaitAsync(First);
        Assert.Equal(gets, lantern.Cloud.Gets);
        Assert.Single(await lantern.Engine.TeamKeysAsync(Ct));
    }

    [Theory]
    [InlineData("one byte")]
    [InlineData("a package of the cloud's own key")]
    [InlineData("no signature")]
    [InlineData("a wrong signature")]
    public async Task AChangedPackage_OrAStrippedSignature_IsRefused_BeforeAnythingIsUnpacked(string how)
    {
        var (harbor, lantern, uid) = await Computers();
        await Compare(harbor, lantern, uid, First);
        var package = await Export(harbor, uid, First);
        package = how switch
        {
            "one byte" => Resealed(package, change: plain => plain[plain.Length / 2] ^= 1),
            "a package of the cloud's own key" => Resealed(package, change: plain => plain[^1] ^= 1, newKey: TeamMoveParts.NewKey()),
            "no signature" => package with { Signature = null },
            _ => package with { Signature = Convert.ToBase64String(new byte[64]) },
        };
        await Refused(harbor, lantern, await Import(lantern, package), TeamMoveTarget.PackageCheckFailed);
        Assert.Empty(lantern.Target.PendingUnchecked());

        var row = Assert.Single(lantern.Target.CheckFailures());
        Assert.Equal((First, "Alpha", "Harbor", TeamMoveTarget.PackageCheckFailed),
            (Text(row, "moveId"), Text(row, "team"), Text(row, "source"), Text(row, "failed")));
        Assert.Null(row["cloudName"]);
        lantern.Restart();
        Assert.Single(lantern.Target.CheckFailures());
        lantern.Target.DismissFailure(First);
        lantern.Target.DismissFailure(First);
        lantern.Target.DismissFailure("move-unknown-0123456789");
        Assert.Empty(lantern.Target.CheckFailures());
    }

    [Theory]
    [InlineData("computer")]
    [InlineData("kind")]
    [InlineData("team")]
    [InlineData("move")]
    [InlineData("challenge")]
    public async Task ASignatureForAnythingElse_IsRefused(string field)
    {
        var (harbor, lantern, uid) = await Computers();
        await Compare(harbor, lantern, uid, First);
        var package = await Export(harbor, uid, First);
        var expect = JsonNode.Parse(File.ReadAllText(Path.Combine(lantern.InDir, First + ".expect")))!;
        var own = harbor.Identity.Key();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var signature = own.Sign(TeamMoveSign.PackageForm(
            field == "move" ? Later : First,
            field == "kind",
            field == "team" ? Guid.NewGuid() : Guid.Parse(uid),
            own.PublicKey,
            field == "computer" ? other.ExportSubjectPublicKeyInfo() : lantern.Identity.Key().PublicKey,
            field == "challenge" ? new byte[32] : Convert.FromBase64String(expect["challenge"]!.GetValue<string>()),
            Convert.FromHexString(package.Hash)));
        await Refused(harbor, lantern, await Import(lantern, package with { Signature = Convert.ToBase64String(signature) }), TeamMoveTarget.PackageCheckFailed);
    }

    [Fact]
    public async Task APackageOfAnotherTeamThanTheMoveWasToldOf_IsRefused()
    {
        var (harbor, lantern, uid) = await Computers();
        var keys = await harbor.Send(TeamMoveLink.KeysType, First, new JsonObject { ["teamUid"] = uid });
        await Compare(harbor, lantern, uid, Later);
        await harbor.Send(TeamMoveLink.CancelType, Later, new JsonObject { ["reason"] = "cancelled" });
        var told = Guid.NewGuid();
        Assert.Equal("ok", Reason(await Preview(lantern, told.ToString("D"), First, Text(keys, "moveKey"), Text(keys, "commit"))));
        var package = await Export(harbor, uid, First);
        var expect = JsonNode.Parse(File.ReadAllText(Path.Combine(lantern.InDir, First + ".expect")))!;
        var own = harbor.Identity.Key();
        // Signed for the team the new computer was told of, over a package that holds another one.
        var signature = own.Sign(TeamMoveSign.PackageForm(First, false, told, own.PublicKey, lantern.Identity.Key().PublicKey,
            Convert.FromBase64String(expect["challenge"]!.GetValue<string>()), Convert.FromHexString(package.Hash)));
        await Refused(harbor, lantern, await Import(lantern, package with { Signature = Convert.ToBase64String(signature) }), TeamMoveTarget.PackageCheckFailed);
    }

    [Theory]
    [InlineData("under a new move")]
    [InlineData("without the expectation")]
    public async Task AReplayedPackage_IsRefused(string how)
    {
        var (harbor, lantern, uid) = await Computers();
        await Compare(harbor, lantern, uid, First);
        var package = await Export(harbor, uid, First);
        var replay = package;
        if (how == "under a new move")
        {
            var keys = await harbor.Send(TeamMoveLink.KeysType, Later, new JsonObject { ["teamUid"] = uid });
            Assert.Equal("ok", Reason(await Preview(lantern, uid, Later, Text(keys, "moveKey"), Text(keys, "commit"))));
            replay = Resealed(package, moveId: Later);
        }
        else File.Delete(Path.Combine(lantern.InDir, First + ".expect"));
        await Refused(harbor, lantern, await Import(lantern, replay), TeamMoveTarget.PackageCheckFailed);

        // The same move again, after a restart, starts nothing.
        lantern.Restart();
        Assert.Equal("not_legal", Reason(await SendImport(lantern, replay)));
    }

    [Fact]
    public async Task ACloudThatSaysTheNewComputerKnowsTheOld_IsNotBelieved_AndAnotherKeyNeitherIs()
    {
        var (harbor, lantern, uid) = await Compared();
        lantern.Identity.ForgetAll();
        var keys = await harbor.Send(TeamMoveLink.KeysType, Later, new JsonObject { ["teamUid"] = uid });
        var preview = await Preview(lantern, uid, Later, Text(keys, "moveKey"), Text(keys, "commit"));
        Assert.Equal("ok", Reason(await harbor.Send(TeamMoveLink.PairType, Later, new JsonObject
        {
            ["teamUid"] = uid, ["targetName"] = "Lantern", ["targetId"] = "lantern-id", ["targetKey"] = Text(preview, "moveKey"),
            ["challenge"] = Text(preview, "challenge"), ["targetPaired"] = true,
        })));
        var package = await Export(harbor, uid, Later);
        Assert.NotNull(package.Signature);
        await Refused(harbor, lantern, await Import(lantern, package), TeamMoveTarget.PairNotConfirmedImport);
        Assert.Empty(lantern.Target.CheckFailures());
    }

    [Fact]
    public async Task ASignedMove_NamesTheComputerAsItWasCompared_AndShowsTheCloudsNameBesideIt()
    {
        var (harbor, lantern, uid) = await Compared();
        await Compare(harbor, lantern, uid, Later);
        var package = await Export(harbor, uid, Later);
        var ready = await Import(lantern, package with { Signature = null }, sourceName: "Attic");
        Assert.Equal(TeamMoveTarget.PackageCheckFailed, ready.Reason);
        var row = Assert.Single(lantern.Target.CheckFailures());
        Assert.Equal(("Harbor", "Attic"), (Text(row, "source"), Text(row, "cloudName")));
    }

    [Fact]
    public async Task OnlyTheNewestEightFailedChecks_AreShown()
    {
        var lantern = await NewPc("Lantern", team: false);
        Directory.CreateDirectory(lantern.InDir);
        for (var i = 0; i < 10; i++)
            File.WriteAllText(Path.Combine(lantern.InDir, $"in-move-failed-{i:00}.json"), new JsonObject
            {
                ["state"] = "failed", ["failedReason"] = TeamMoveTarget.PackageCheckFailed, ["failedAt"] = _clock.Now.AddMinutes(i).ToString("O"),
            }.ToJsonString());
        var rows = lantern.Target.CheckFailures();
        Assert.Equal(TeamMoveTarget.MaxFailureRows, rows.Count);
        Assert.Equal("move-failed-09", Text(rows[0], "moveId"));
        Assert.Equal(("a team", "another computer"), (Text(rows[0], "team"), Text(rows[0], "source")));
    }

    // ------------------------------------------------------------------ a move without a check

    [Fact]
    public async Task ANewComputerThatNeverCompared_TakesAnUnsignedMoveAsBefore_WithThePackageCode()
    {
        var (harbor, lantern, uid) = await Computers();
        Assert.Null((await Preview(lantern, uid, First))["uncheckedWait"]);
        var package = await Export(harbor, uid, First);
        Assert.Null(package.Signature);
        var ready = await Import(lantern, package);
        Assert.True(ready.Ok, string.Join(", ", ready.Failed));
        var record = Record(lantern, First);
        Assert.False(record["checked"]!.GetValue<bool>());
        Assert.NotNull(record["checkCode"]);
    }

    [Fact]
    public async Task AComparedComputer_AsksBeforeAnythingIsPaused_AndTheAllowedMoveLands()
    {
        var (harbor, lantern, uid) = await Compared();
        var preview = await Preview(lantern, uid, Later);
        Assert.True(preview["uncheckedWait"]!.GetValue<bool>());
        Assert.False(Assert.Single(await harbor.Engine.TeamsAsync(Ct)).Paused);
        var row = Assert.Single(lantern.Target.PendingUnchecked());
        Assert.Equal((Later, "Alpha", "Harbor", true), (Text(row, "moveId"), Text(row, "team"), Text(row, "source"), row["unchecked"]!.GetValue<bool>()));
        Assert.NotNull(row["comparedBefore"]);
        Assert.Null(row["listEmpty"]);

        Assert.True(lantern.Target.AnswerUnchecked(Later, true));
        Assert.False(lantern.Target.AnswerUnchecked(Later, false));
        Assert.Empty(lantern.Target.PendingUnchecked());
        lantern.Restart();
        Assert.Null((await Preview(lantern, uid, Later))["uncheckedWait"]);
        var ready = await Import(lantern, await Export(harbor, uid, Later));
        Assert.True(ready.Ok, string.Join(", ", ready.Failed));
        Assert.NotNull(Record(lantern, Later)["checkCode"]);
        Assert.False(File.Exists(Path.Combine(lantern.InDir, Later + ".ask")));
    }

    [Theory]
    [InlineData("another computer", false)]
    [InlineData("forgotten", true)]
    public async Task TheQuestion_SaysWhetherThatComputerWasCompared(string who, bool listEmpty)
    {
        var (_, lantern, uid) = await Compared();
        if (who == "forgotten") lantern.Identity.ForgetAll();
        var sourceName = who == "forgotten" ? "Harbor" : "Attic";
        await Preview(lantern, uid, Later, sourceName: sourceName, sourceId: "other-id");
        var row = Assert.Single(lantern.Target.PendingUnchecked());
        Assert.Null(row["comparedBefore"]);
        Assert.Equal(listEmpty, row["listEmpty"] is not null);
        Assert.Equal(sourceName, Text(row, "source"));

        // The cloud's id of a compared computer under another name: the kept name, with the cloud's beside it.
        if (listEmpty) return;
        await Preview(lantern, uid, "move-third-0123456789", sourceName: "Attic");
        var known = lantern.Target.PendingUnchecked().Single(r => Text(r, "moveId") == "move-third-0123456789");
        Assert.Equal(("Harbor", "Attic"), (Text(known, "source"), Text(known, "cloudName")));
    }

    [Fact]
    public async Task StopTheMove_RefusesThePreviewAndAnyImport()
    {
        var (harbor, lantern, uid) = await Compared();
        await Preview(lantern, uid, Later);
        Assert.True(lantern.Target.AnswerUnchecked(Later, false));
        Assert.Equal(TeamMoveTarget.UncheckedNotAllowed, Reason(await Preview(lantern, uid, Later)));
        var package = await Export(harbor, uid, Later);
        await Refused(harbor, lantern, await Import(lantern, package), TeamMoveTarget.UncheckedNotAllowed);
        Assert.Equal(0, lantern.Cloud.Gets);
        Assert.Empty(lantern.Target.CheckFailures());
        Assert.True(File.Exists(Path.Combine(lantern.InDir, Later + ".ask")));
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("stop")]
    [InlineData("ten minutes")]
    public async Task AnImportBeforeAnyAnswer_AsksAndWaits_BeforeItDownloads(string what)
    {
        var (harbor, lantern, uid) = await Compared();
        // A question a preview opened runs out; the import asks it again.
        await Preview(lantern, uid, Later);
        _clock.Now += TimeSpan.FromMinutes(11);
        Assert.Empty(lantern.Target.PendingUnchecked());
        Assert.False(lantern.Target.AnswerUnchecked(Later, true));
        Assert.True((await Preview(lantern, uid, Later))["uncheckedWait"]!.GetValue<bool>());
        var package = await Export(harbor, uid, Later);
        Assert.Equal("ok", Reason(await SendImport(lantern, package)));
        var running = lantern.Target.WaitAsync(Later);
        while (lantern.Target.PendingUnchecked().Count == 0) await Task.Delay(10, Ct);
        Assert.Equal(0, lantern.Cloud.Gets);
        Assert.False(running.IsCompleted);

        if (what == "ten minutes") _clock.Now += TimeSpan.FromMinutes(10);
        else Assert.True(lantern.Target.AnswerUnchecked(Later, what == "allow"));
        await running;
        var ready = lantern.Cloud.Readies.Single();
        if (what == "allow") Assert.True(ready.Ok, string.Join(", ", ready.Failed));
        else await Refused(harbor, lantern, ready, TeamMoveTarget.UncheckedNotAllowed);
    }

    [Fact]
    public async Task ACancel_EndsAWaitingImport_AndItsQuestion()
    {
        var (harbor, lantern, uid) = await Compared();
        var package = await Export(harbor, uid, Later);
        Assert.Equal("ok", Reason(await SendImport(lantern, package)));
        while (lantern.Target.PendingUnchecked().Count == 0) await Task.Delay(10, Ct);
        Assert.Equal("ok", Reason(await lantern.Send(TeamMoveLink.CancelType, Later, new JsonObject { ["reason"] = "cancelled" })));
        Assert.Empty(lantern.Target.PendingUnchecked());
        Assert.False(File.Exists(Path.Combine(lantern.InDir, Later + ".ask")));
        await NothingLanded(lantern);
    }

    [Fact]
    public async Task ACancelBeforeTheImport_ReachesTheNewComputersQuestion_ThroughTheLink()
    {
        var (_, lantern, uid) = await Compared();
        await Preview(lantern, uid, Later);
        Assert.Equal("ok", Reason(await lantern.Send(TeamMoveLink.CancelType, Later, new JsonObject { ["reason"] = "cancelled" })));
        Assert.Empty(lantern.Target.PendingUnchecked());
        Assert.False(File.Exists(Path.Combine(lantern.InDir, Later + ".ask")));
    }

    [Fact]
    public async Task ASignatureWithoutAnExpectation_IsRefused_WithoutAQuestion_AndOneThatCannotBeReadIsABadRequest()
    {
        var (harbor, lantern, uid) = await Compared();
        // The downgrade that takes the source's key from the preview: its question names the team, the failed check does not.
        await Preview(lantern, uid, Later);
        var package = await Export(harbor, uid, Later);
        Assert.Equal("bad_request", Reason(await SendImport(lantern, package with { Signature = "not a signature" })));
        await Refused(harbor, lantern, await Import(lantern, package with { Signature = Convert.ToBase64String(new byte[64]) }), TeamMoveTarget.PackageCheckFailed);
        var row = Assert.Single(lantern.Target.CheckFailures());
        Assert.Equal("a team", Text(row, "team"));
    }

    [Fact]
    public async Task ANinthOpenQuestion_IsRefused()
    {
        var (_, lantern, uid) = await Compared();
        for (var i = 0; i < 8; i++) Assert.Equal("ok", Reason(await Preview(lantern, uid, $"move-waiting-{i:00}")));
        Assert.Equal(TeamMoveSource.TooManyPairChecks, Reason(await Preview(lantern, uid, "move-waiting-08")));
    }

    [Fact]
    public async Task ACancelThatComesLate_LeavesTheRecord_AndAMoveWithoutACheckIsStillAskedAbout()
    {
        var (_, lantern, uid) = await Compared();
        _clock.Now += TimeSpan.FromMinutes(11);
        await lantern.Send(TeamMoveLink.CancelType, First, new JsonObject { ["reason"] = "pair_refused" });
        Assert.Single(lantern.Identity.Peers());
        Assert.True((await Preview(lantern, uid, Later))["uncheckedWait"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AKeyOfTheCloudsOwn_BesideAComparedPair_IsRefused_WithItsOwnSignature()
    {
        var (harbor, lantern, uid) = await Compared();
        var package = await Export(harbor, uid, Later);
        using var cloud = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var key = cloud.ExportSubjectPublicKeyInfo();
        var preview = await Preview(lantern, uid, Later, Convert.ToBase64String(key), Convert.ToBase64String(new byte[32]));
        var signature = cloud.SignData(TeamMoveSign.PackageForm(Later, false, Guid.Parse(uid), key, lantern.Identity.Key().PublicKey,
            Convert.FromBase64String(Text(preview, "challenge")!), Convert.FromHexString(package.Hash)), HashAlgorithmName.SHA256);
        await Refused(harbor, lantern, await Import(lantern, package with { Signature = Convert.ToBase64String(signature) }), TeamMoveTarget.PairNotConfirmedImport);
    }

    [Fact]
    public async Task NotTheSameOnAKnownKey_NamesTheComputerAsItWasCompared_InTheAuditAndTheRefusals()
    {
        var (harbor, lantern, uid) = await Compared();
        lantern.Identity.ForgetAll();
        var keys = await harbor.Send(TeamMoveLink.KeysType, Later, new JsonObject { ["teamUid"] = uid });
        var preview = await Preview(lantern, uid, Later, Text(keys, "moveKey"), Text(keys, "commit"), sourceName: "Attic");
        var pair = await harbor.Send(TeamMoveLink.PairType, Later, new JsonObject
        {
            ["teamUid"] = uid, ["targetName"] = "Cellar", ["targetId"] = "lantern-id", ["targetKey"] = Text(preview, "moveKey"),
            ["challenge"] = Text(preview, "challenge"), ["targetPaired"] = false,
        });
        Assert.Equal("ok", Reason(await lantern.Send(TeamMoveLink.PairCheckType, Later, new JsonObject { ["sourceRandom"] = Text(pair, "sourceRandom") })));
        // Harbor knows Lantern's key by the name of the first comparison, whatever the cloud calls it now.
        var here = Assert.Single(await harbor.Source.PendingPairChecksAsync(Ct));
        Assert.True(await harbor.Source.AnswerPairAsync(Later, false, Text(here, "code")!, Ct));
        Assert.Contains(harbor.Engine.Audit!.Recent(50), r => r.Method == "teams.movePairAnswered" && r.Outcome == "the code compared with Lantern: Not the same");
        var begin = await harbor.Send(TeamMoveLink.BeginType, Later, new JsonObject { ["teamUid"] = uid, ["targetName"] = "Cellar" });
        Assert.Equal(TeamMoveSource.PairNotConfirmed, Reason(begin));
        Assert.Contains(harbor.Log, l => l.Contains("Harbor and Lantern", StringComparison.Ordinal));

        var there = Assert.Single(lantern.Target.PendingPairChecks());
        Assert.True(lantern.Target.AnswerPair(Later, false, Text(there, "code")!));
    }

    // ------------------------------------------------------------------ the old computer

    [Fact]
    public async Task TheExport_SignsOnlyForAComputerThatIsStillCompared()
    {
        var (harbor, lantern, uid) = await Computers();
        await Compare(harbor, lantern, uid, First);
        harbor.Identity.ForgetAll();
        Assert.Null((await Export(harbor, uid, First)).Signature);
    }

    [Fact]
    public async Task WithoutTheNewComputersKey_TheExportIsUnsigned_AndKeepsItsPackageCode()
    {
        var (harbor, _, uid) = await Compared();
        Assert.Null((await Export(harbor, uid, Later)).Signature);
        Assert.NotNull(JsonNode.Parse(File.ReadAllText(Path.Combine(harbor.OutDir, Later + ".json")))!["checkCode"]);
    }

    [Fact]
    public async Task ADontSendOlderThanTwoDays_IsRemovedAtAConnect()
    {
        var harbor = await NewPc("Harbor", team: false);
        Directory.CreateDirectory(harbor.OutDir);
        var old = Path.Combine(harbor.OutDir, First + ".nosend");
        var fresh = Path.Combine(harbor.OutDir, Later + ".nosend");
        File.WriteAllText(old, new JsonObject { ["at"] = _clock.Now.AddDays(-2).ToString("O") }.ToJsonString());
        File.WriteAllText(fresh, new JsonObject { ["at"] = _clock.Now.AddDays(-1).ToString("O") }.ToJsonString());
        await harbor.Source.RecoverAsync(_ => Task.FromResult(true), Ct);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }
}
