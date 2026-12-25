using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>The new computer's half: what is created, and what is taken back after a failure, a cancel and a stop.</summary>
public partial class TeamMoveCreatesTests
{
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The target's import, through the message the cloud sends, to its end.</summary>
    private static async Task<MoveReady?> Receive(Move m, bool links = true)
    {
        var told = m.Cloud.Told!;
        var before = m.Cloud.Readies.Count;
        var answer = await m.ToTarget("teams.moveImport", ("contentKey", told.ContentKey), ("bytes", told.Bytes), ("parts", told.Parts),
            ("manifestHash", told.ManifestHash), ("goAheadAnyway", true), ("links", links), ("name", m.ImportName));
        Assert.True(answer["ok"]!.GetValue<bool>(), answer.ToJsonString());
        await m.In.WaitAsync(m.Id);
        return m.Cloud.Readies.Count > before ? m.Cloud.Readies[^1] : null;
    }

    private async Task<Move> Arrived(bool secrets = true, Action<Pc>? here = null)
    {
        var m = await NewMove(here);
        await Send(m, secrets);
        var ready = await Receive(m);
        Assert.True(ready!.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        Assert.Equal("staged", m.In.StateOf(MoveId));
        return m;
    }

    private static JsonObject RecordOf(Move m) => JsonNode.Parse(File.ReadAllText(RecordFile(m)))!.AsObject();
    private static string RecordFile(Move m) => Path.Combine(m.Target.Root, "data", "moves-in", "in-" + MoveId + ".json");

    private static void ChangeRecord(Move m, Action<JsonObject> change)
    {
        var rec = RecordOf(m);
        change(rec);
        File.WriteAllText(RecordFile(m), rec.ToJsonString());
    }

    /// <summary>The process stopped and started again: a new object over the same records.</summary>
    private static void Restart(Move m)
    {
        m.In = NewTargetMove(m.Target, m.Cloud);
        m.TargetLink = TargetLinkOf(m.Target, m.Cloud, m.In, () => m);
    }

    /// <summary>The link connected; the cloud knows the moves given. What this computer sent.</summary>
    private static async Task<List<JsonObject>> Connect(Move m, params string[] known)
    {
        var sent = new List<JsonObject>();
        await m.TargetLink.ConnectedAsync(o =>
        {
            sent.Add(o);
            if (o["type"]!.GetValue<string>() == "move.ask")
                m.TargetLink.HandleAskResult(new JsonObject { ["moveIds"] = new JsonArray([.. known.Select(k => (JsonNode?)k)]) });
            return Task.CompletedTask;
        }, Ct);
        return sent;
    }

    private static (long Teams, long Apis, long Mailboxes, long Connections, long Rows) Here(Move m) =>
        (m.Target.Count("SELECT count(*) FROM teams"), m.Target.Count("SELECT count(*) FROM apis"), m.Target.Count("SELECT count(*) FROM email_integrations"),
            m.Target.Count("SELECT count(*) FROM connections"), m.Target.Count("SELECT count(*) FROM move_created"));

    /// <summary>Changes the package between the two computers: sealed again, with the hash of the changed bytes.</summary>
    private static void OnTheWay(Move m, Action<ZipArchive> change)
    {
        using var file = new MemoryStream();
        file.Write(PackageBytes(m));
        using (var zip = new ZipArchive(file, ZipArchiveMode.Update, leaveOpen: true)) change(zip);
        Upload(m, file.ToArray());
    }

    private static void Upload(Move m, byte[] bytes)
    {
        var told = m.Cloud.Told!;
        m.Cloud.Parts.Clear();
        m.Cloud.Parts[1] = TeamMoveParts.Seal(Convert.FromBase64String(told.ContentKey), MoveId, 1, 1, bytes);
        m.Cloud.Told = told with { Parts = 1, Bytes = m.Cloud.Parts[1].Length, ManifestHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() };
    }

    private static void ChangeSettings(ZipArchive zip)
    {
        string text;
        using (var r = new StreamReader(zip.GetEntry("setup.json")!.Open())) text = r.ReadToEnd();
        Assert.Contains("api.twilio.example", text);
        zip.GetEntry("setup.json")!.Delete();
        using var w = zip.CreateEntry("setup.json").Open();
        w.Write(Encoding.UTF8.GetBytes(text.Replace("api.twilio.example", "api.twilio.invalid", StringComparison.Ordinal)));
    }

    // ------------------------------------------------------------------ what arrives

    [Fact]
    public async Task AMailboxAndAnApi_ArriveWithTheirSecrets_AndTheirTeamOnly()
    {
        var m = await Arrived();

        Assert.Equal((1, 2, 1, 3), (Here(m).Teams, Here(m).Apis, Here(m).Mailboxes, Here(m).Connections));
        Assert.Equal(6, Here(m).Rows);
        Assert.Equal(MailPassword, m.Target.SecretOf("Gmail", "password"));
        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
        Assert.Null(m.Target.SecretOf("Calendar account", "access_token"));
        Assert.Empty(m.Target.Tested);
        var team = m.Target.Count("SELECT id FROM teams");
        Assert.Equal(2, m.Target.Count("SELECT count(*) FROM api_teams WHERE team_id = $t", ("$t", team)));
        Assert.Equal(1, m.Target.Count("SELECT count(*) FROM email_integration_teams WHERE team_id = $t", ("$t", team)));
        Assert.Equal(team, RecordOf(m)["teamId"]!.GetValue<long>());
        Assert.Null(RecordOf(m)["activeAt"]);
        Assert.False(m.In.HoldsSecretsKey(MoveId));
        AssertNoValue(m.Target.AllLog, m.Source.AllLog, string.Join("\n", m.LinkLog), string.Join("\n", m.Cloud.Notes), File.ReadAllText(RecordFile(m)), m.Cloud.Readies[^1].ToString());
    }

    [Fact]
    public async Task ATakenName_IsRenamed_AndTheTeamsScriptFindsTheRenamedOne()
    {
        var m = await Arrived(here: target =>
        {
            target.Sql($"INSERT INTO apis (name, base_url, kind, enabled_all, created_at, updated_at) VALUES ('Twilio', 'https://other.example', 'http', 0, {MoveRig.At})");
            target.Connection("Twilio account", "secret", [new("token", "Token", true, null)], ("token", TokenHere));
        });
        var team = m.Target.Count("SELECT id FROM teams");
        Assert.Equal("api:Twilio 2", m.Target.Integrations.ScriptNameFor(team, "Twilio").Name);
        Assert.Equal(TokenHere, m.Target.SecretOf("Twilio account", "token"));

        // Taken back, the one that was here is as it was.
        Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
        Assert.Equal((0, 1, 0, 1, 0), Here(m));
        Assert.Equal(TokenHere, m.Target.SecretOf("Twilio account", "token"));
    }

    [Fact]
    public async Task WithoutSecrets_EverythingIsMade_AndItsSecretFieldsAreEmpty()
    {
        var m = await Arrived(secrets: false);
        Assert.Equal((1, 2, 1, 3, 6), Here(m));
        Assert.Null(m.Target.SecretOf("Gmail", "password"));
        Assert.Null(m.Target.SecretOf("Twilio account", "token"));
        Assert.Null(m.Cloud.Readies[^1].SecretsCarried);
    }

    // A move with secrets whose two sides were told different kinds is refused (see TheKindChangedThroughTheMessages_...): only the plain one is left.
    [Theory]
    [InlineData(false, false)]
    public async Task LinksOnNeitherSide_IsAMoveAsToday_AndARestoredSignInIsTestCalled(bool source, bool target)
    {
        var m = await NewMove(here =>
        {
            // On for every team, so the moved team uses the sign-in here: only then is it test-called.
            var calendar = here.Connection("Calendar account", "oauth", [new("access_token", "Token", true, null)], ("access_token", TokenHere));
            here.Sql($"INSERT INTO apis (name, base_url, kind, connection_id, enabled_all, created_at, updated_at) VALUES ('Calendar', 'https://calendar.example', 'http', {calendar}, 1, {MoveRig.At})");
            here.Connection("Twilio account", "secret", [new("token", "Token", true, null)], ("token", TokenHere));
        });
        await Send(m, secrets: true, links: source);
        var ready = await Receive(m, target);

        Assert.True(ready!.Ok, string.Join(", ", ready.Failed));
        Assert.Equal((1, 1, 0, 2, 0), Here(m));
        // Restored by name, as today; a package made for creating carries no sign-in.
        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
        Assert.Equal(source ? TokenHere : SignInToken, m.Target.SecretOf("Calendar account", "access_token"));
        Assert.Equal(source ? [] : new[] { "Calendar account" }, m.Target.Tested);
        Assert.Equal(source ? 2 : 3, ready.SecretsCarried);

        Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
        Assert.Equal((0, 1, 0, 2, 0), Here(m));
    }

    // ------------------------------------------------------------------ failures

    [Fact]
    public async Task SettingsChangedOnTheWay_WithSecrets_IsSettingsChanged_WithNoTeamAndNoRow()
    {
        var m = await NewMove();
        await Send(m, secrets: true);
        OnTheWay(m, ChangeSettings);

        var ready = await Receive(m);

        Assert.False(ready!.Ok);
        Assert.Equal(["settings_changed"], ready.Failed);
        Assert.Equal("settings_changed", ready.Reason);
        Assert.Equal("failed", m.In.StateOf(MoveId));
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.Contains("(settings_changed)", m.Target.AllLog);
        AssertNoValue(m.Target.AllLog);
    }

    [Fact]
    public async Task ADamagedPackage_IsVerifyFailedForTheCloud_AndTheReasonIsInTheAuditAndTheLog()
    {
        const string code = "bad_file";
        var m = await NewMove();
        await Send(m, secrets: true);
        OnTheWay(m, zip => zip.GetEntry("setup.json")!.Delete());

        var ready = await Receive(m);

        Assert.Equal(["verify_failed"], ready!.Failed);
        Assert.Null(ready.Reason);
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.EndsWith("failed here: " + code, StringComparison.Ordinal));
        Assert.Contains(m.Target.Engine.Audit!.Recent(50), r => r.Method == "teams.moveFailed" && $"{r.Target} {r.Outcome}".Contains($"({code})", StringComparison.Ordinal));
    }

    /// <summary>Replaces the package in the cloud with one the source made by hand: sealed to the target's key, with or without hashes, with or without settings.</summary>
    private async Task UploadMadeByHand(Move m, bool links, bool bindsHashes, bool withSetup, string? otherKey = null)
    {
        var file = Path.Combine(_dir, "by-hand-" + Guid.NewGuid().ToString("N")[..6] + ".zip");
        var key = otherKey ?? (await m.In.PreviewAsync(m.Uid, null, Ct, MoveId, includeSecrets: true, creates: links))["secretsKey"]!.GetValue<string>();
        await m.Source.Engine.ExportTeamAsync(m.TeamId, file, Ct, ExportOptions.Essentials with { WithSetup = withSetup }, new ExportSecrets(null, key, MoveId) { BindsHashes = bindsHashes, LeaveOutSignIns = links });
        Upload(m, File.ReadAllBytes(file));
    }

    private static void AssertRefusedUntouched(Move m, MoveReady? ready, string code)
    {
        Assert.False(ready!.Ok);
        Assert.Equal([code], ready.Failed);
        Assert.Equal(code, ready.Reason);
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.EndsWith("failed here: " + code, StringComparison.Ordinal));
        Assert.Null(m.Target.SecretOf("Twilio account", "token"));
        AssertNoValue(m.Target.AllLog, m.Cloud.Readies[^1].ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task ABareList_WithoutLinks_OrWithSettings_IsSecretsNotTied_NothingIsWritten_AndTheReasonIsTold(bool links, bool withSetup)
    {
        var m = await NewMove();
        await Send(m, secrets: true, links);
        await UploadMadeByHand(m, links, bindsHashes: false, withSetup);

        var ready = await Receive(m, links);

        AssertRefusedUntouched(m, ready, "secrets_not_tied");
        Assert.Contains("older", Yawble.Core.Bus.BusEngine.SecretsNotTiedText, StringComparison.Ordinal);
        Assert.Contains("without Include secrets", Yawble.Core.Bus.BusEngine.SecretsNotTiedText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AListWithoutTheHash_OfAPlainMove_IsSecretsNotTied_AlsoWhenThePackageHoldsSettings()
    {
        var m = await NewMove();
        await Send(m, secrets: true, links: false);
        await UploadMadeByHand(m, links: false, bindsHashes: false, withSetup: true);

        AssertRefusedUntouched(m, await Receive(m, links: false), "secrets_not_tied");
    }

    [Fact]
    public async Task ASetupJsonAddedToAPlainPackage_IsSettingsChanged_NothingIsWritten()
    {
        var m = await NewMove();
        await Send(m, secrets: true, links: false);
        OnTheWay(m, zip =>
        {
            using var w = zip.CreateEntry("setup.json").Open();
            w.Write(Encoding.UTF8.GetBytes("""{"v":1,"entries":[]}"""));
        });

        AssertRefusedUntouched(m, await Receive(m, links: false), "settings_changed");
    }

    [Fact]
    public async Task ASetupJsonTakenOutOfACreatingPackage_IsSettingsChanged_NothingIsWritten()
    {
        var m = await NewMove();
        await Send(m, secrets: true);
        OnTheWay(m, zip =>
        {
            zip.GetEntry("setup.json")!.Delete();
            string text;
            using (var r = new StreamReader(zip.GetEntry("manifest.json")!.Open())) text = r.ReadToEnd();
            var manifest = JsonNode.Parse(text)!.AsObject();
            manifest.Remove("setup");
            zip.GetEntry("manifest.json")!.Delete();
            using var w = zip.CreateEntry("manifest.json").Open();
            w.Write(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
        });

        AssertRefusedUntouched(m, await Receive(m), "settings_changed");
    }

    [Fact]
    public async Task APlainMoveWithSecrets_ChangedOnTheWay_IsSettingsChanged_NothingIsWritten()
    {
        var m = await NewMove();
        await Send(m, secrets: true, links: false);
        OnTheWay(m, zip =>
        {
            string text;
            using (var r = new StreamReader(zip.GetEntry("manifest.json")!.Open())) text = r.ReadToEnd();
            zip.GetEntry("manifest.json")!.Delete();
            using var w = zip.CreateEntry("manifest.json").Open();
            w.Write(Encoding.UTF8.GetBytes(text + " "));
        });

        AssertRefusedUntouched(m, await Receive(m, links: false), "settings_changed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APackageSealedToAnotherKey_IsRefused_NothingIsRestoredUnchecked(bool links)
    {
        var m = await NewMove();
        await Send(m, secrets: true, links);
        await UploadMadeByHand(m, links, bindsHashes: true, withSetup: links, otherKey: SecretSeal.NewRecipient().PublicKey);

        var ready = await Receive(m, links);

        Assert.False(ready!.Ok);
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.Null(m.Target.SecretOf("Twilio account", "token"));
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.Contains("failed here: secrets_wrong_key", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheTargetThatNoLongerHoldsTheKey_RefusesThePackageWithSecrets_NothingIsRestored(bool links)
    {
        var m = await NewMove();
        await Send(m, secrets: true, links);
        Restart(m);   // the key lives in memory only: a restart (or its time or place being used up) takes it
        Assert.False(m.In.HoldsSecretsKey(MoveId));

        var ready = await Receive(m, links);

        Assert.False(ready!.Ok);
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.Null(m.Target.SecretOf("Twilio account", "token"));
        Assert.Null(m.Target.SecretOf("Gmail", "password"));
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.Contains("failed here: secrets_wrong_key", StringComparison.Ordinal));
        AssertNoValue(m.Target.AllLog, m.Cloud.Readies[^1].ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnHonestMoveWithSecrets_OfBothKinds_ArrivesWithAndWithoutSettings(bool links)
    {
        // With settings: the creating kind; without: the plain one. Both seal the hashes, both compare them.
        var m = await NewMove();
        await Send(m, secrets: true, links);
        var ready = await Receive(m, links);

        Assert.True(ready!.Ok, string.Join(", ", ready.Failed) + "\n" + m.Target.AllLog);
        Assert.Equal(1, Here(m).Teams);
        Assert.True(ready.SecretsCarried > 0);
        if (links) Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
    }

    [Theory]
    [InlineData("settings_changed", true)]
    [InlineData("verify_failed", false)]
    public void TheReadyMessage_CarriesAReasonOnlyWhenThereIsOne(string code, bool reason)
    {
        var sent = new List<JsonObject>();
        using var http = new HttpClient();
        new HttpTeamMoveCloud(http, () => null, sent.Add).Ready(new MoveReady(MoveId, false, 0, [code]) { Reason = reason ? code : null });
        var message = Assert.Single(sent);
        Assert.Equal(reason ? code : null, message["reason"]?.GetValue<string>());
        Assert.Equal(code, message["failed"]!.AsArray().Single()!.GetValue<string>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureAfterTheTeamWasMade_TakesEverythingBack(bool beforeTheFirstEntry)
    {
        var m = await NewMove();
        await Send(m, secrets: true);
        long recorded = 0;
        if (beforeTheFirstEntry) m.Target.Engine.LinkCreator = new TeamLinkCreate("Data Source=" + Path.Combine(_dir, "no-such-folder", "x.db"), m.Target.Connections);
        else m.Cloud.OnProgress = (state, done) =>
        {
            if (state != "importing" || done != 100) return;
            recorded = Here(m).Rows;
            throw new InvalidOperationException("broken on purpose");
        };

        var ready = await Receive(m);

        Assert.Equal(["failed"], ready!.Failed);
        Assert.Equal(beforeTheFirstEntry ? 0 : 6, recorded);
        Assert.Equal("failed", m.In.StateOf(MoveId));
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.Null(RecordOf(m)["teamId"]);
        Assert.False(m.In.HoldsSecretsKey(MoveId));
    }

    // ------------------------------------------------------------------ cancel, stop, and an undo that fails

    [Fact]
    public async Task ACancelWhileItRuns_AfterTheCreation_TakesEverythingBack_AndTellsNothing()
    {
        var m = await NewMove();
        await Send(m, secrets: true);
        Task<string>? cancel = null;
        long made = 0;
        m.Cloud.OnProgress = (state, done) =>
        {
            if (state != "importing" || done != 100) return;
            made = Here(m).Rows;
            cancel = m.In.CancelAsync(MoveId, "test", Ct);
        };

        Assert.Null(await Receive(m));
        Assert.Equal("restored", await cancel!);
        Assert.Equal(6, made);
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
        Assert.Equal("restored", m.In.StateOf(MoveId));
        Assert.Equal("not_legal", Assert.Throws<MoveRefusal>(() => m.In.Activate(MoveId)).Code);
    }

    [Theory]
    [InlineData("importing", true)]
    [InlineData("staged", false)]
    public async Task AStopAfterTheCreation_AndBeforeActive_IsTakenBackAtTheNextConnect(string state, bool cloudKnows)
    {
        var m = await Arrived();
        ChangeRecord(m, r => r["state"] = state);
        Restart(m);

        var sent = await Connect(m, cloudKnows ? [MoveId] : []);

        Assert.Contains(sent, o => o["type"]!.GetValue<string>() == "move.ready" && !o["ok"]!.GetValue<bool>());
        Assert.Equal("restored", m.In.StateOf(MoveId));
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
    }

    [Fact]
    public async Task AStagedMoveTheCloudKnows_StaysAcrossARestart()
    {
        var m = await Arrived();
        Restart(m);
        await Connect(m, MoveId);
        Assert.Equal("staged", m.In.StateOf(MoveId));
        Assert.Equal((1, 2, 1, 3, 6), Here(m));
    }

    [Fact]
    public async Task AnImportSentAgainAfterAStop_TakesTheFirstOneBack_AndNothingIsMadeTwice()
    {
        var m = await NewMove();
        await Send(m, secrets: false);
        Assert.True((await Receive(m))!.Ok);
        ChangeRecord(m, r => r["state"] = "importing");
        Restart(m);
        // This engine has no repositories, so its delete of a team leaves the folder, which the app's removes.
        m.Cloud.OnProgress = (state, done) =>
        {
            if (state != "downloading" || done != 0) return;
            Assert.Equal((0, 0, 0, 0, 0), Here(m));
            TestFiles.DeleteTree(Path.Combine(m.Target.Root, "teams"));
        };

        var ready = await Receive(m);

        Assert.True(ready!.Ok, string.Join(", ", ready.Failed));
        Assert.Equal((1, 2, 1, 3, 6), Here(m));
        Assert.Equal(["Gmail"], m.Target.Connections.List().Where(c => c.Kind == "email").Select(c => c.Name));
        Assert.Equal(m.Target.Count("SELECT id FROM teams"), RecordOf(m)["teamId"]!.GetValue<long>());
    }

    [Theory]
    [InlineData("apis", true)]
    [InlineData("apis", false)]
    [InlineData("teams", true)]
    [InlineData("teams", false)]
    public async Task AnUndoThatFailsOnce_StillEndsTheMove_AndIsFinishedAtTheNextConnect(string table, bool byFailure)
    {
        var m = await NewMove();
        await Send(m, secrets: true);
        m.Target.Sql($"CREATE TRIGGER stuck BEFORE DELETE ON {table} BEGIN SELECT RAISE(ABORT, 'stuck on purpose'); END");
        if (byFailure)
        {
            m.Cloud.OnProgress = (state, done) => { if (state == "importing" && done == 100) throw new InvalidOperationException("broken on purpose"); };
            Assert.False((await Receive(m))!.Ok);
        }
        else
        {
            Assert.True((await Receive(m))!.Ok);
            Assert.Equal("restored", await m.In.CancelAsync(MoveId, "test", Ct));
        }
        var ended = m.In.StateOf(MoveId);
        Assert.Equal(byFailure ? "failed" : "restored", ended);
        Assert.Contains(m.Target.Log, l => l.Contains(MoveId, StringComparison.Ordinal) && l.Contains("SqliteException", StringComparison.Ordinal));
        if (table == "apis") Assert.Equal((0, 2), (Here(m).Teams, Here(m).Apis));
        else Assert.Equal((1, 0, 0, 0, 0), Here(m));

        m.Target.Sql("DROP TRIGGER stuck");
        Restart(m);
        var sent = await Connect(m);

        Assert.DoesNotContain(sent, o => o["type"]!.GetValue<string>() == "move.ready");
        Assert.Equal(ended, m.In.StateOf(MoveId));
        Assert.Equal((0, 0, 0, 0, 0), Here(m));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATeamLeftByAFailedUndo_ThatIsThePersonsByNow_IsNotDeletedLater(bool runs)
    {
        var m = await Arrived();
        m.Target.Sql("CREATE TRIGGER stuck BEFORE DELETE ON teams BEGIN SELECT RAISE(ABORT, 'stuck on purpose'); END");
        m.Target.Sql("CREATE TRIGGER stuck2 BEFORE DELETE ON apis BEGIN SELECT RAISE(ABORT, 'stuck on purpose'); END");
        await m.In.CancelAsync(MoveId, "test", Ct);
        m.Target.Sql("DROP TRIGGER stuck");
        m.Target.Sql("DROP TRIGGER stuck2");
        var team = m.Target.Count("SELECT id FROM teams");
        Assert.True(RecordOf(m)["teamLeft"]!.GetValue<bool>());
        // The person runs it, or imported the team again and it got the same id; and turned Twilio on for it.
        if (runs) await m.Target.Engine.ResumeTeamAsync("Alpha", Ct);
        else m.In.DismissNotes(m.Uid, team);
        m.Target.Sql("INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", team));

        await Connect(m);

        // The team stays, and with it what it uses.
        Assert.Equal((1, 1, 0, 1, 0), Here(m));
        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
        Assert.False(RecordOf(m)["teamLeft"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AnEntryAnotherTeamTookMeanwhile_IsKeptWithItsConnection()
    {
        var m = await Arrived();
        var beta = await m.Target.Engine.CreateTeamAsync("Beta", ct: Ct);
        m.Target.Sql("INSERT INTO api_teams (api_id, team_id) SELECT id, $t FROM apis WHERE name = 'Twilio'", ("$t", beta));

        await m.In.CancelAsync(MoveId, "test", Ct);

        Assert.Equal((1, 1, 0, 1, 0), Here(m));
        Assert.Equal(TwilioToken, m.Target.SecretOf("Twilio account", "token"));
        Assert.Contains(m.Target.Log, l => l.Contains("Twilio", StringComparison.Ordinal) && l.Contains(TeamMoveCreated.UsedByOtherTeam, StringComparison.Ordinal));
        AssertNoValue(m.Target.AllLog);
    }

    // ------------------------------------------------------------------ active

    [Fact]
    public async Task ActiveAt_IsSetOnce_AndTheListIsForgottenAfterItsTime_WhileTheEntriesStay()
    {
        var m = await Arrived();
        var clock = new FixedClock(DateTimeOffset.UtcNow);
        m.In.Clock = clock;
        m.In.Activate(MoveId);
        var at = RecordOf(m)["activeAt"]!.GetValue<string>();
        clock.Now += TimeSpan.FromHours(1);
        m.In.Activate(MoveId);
        Assert.Equal(at, RecordOf(m)["activeAt"]!.GetValue<string>());

        await Connect(m);
        Assert.Equal((1, 2, 1, 3, 6), Here(m));

        ChangeRecord(m, r => r["activeAt"] = DateTimeOffset.UtcNow.Subtract(TeamMoveCreated.RemoveWindow + TimeSpan.FromHours(1)).ToString("O"));
        await Connect(m);
        Assert.Equal((1, 2, 1, 3, 0), Here(m));
        Assert.Equal("active", m.In.StateOf(MoveId));
    }

    [Fact]
    public async Task Dismiss_ForgetsTheListOnlyWhenTheCodeGoesToo()
    {
        var m = await Arrived();
        m.In.Activate(MoveId);
        var team = m.Target.Count("SELECT id FROM teams");

        m.In.DismissNotes(m.Uid, team, keepCode: true);
        Assert.Equal(6, Here(m).Rows);
        m.In.DismissNotes(m.Uid, team);
        Assert.Equal((1, 2, 1, 3, 0), Here(m));
    }

    [Fact]
    public async Task AComputerThatCannotTakeBack_RefusesToCreate()
    {
        var m = await NewMove();
        var bare = new TeamMoveTarget(m.Target.Engine, m.Cloud, Path.Combine(m.Target.Root, "data", "moves-bare"));
        var refused = await Assert.ThrowsAsync<MoveRefusal>(() => bare.ImportAsync(MoveId, Convert.ToBase64String(new byte[32]), 10, 1, "x", links: true));
        Assert.Equal("not_allowed", refused.Code);
        Assert.Equal("none", bare.StateOf(MoveId));
    }
}
