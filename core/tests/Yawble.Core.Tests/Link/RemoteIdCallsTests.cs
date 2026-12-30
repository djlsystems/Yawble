using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Credentials;
using Yawble.Core.Hosting;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Logs;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// The remote view's calls that name a team by its uid and a run by its identifier, sent into CloudLink.AnswerAsync
/// unsigned and signed, over the dispatcher CoreServices composes (not a hand-built one).
/// </summary>
public class RemoteIdCallsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Computer = "computer-a";
    private const string Ada = "ada@example.com";

    private sealed class Rig : IAsyncDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("yawble-remote-ids-").FullName;
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public CoreServices Core { get; private set; } = null!;
        public CloudLink Link { get; private set; } = null!;
        public string Uid { get; private set; } = "";
        public string Key { get; private set; } = "";
        public long TeamNumber { get; private set; }
        public List<string> Lines { get; } = [];

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            var dataDir = Path.Combine(rig._root, "data");
            Directory.CreateDirectory(dataDir);
            var dbPath = CoreHost.DatabasePath(dataDir);
            TemplateDb.CopyTo(dbPath);
            var backups = new BackupService(dataDir, connections: () => BackupConnections.FromDatabase($"Data Source={dbPath};Pooling=False"), log: _ => { });
            rig.Core = await CoreServices.ComposeAsync(new CoreHost
            {
                DataDir = dataDir,
                AppliedMigrations = SchemaMigrator.Migrate($"Data Source={dbPath}", backups.BeforeMigration),
                Backups = backups,
                ConnectionsForBackups = new Late<ConnectionService>("BackupService's Connections", "BindConnectionsToBackups"),
                Diagnostics = new DiagnosticLog(dataDir, "core"),
                Clis = new FakeCliDetector(),
                HostChecks = [],
                Log = _ => { },
                Env = _ => null,
                EnsureGitOnPath = () => { },
                CredentialsWithoutLauncher = CredentialService.FileFallback,
                PeriodicDoctor = false,
                KernelPool = Yawble.Core.Ops.NotApplicableKernelPoolSource.Instance,
            });
            await rig.Core.Bus.CreateTeamAsync("Photos", ct: Ct);
            var row = (await rig.Core.Bus.TeamKeysForScreenAsync(Ct)).Single();
            (rig.Uid, rig.Key) = (row.Uid, row.Key);
            var linkDir = Path.Combine(rig._root, "link");
            Directory.CreateDirectory(linkDir);
            File.WriteAllText(Path.Combine(linkDir, "cloud-link.json"),
                JsonSerializer.Serialize(new LinkSettings("https://cloud.example.com/", Computer, "fake-secret", "Desk", "Org", "Group"), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            rig.TeamNumber = row.TeamId;
            rig.Link = new CloudLink(linkDir, (m, p, ct) => rig.Core.Dispatcher.DispatchAsAsync(Actor.Current ?? Actor.Window, m, p, ct), new AppEvents(), rig.Lines.Add);
            var spki = rig._key.ExportSubjectPublicKeyInfo();
            rig.Link.Devices.Enroll(Ada, "full", new JsonObject { ["deviceName"] = "test", ["publicKey"] = DeviceKeys.ToBase64Url(spki) });
            rig.Link.Devices.Approve(new JsonObject { ["kid"] = DeviceKeys.KidOf(spki), ["access"] = "full" });
            return rig;
        }

        public async Task<JsonObject> Unsigned(string method, JsonObject p) =>
            await Send(new JsonObject { ["type"] = "call", ["session"] = "v1", ["id"] = 1, ["method"] = method, ["params"] = p, ["user"] = Ada, ["access"] = "full" });

        public async Task<JsonObject> Signed(string method, JsonObject p) => await Send(SignedCall(method, p));

        public JsonObject SignedCall(string method, JsonObject p)
        {
            var text = p.ToJsonString();
            var nonce = DeviceKeys.ToBase64Url(RandomNumberGenerator.GetBytes(16));
            var ts = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var s = _key.SignData(DeviceKeys.SignedText(Computer, method, text, nonce, ts), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
            var sig = new JsonObject { ["v"] = 1, ["kid"] = DeviceKeys.KidOf(_key.ExportSubjectPublicKeyInfo()), ["nonce"] = nonce, ["ts"] = ts, ["p"] = text, ["s"] = DeviceKeys.ToBase64Url(s) };
            var call = new JsonObject { ["type"] = "call", ["session"] = "v1", ["id"] = 1, ["method"] = method, ["user"] = Ada, ["access"] = "full", ["sig"] = sig };
            return JsonNode.Parse(call.ToJsonString())!.AsObject();
        }

        public async Task<JsonObject> Send(JsonObject call)
        {
            JsonObject? sent = null;
            await Link.AnswerAsync(call, m => { sent = m; return Task.CompletedTask; }, Ct);
            return sent!;
        }

        public async ValueTask DisposeAsync()
        {
            await Link.DisposeAsync();
            await Core.DisposeAsync();
            _key.Dispose();
            SqliteConnection.ClearAllPools();
            try { TestFiles.DeleteTree(_root); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The refusals that mean an id was lost or misread on the way.</summary>
    private static string? IdFault(JsonObject reply)
    {
        var message = reply["error"]?["message"]?.GetValue<string>();
        var code = reply["error"]?["code"]?.GetValue<string>();
        return message is not null && (message.Contains("must be a number", StringComparison.Ordinal) || message.Contains("is required", StringComparison.Ordinal)
            || code is "no_such_team")
            ? $"{code}: {message}" : null;
    }

    public static TheoryData<string, bool> Reads() => new()
    {
        { "bus.deliverables", false }, { "teams.agents", false }, { "bus.decisions", false }, { "bus.oldDecisions", false },
        { "integrations.asks", false }, { "teams.bottleneck", false }, { "tasks.list", false }, { "tasks.runs", false },
        { "tasks.asks", false }, { "deliverables.list", false }, { "teams.resume", false }, { "teams.get", false },
    };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task ATeamUid_IsReadByEveryRoute_UnsignedAndSigned(string method, bool _)
    {
        await using var rig = await Rig.CreateAsync();
        foreach (var signed in new[] { false, true })
        {
            var p = new JsonObject { ["teamId"] = rig.Uid };
            var reply = signed ? await rig.Signed(method, p) : await rig.Unsigned(method, p);
            Assert.True(IdFault(reply) is null, $"{(signed ? "signed" : "unsigned")} {method}: {IdFault(reply)}");
        }
    }

    [Theory]
    [InlineData("KEY-T220")]
    [InlineData("#KEY-T220")]
    [InlineData("220")]
    public async Task AHostRun_NamedByIdentifier_IsReadByTasksRun_UnsignedAndSigned(string runId)
    {
        await using var rig = await Rig.CreateAsync();
        var id = runId.Replace("KEY", rig.Key);
        foreach (var signed in new[] { false, true })
        {
            var p = new JsonObject { ["runId"] = id };
            var reply = signed ? await rig.Signed("tasks.run", p) : await rig.Unsigned("tasks.run", p);
            Assert.True(IdFault(reply) is null, $"{(signed ? "signed" : "unsigned")} tasks.run {id}: {IdFault(reply)}");
        }
    }

    /// <summary>A team named in teamId however the remote screen holds it: the uid in any spelling, its key, its name.</summary>
    [Theory]
    [InlineData("upper")]
    [InlineData("N")]
    [InlineData("braces")]
    [InlineData("hash")]
    [InlineData("key")]
    [InlineData("keyLower")]
    [InlineData("name")]
    public async Task ATeamNamedInAnotherSpelling_IsReadByTheRoutes_UnsignedAndSigned(string form)
    {
        await using var rig = await Rig.CreateAsync();
        var g = Guid.Parse(rig.Uid);
        var id = form switch
        {
            "upper" => rig.Uid.ToUpperInvariant(),
            "N" => g.ToString("N"),
            "braces" => g.ToString("B"),
            "hash" => "#" + rig.Uid,
            "key" => rig.Key,
            "keyLower" => rig.Key.ToLowerInvariant(),
            _ => "Photos",
        };
        foreach (var method in new[] { "bus.deliverables", "teams.agents", "tasks.list", "teams.resume" })
            foreach (var signed in new[] { false, true })
            {
                var p = new JsonObject { ["teamId"] = id };
                var reply = signed ? await rig.Signed(method, p) : await rig.Unsigned(method, p);
                Assert.True(IdFault(reply) is null, $"{(signed ? "signed" : "unsigned")} {method} with {id}: {IdFault(reply)}");
            }
    }

    /// <summary>
    /// Every route that reads teamId as a number (Long or OptLong, directly or through the team helper), but git's, which start
    /// git, and the one that tells the Manager.
    /// </summary>
    public static TheoryData<string> TeamIdRoutes() => new(
    [
        "backlog.dispatch", "folder.asks", "network.asks", "tools.asks",
        "integrations.apiEnable", "integrations.emailEnable", "integrations.emailPolicy", "integrations.emailPolicySet",
        "integrations.mcpEnable", "integrations.mcpSaveRule", "integrations.watches", "integrations.saveWatch",
        "integrations.enable", "integrations.saveRule", "integrations.asks", "integrations.taskRuns",
        "tasks.list", "tasks.preview", "tasks.save", "tasks.delete", "tasks.revoke", "tasks.alwaysAllow", "tasks.runNow", "tasks.runs", "tasks.testRuns", "tasks.asks",
        "bus.decisions", "bus.answer", "bus.oldDecisions", "bus.closeObsolete",
        "bus.deliverables", "bus.closeDeliverable", "bus.stopDeliverable", "bus.nudgeDeliverable", "deliverables.list",
        "docs.list", "docs.read", "docs.write", "docs.upload", "docs.mkdir", "docs.rename", "docs.delete", "docs.moveToBacklog", "docs.folder",
        "members.add", "bus.replyBlocked",
        "policy.teamHosts", "policy.removeTeamHost", "policy.addTeamHost", "policy.teamFolders", "policy.addTeamFolder", "policy.removeTeamFolder",
        "teams.releaseChecklists", "teams.releaseCheckAgain", "teams.releaseUpdateCheckout",
        "teams.syncToBase", "teams.push", "teams.repos", "teams.addRepo", "teams.removeRepo", "teams.setRepo", "teams.setRepoOrigin", "teams.setRepoPullRequests",
        "teams.makeMainPreview", "teams.makeMain", "skills.versions", "teams.lessons", "triggers.list",
        "scripts.list", "scripts.duplicate", "scripts.enable", "scripts.disable", "scripts.runs",
        "teams.agents", "teams.bottleneck", "teams.get", "teams.resume", "teams.quiet", "teams.drainStatus", "teams.readWebSites", "teams.env",
        "teams.secretsManifest", "teams.readyChecklist", "teams.approvals", "teams.exportEstimate", "teams.dataDiagnostics", "teams.dataCleanupStatus", "teams.dataCleanup", "teams.dataRemoveMemberFolder", "teams.dataRemoveHomeEntry", "teams.hireList", "teams.rename", "teams.setKey", "teams.releaseKey",
        "teams.setEnv", "teams.addApproval", "teams.removeApproval", "teams.delete",
    ]);

    [Theory]
    [MemberData(nameof(TeamIdRoutes))]
    public async Task ATeamUid_IsNeverRefusedAsNotANumber_ByTheDispatcher(string method)
    {
        await using var rig = await Rig.CreateAsync();
        foreach (var form in new[] { rig.Uid, rig.Uid.ToUpperInvariant(), "#" + rig.Uid })
        {
            var p = new JsonObject { ["teamId"] = form };
            string? refused = null;
            try { await rig.Core.Dispatcher.DispatchAsAsync(Actor.Window, method, p, Ct); }
            catch (RpcException e) { refused = e.Message; }
            catch (Exception) { /* another fault than the id's: the route went on past it */ }
            Assert.True(refused is null || !(refused.Contains("teamId", StringComparison.Ordinal) && refused.Contains("must be a number", StringComparison.Ordinal)),
                $"{method} with {form}: {refused}");
        }
    }

    /// <summary>What a missing teamId or runId answers, signed and unsigned.</summary>
    [Fact]
    public async Task AMissingId_IsAnsweredTheSameSignedAndUnsigned()
    {
        await using var rig = await Rig.CreateAsync();
        var lines = new List<string>();
        foreach (var signed in new[] { false, true })
        {
            foreach (var method in new[] { "teams.agents", "bus.deliverables", "teams.resume" })
                foreach (var shape in new[] { "absent", "null", "empty" })
                {
                    var p = new JsonObject();
                    if (shape == "null") p["teamId"] = null;
                    if (shape == "empty") p["teamId"] = "";
                    var reply = signed ? await rig.Signed(method, p) : await rig.Unsigned(method, p);
                    lines.Add($"{(signed ? "signed" : "unsigned")} {method} {shape}: {reply["error"]?["code"]} | {reply["error"]?["message"]}");
                }
            foreach (var shape in new[] { "absent", "null" })
            {
                var p = new JsonObject();
                if (shape == "null") p["runId"] = null;
                var reply = signed ? await rig.Signed("tasks.run", p) : await rig.Unsigned("tasks.run", p);
                lines.Add($"{(signed ? "signed" : "unsigned")} tasks.run {shape}: {reply["error"]?["code"]} | {reply["error"]?["message"]}");
            }
        }
        // A call that arrives with no teamId at all (absent or null) is answered "teamId must be a number"; so is "" on bus.deliverables, while teams.agents and teams.resume say no_such_team for "".
        Assert.Equal(
        [
            "teams.agents absent: bad_params | teamId must be a number", "teams.agents null: bad_params | teamId must be a number", "teams.agents empty: no_such_team | there is no team ",
            "bus.deliverables absent: bad_params | teamId must be a number", "bus.deliverables null: bad_params | teamId must be a number", "bus.deliverables empty: bad_params | teamId must be a number",
            "teams.resume absent: bad_params | teamId must be a number", "teams.resume null: bad_params | teamId must be a number", "teams.resume empty: no_such_team | there is no team ",
            "tasks.run absent: bad_params | runId is required", "tasks.run null: bad_params | runId is required",
        ], lines.Where(l => l.StartsWith("unsigned ")).Select(l => l["unsigned ".Length..]));
        Assert.Equal(lines.Where(l => l.StartsWith("unsigned ")).Select(l => l["unsigned ".Length..]), lines.Where(l => l.StartsWith("signed ")).Select(l => l["signed ".Length..]));
    }

    /// <summary>An enrolled browser signs every call and sends no outer params: with signing off the parameters in sig.p still run.</summary>
    [Theory]
    [InlineData("teams.agents")]
    [InlineData("teams.resume")]
    [InlineData("bus.deliverables")]
    [InlineData("tasks.run")]
    public async Task ASignedCall_WithSigningOff_RunsWithTheParametersItSigned(string method)
    {
        await using var rig = await Rig.CreateAsync();
        rig.Link.Devices.SetSigning(new JsonObject { ["mode"] = "off" });
        Assert.Equal(DeviceKeys.Off, rig.Link.Devices.Signing);
        var p = method == "tasks.run" ? new JsonObject { ["runId"] = rig.Key + "-T220" } : new JsonObject { ["teamId"] = rig.Uid };
        var reply = await rig.Signed(method, p);
        Assert.True(IdFault(reply) is null, $"{method}: {IdFault(reply)}");
    }

    [Fact]
    public async Task ASignedCall_WithSigningOff_AndOuterParams_RunsWithTheOuterParams()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Link.Devices.SetSigning(new JsonObject { ["mode"] = "off" });
        var call = rig.SignedCall("teams.agents", new JsonObject { ["teamId"] = "nobody-here" });
        call["params"] = new JsonObject { ["teamId"] = rig.Uid };
        var reply = await rig.Send(call);
        Assert.True(IdFault(reply) is null, IdFault(reply));
    }

    [Fact]
    public async Task ASignedCall_WithSigningOff_IsStillHeldToTheAccessRefusals()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Link.Devices.SetSigning(new JsonObject { ["mode"] = "off" });
        var call = rig.SignedCall("teams.delete", new JsonObject { ["teamId"] = rig.Uid, ["confirm"] = "Photos" });
        call["access"] = "read";
        var reply = await rig.Send(call);
        Assert.Equal("remote_refused", reply["error"]?["code"]?.GetValue<string>());
    }

    /// <summary>The team's number sent as text ("12", from a query string or a form) is read as the number by every route, signed and unsigned.</summary>
    [Theory]
    [InlineData("{n}")]
    [InlineData(" {n} ")]
    public async Task ATeamNumberSentAsText_IsReadByTheRoutes_UnsignedAndSigned(string form)
    {
        await using var rig = await Rig.CreateAsync();
        var text = form.Replace("{n}", rig.TeamNumber.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var method in new[] { "teams.agents", "bus.decisions", "integrations.asks" })
            foreach (var signed in new[] { false, true })
            {
                var p = new JsonObject { ["teamId"] = text };
                var reply = signed ? await rig.Signed(method, p) : await rig.Unsigned(method, p);
                Assert.True(reply["error"] is null, $"{(signed ? "signed" : "unsigned")} {method} with \"{text}\": {reply["error"]}");
            }
        Assert.DoesNotContain(rig.Lines, l => l.Contains("teamId not resolved", StringComparison.Ordinal));
    }

    /// <summary>A teamId that is no whole number and no name is refused, and the link's log says how it arrived.</summary>
    [Theory]
    [InlineData(false, "params")]
    [InlineData(true, "sig.p")]
    public async Task ATeamIdThatStaysUnresolved_IsLoggedWithItsMethodSourceAndShape(bool signed, string from)
    {
        await using var rig = await Rig.CreateAsync();
        var p = new JsonObject { ["teamId"] = 12.5 };
        var agents = signed ? await rig.Signed("teams.agents", p) : await rig.Unsigned("teams.agents", p);
        var asks = signed ? await rig.Signed("integrations.asks", p.DeepClone().AsObject()) : await rig.Unsigned("integrations.asks", p.DeepClone().AsObject());
        Assert.Equal("teamId must be a number", agents["error"]?["message"]?.GetValue<string>());
        Assert.Contains("names no team", asks["error"]?["message"]?.GetValue<string>());
        var s = signed ? "yes" : "no";
        Assert.Contains($"Cloud Link: teamId not resolved: method=teams.agents signed={s} from={from} kind=Number shape=12.5", rig.Lines);
        Assert.Contains($"Cloud Link: teamId not resolved: method=integrations.asks signed={s} from={from} kind=Number shape=12.5", rig.Lines);
    }

    [Fact]
    public async Task TeamsDelete_ByUid_RunsRemotely()
    {
        await using var rig = await Rig.CreateAsync();
        var reply = await rig.Unsigned("teams.delete", new JsonObject { ["teamId"] = rig.Uid, ["confirm"] = "Photos" });
        Assert.True(IdFault(reply) is null, IdFault(reply));
    }
}
