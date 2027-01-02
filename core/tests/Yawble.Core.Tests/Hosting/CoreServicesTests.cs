using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Connections;
using Yawble.Core.Credentials;
using Yawble.Core.Hosting;
using Yawble.Core.Logs;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Hosting;

/// <summary>
/// The core's services composed in this process over a temp data folder, as Program.cs has them composed: no agent CLI is
/// installed (a fake detector), the launcher is off (no install folder), the credentials are the data folder's own file,
/// git is not put on PATH and the periodic health check does not run.
/// </summary>
public class CoreServicesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A composed core over its own temp folder. <paramref name="appRoot"/>: the data folder is &lt;temp&gt;/data, so the teams have repositories.</summary>
    private sealed class Composed(string root, CoreHost host, List<string> lines) : IAsyncDisposable
    {
        public CoreHost Host => host;
        public CoreServices Core { get; private set; } = null!;

        public IReadOnlyList<string> Lines
        {
            get { lock (lines) return [.. lines]; }
        }

        /// <param name="seed">Runs on the data folder and the database before the core starts (what an older app left there).</param>
        /// <param name="kernelPool">The kernel memory watchdog's source; none (not applicable) unless given, so no real counter is read.</param>
        public static async Task<Composed> StartAsync(bool appRoot = true, Func<string, string?>? env = null, Action<string, string>? seed = null,
            Yawble.Core.Ops.IKernelPoolSource? kernelPool = null)
        {
            var root = Directory.CreateTempSubdirectory("yawble-core-").FullName;
            var dataDir = Path.Combine(root, appRoot ? "data" : "elsewhere");
            Directory.CreateDirectory(dataDir);
            var dbPath = CoreHost.DatabasePath(dataDir);
            TemplateDb.CopyTo(dbPath);
            seed?.Invoke(dataDir, $"Data Source={dbPath};Pooling=False");
            var lines = new List<string>();
            void Log(string line)
            {
                lock (lines) lines.Add(line);
            }
            var connections = new Late<ConnectionService>("BackupService's Connections", "BindConnectionsToBackups");
            var backups = new BackupService(dataDir,
                connections: () => connections.OrNull is { } service
                    ? BackupConnections.FromService(service)
                    : BackupConnections.FromDatabase($"Data Source={dbPath};Pooling=False"),
                log: Log);
            var composed = new Composed(root, new CoreHost
            {
                DataDir = dataDir,
                AppliedMigrations = SchemaMigrator.Migrate($"Data Source={dbPath}", backups.BeforeMigration),
                Backups = backups,
                ConnectionsForBackups = connections,
                Diagnostics = new DiagnosticLog(dataDir, "core"),
                Clis = new FakeCliDetector(),
                HostChecks = [],
                Log = Log,
                Env = env ?? (_ => null),
                EnsureGitOnPath = () => { },
                CredentialsWithoutLauncher = CredentialService.FileFallback,
                PeriodicDoctor = false,
                KernelPool = kernelPool ?? Yawble.Core.Ops.NotApplicableKernelPoolSource.Instance,
            }, lines);
            try
            {
                composed.Core = await CoreServices.ComposeAsync(composed.Host);
            }
            catch
            {
                await composed.DisposeAsync();
                throw;
            }
            return composed;
        }

        public async ValueTask DisposeAsync()
        {
            if (Core is not null) await Core.DisposeAsync();
            SqliteConnection.ClearAllPools();
            try { TestFiles.DeleteTree(root); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Doctor_uses_the_composed_Cloud_Link_model_instead_of_a_local_CLI_sign_in()
    {
        await using var composed = await Composed.StartAsync();
        var detector = Assert.IsType<FakeCliDetector>(composed.Host.Clis);
        detector.Replace(new Yawble.Core.Agents.DetectedCli("yawble-agent", true, null, null, null, "other", [], [], [], ""));
        var calls = detector.Calls;
        var check = await composed.Core.Doctor.CheckAgentsAsync(Ct);
        Assert.Equal("fail", check.Status);
        Assert.Contains(YawbleAgentModel.NotLinked, check.Detail);
        Assert.Equal(calls + 1, detector.Calls);
    }

    [Fact]
    public async Task TheComposedGrokSignInPane_RefusesGrok2x_WithTheDetectorsWords()
    {
        await using var composed = await Composed.StartAsync();
        var detector = Assert.IsType<FakeCliDetector>(composed.Host.Clis);
        // The program does not exist, so nothing could start even if the check were missing.
        detector.Replace(TestClis.Found("grok", Path.Combine(composed.Host.DataDir, "no-such-grok"), [], []) with { WrongAgent = "the detector's words" });
        var refused = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() =>
            composed.Core.Window.DispatchAsync("hostTerminal.start", new System.Text.Json.Nodes.JsonObject { ["kind"] = "grok-login" }, Ct));
        Assert.Equal("wrong_version", refused.Code);
        Assert.Equal("the detector's words", refused.Message);
    }

    [Fact]
    public async Task TheBusKnowsADeliverablesOpenCards_FromTheComposedBoard()
    {
        await using var composed = await Composed.StartAsync();
        var core = composed.Core;
        await core.Bus.CreateTeamAsync("Photos", ct: Ct);
        var has = Assert.IsType<Func<long, bool>>(core.Bus.HasOpenCard);
        Assert.False(has(41));
        var open = core.Board.Store.AddCard("Photos", "Dev", null, "Build it", "spec", "running", Yawble.Core.Board.Lanes.InProgress, 41);
        Assert.True(has(41));
        Assert.False(has(42));
        core.Board.Store.AddCard("Photos", null, null, "Done one", "spec", "done", Yawble.Core.Board.Lanes.Done, 42);
        Assert.False(has(42));
        Assert.NotNull(open);
    }

    [Fact]
    public async Task TheManagersBlockedCard_IsNotWorkInMotion_ButACardInProgressIs_OverTheRealBoard()
    {
        await using var composed = await Composed.StartAsync();
        var core = composed.Core;
        await core.Bus.CreateTeamAsync("Photos", ct: Ct);
        var has = Assert.IsType<Func<long, bool>>(core.Bus.HasOpenCard);
        var store = core.Board.Store;
        var projector = new Yawble.Core.Board.BoardProjector(store);
        var at = new DateTimeOffset(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);
        var managerCard = store.AddCard("Photos", "Manager", null, "Plan it", "spec", "queued", Yawble.Core.Board.Lanes.Todo, 51);
        // The Manager works on the card (progress), then reports itself blocked on the person, naming the card.
        projector.Apply(new Message(1, MessageTypes.Progress, $"{{\"status\":\"planning\",\"card\":{managerCard.Id}}}", "Photos/Manager", 51, null, 0, at));
        Assert.Equal(Yawble.Core.Board.Lanes.InProgress, store.Card(managerCard.Id)!.Lane);
        Assert.True(has(51));
        projector.Apply(new Message(2, MessageTypes.Blocked, $"{{\"reason\":\"is it finished?\",\"card\":{managerCard.Id}}}", "Photos/Manager", 51, null, 0, at));
        Assert.Equal(Yawble.Core.Board.Lanes.NeedsYou, store.Card(managerCard.Id)!.Lane);
        Assert.False(has(51));
        // The Manager's run ends right after its block: the card stays in Needs You, not Done.
        projector.Apply(new Message(3, MessageTypes.Completed, "{}", "Photos/Manager", 51, null, 0, at));
        Assert.Equal(Yawble.Core.Board.Lanes.NeedsYou, store.Card(managerCard.Id)!.Lane);
        Assert.False(has(51));
        // A member's card in progress in the same deliverable still holds the ask back.
        store.AddCard("Photos", "Dev", null, "Build it", "spec", "running", Yawble.Core.Board.Lanes.InProgress, 51);
        Assert.True(has(51));
        // A planned card nobody was told is not in motion (a told one is a pending instruction, which the bus counts itself).
        store.AddCard("Photos", null, null, "Later", "spec", "queued", Yawble.Core.Board.Lanes.Todo, 52);
        Assert.False(has(52));
    }

    [Fact]
    public async Task ACardInToDoTold_ToAMemberAndStillQueued_KeepsTheManagersAskBack_OverTheRealBoard()
    {
        using var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2031, 3, 4, 21, 45, 0, TimeSpan.Zero));
        var runs = 0;
        var runner = new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            await run.BlockedAsync($"is plan {Interlocked.Increment(ref runs)} finished?", ct: ct);
            return RunResult.Ok;
        });
        await using var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, MaxConcurrentAgents = () => 4 });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Dev", ct: Ct);
        await engine.StartAsync(Ct);
        // The same wiring the core gives its bus: the real board's cards In Progress.
        var board = new Yawble.Core.Board.BoardStore(db.ConnectionString);
        engine.HasOpenCard = d => board.CardsOfDeliverable(d).Any(c => c.Lane == Yawble.Core.Board.Lanes.InProgress);
        engine.CardIsDone = card => board.Card(card) is { } c && c.Lane == Yawble.Core.Board.Lanes.Done;

        var a = await engine.PersonTellAsync("Alpha", "Manager", "plan 1", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
        var b = await engine.PersonTellAsync("Alpha", "Manager", "plan 2", ct: Ct);
        await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");
        // The Manager told Dev a card in plan 1 (To Do on the board), and the team is paused: the instruction stays queued.
        await engine.PauseTeamAsync("Alpha", Ct);
        await engine.PersonTellAsync("Alpha", "Dev", "build the parser", a.Seq, Ct);
        var card = board.AddCard("Alpha", "Dev", null, "Build the parser", "spec", "queued", Yawble.Core.Board.Lanes.Todo, a.Seq);
        Assert.Equal(Yawble.Core.Board.Lanes.Todo, board.Card(card.Id)!.Lane);
        clock.Advance(NeedsYouRules.ManagerAnswerGrace);
        await engine.CheckStallsAsync(clock.Now, Ct);

        // Plan 2 has nothing queued: its ask is listed. Plan 1 has Dev's queued card: held back, and Reply is refused.
        Assert.Equal(b.Seq, Assert.Single(engine.BlockedOnPersonNow()).Deliverable);
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => engine.ReplyToBlockedAsync("Alpha", a.Seq, "yes", Ct));
        Assert.Equal("not_blocked", refused.Code);
    }

    [Fact]
    public async Task TheCoreComposesOverAnEmptyDataFolder_WithEveryRequiredMemberSet()
    {
        await using var composed = await Composed.StartAsync();
        var core = composed.Core;

        var wiring = core.Wiring();
        Assert.Empty(wiring.Missing);
        wiring.Verify();
        // With team repositories every member is required but the gateway's (the launcher is off here) and the two the
        // process sets after the composition.
        Assert.Equal(["LaunchWiring.HostRefusals", "CompanionRpc's host", "BackupService.RestartRequested"], wiring.Entries.Where(e => !e.Required).Select(e => e.Member));
        Assert.All(wiring.Entries.Where(e => e.Required), e => Assert.True(e.IsSet, e.Member));
        Assert.All(wiring.Entries.Where(e => !e.Required), e => Assert.False(string.IsNullOrEmpty(e.AbsentWhen), e.Member));

        // The services are each other's: the bus's tools reach the composed Board, integrations and asks.
        Assert.NotNull(core.Bus.Repos);
        Assert.Same(core.Board, core.Bus.Board);
        Assert.Same(core.Integrations, core.Bus.Integrations);
        Assert.Same(core.NetworkAsks, core.Bus.NetworkAsks);
        Assert.Same(core.ToolAsks, core.Bus.ToolAsks);
        Assert.Same(core.FolderAsks, core.Bus.FolderAsks);
        Assert.Same(core.ScriptRunner, core.Bus.ScriptMembers);
        Assert.Same(core.ScriptTools, core.Bus.Scripts);
        Assert.Same(core.AgentResolver, core.Bus.AgentResolver);
        Assert.Same(core.AgentResolver, core.Concierge.AgentResolver);
        // The import check and the Ready checklist resolve a custom agent's name to the CLI it runs.
        Assert.Same(core.AgentResolver, core.Bus.DependencyProbe!.Agents);
        Assert.Same(core.AgentResolver, core.Bus.ReadyChecklist.Probe.Agents);
        Assert.Same(core.AgentChangeLog, core.Bus.AgentChanges);
        Assert.Same(core.Approvals, core.Concierge.Approvals);
        Assert.NotNull(core.Concierge.Actions);
        Assert.NotNull(core.Integrations.HostTasks);
        Assert.Same(core.Connections, composed.Host.ConnectionsForBackups.OrNull);
        Assert.NotNull(composed.Host.Diagnostics.Tail);
        // No install folder: the launcher is off, and says so once.
        Assert.Null(core.Launch.Launcher);
        Assert.Contains(composed.Lines, l => l.StartsWith("launch: the sandbox launcher is off:", StringComparison.Ordinal));

        // The dispatcher answers as the window's: the version, and a team made through the bus is read back through the window's operations.
        var info = await core.Dispatcher.DispatchAsAsync(Actor.Window, "core.getInfo", null, Ct);
        Assert.Equal(CoreInfo.Version, info!["version"]!.GetValue<string>());
        await core.Bus.CreateTeamAsync("Photos", ct: Ct);
        Assert.Contains(await core.Bus.TeamsAsync(Ct), t => t.Name == "Photos");
        // The Concierge's route reaches the Board, made after the Concierge.
        Assert.NotNull(await core.ConciergeRoute("backlog.list", null, Ct));
    }

    /// <summary>The copy an earlier Antigravity run left is gone, and said so, before the launcher is made (whose first line comes after).</summary>
    [Fact]
    public async Task ALeftoverAntigravitySignInCopy_IsRemovedAtStart_BeforeThereIsALauncher()
    {
        string? file = null;
        await using var composed = await Composed.StartAsync(seed: (dataDir, _) =>
        {
            file = Path.Combine(Path.GetDirectoryName(dataDir)!, "teams", "a-removed-team", "members", "gone", "home", ".gemini", "antigravity-cli", "antigravity-oauth-token");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "FAKE-start-copy");
        });
        Assert.False(File.Exists(file));
        var lines = composed.Lines.ToList();
        var removed = lines.FindIndex(l => l.StartsWith("launch: removed Antigravity's leftover copy", StringComparison.Ordinal));
        Assert.InRange(removed, 0, lines.FindIndex(l => l.StartsWith("launch: the sandbox launcher is off:", StringComparison.Ordinal)) - 1);
    }

    /// <summary>
    /// Yawble Agent runs on Yawble Cloud only: an own endpoint and key an older app kept in the credential store, and its
    /// device-code sign-in's token and site, are removed when the core starts, audited and logged by entry name only (never
    /// the value). The
    /// hire and run gates are the model's, wired into the bus, the Terminal/Test sessions and the Concierge.
    /// </summary>
    [Fact]
    public async Task AYawbleAgentOwnKeyAnOlderAppKept_IsRemovedAtStart_AuditedWithoutTheValue()
    {
        const string oldKey = "FAKE-foundry-key-for-tests-0000";
        const string oldUrl = "https://foundry-fake.services.ai.azure.com/openai/v1";
        const string oldToken = "FAKE-cloud-token-for-tests-0000";
        const string oldSite = "https://cloud-fake.example.com/";
        await using var composed = await Composed.StartAsync(seed: (dataDir, cs) =>
        {
            var store = CredentialService.FileFallback(Path.Combine(dataDir, "credentials"), cs).Store;
            store.Set("yawble-agent.api-key", oldKey);
            store.Set("yawble-agent.base-url", oldUrl);
            store.Set("yawble-agent.mode", "ownKey");
            store.Set("yawble-agent.cloud-token", oldToken);
            store.Set("yawble-agent.cloud-site", oldSite);
        });
        var core = composed.Core;

        // Every retired entry is gone, the device-code sign-in's token and site included.
        foreach (var key in YawbleAgentModel.RetiredStoreKeys)
            Assert.Null(core.Credentials.Store.Get(key));

        const string expected = "removed at start: Yawble Agent uses Yawble Cloud only (yawble-agent.api-key, yawble-agent.base-url, "
            + "yawble-agent.mode, yawble-agent.cloud-token, yawble-agent.cloud-site)";
        var line = Assert.Single(composed.Lines, l => l.Contains(YawbleAgentModel.CloudOnly, StringComparison.Ordinal));
        Assert.Equal("credentials: " + expected, line);
        var audit = Assert.Single(new AuditLog($"Data Source={CoreHost.DatabasePath(composed.Host.DataDir)}").Recent(),
            r => r.Outcome.Contains(YawbleAgentModel.CloudOnly, StringComparison.Ordinal));
        Assert.Equal(("credentials.remove", Actor.Host), (audit.Method, audit.Via));
        Assert.Equal(expected, audit.Outcome);
        foreach (var text in composed.Lines.Append(audit.Outcome + " " + audit.Target))
        {
            Assert.DoesNotContain(oldKey, text);
            Assert.DoesNotContain("foundry-fake", text);
            Assert.DoesNotContain(oldToken, text);
            Assert.DoesNotContain(oldSite, text);
            Assert.DoesNotContain("cloud-fake", text);
        }

        // Not linked here: hiring Yawble Agent and its session are refused with the sentence through the composed core.
        var teamId = await core.Bus.CreateTeamAsync("Payments", "Manager", "claude", null, Ct);
        var hire = await Assert.ThrowsAsync<BusRefusal>(() => core.Bus.AddMemberAsync(teamId, "Developer Ada", "yawble-agent", Ct));
        Assert.Equal(("unavailable", YawbleAgentModel.NotLinked), (hire.Code, hire.Message));
        var session = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => core.AgentTests.StartAsync("yawble-agent", false, Ct));
        Assert.Equal(("unavailable", YawbleAgentModel.NotLinked), (session.Code, session.Message));
        var turn = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() =>
            core.Concierge.DispatchAsync("concierge.send", new System.Text.Json.Nodes.JsonObject { ["text"] = "hi", ["cli"] = "yawble-agent" }, Ct));
        Assert.Equal("unavailable", turn.Code);
    }

    /// <summary>The Concierge's request for approval is a bell item and a Needs you count for the window and a cloud viewer alike.</summary>
    [Fact]
    public async Task TheConciergesRequestForApproval_IsInTheOverview_ForTheWindowAndTheCloud()
    {
        await using var composed = await Composed.StartAsync();
        var core = composed.Core;
        var before = (await core.Dispatcher.DispatchAsAsync(Actor.Window, "app.overview", null, Ct))!["needsYou"]!.GetValue<int>();
        core.Approvals.Request("chat-1", "git_prune", new System.Text.Json.Nodes.JsonObject { ["team"] = "Photos" }, "prune origin\nmore", "k1", null, "Photos");
        foreach (var who in new[] { Actor.Window, Actor.CloudViewer("owner@example.test"), Actor.CloudViewer("visitor@example.test", "read") })
        {
            var overview = (await core.Dispatcher.DispatchAsAsync(who, "app.overview", null, Ct))!;
            Assert.Equal(before + 1, overview["needsYou"]!.GetValue<int>());
            Assert.Contains(overview["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "action" && a["title"]!.GetValue<string>() == "git_prune: prune origin");
        }
        // Anyone else (an agent's call) is not the person: no such alert.
        var agent = (await core.Dispatcher.DispatchAsAsync(new Actor(Actor.Agent, "Photos/Dev"), "app.overview", null, Ct))!;
        Assert.DoesNotContain(agent["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "action");
    }

    [Fact]
    public async Task WithoutAnAppRoot_TheMembersThatNeedTeamRepositoriesAreOptional()
    {
        await using var composed = await Composed.StartAsync(appRoot: false);
        var core = composed.Core;

        Assert.Null(core.Bus.Repos);
        var wiring = core.Wiring();
        wiring.Verify();
        var optional = wiring.Entries.Where(e => !e.Required).ToDictionary(e => e.Member);
        foreach (var member in new[]
        {
            "ScriptRunner.Repos", "IntegrationService.HostTasks", "HostTaskService.ShimDir", "HostTaskService.RepoNamesOf", "HostTaskService.TeamFoldersOf",
            "HostTaskStore.AsksChanged", "TeamRepos.SyncNotesChanged", "TeamRepos.BusyMembers", "ConciergeService.Actions", "ConciergeActions.HostTasks",
            "ConciergeActions.Approvals", "LaunchWiring.HostRefusals",
        })
        {
            Assert.True(optional.ContainsKey(member), member);
            Assert.False(optional[member].IsSet, member);
        }
        Assert.Null(core.Integrations.HostTasks);
        Assert.Null(core.Concierge.Actions);
    }

    [Fact]
    public async Task ARequiredMemberLeftUnset_StopsTheCheckWithItsNameAndWhoSetsIt()
    {
        await using var composed = await Composed.StartAsync();
        var core = composed.Core;

        core.Bus.Board = null;
        core.Window.Dispatch = null;

        var e = Assert.Throws<CoreWiringException>(() => core.Wiring().Verify());
        Assert.Equal(
            ["BusEngine.Board is not set (BindBoardToBus sets it)", "UiRpc.Dispatch is not set (BindDispatcherToWindow sets it)"],
            e.Missing);
        Assert.Equal(
            "The core's services are not wired completely: BusEngine.Board is not set (BindBoardToBus sets it); " +
            "UiRpc.Dispatch is not set (BindDispatcherToWindow sets it).",
            e.Message);
    }

    [Fact]
    public async Task TheFakePtyRunnerOfTheUiTests_ComposesToo()
    {
        await using var composed = await Composed.StartAsync(env: name => name == BusHost.RunnerVariable ? "fake-pty" : null);

        composed.Core.Wiring().Verify();
    }

    private sealed class HeldPool : Yawble.Core.Ops.IKernelPoolSource
    {
        public Yawble.Core.Ops.KernelPoolSample? Read() => new(45L << 30, null, 100L << 30, TimeSpan.FromDays(2));
    }

    [Fact]
    public async Task TheKernelMemoryWatchdog_IsWiredToTheDispatcher_TheConcierge_TheDoctor_AndNeedsYou()
    {
        await using var composed = await Composed.StartAsync(kernelPool: new HeldPool());
        var core = composed.Core;
        core.KernelMemory.Sample();

        var status = (System.Text.Json.Nodes.JsonObject)(await core.Dispatcher.DispatchAsync("ops.kernelMemory", null, Ct))!;
        Assert.Equal("hold", status["state"]!.GetValue<string>());
        Assert.Equal(45, status["percentOfRam"]!.GetValue<int>());
        var viaConcierge = (System.Text.Json.Nodes.JsonObject)(await core.ConciergeRoute("ops.kernelMemory", null, Ct))!;
        Assert.Equal("hold", viaConcierge["state"]!.GetValue<string>());
        Assert.Contains(await core.Doctor.RunAsync(Ct), c => c.Id == "kernelMemory" && c.Detail.StartsWith("hold, new runs wait", StringComparison.Ordinal));

        string[] Kinds(System.Text.Json.Nodes.JsonNode? overview) =>
            [.. overview!["alerts"]!.AsArray().Select(a => a!["kind"]!.GetValue<string>())];
        var before = await core.Window.DispatchAsync("app.overview", null, Ct);
        Assert.Contains("kernelMemoryHold", Kinds(before));
        Assert.True(before!["needsYou"]!.GetValue<int>() >= 1);

        var after = (System.Text.Json.Nodes.JsonObject)(await core.Dispatcher.DispatchAsync("ops.kernelMemoryOverride", null, Ct))!;
        Assert.True(after["override"]!.GetValue<bool>());
        Assert.False(core.KernelMemory.Holds);
        var overview = await core.Window.DispatchAsync("app.overview", null, Ct);
        Assert.DoesNotContain("kernelMemoryHold", Kinds(overview));
        Assert.Equal(before!["needsYou"]!.GetValue<int>() - 1, overview!["needsYou"]!.GetValue<int>());
    }

    /// <summary>A newly fetched catalog makes the pickers' lists forget what they kept: the composed core joins the two.</summary>
    [Fact]
    public async Task AChangedModelCatalog_IsToldToThePickersLists()
    {
        await using var composed = await Composed.StartAsync();
        var field = typeof(Yawble.Core.Agents.CatalogRefresher).GetField("Changed",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var changed = Assert.IsType<Action>(field!.GetValue(composed.Core.PublishedModels));
        Assert.Contains(changed.GetInvocationList(), d =>
            d.Target is Yawble.Core.Agents.ModelCatalog && d.Method.Name == nameof(Yawble.Core.Agents.ModelCatalog.Forget));
    }

    [Fact]
    public async Task DisposingGivesTheServicesBack_TheLastMadeFirst()
    {
        await using var composed = await Composed.StartAsync();

        Assert.Equal(
            [
                "OrgSummaryService", "CodeBrowserService", "ConciergeApprovals", "CompanionService", "RestartGoneRequests", "IntegrationService", "CloudLink",
                // The run process keeper goes after the launcher and the bus: at quit it ends what their runs left.
                // The kernel memory watchdog's timer stops before the run process keeper.
                "GrokKeeper", "BusEngine", "RunTerminalBridge", "LaunchWiring", "KernelMemoryWatchdog", "RunProcessKeeper", "ChangeEvents",
            ],
            composed.Core.DisposalOrder);

        await composed.Core.DisposeAsync();
        Assert.Empty(composed.Core.DisposalOrder);
        await composed.Core.DisposeAsync(); // a second time does nothing
    }

    [Fact]
    public async Task TheCompanionStatus_AnswersFromTheHostTheProcessOpened()
    {
        await using var composed = await Composed.StartAsync();
        var core = composed.Core;
        async Task<string> ReasonAsync() =>
            (await core.Dispatcher.DispatchAsAsync(Actor.Window, "companion.status", null, Ct))!.ToJsonString();

        Assert.Contains("yawble-companion is still starting", await ReasonAsync());

        var off = Yawble.Core.Companion.CompanionHost.Off(_ => null, core.CompanionBinary, "yawble-companion is off for this launch (--no-control)");
        Assert.Same(off, core.BindCompanionHost(off));

        Assert.Contains("yawble-companion is off for this launch (--no-control)", await ReasonAsync());
        Assert.Contains(core.Wiring().Entries, e => e.Member == "CompanionRpc's host" && e.IsSet);
    }
}
