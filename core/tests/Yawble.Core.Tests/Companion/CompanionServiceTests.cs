using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Companion;

/// <summary>
/// Companion task 3: the CompanionService. Levels over the Concierge's own tools, approval requests the window decides, and
/// the executor that runs exactly what was approved. Fakes for the app's calls (ui/route, board, gh); git runs for real but
/// only on temp repositories with an empty global config and no system config. No other program is ever run.
/// </summary>
public class CompanionServiceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-csvc-").FullName;
    private readonly TempDb _db = new();
    private string TestGitConfig => Path.Combine(_root, "test.gitconfig");
    private string Origin => Path.Combine(_root, "origin.git");
    private string Work => Path.Combine(_root, "work");

    public CompanionServiceTests() => File.WriteAllText(TestGitConfig, "");

    public void Dispose()
    {
        _db.Dispose();
        try { TestFiles.DeleteTree(_root); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---------------------------------------------------------------- rig

    private sealed class Rig
    {
        public required BusEngine Bus;
        public required ConciergeStore Store;
        public required CompanionClientStore Clients;
        public required AuditLog Audit;
        public required AppEvents Events;
        public required ManualClock Clock;
        public required ConciergeGit Git;
        public ActionRepo? Repo;
        public CompanionService Service = null!;
        public List<(string Method, JsonObject? P, Actor? Actor)> Ui { get; } = [];
        public List<(string Method, JsonObject? P)> Board { get; } = [];
        public JsonObject Env = new() { ["KEEP"] = "s3cret-old" };
        /// <summary>What link.status answers: an attached link carrying fields that must never be shown.</summary>
        public JsonObject Link = JsonNode.Parse("""
            {"state":"connected","url":"https://manage.example.test/","machineName":"DESK-1","appVersion":"1.2.3","account":"person@example.test",
             "org":"Acme","workgroup":"Engineering","attachedBy":"pat","attachedAt":"2026-12-01T10:00:00Z",
             "instanceId":"inst-abc123","instanceKey":"KEY-SECRET-9","accessToken":"TOKEN-SECRET-7","code":"ATTACH-CODE-5",
             "pairUrl":"https://manage.example.test/pair?code=ATTACH-CODE-5","allows":{"yawbleAgent":true},"signing":"warn"}
            """)!.AsObject();
        public bool LinkFails;
        public JsonObject GitStatus = JsonNode.Parse("""
            {"repoPath":"x","managed":true,"baseBranch":"main","teamBranch":"team/alpha","teamSha":"abc","teamAheadOfBase":2,"teamBehindBase":0,
             "merge":"fast-forward","conflictFiles":[],"origin":null}
            """)!.AsObject();
        /// <summary>The team's network allow list as policy.teamHosts / addTeamHost / removeTeamHost keep it.</summary>
        public List<string> Hosts { get; } = [];
        /// <summary>When set, what git.merge answers (else a fast-forward).</summary>
        public JsonObject? GitMerge;
        public readonly Dictionary<string, string> Keys = [];
        /// <summary>Runs first on every routed call (a test throws or blocks here).</summary>
        public Func<string, JsonObject?, Task>? OnRoute;
        /// <summary>What a routed method answers, before the answers below.</summary>
        public Dictionary<string, Func<JsonObject?, JsonNode?>> Answers { get; } = [];
        /// <summary>Runs each time the service makes its Concierge actions (a plan, or the start of an approved run).</summary>
        public Action? OnActions;
        /// <summary>The token the last routed call was given.</summary>
        public CancellationToken LastRouteToken;

        public IEnumerable<string> Methods => Ui.Select(u => u.Method);

        public async Task<JsonNode?> RouteAsync(string method, JsonObject? p, CancellationToken ct)
        {
            lock (Ui) Ui.Add((method, p?.DeepClone().AsObject(), Actor.Current));
            LastRouteToken = ct;
            if (OnRoute is { } hook) await hook(method, p);
            if (Answers.TryGetValue(method, out var answer)) return answer(p);
            switch (method)
            {
                case "bus.tellManager":
                {
                    var m = await Bus.PersonTellAsync("alpha", "Manager", p!["text"]!.GetValue<string>(), null, ct);
                    return new JsonObject { ["seq"] = m.Seq, ["deliverable"] = m.CorrelationId };
                }
                case "teams.env": return Env.DeepClone();
                case "docs.read": return new JsonObject { ["kind"] = "text", ["text"] = "Release notes: commit 0123456789abcdef shipped the login form." };
                case "link.status":
                    if (LinkFails) throw new RpcException("link_failed", "the link is not running");
                    return Link.DeepClone();
                case "git.status": return GitStatus.DeepClone();
                case "git.merge": return GitMerge?.DeepClone() ?? new JsonObject { ["outcome"] = "fast-forward", ["message"] = "Fast-forwarded main to team/alpha.", ["changed"] = true, ["sha"] = "abc" };
                case "policy.teamHosts" or "policy.addTeamHost" or "policy.removeTeamHost":
                {
                    var host = p?["host"]?.GetValue<string>().Trim().ToLowerInvariant();
                    if (method == "policy.addTeamHost" && host is not null && !Hosts.Contains(host)) Hosts.Add(host);
                    if (method == "policy.removeTeamHost" && host is not null && !Hosts.Remove(host)) throw new RpcException("not_found", $"'{host}' is not on this team's network allow list");
                    return new JsonObject
                    {
                        ["teamId"] = p!["teamId"]!.GetValue<long>(),
                        ["hosts"] = new JsonArray([.. Hosts.Select(h => (JsonNode)new JsonObject { ["host"] = h, ["addedBy"] = "pat", ["addedVia"] = "companion", ["addedAt"] = "2026-12-01T20:00:00Z" })]),
                    };
                }
                case "ops.backups":
                    return JsonNode.Parse("""[{"name":"daily-20261110.db","size":4096,"reason":"daily","time":"2026-11-10T03:00:00Z"}]""");
                case "ops.restore":
                    // As BackupRpc: only the person, or an external call the person approved.
                    if (BackupRpc.RestoreRefusal(Actor.Current) is { } refusal) throw new RpcException("forbidden", refusal);
                    return new JsonObject { ["staged"] = new JsonObject { ["name"] = p!["backup"]!.GetValue<string>() }, ["restarting"] = true };
                default: return new JsonObject();
            }
        }

        public ConciergeActions Actions(ConciergeTurn turn, ConfirmationBook book)
        {
            OnActions?.Invoke();
            return MakeActions(turn, book);
        }

        private ConciergeActions MakeActions(ConciergeTurn turn, ConfirmationBook book) => new(Bus, RouteAsync,
            (m, p, _) => { lock (Board) Board.Add((m, p?.DeepClone().AsObject())); return Task.FromResult<JsonNode?>(new JsonObject { ["label"] = "B006" }); },
            Git, (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>(Repo is null ? [] : [Repo]), book,
            (_, a, _) => Task.FromResult(new GitResult(0, a[1] == "list" ? "[]" : "https://example.test/pr/7", "")), Audit, turn);

        public CompanionClient Client(string name, CompanionLevel level)
        {
            var c = Clients.Add(name, level, "tester", out var key);
            Keys[name] = key;
            return c;
        }

        /// <summary>The window's decision as it answers (an approval answers Running at once; the run goes on by itself).</summary>
        public async Task<ActionStatus> Decide(string id, bool approve = true)
        {
            using (Actor.Use(Actor.Window)) return await Service.DecideActionAsync(id, approve, Ct);
        }

        /// <summary>The window's decision and, when it started a run, how that run ended.</summary>
        public async Task<ActionStatus> Approve(string id, bool approve = true)
        {
            var s = await Decide(id, approve);
            return s.State == ActionState.Running && Service.RunOf(id) is { } run ? await run.WaitAsync(TimeSpan.FromSeconds(30), Ct) : s;
        }
    }

    private async Task<Rig> MakeRigAsync(bool git = false, TeamRepos? repos = null)
    {
        var bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false, Repos = repos });
        await bus.StartAsync(Ct);
        await bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 11, 10, 0, 0, TimeSpan.Zero));
        var rig = new Rig
        {
            Bus = bus,
            Store = new ConciergeStore(_db.ConnectionString),
            Clients = new CompanionClientStore(_db.ConnectionString, clock),
            Audit = new AuditLog(_db.ConnectionString, clock),
            Events = new AppEvents(),
            Clock = clock,
            Git = new ConciergeGit(new HostGit(Path.Combine(_root, "empty.gitconfig")), new PersonGitPush(globalConfig: TestGitConfig)),
        };
        if (git)
        {
            // Made without git's local transport (no clone or push between folders): that starts Git for Windows'
            // sh, which cannot start in an agent's sandbox (see SandboxGit). Origin gets main through a bundle.
            Run(_root, "init", "-q", "--bare", "-b", "main", Origin);
            Run(_root, "init", "-q", "-b", "main", Work);
            Run(Work, "remote", "add", "origin", Origin);
            Run(Work, "config", "branch.main.remote", "origin");
            Run(Work, "config", "branch.main.merge", "refs/heads/main");
            Config(Work);
            Commit(Work, "base.txt", "base");
            var bundle = Path.Combine(_root, "main.bundle");
            Run(Work, "bundle", "create", "-q", bundle, "refs/heads/main");
            Run(Origin, "fetch", "-q", bundle, "+refs/heads/main:refs/heads/main");
            Run(Work, "update-ref", "refs/remotes/origin/main", "refs/heads/main");
            File.Delete(bundle);
            rig.Repo = new ActionRepo("main", Work, "main", []);
        }
        rig.Service = new CompanionService(rig.Bus, rig.Store, rig.RouteAsync, rig.Actions, rig.Clients, rig.Audit, rig.Events, clock);
        return rig;
    }

    private static string RequestPrefix(string id) => $"NOT DONE: waiting for the person's approval in the Yawble window (request {id}): ";

    private static readonly System.Text.RegularExpressions.Regex AnyToken = new("confirm=|\\b[0-9a-f]{16}\\b");

    private static List<AuditLog.Row> AuditRows(Rig rig) => [.. rig.Audit.Recent(500)];

    /// <summary>Every text value of every row of every table, for a "never stored anywhere" check.</summary>
    private List<string> EveryStoredText()
    {
        var all = new List<string>();
        using var c = new SqliteConnection(_db.ConnectionString);
        c.Open();
        var tables = new List<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            using var r = cmd.ExecuteReader();
            while (r.Read()) tables.Add(r.GetString(0));
        }
        foreach (var t in tables)
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT * FROM \"{t}\";";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                for (var i = 0; i < r.FieldCount; i++)
                    if (!r.IsDBNull(i) && r.GetValue(i) is string s) all.Add($"{t}: {s}");
        }
        return all;
    }

    // ---------------------------------------------------------------- git helpers (temp repos only, hermetic)

    private string Run(string dir, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToList()) psi.Environment.Remove(key);
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_CONFIG_GLOBAL"] = TestGitConfig;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        var e = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {e}");
        return o.Trim();
    }

    private void Config(string dir) { Run(dir, "config", "user.name", "T"); Run(dir, "config", "user.email", "t@example.test"); Run(dir, "config", "commit.gpgsign", "false"); }

    private string Commit(string dir, string file, string text)
    {
        File.WriteAllText(Path.Combine(dir, file), text);
        Run(dir, "add", "-A");
        Run(dir, "commit", "-m", text);
        return Run(dir, "rev-parse", "HEAD");
    }

    private string Branch(string name, bool merged)
    {
        Run(Work, "checkout", "-q", "-b", name, "main");
        var sha = Commit(Work, name.Replace('/', '-') + ".txt", name);
        Run(Work, "checkout", "-q", "main");
        if (merged) Run(Work, "merge", "--no-ff", "-q", "-m", "merge " + name, name);
        return sha;
    }

    private bool Has(string branch) => Run(Work, "branch", "--list", branch).Length > 0;

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(d.Replace(from, to));
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories)) File.Copy(file, file.Replace(from, to), true);
    }

    // ---------------------------------------------------------------- levels and definitions

    private static HashSet<string> Names(JsonArray defs) => [.. defs.Select(d => d!["name"]!.GetValue<string>())];

    [Fact]
    public void DefinitionsPerLevel_ReadHasOnlyReads_ActAddsActions_DestructiveAddsTheRest_NoConfirmPropertyAnywhere_NoNotesOrWatches()
    {
        var read = CompanionTools.Definitions(CompanionLevel.Read);
        var act = CompanionTools.Definitions(CompanionLevel.Act);
        var destructive = CompanionTools.Definitions(CompanionLevel.Destructive);

        Assert.Equal(CompanionTools.Read.Order().ToList(), Names(read).Order().ToList());
        Assert.Equal(CompanionTools.Read.Concat(CompanionTools.Act).Order().ToList(), Names(act).Order().ToList());
        Assert.Equal(CompanionTools.Read.Concat(CompanionTools.Act).Concat(CompanionTools.Destructive).Order().ToList(), Names(destructive).Order().ToList());
        Assert.Contains("team_git", Names(read));
        Assert.Contains("backups_list", Names(read));
        Assert.Contains("request_status", Names(read));
        Assert.DoesNotContain("board_move", Names(read));
        Assert.Contains("board_move", Names(act));
        Assert.DoesNotContain("git_prune", Names(act));
        Assert.Contains("git_merge_team", Names(destructive));
        Assert.Contains("backup_restore", Names(destructive));
        Assert.Contains("backup_now", Names(destructive));
        Assert.Contains("team_create", Names(destructive));

        foreach (var excluded in new[] { "notes_read", "notes_write", "watch", "watch_list", "unwatch", "team_current" })
        {
            Assert.DoesNotContain(excluded, Names(destructive));
            Assert.Null(CompanionTools.LevelOf(excluded, []));
        }
        Assert.Null(CompanionTools.LevelOf("no_such_tool", []));

        foreach (var def in destructive)
        {
            var schema = def!["inputSchema"]!.AsObject();
            Assert.False(schema["properties"]!.AsObject().ContainsKey("confirm"), def["name"] + " offers confirm");
            Assert.DoesNotContain(schema["required"]!.AsArray(), r => r!.GetValue<string>() == "confirm");
            var name = def["name"]!.GetValue<string>();
            if (CompanionTools.Destructive.Contains(name))
                Assert.Contains("needs the person's approval in the Yawble window", def["description"]!.GetValue<string>());
        }

        // backlog_dispatch is act for an existing team; with new_team it makes a team, so it is destructive.
        Assert.Equal(CompanionLevel.Act, CompanionTools.LevelOf("backlog_dispatch", new JsonObject { ["item"] = "B006", ["team"] = "alpha" }));
        Assert.Equal(CompanionLevel.Destructive, CompanionTools.LevelOf("backlog_dispatch", new JsonObject { ["item"] = "B006", ["new_team"] = "beta" }));
        var actDispatch = act.Single(d => d!["name"]!.GetValue<string>() == "backlog_dispatch")!["inputSchema"]!["properties"]!.AsObject();
        Assert.False(actDispatch.ContainsKey("new_team"));
        var fullDispatch = destructive.Single(d => d!["name"]!.GetValue<string>() == "backlog_dispatch")!["inputSchema"]!["properties"]!.AsObject();
        Assert.True(fullDispatch.ContainsKey("new_team"));

        Assert.Equal(CompanionLevel.Read, CompanionTools.LevelOf("team_list", []));
        Assert.Equal(CompanionLevel.Act, CompanionTools.LevelOf("tell", []));
        Assert.Equal(CompanionLevel.Destructive, CompanionTools.LevelOf("git_merge_team", []));
        Assert.Equal(["git_branches_delete", "git_branch_realign", "git_branch_restart", "git_branch_restore", "git_branch_backup_delete", "git_prune", "git_pr_merge", "team_archive", "team_delete", "goal_delete", "release_computer_setup"], CompanionTools.SelfConfirming);
    }

    [Fact]
    public async Task AReadClientIsRefusedAnActTool_AndNothingRuns()
    {
        var rig = await MakeRigAsync();
        var reader = rig.Client("reader", CompanionLevel.Read);

        var refused = await rig.Service.CallAsync(reader, "board_move", new JsonObject { ["card"] = 38, ["lane"] = "done" }, Ct);
        Assert.True(refused.IsError);
        Assert.Equal("refused: board_move needs the act level; this client was paired for read", refused.Text);
        Assert.Null(refused.RequestId);
        Assert.Empty(rig.Board);

        var prune = await rig.Service.CallAsync(reader, "git_prune", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.Equal("refused: git_prune needs the destructive level; this client was paired for read", prune.Text);
        Assert.True((await rig.Service.CallAsync(reader, "notes_write", new JsonObject { ["text"] = "x" }, Ct)).IsError);
        Assert.Equal("", rig.Store.Notes() ?? "");

        // An act client may dispatch to an existing team, but not make a new one.
        var actor = rig.Client("actor", CompanionLevel.Act);
        var fresh = await rig.Service.CallAsync(actor, "backlog_dispatch", new JsonObject { ["item"] = "B006", ["new_team"] = "beta" }, Ct);
        Assert.Equal("refused: backlog_dispatch needs the destructive level; this client was paired for act", fresh.Text);
        Assert.Empty(rig.Board);
        Assert.Equal(0, rig.Service.PendingCount);

        var row = Assert.Single(AuditRows(rig), r => r.Method == "companion.board_move");
        Assert.Equal(Actor.External, row.Via);
        Assert.Equal("reader", row.Client);
        Assert.StartsWith("refused", row.Outcome);
    }

    [Fact]
    public async Task ActCallsRunAsTheExternalClient()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Act);

        var told = await rig.Service.CallAsync(cc, "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "Add a README" }, Ct);
        Assert.False(told.IsError, told.Text);
        Assert.StartsWith("ok: told the Manager of alpha", told.Text);
        var message = Assert.Single(await rig.Bus.RecentTeamMessagesAsync("alpha", 10, Ct), m => m.Source == MessageTypes.PersonSource);
        var provenance = _db.OpenStore().ProvenanceOf(message.Seq)!;
        Assert.Equal(Actor.External, provenance.Via);
        Assert.Equal(Actor.LocalUser, provenance.User);
        var call = Assert.Single(rig.Ui, u => u.Method == "bus.tellManager");
        Assert.Equal(Actor.External, call.Actor!.Via);
        Assert.Equal("cc", call.Actor.Client);
        Assert.Null(call.Actor.ApprovedBy);
        // No Concierge watch is made for an external client (it has no chat to post updates in).
        Assert.Empty(rig.Store.ActiveWatches());

        var moved = await rig.Service.CallAsync(cc, "board_move", new JsonObject { ["card"] = 38, ["lane"] = "done" }, Ct);
        Assert.False(moved.IsError, moved.Text);
        Assert.Equal("board.move", Assert.Single(rig.Board).Method);
        var row = Assert.Single(AuditRows(rig), r => r.Method == "concierge.board_move");
        Assert.Equal(Actor.External, row.Via);
        Assert.Equal("cc", row.Client);

        // Act tools never wait for approval.
        Assert.Null(moved.RequestId);
        Assert.Equal(0, rig.Service.PendingCount);
    }

    [Fact]
    public async Task ExternalReadsKeepToCloudLinkParity()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        var status = await rig.Service.CallAsync(cc, "system_status", [], Ct);
        Assert.False(status.IsError, status.Text);
        // The companion is on this computer: it sees the Cloud Link's named fields and never a secret.
        Assert.Contains("Cloud Link: state connected", status.Text);
        Assert.Contains("organization Acme", status.Text);
        Assert.Contains("workgroup Engineering", status.Text);
        Assert.Contains("computer DESK-1", status.Text);
        Assert.Contains("site https://manage.example.test/", status.Text);
        Assert.Contains("yawble-agent allowed", status.Text);
        Assert.Contains("signed calls warn", status.Text);
        foreach (var secret in new[] { "KEY-SECRET-9", "TOKEN-SECRET-7", "ATTACH-CODE-5", "inst-abc123", "person@example.test" })
            Assert.DoesNotContain(secret, status.Text);

        var teams = await rig.Service.CallAsync(cc, "team_list", [], Ct);
        Assert.Contains("alpha", teams.Text);
    }

    [Fact]
    public async Task CompanionSystemStatus_DetachedLinkSaysOff_AndAFailingCheckSaysNotAvailable()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        rig.Link = new JsonObject { ["state"] = "off", ["machineName"] = "DESK-1", ["org"] = null, ["code"] = "ATTACH-CODE-5" };
        var off = await rig.Service.CallAsync(cc, "system_status", [], Ct);
        Assert.Contains("Cloud Link: state off", off.Text);
        Assert.DoesNotContain("organization", off.Text);
        Assert.DoesNotContain("ATTACH-CODE-5", off.Text);

        rig.LinkFails = true;
        var failed = await rig.Service.CallAsync(cc, "system_status", [], Ct);
        Assert.False(failed.IsError, failed.Text);
        Assert.Contains("Cloud Link: state not available from here", failed.Text);
    }

    [Fact]
    public async Task TeamGitThroughTheCompanionStillNeverRunsGitInAClone()
    {
        var appRoot = Path.Combine(_root, "app");
        var hostConfig = Path.Combine(appRoot, "data", "git", "empty.gitconfig");
        Directory.CreateDirectory(Path.GetDirectoryName(hostConfig)!);
        // The temp folders may belong to another account in this sandbox; the host git trusts none by default.
        File.WriteAllText(hostConfig, "[safe]\n\tdirectory = *\n[core]\n\tlongpaths = true\n");
        var repos = new TeamRepos(appRoot, _db.ConnectionString);
        var rig = await MakeRigAsync(repos: repos);
        var team = (await rig.Bus.TeamsAsync(Ct)).Single();
        var repo = await repos.EnsureTeamRepoAsync(team.Id, team.Name, Ct);

        var clone = Path.Combine(repos.MemberRoot("alpha", "Manager"), "repo");
        CopyTree(repo.Path, clone);
        Config(clone);
        Run(clone, "checkout", "-q", "-b", "team/alpha");
        Commit(clone, "c.txt", "manager's work");
        static string Sh(string p) => p.Replace('\\', '/');
        var marker = Path.Combine(_root, "clone-program-ran");
        Run(clone, "config", "core.fsmonitor", $"echo ran >> '{Sh(marker)}'; false");
        Run(clone, "config", "filter.evil.clean", $"echo ran >> '{Sh(marker)}'; cat");
        File.WriteAllText(Path.Combine(clone, ".git", "info", "attributes"), "* filter=evil\n");
        var hooks = Directory.CreateDirectory(Path.Combine(_root, "evil-hooks")).FullName;
        foreach (var hook in new[] { "reference-transaction", "post-checkout", "post-index-change" })
            File.WriteAllText(Path.Combine(hooks, hook), $"#!/bin/sh\necho ran >> '{Sh(marker)}'\n");
        Run(clone, "config", "core.hooksPath", Sh(hooks));

        var cc = rig.Client("cc", CompanionLevel.Read);
        var text = await rig.Service.CallAsync(cc, "team_git", new JsonObject { ["team"] = "alpha" }, Ct);

        Assert.False(File.Exists(marker), "a program the clone's config names ran on the host");
        Assert.False(text.IsError, text.Text);
        Assert.Contains("Manager: on team/alpha", text.Text);
        Assert.Contains("uncommitted changes: not checked", text.Text);
    }

    // ---------------------------------------------------------------- destructive: approval requests

    [Fact]
    public async Task ADestructiveCallReturnsTheExactListAndRunsNothing()
    {
        var rig = await MakeRigAsync(git: true);
        var shaOld = Branch("members/old", merged: true);
        Branch("members/live", merged: false);
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        var r = await rig.Service.CallAsync(cc, "git_branches_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.False(r.IsError, r.Text);
        Assert.NotNull(r.RequestId);
        Assert.StartsWith(RequestPrefix(r.RequestId), r.Text);
        Assert.Contains($"delete members/old at {shaOld}", r.Text);
        Assert.Contains("KEPT, not merged", r.Text);
        Assert.DoesNotMatch(AnyToken, r.Text);
        Assert.True(Has("members/old")); // asking deletes nothing

        var listed = rig.Service.ListForWindow();
        var action = Assert.Single(listed["actions"]!.AsArray())!;
        Assert.Equal(r.RequestId, action["id"]!.GetValue<string>());
        Assert.Equal("cc", action["client"]!.GetValue<string>());
        Assert.Equal("git_branches_delete", action["tool"]!.GetValue<string>());
        Assert.Contains($"delete members/old at {shaOld}", action["plan"]!.GetValue<string>());
        Assert.Equal(r.Text[RequestPrefix(r.RequestId).Length..], action["plan"]!.GetValue<string>());
        Assert.DoesNotMatch(AnyToken, listed.ToJsonString());

        var status = rig.Service.Status(cc, r.RequestId)!;
        Assert.Equal(ActionState.Pending, status.State);
        Assert.Equal(action["plan"]!.GetValue<string>(), status.Plan);
        Assert.Null(status.Result);
        Assert.Equal(1, rig.Service.PendingCount);

        // Another client cannot see this client's request.
        Assert.Null(rig.Service.Status(rig.Client("other", CompanionLevel.Destructive), r.RequestId));

        // Nothing to delete: said at once, no request.
        Run(Work, "branch", "-D", "members/old");
        var none = await rig.Service.CallAsync(cc, "git_prune", new JsonObject { ["team"] = "alpha" }, Ct);
        SandboxGit.SkipIfShCouldNotStart(none.Text); // prune asks the test's local origin, over git's local transport
        Assert.StartsWith("nothing to do", none.Text);
        Assert.Null(none.RequestId);
    }

    [Fact]
    public async Task StartingABranchAgain_WaitsForTheWindow_AndAPlanThatChangedMeanwhileRunsNothing()
    {
        var rig = await MakeRigAsync();
        var token = "t1";
        rig.Answers["git.branchRestart"] = p => new JsonObject
        {
            ["plan"] = new JsonObject { ["text"] = $"Start Ada's branch again ({token})." }, ["token"] = token,
            ["result"] = p!["confirm"] is null ? null : new JsonObject { ["message"] = "Ada's branch starts again.", ["finished"] = true },
        };
        List<string> Confirmed() => [.. rig.Ui.Where(u => u.Method == "git.branchRestart" && u.P!["confirm"] is not null).Select(u => u.P!["confirm"]!.GetValue<string>())];
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var args = new JsonObject { ["team"] = "alpha", ["member"] = "Ada" };

        var asked = await rig.Service.CallAsync(cc, "git_branch_restart", args.DeepClone().AsObject(), Ct);
        Assert.NotNull(asked.RequestId);
        Assert.Contains("Start Ada's branch again (t1).", asked.Text);
        Assert.Empty(Confirmed());

        token = "t2"; // the plan is another one by the time the person approves
        Assert.Equal(ActionState.Changed, (await rig.Approve(asked.RequestId)).State);
        Assert.Empty(Confirmed());

        var again = await rig.Service.CallAsync(cc, "git_branch_restart", args.DeepClone().AsObject(), Ct);
        var done = await rig.Approve(again.RequestId!);
        Assert.Equal(ActionState.Done, done.State);
        Assert.Equal("ok: Ada's branch starts again.", done.Result);
        Assert.Equal(["t2"], Confirmed());
    }

    [Fact]
    public async Task ApprovalRunsExactlyTheStoredArgsOnce()
    {
        var rig = await MakeRigAsync(git: true);
        Branch("members/old", merged: true);
        Branch("members/also", merged: true);
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        var r = await rig.Service.CallAsync(cc, "git_branches_delete", new JsonObject { ["team"] = "alpha", ["branches"] = "members/old" }, Ct);
        Assert.NotNull(r.RequestId);
        var done = await rig.Approve(r.RequestId);
        Assert.Equal(ActionState.Done, done.State);
        Assert.StartsWith("ok:", done.Result);
        Assert.False(Has("members/old"));
        Assert.True(Has("members/also")); // only what was asked for and shown

        // team_delete: approved twice, run once, as the client, approved by the person.
        var del = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.StartsWith(RequestPrefix(del.RequestId!), del.Text);
        Assert.Contains("DELETE team alpha", del.Text);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");
        var first = await rig.Approve(del.RequestId!);
        var second = await rig.Approve(del.RequestId!);
        Assert.Equal(ActionState.Done, first.State);
        Assert.Equal(ActionState.Done, second.State);
        var call = Assert.Single(rig.Ui, u => u.Method == "teams.delete");
        Assert.Equal("alpha", call.P!["confirm"]!.GetValue<string>());
        Assert.Equal(Actor.External, call.Actor!.Via);
        Assert.Equal("cc", call.Actor.Client);
        Assert.Equal(Actor.LocalUser, call.Actor.ApprovedBy);

        var row = AuditRows(rig).First(x => x.Method == "companion.team_delete" && x.Outcome.StartsWith("approved", StringComparison.Ordinal));
        Assert.Equal("cc", row.Client);
        Assert.Contains("approved by " + Actor.LocalUser, row.Outcome);
        Assert.Equal(0, rig.Service.PendingCount);
        Assert.Empty(rig.Service.ListForWindow()["actions"]!.AsArray());
    }

    [Fact]
    public async Task AClientCannotSelfConfirm()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        var r = await rig.Service.CallAsync(cc, "team_archive", new JsonObject { ["team"] = "alpha", ["confirm"] = "0123456789abcdef" }, Ct);
        Assert.NotNull(r.RequestId);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.archive");
        // A request keeps the key its list was worked out from, never a token: the token is issued when the person approves.
        Assert.NotNull(rig.Service.ListKeyOf(r.RequestId));
        // A token of the companion's own book, for this tool: still nothing the client can use.
        var token = rig.Service.Book.Issue(new ConciergeTurn("external:cc:" + r.RequestId, byPerson: true, remote: false), "team_archive", rig.Service.ListKeyOf(r.RequestId)!);
        Assert.DoesNotContain(token, rig.Service.ListForWindow().ToJsonString());

        // Even with a real token, every path the client has makes a new request or is refused; nothing runs.
        var again = await rig.Service.CallAsync(cc, "team_archive", new JsonObject { ["team"] = "alpha", ["confirm"] = token }, Ct);
        Assert.NotNull(again.RequestId);
        Assert.NotEqual(r.RequestId, again.RequestId);
        Assert.DoesNotContain(token, again.Text);
        // The same tool and target: the newer request replaced the older one.
        Assert.Equal(again.RequestId, rig.Service.Status(cc, r.RequestId)!.NextId);
        var status = await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = again.RequestId, ["confirm"] = token }, Ct);
        Assert.Contains("pending", status.Text);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.archive");
        await Assert.ThrowsAsync<RpcException>(async () =>
        {
            using (Actor.Use(Actor.ExternalClient("cc"))) await rig.Service.DecideActionAsync(again.RequestId!, true, Ct);
        });
        Assert.DoesNotContain(rig.Methods, m => m == "teams.archive");
        Assert.Equal(ActionState.Pending, rig.Service.Status(cc, again.RequestId!)!.State);
        // The stored args never kept the client's confirm.
        Assert.DoesNotContain("0123456789abcdef", rig.Service.ListForWindow().ToJsonString());
    }

    [Fact]
    public async Task AListThatChangedBeforeApprovalMakesANewRequest()
    {
        var rig = await MakeRigAsync(git: true);
        Branch("members/a", merged: true);
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var r = await rig.Service.CallAsync(cc, "git_branches_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        Branch("members/b", merged: true); // another merged branch appears after the list was shown

        var changed = await rig.Approve(r.RequestId!);
        Assert.Equal(ActionState.Changed, changed.State);
        Assert.NotNull(changed.NextId);
        Assert.True(Has("members/a") && Has("members/b"));
        Assert.Equal($"the list changed before approval; request {changed.NextId} shows the new list", changed.Result);

        var next = rig.Service.Status(cc, changed.NextId)!;
        Assert.Equal(ActionState.Pending, next.State);
        Assert.Contains("members/b", next.Plan);
        Assert.Equal(1, rig.Service.PendingCount);

        // No text a client or the window sees holds a confirm token or the Concierge's "call again with confirm" instruction.
        var visible = new List<string>
        {
            r.Text, changed.ToString(), next.ToString(), rig.Service.Status(cc, r.RequestId!)!.ToString(), rig.Service.ListForWindow().ToJsonString(),
            (await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = r.RequestId }, Ct)).Text,
            (await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = changed.NextId }, Ct)).Text,
            (await rig.Service.WaitAsync(cc, r.RequestId!, TimeSpan.Zero, Ct))!.ToString(),
        };
        var done = await rig.Approve(changed.NextId);
        Assert.Equal(ActionState.Done, done.State);
        Assert.False(Has("members/a") || Has("members/b"));
        visible.Add(done.ToString());
        visible.Add((await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = changed.NextId }, Ct)).Text);
        foreach (var text in visible)
        {
            Assert.DoesNotMatch(AnyToken, text);
            Assert.DoesNotContain("say yes in chat", text);
        }
    }

    [Fact]
    public async Task ADestructiveCallMissingARequiredValue_IsRefusedBeforeTheWindowIsAsked()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        foreach (var args in new[] { new JsonObject(), new JsonObject { ["name"] = "  " }, new JsonObject { ["name"] = null, ["manager_cli"] = "claude" } })
        {
            var r = await rig.Service.CallAsync(cc, "team_create", args, Ct);
            Assert.True(r.IsError);
            Assert.Contains("'name' is required", r.Text);
            Assert.Null(r.RequestId);
        }
        var noTeam = await rig.Service.CallAsync(cc, "team_delete", [], Ct);
        Assert.True(noTeam.IsError);
        Assert.Contains("'team' is required", noTeam.Text);
        Assert.Equal(0, rig.Service.PendingCount);
        Assert.Empty(rig.Methods);
        // A complete call still waits for the window.
        Assert.NotNull((await rig.Service.CallAsync(cc, "team_create", new JsonObject { ["name"] = "gamma" }, Ct)).RequestId);
        Assert.Equal(1, rig.Service.PendingCount);
    }

    [Fact]
    public async Task DenyRunsNothing()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var r = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);

        var denied = await rig.Approve(r.RequestId!, approve: false);
        Assert.Equal(ActionState.Denied, denied.State);
        Assert.Equal(ActionState.Denied, (await rig.Approve(r.RequestId!)).State);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");
        Assert.Equal(0, rig.Service.PendingCount);
        Assert.Contains(AuditRows(rig), x => x.Method == "companion.team_delete" && x.Outcome.StartsWith("denied", StringComparison.Ordinal) && x.Client == "cc");
    }

    [Fact]
    public async Task ARequestUndecidedForSevenDaysExpires_AndRunsNothing()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        Assert.Equal(TimeSpan.FromDays(7), CompanionService.ActionCap);
        var r = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.Equal(1, rig.Service.PendingCount);

        // Long past a token's life, short of the cap: still pending, still in the window's list.
        rig.Clock.Now += CompanionService.ActionCap - TimeSpan.FromSeconds(1);
        Assert.Equal(1, rig.Service.PendingCount);
        Assert.Single(rig.Service.ListForWindow()["actions"]!.AsArray());
        Assert.Equal(ActionState.Pending, rig.Service.Status(cc, r.RequestId!)!.State);

        rig.Clock.Now += TimeSpan.FromSeconds(1);
        Assert.Equal(0, rig.Service.PendingCount);
        Assert.Empty(rig.Service.ListForWindow()["actions"]!.AsArray());
        var expired = rig.Service.Status(cc, r.RequestId!)!;
        Assert.Equal(ActionState.Expired, expired.State);
        Assert.Equal("expired: not decided within 7 days", expired.Result);
        Assert.Contains("expired: not decided within 7 days", (await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = r.RequestId }, Ct)).Text);
        Assert.Equal(ActionState.Expired, (await rig.Approve(r.RequestId!)).State);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");
    }

    [Fact]
    public async Task OnlyTheWindowCanApprove()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var r = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);

        foreach (var who in new Actor?[] { null, Actor.ExternalClient("cc"), Actor.CloudViewer("someone@example.test"), new(Actor.Concierge, Actor.LocalUser),
                     Actor.ExternalClient("cc") with { ApprovedBy = Actor.LocalUser } })
        {
            var e = await Assert.ThrowsAsync<RpcException>(async () =>
            {
                using (who is null ? null : Actor.Use(who)) await rig.Service.DecideActionAsync(r.RequestId!, true, Ct);
            });
            Assert.Equal("forbidden", e.Code);
        }
        Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");
        Assert.Equal(ActionState.Pending, rig.Service.Status(cc, r.RequestId!)!.State);

        Assert.Equal(ActionState.Done, (await rig.Approve(r.RequestId!)).State);
        Assert.Single(rig.Ui, u => u.Method == "teams.delete");
    }

    [Fact]
    public async Task PushSyncAndMergeTeamWaitForApproval()
    {
        var rig = await MakeRigAsync(git: true);
        var sha = Branch("members/ines", merged: false);
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        var push = await rig.Service.CallAsync(cc, "git_push_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines" }, Ct);
        Assert.NotNull(push.RequestId);
        Assert.Contains("members/ines", push.Text);
        Assert.Equal("", Run(Origin, "branch", "--list", "members/ines")); // not pushed by asking

        var sync = await rig.Service.CallAsync(cc, "git_sync_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines" }, Ct);
        Assert.NotNull(sync.RequestId);
        Assert.Equal(sha, Run(Work, "rev-parse", "members/ines")); // not synced by asking

        var merge = await rig.Service.CallAsync(cc, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.NotNull(merge.RequestId);
        Assert.Contains("team/alpha", merge.Text);
        Assert.Contains("main", merge.Text);
        Assert.Contains(rig.Methods, m => m == "git.status");
        Assert.DoesNotContain(rig.Methods, m => m == "git.merge");
        Assert.Equal(3, rig.Service.PendingCount);

        var pushed = await rig.Approve(push.RequestId);
        SandboxGit.SkipIfShCouldNotStart(pushed.Result); // the push to the test's local origin needs git's local transport
        Assert.Equal(ActionState.Done, pushed.State);
        Assert.Equal(sha, Run(Origin, "rev-parse", "members/ines"));

        var merged = await rig.Approve(merge.RequestId);
        Assert.Equal(ActionState.Done, merged.State);
        var call = Assert.Single(rig.Ui, u => u.Method == "git.merge");
        Assert.Equal((await rig.Bus.TeamsAsync(Ct)).Single().Id, call.P!["teamId"]!.GetValue<long>());
        Assert.Equal(Actor.LocalUser, call.Actor!.ApprovedBy);
        Assert.Contains("Fast-forwarded", merged.Result);

        // Nothing to merge: said at once, no request.
        rig.GitStatus["merge"] = "up-to-date";
        var none = await rig.Service.CallAsync(cc, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.Null(none.RequestId);
        Assert.StartsWith("nothing to do", none.Text);
    }

    /// <summary>
    /// The field names the service reads from git.status and git.merge are the window's own: the real TeamGitStatus and
    /// TeamGitResult records, serialized exactly as UiRpc answers them (RpcDispatcher.Json).
    /// </summary>
    [Fact]
    public async Task MergeAndPushPlansReadTheRealGitSerializers()
    {
        var rig = await MakeRigAsync();
        var status = new TeamGitStatus("x", true, "main", "main", false, "https://example.test/origin.git",
            "1111111", "1111111", 0, 0, "team/alpha", "2222222", 3, 1, "merge", [],
            [new TeamGitBranch("members/ines", "3333333", 1, false)]);
        rig.GitStatus = System.Text.Json.JsonSerializer.SerializeToNode(status, RpcDispatcher.Json)!.AsObject();
        rig.GitMerge = System.Text.Json.JsonSerializer.SerializeToNode(
            new TeamGitResult("merged", "Merged team/alpha into main.", true, "4444444"), RpcDispatcher.Json)!.AsObject();
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        var merge = await rig.Service.CallAsync(cc, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.NotNull(merge.RequestId);
        Assert.Contains("Now: team/alpha at 2222222 is 3 commit(s) ahead of main and 1 behind; it lands as a merge commit and is pushed to origin.", merge.Text);

        var push = await rig.Service.CallAsync(cc, "git_push_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines" }, Ct);
        Assert.Contains("Its tip now: 3333333.", push.Text);
        var pushTeam = await rig.Service.CallAsync(cc, "git_push_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "team/alpha" }, Ct);
        Assert.Contains("Its tip now: 2222222.", pushTeam.Text);

        var merged = await rig.Approve(merge.RequestId);
        Assert.Equal(ActionState.Done, merged.State);
        Assert.Equal("ok: Merged team/alpha into main.", merged.Result);

        rig.GitStatus = System.Text.Json.JsonSerializer.SerializeToNode(status with { Merge = "conflict", ConflictFiles = ["a.txt", "b.txt"] }, RpcDispatcher.Json)!.AsObject();
        var conflict = await rig.Service.CallAsync(cc, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.Null(conflict.RequestId);
        Assert.Contains("conflicts in a.txt, b.txt", conflict.Text);

        rig.GitStatus = System.Text.Json.JsonSerializer.SerializeToNode(status with { Origin = null, Merge = "fast-forward" }, RpcDispatcher.Json)!.AsObject();
        var local = await rig.Service.CallAsync(cc, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.Contains("it lands as a fast-forward.", local.Text);
    }

    [Fact]
    public async Task ATeamsNetworkAllowList_IsReadAtRead_AHostIsAddedOnlyAfterApproval_AndTakenOffAtAct()
    {
        var rig = await MakeRigAsync();
        var reader = rig.Client("reader", CompanionLevel.Read);
        var actor = rig.Client("actor", CompanionLevel.Act);
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        Assert.Contains(CompanionTools.NetworkList, Names(CompanionTools.Definitions(CompanionLevel.Read)));
        Assert.DoesNotContain(CompanionTools.NetworkAllow, Names(CompanionTools.Definitions(CompanionLevel.Act)));
        Assert.Contains(CompanionTools.NetworkAllow, Names(CompanionTools.Definitions(CompanionLevel.Destructive)));
        Assert.Contains("needs the person's approval", CompanionTools.Definitions(CompanionLevel.Destructive).OfType<JsonObject>()
            .Single(d => d["name"]!.GetValue<string>() == CompanionTools.NetworkAllow)["description"]!.GetValue<string>());

        Assert.Contains("is empty", (await rig.Service.CallAsync(reader, CompanionTools.NetworkList, new JsonObject { ["team"] = "alpha" }, Ct)).Text);
        Assert.True((await rig.Service.CallAsync(actor, CompanionTools.NetworkAllow, new JsonObject { ["team"] = "alpha", ["host"] = "api.github.com" }, Ct)).IsError);

        // A host the floor refuses is refused before the person is asked.
        var bad = await rig.Service.CallAsync(cc, CompanionTools.NetworkAllow, new JsonObject { ["team"] = "alpha", ["host"] = "*.com" }, Ct);
        Assert.True(bad.IsError);
        Assert.Null(bad.RequestId);

        var r = await rig.Service.CallAsync(cc, CompanionTools.NetworkAllow, new JsonObject { ["team"] = "alpha", ["host"] = "API.GitHub.com", ["reason"] = "the release watcher polls releases" }, Ct);
        Assert.NotNull(r.RequestId);
        Assert.Contains("reach api.github.com", r.Text);
        Assert.Contains("the release watcher polls releases", r.Text);
        Assert.DoesNotContain(rig.Methods, m => m == "policy.addTeamHost");

        var done = await rig.Approve(r.RequestId!);
        Assert.Equal(ActionState.Done, done.State);
        var add = Assert.Single(rig.Ui, u => u.Method == "policy.addTeamHost");
        Assert.Equal("api.github.com", add.P!["host"]!.GetValue<string>());
        Assert.Equal(["api.github.com"], rig.Hosts);

        // Again: already there, nothing to approve.
        var again = await rig.Service.CallAsync(cc, CompanionTools.NetworkAllow, new JsonObject { ["team"] = "alpha", ["host"] = "api.github.com" }, Ct);
        Assert.Null(again.RequestId);
        Assert.StartsWith("nothing to do", again.Text);

        Assert.Contains("- api.github.com", (await rig.Service.CallAsync(reader, CompanionTools.NetworkList, new JsonObject { ["team"] = "alpha" }, Ct)).Text);
        Assert.True((await rig.Service.CallAsync(reader, CompanionTools.NetworkRemove, new JsonObject { ["team"] = "alpha", ["host"] = "api.github.com" }, Ct)).IsError);
        var removed = await rig.Service.CallAsync(actor, CompanionTools.NetworkRemove, new JsonObject { ["team"] = "alpha", ["host"] = "api.github.com" }, Ct);
        Assert.False(removed.IsError, removed.Text);
        Assert.Empty(rig.Hosts);
    }

    [Fact]
    public async Task RestoreIsStagedOnlyAfterApproval()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        var unknown = await rig.Service.CallAsync(cc, "backup_restore", new JsonObject { ["backup"] = "nope.db" }, Ct);
        Assert.True(unknown.IsError);
        Assert.Null(unknown.RequestId);

        var list = await rig.Service.CallAsync(rig.Client("reader", CompanionLevel.Read), "backups_list", [], Ct);
        Assert.Contains("daily-20261110.db", list.Text);

        var r = await rig.Service.CallAsync(cc, "backup_restore", new JsonObject { ["backup"] = "daily-20261110.db" }, Ct);
        Assert.NotNull(r.RequestId);
        Assert.Contains("daily-20261110.db", r.Text);
        Assert.DoesNotContain(rig.Methods, m => m == "ops.restore");

        var done = await rig.Approve(r.RequestId);
        Assert.Equal(ActionState.Done, done.State);
        var call = Assert.Single(rig.Ui, u => u.Method == "ops.restore");
        Assert.True(call.P!["confirm"]!.GetValue<bool>());
        Assert.Equal("daily-20261110.db", call.P["backup"]!.GetValue<string>());
        Assert.Equal(Actor.External, call.Actor!.Via);
        Assert.Equal(Actor.LocalUser, call.Actor.ApprovedBy);
    }

    [Fact]
    public async Task EnvValueNeverInThePlanOrAudit()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var seen = new List<string>();

        var r = await rig.Service.CallAsync(cc, "team_env_set", new JsonObject { ["team"] = "alpha", ["name"] = "KEEP", ["value"] = "s3cret-new" }, Ct);
        seen.Add(r.Text);
        Assert.NotNull(r.RequestId);
        Assert.Contains("KEEP", r.Text);
        seen.Add(rig.Service.ListForWindow().ToJsonString());
        Assert.DoesNotContain(rig.Methods, m => m == "teams.setEnv");

        // Replacing an existing variable needs the Concierge's own second yes: approving shows that list as a new request.
        var first = await rig.Approve(r.RequestId);
        seen.Add(first.ToString());
        Assert.Equal(ActionState.Changed, first.State);
        Assert.Equal($"needs another approval; request {first.NextId} shows exactly what it will do", first.Result);
        Assert.NotNull(first.NextId);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.setEnv");
        var next = rig.Service.Status(cc, first.NextId)!;
        seen.Add(next.Plan);
        Assert.Contains("Replace the value of environment variable KEEP", next.Plan);
        seen.Add(rig.Service.ListForWindow().ToJsonString());

        var done = await rig.Approve(first.NextId);
        seen.Add(done.ToString());
        Assert.Equal(ActionState.Done, done.State);
        var set = Assert.Single(rig.Ui, u => u.Method == "teams.setEnv").P!["entries"]!.AsArray();
        Assert.Contains(set, e => e!["name"]!.GetValue<string>() == "KEEP" && e["value"]!.GetValue<string>() == "s3cret-new");

        seen.Add((await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = r.RequestId }, Ct)).Text);
        seen.Add((await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = first.NextId }, Ct)).Text);
        seen.Add(rig.Service.Status(cc, r.RequestId)!.ToString());
        foreach (var text in seen)
        {
            Assert.DoesNotContain("s3cret", text);
            Assert.DoesNotMatch(AnyToken, text);
            Assert.DoesNotContain("say yes in chat", text);
        }
        foreach (var row in AuditRows(rig)) Assert.DoesNotContain("s3cret", row.ToString());
        Assert.DoesNotContain(EveryStoredText(), s => s.Contains("s3cret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NoAuditRowResultOrListHoldsAClientKeyOrItsHash()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var key = rig.Keys["cc"];
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
        var texts = new List<string>();

        texts.Add((await rig.Service.CallAsync(cc, "team_list", [], Ct)).Text);
        texts.Add((await rig.Service.CallAsync(cc, "board_move", new JsonObject { ["card"] = 1, ["lane"] = "done" }, Ct)).Text);
        var r = await rig.Service.CallAsync(cc, "team_archive", new JsonObject { ["team"] = "alpha" }, Ct);
        texts.Add(r.Text);
        texts.Add((await rig.Approve(r.RequestId!)).ToString());
        texts.Add((await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = r.RequestId }, Ct)).Text);

        var ticket = rig.Service.BeginPairing("second", CompanionLevel.Read);
        texts.Add(rig.Service.ListForWindow().ToJsonString());
        var wait = rig.Service.WaitPairingAsync(ticket.Id, Ct);
        using (Actor.Use(Actor.Window)) rig.Service.DecidePairing(ticket.Id, true, null);
        var outcome = await wait;
        var secondHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(outcome.Key!)));
        texts.Add(rig.Service.ListForWindow().ToJsonString());
        Assert.True(rig.Service.Revoke("second"));
        texts.Add(rig.Service.ListForWindow().ToJsonString());

        foreach (var text in texts.Concat(AuditRows(rig).Select(x => x.ToString())))
        {
            Assert.DoesNotContain(key, text);
            Assert.DoesNotContain(hash, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(outcome.Key!, text);
            Assert.DoesNotContain(secondHash, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ywb_", text);
        }
        // Outside companion_clients.key_hash, the database holds neither.
        Assert.DoesNotContain(EveryStoredText().Where(s => !s.StartsWith("companion_clients:", StringComparison.Ordinal)),
            s => s.Contains(key, StringComparison.Ordinal) || s.Contains(hash, StringComparison.OrdinalIgnoreCase) || s.Contains(secondHash, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RevokeVoidsThatClientsPendingRequests()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var other = rig.Client("other", CompanionLevel.Destructive);
        var mine = await rig.Service.CallAsync(cc, "team_archive", new JsonObject { ["team"] = "alpha" }, Ct);
        var theirs = await rig.Service.CallAsync(other, "team_archive", new JsonObject { ["team"] = "alpha" }, Ct);
        var revoked = new List<string>();
        rig.Service.Revoked += revoked.Add;

        Assert.True(rig.Service.Revoke("cc"));
        Assert.Equal(["cc"], revoked);
        Assert.Equal(ActionState.Denied, rig.Service.Status(cc, mine.RequestId!)!.State);
        Assert.Equal(ActionState.Denied, (await rig.Approve(mine.RequestId!)).State);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.archive");
        Assert.Equal(ActionState.Pending, rig.Service.Status(other, theirs.RequestId!)!.State);
        Assert.Equal(1, rig.Service.PendingCount);

        // A revoked client's next call is refused, even on a connection that is still open.
        var after = await rig.Service.CallAsync(cc, "team_list", [], Ct);
        Assert.True(after.IsError);
        Assert.Contains("revoked", after.Text);
        Assert.False(rig.Service.Revoke("cc"));
    }

    // ---------------------------------------------------------------- pairing

    [Fact]
    public async Task PairingApprovedHandsTheKeyOnce_DeniedHandsNone_LevelCanBeLoweredNotRaised_AtMostThreePending_ExpiresAfterFiveMinutes()
    {
        var rig = await MakeRigAsync();
        Assert.Equal(TimeSpan.FromMinutes(5), CompanionService.PairingLife);

        // Approved, lowered from act to read: the key once, at the lowered level.
        var t1 = rig.Service.BeginPairing("claude-code", CompanionLevel.Act);
        Assert.Matches("^[A-Z0-9]{6}$", t1.Code);
        Assert.Equal(rig.Clock.Now + CompanionService.PairingLife, t1.Expires);
        var pairing = Assert.Single(rig.Service.ListForWindow()["pairings"]!.AsArray())!;
        Assert.Equal("claude-code", pairing["name"]!.GetValue<string>());
        Assert.Equal("act", pairing["level"]!.GetValue<string>());
        Assert.Equal(t1.Code, pairing["code"]!.GetValue<string>());
        var wait1 = rig.Service.WaitPairingAsync(t1.Id, Ct);
        Assert.False(wait1.IsCompleted);
        Assert.Throws<RpcException>(() => rig.Service.DecidePairing(t1.Id, true, null)); // not from the window
        using (Actor.Use(Actor.Window))
        {
            Assert.Equal("bad_params", Assert.Throws<RpcException>(() => rig.Service.DecidePairing(t1.Id, true, CompanionLevel.Destructive)).Code);
            rig.Service.DecidePairing(t1.Id, true, CompanionLevel.Read);
        }
        var o1 = await wait1;
        Assert.True(o1.Approved);
        Assert.StartsWith("ywb_", o1.Key);
        Assert.Equal(CompanionLevel.Read, o1.Level);
        Assert.Equal(CompanionLevel.Read, rig.Clients.Authenticate("claude-code", o1.Key!)!.Level);
        var o1Again = await rig.Service.WaitPairingAsync(t1.Id, Ct);
        Assert.Null(o1Again.Key);
        Assert.False(o1Again.Approved);
        Assert.Empty(rig.Service.ListForWindow()["pairings"]!.AsArray());

        // A paired name cannot pair again; a bad name is refused.
        Assert.Equal("exists", Assert.Throws<RpcException>(() => rig.Service.BeginPairing("claude-code", CompanionLevel.Read)).Code);
        Assert.Equal("bad_params", Assert.Throws<RpcException>(() => rig.Service.BeginPairing("Claude Code", CompanionLevel.Read)).Code);

        // Denied: no key, no client.
        var t2 = rig.Service.BeginPairing("denied-one", CompanionLevel.Read);
        var wait2 = rig.Service.WaitPairingAsync(t2.Id, Ct);
        using (Actor.Use(Actor.Window)) rig.Service.DecidePairing(t2.Id, false, null);
        var o2 = await wait2;
        Assert.False(o2.Approved);
        Assert.Null(o2.Key);
        Assert.DoesNotContain(rig.Clients.List(), c => c.Name == "denied-one");

        // At most six pending; a seventh is busy and says which limit and when a place frees; a pending name cannot be asked for twice.
        Assert.Equal(6, CompanionService.MaxPendingPairings);
        var a = rig.Service.BeginPairing("a", CompanionLevel.Read);
        rig.Service.BeginPairing("b", CompanionLevel.Read);
        Assert.Equal("exists", Assert.Throws<RpcException>(() => rig.Service.BeginPairing("b", CompanionLevel.Read)).Code);
        foreach (var name in new[] { "c", "e", "f", "g" }) rig.Service.BeginPairing(name, CompanionLevel.Read);
        var busy = Assert.Throws<RpcException>(() => rig.Service.BeginPairing("d", CompanionLevel.Read));
        Assert.Equal("busy", busy.Code);
        Assert.Contains("pending-pairings limit", busy.Message);
        Assert.Contains("6 pairings", busy.Message);
        Assert.Contains("within 5 minutes", busy.Message);

        // Five minutes later they have expired: a waiting client hears so, and new pairings can start.
        var waitA = rig.Service.WaitPairingAsync(a.Id, Ct);
        rig.Clock.Now += CompanionService.PairingLife + TimeSpan.FromSeconds(1);
        var oa = await waitA.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(oa.Approved);
        Assert.Null(oa.Key);
        Assert.Contains("expired", oa.Reason);
        using (Actor.Use(Actor.Window))
            Assert.Equal("not_found", Assert.Throws<RpcException>(() => rig.Service.DecidePairing(a.Id, true, null)).Code);
        Assert.DoesNotContain(rig.Clients.List(), c => c.Name == "a");
        Assert.Empty(rig.Service.ListForWindow()["pairings"]!.AsArray());
        rig.Service.BeginPairing("d", CompanionLevel.Read);

        // Revoked, the name can pair again.
        Assert.True(rig.Service.Revoke("claude-code"));
        rig.Service.BeginPairing("claude-code", CompanionLevel.Read);
    }

    [Fact]
    public async Task PendingCountCountsPairingsAndActions_ChangedEventHasNoData()
    {
        var rig = await MakeRigAsync();
        var seen = new ConcurrentQueue<JsonObject>();
        using var sub = rig.Events.Subscribe(m => { seen.Enqueue(m); return Task.CompletedTask; });
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        Assert.Equal(0, rig.Service.PendingCount);
        var ticket = rig.Service.BeginPairing("pairing", CompanionLevel.Read);
        Assert.Equal(1, rig.Service.PendingCount);
        var r = await rig.Service.CallAsync(cc, "team_archive", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.Equal(2, rig.Service.PendingCount);
        using (Actor.Use(Actor.Window)) rig.Service.DecidePairing(ticket.Id, false, null);
        Assert.Equal(1, rig.Service.PendingCount);
        await rig.Approve(r.RequestId!);
        Assert.Equal(0, rig.Service.PendingCount);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (seen.Count < 4 && DateTime.UtcNow < deadline) await Task.Delay(20, Ct);
        Assert.True(seen.Count >= 4, $"only {seen.Count} events");
        foreach (var e in seen)
        {
            Assert.Equal(CompanionService.ChangedEvent, e["event"]!.GetValue<string>());
            Assert.Null(e["data"]);
        }
        Assert.Equal("companion.changed", CompanionService.ChangedEvent);
    }

    // ---------------------------------------------------------------- failures, audit and pinned plans

    [Fact]
    public async Task ExecutorFailuresFinishTheRequest_AndItIsNeverLeftRunning()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        rig.OnRoute = (method, _) => method switch
        {
            "git.merge" => throw new GitException("git exploded"),
            "ops.restore" => throw new IOException("the disk is gone"),
            "teams.delete" => throw new OperationCanceledException(),
            _ => Task.CompletedTask,
        };

        var merge = await rig.Service.CallAsync(cc, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);
        var restore = await rig.Service.CallAsync(cc, "backup_restore", new JsonObject { ["backup"] = "daily-20261110.db" }, Ct);
        var delete = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.Equal(3, rig.Service.PendingCount);

        var m = await rig.Approve(merge.RequestId!);
        Assert.Equal(ActionState.Failed, m.State);
        Assert.Contains("git exploded", m.Result);
        var s = await rig.Approve(restore.RequestId!);
        Assert.Equal(ActionState.Failed, s.State);
        Assert.Contains("the disk is gone", s.Result);
        // A cancellation inside the run (not the window's call) also finishes it: Failed, never left running.
        var d = await rig.Approve(delete.RequestId!);
        Assert.Equal(ActionState.Failed, d.State);
        Assert.Equal("failed: cancelled before it finished", d.Result);
        Assert.Equal(ActionState.Failed, rig.Service.Status(cc, delete.RequestId!)!.State);
        Assert.Equal(0, rig.Service.PendingCount);

        // Decided once: a later Approve runs nothing again.
        Assert.Equal(ActionState.Failed, (await rig.Approve(merge.RequestId!)).State);
        Assert.Equal(ActionState.Failed, (await rig.Approve(delete.RequestId!)).State);
        Assert.Single(rig.Ui, u => u.Method == "git.merge");
        Assert.Single(rig.Ui, u => u.Method == "teams.delete");
        foreach (var tool in new[] { "git_merge_team", "backup_restore", "team_delete" })
            Assert.Contains(AuditRows(rig), x => x.Method == "companion." + tool && x.Client == "cc" && x.Outcome.StartsWith("approved by " + Actor.LocalUser, StringComparison.Ordinal) && x.Outcome.Contains("failed"));
    }

    [Fact]
    public async Task EveryActCallIsAudited_AsTheExternalClient_OnceEach()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Act);

        Assert.False((await rig.Service.CallAsync(cc, "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "Add a README" }, Ct)).IsError);
        Assert.False((await rig.Service.CallAsync(cc, "team_pause", new JsonObject { ["team"] = "alpha" }, Ct)).IsError);
        Assert.True((await rig.Service.CallAsync(cc, "team_resume", new JsonObject { ["team"] = "nobody" }, Ct)).IsError);
        Assert.False((await rig.Service.CallAsync(cc, "board_move", new JsonObject { ["card"] = 38, ["lane"] = "done" }, Ct)).IsError);
        Assert.False((await rig.Service.CallAsync(cc, "team_list", [], Ct)).IsError);
        Assert.True((await rig.Service.CallAsync(cc, "notes_read", [], Ct)).IsError);

        var rows = AuditRows(rig);
        var tell = Assert.Single(rows, x => x.Method == "companion.tell");
        Assert.Equal(Actor.External, tell.Via);
        Assert.Equal(Actor.LocalUser, tell.User);
        Assert.Equal("cc", tell.Client);
        Assert.Equal("ok", tell.Outcome);
        Assert.Contains("team=alpha", tell.Target);
        Assert.DoesNotContain("README", tell.ToString()); // never the instruction itself
        var pause = Assert.Single(rows, x => x.Method == "companion.team_pause");
        Assert.Equal("cc", pause.Client);
        Assert.Equal("ok", pause.Outcome);
        Assert.StartsWith("refused", Assert.Single(rows, x => x.Method == "companion.team_resume").Outcome);
        Assert.StartsWith("refused", Assert.Single(rows, x => x.Method == "companion.notes_read").Outcome);
        // board_move is audited by the Concierge's actions already: one row, not two.
        Assert.Single(rows, x => x.Method.EndsWith(".board_move", StringComparison.Ordinal));
        Assert.DoesNotContain(rows, x => x.Method.EndsWith("team_list", StringComparison.Ordinal)); // reads are not audited
    }

    [Fact]
    public async Task MergePushAndSyncAreBoundToTheShasShown()
    {
        var rig = await MakeRigAsync(git: true);
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var sha1 = Branch("members/ines", merged: false);
        rig.GitStatus["members"] = new JsonArray(new JsonObject { ["branch"] = "members/ines", ["sha"] = sha1, ["aheadOfBase"] = 1, ["inTeamBranch"] = false });
        rig.GitStatus["teamSha"] = "1111111111111111111111111111111111111111";

        var push = await rig.Service.CallAsync(cc, "git_push_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines" }, Ct);
        var sync = await rig.Service.CallAsync(cc, "git_sync_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines" }, Ct);
        var merge = await rig.Service.CallAsync(cc, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.Contains(sha1, push.Text);
        Assert.Contains(sha1, sync.Text);
        Assert.Contains("1111111111111111111111111111111111111111", merge.Text);

        // The branch moves after the plan was shown: the approval of the old plan does not push the new tip.
        Run(Work, "checkout", "-q", "members/ines");
        var sha2 = Commit(Work, "more.txt", "more");
        Run(Work, "checkout", "-q", "main");
        rig.GitStatus["members"]![0]!["sha"] = sha2;
        rig.GitStatus["teamSha"] = "2222222222222222222222222222222222222222";

        var pushed = await rig.Approve(push.RequestId!);
        Assert.Equal(ActionState.Changed, pushed.State);
        Assert.Equal("", Run(Origin, "branch", "--list", "members/ines"));
        Assert.Contains(sha2, rig.Service.Status(cc, pushed.NextId!)!.Plan);
        var synced = await rig.Approve(sync.RequestId!);
        Assert.Equal(ActionState.Changed, synced.State);
        Assert.Equal(sha2, Run(Work, "rev-parse", "members/ines"));
        var merged = await rig.Approve(merge.RequestId!);
        Assert.Equal(ActionState.Changed, merged.State);
        Assert.DoesNotContain(rig.Methods, x => x == "git.merge");
        Assert.Contains("2222222222222222222222222222222222222222", rig.Service.Status(cc, merged.NextId!)!.Plan);

        // The new requests, approved while nothing moved, run.
        var pushedNew = await rig.Approve(pushed.NextId!);
        SandboxGit.SkipIfShCouldNotStart(pushedNew.Result); // the push to the test's local origin needs git's local transport
        Assert.Equal(ActionState.Done, pushedNew.State);
        Assert.Equal(sha2, Run(Origin, "rev-parse", "members/ines"));
        Assert.Equal(ActionState.Done, (await rig.Approve(merged.NextId!)).State);
        Assert.Single(rig.Ui, u => u.Method == "git.merge");
    }

    [Fact]
    public async Task ARevokedClientsRequestsCannotBeApproved_EvenWhenRevokedBehindTheServicesBack()
    {
        var rig = await MakeRigAsync();

        // Revoked in the store while a request waits (a race with the service's Revoke): approving runs nothing.
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var r = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.True(rig.Clients.Revoke("cc"));
        Assert.Equal(ActionState.Denied, (await rig.Approve(r.RequestId!)).State);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");

        // Revoked while its request's plan is being made: no request is stored.
        var c2 = rig.Client("c2", CompanionLevel.Destructive);
        rig.OnRoute = (method, _) => { if (method == "git.status") rig.Clients.Revoke("c2"); return Task.CompletedTask; };
        var racing = await rig.Service.CallAsync(c2, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.True(racing.IsError);
        Assert.Contains("revoked", racing.Text);
        Assert.Null(racing.RequestId);
        Assert.Equal(0, rig.Service.PendingCount);

        // Revoked while its approved run makes a second list: the new request is not stored.
        var c3 = rig.Client("c3", CompanionLevel.Destructive);
        var env = await rig.Service.CallAsync(c3, "team_env_set", new JsonObject { ["team"] = "alpha", ["name"] = "KEEP", ["value"] = "x" }, Ct);
        rig.OnRoute = (method, _) => { if (method == "teams.env") rig.Clients.Revoke("c3"); return Task.CompletedTask; };
        var decided = await rig.Approve(env.RequestId!);
        Assert.NotEqual(ActionState.Done, decided.State);
        Assert.Null(decided.NextId);
        Assert.Equal(0, rig.Service.PendingCount);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.setEnv");
    }

    [Fact]
    public async Task AnApprovedPairingNobodyCollectsExpiresAndFreesTheName_AndAHandedKeyIsForgotten()
    {
        var rig = await MakeRigAsync();

        var handed = rig.Service.BeginPairing("handed", CompanionLevel.Read);
        var wait = rig.Service.WaitPairingAsync(handed.Id, Ct);
        using (Actor.Use(new Actor(Actor.App, "person-at-window"))) rig.Service.DecidePairing(handed.Id, true, null);
        Assert.NotNull((await wait).Key);
        Assert.False(rig.Service.HoldsKey(handed.Id));
        // The decision is audited as whoever decided it at the window.
        var row = Assert.Single(AuditRows(rig), x => x.Method == "companion.pair");
        Assert.Equal(Actor.App, row.Via);
        Assert.Equal("person-at-window", row.User);

        var late = rig.Service.BeginPairing("late", CompanionLevel.Read);
        using (Actor.Use(Actor.Window)) rig.Service.DecidePairing(late.Id, true, null);
        Assert.True(rig.Service.HoldsKey(late.Id));
        rig.Clock.Now += CompanionService.PairingLife + TimeSpan.FromMinutes(2);
        Assert.False(rig.Service.HoldsKey(late.Id));
        var outcome = await rig.Service.WaitPairingAsync(late.Id, Ct);
        Assert.False(outcome.Approved);
        Assert.Null(outcome.Key);
        Assert.NotNull(rig.Clients.List().Single(c => c.Name == "late").RevokedAt);
        rig.Service.BeginPairing("late", CompanionLevel.Read); // the name is free again
    }

    [Fact]
    public async Task PrOpenPlanShowsTheFullTitleAndBody_AndAnOverlongArgumentIsRefused()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var title = "T" + new string('t', 300);
        var body = string.Join('\n', Enumerable.Range(1, 40).Select(i => $"line {i} of what the pull request does"));

        var r = await rig.Service.CallAsync(cc, "git_pr_open", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines", ["title"] = title, ["body"] = body }, Ct);
        Assert.NotNull(r.RequestId);
        Assert.Contains(title, r.Text);
        Assert.Contains(body, r.Text);
        Assert.DoesNotContain("…", r.Text);

        var tooLong = await rig.Service.CallAsync(cc, "git_pr_open", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines", ["title"] = "x", ["body"] = new string('b', 9000) }, Ct);
        Assert.True(tooLong.IsError);
        Assert.Contains("8 KB", tooLong.Text);
        Assert.Null(tooLong.RequestId);
        Assert.Equal(1, rig.Service.PendingCount);
    }

    [Fact]
    public async Task PrOpenPlan_SaysWhenTheRepositoryIsSetToNever_AndIsUnchangedOnAuto()
    {
        var repos = new TeamRepos(Path.Combine(_root, "app"), _db.ConnectionString);
        var rig = await MakeRigAsync(repos: repos);
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var args = () => new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines", ["title"] = "Add x", ["body"] = "Why" };

        var auto = await rig.Service.CallAsync(cc, "git_pr_open", args(), Ct);
        Assert.Contains("Open a pull request for branch members/ines of alpha (main repository) into the base branch, titled \"Add x\".\nIts description, in full:\nWhy", auto.Text);
        Assert.DoesNotContain("Pull requests: never", auto.Text);

        repos.SetPullRequestMode((await rig.Bus.TeamsAsync(Ct)).Single(t => t.Name == "alpha").Id, null, RepoPullRequests.Never);
        var never = await rig.Service.CallAsync(cc, "git_pr_open", args(), Ct);
        Assert.NotNull(never.RequestId); // still asked for: the person may open one by hand
        Assert.Contains("titled \"Add x\". This repository is set to Pull requests: never.\nIts description, in full:\nWhy", never.Text);
    }

    [Fact]
    public void NoDestructiveToolDefinitionMentionsATokenOrConfirm()
    {
        foreach (var def in CompanionTools.Definitions(CompanionLevel.Destructive))
        {
            var name = def!["name"]!.GetValue<string>();
            if (!CompanionTools.Destructive.Contains(name) && name != "backlog_dispatch") continue;
            var text = def.ToJsonString();
            Assert.DoesNotContain("token", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("confirm", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("yes in", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task ASecondApproveDuringARunSaysItIsRunning()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnRoute = async (method, _) =>
        {
            if (method != "git.merge") return;
            started.TrySetResult();
            await release.Task;
        };
        var r = await rig.Service.CallAsync(cc, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);

        var first = rig.Approve(r.RequestId!);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var second = await rig.Decide(r.RequestId!);
        Assert.Equal(ActionState.Running, second.State);
        Assert.Equal(ActionState.Running, rig.Service.Status(cc, r.RequestId!)!.State);
        var shown = Assert.Single(rig.Service.ListForWindow()["actions"]!.AsArray())!;
        Assert.Equal("running", shown["state"]!.GetValue<string>());
        Assert.Equal(0, rig.Service.PendingCount); // nothing waits for the person now

        release.SetResult();
        Assert.Equal(ActionState.Done, (await first).State);
        Assert.Single(rig.Ui, u => u.Method == "git.merge");
        Assert.Empty(rig.Service.ListForWindow()["actions"]!.AsArray());
    }

    // ---------------------------------------------------------------- unpinned tips, masked texts, undone pairings

    [Fact]
    public async Task APushOrSyncWhoseTipCannotBePinnedSaysSo()
    {
        var rig = await MakeRigAsync(); // git.status lists no member branches
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        var push = await rig.Service.CallAsync(cc, "git_push_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "feature/x" }, Ct);
        Assert.Contains("Its tip is not pinned: whatever it holds when you approve is pushed.", push.Text);
        var sync = await rig.Service.CallAsync(cc, "git_sync_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "feature/x" }, Ct);
        Assert.Contains("Its tip is not pinned: whatever it holds when you approve is synced.", sync.Text);

        // A listed branch is pinned, and the plan does not say otherwise.
        rig.GitStatus["members"] = new JsonArray(new JsonObject { ["branch"] = "members/ines", ["sha"] = "3333333333333333333333333333333333333333" });
        var pinned = await rig.Service.CallAsync(cc, "git_push_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines" }, Ct);
        Assert.Contains("Its tip now: 3333333333333333333333333333333333333333.", pinned.Text);
        Assert.DoesNotContain("not pinned", pinned.Text);
    }

    [Fact]
    public async Task ReadResultsKeepTheirText_RequestTextsAreMasked()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        var read = await rig.Service.CallAsync(cc, "documents_read", new JsonObject { ["team"] = "alpha", ["path"] = "notes.md" }, Ct);
        Assert.False(read.IsError, read.Text);
        Assert.Contains("commit 0123456789abcdef shipped", read.Text);

        var r = await rig.Service.CallAsync(cc, "git_pr_open", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines", ["title"] = "Fix 0123456789abcdef" }, Ct);
        Assert.NotNull(r.RequestId);
        Assert.DoesNotMatch(AnyToken, r.Text);
        Assert.Contains("[withheld]", r.Text);
        Assert.DoesNotMatch(AnyToken, rig.Service.ListForWindow().ToJsonString());
        Assert.DoesNotMatch(AnyToken, rig.Service.Status(cc, r.RequestId)!.ToString());
    }

    [Fact]
    public async Task AnUncollectedPairingIsUndone_ByItsOwnClientOnly_AuditedAndAnnounced()
    {
        var rig = await MakeRigAsync();
        var revoked = new ConcurrentQueue<string>();
        rig.Service.Revoked += revoked.Enqueue;

        // A: approved, never collected. The person revokes "x"; B pairs "x" again and collects its key.
        var a = rig.Service.BeginPairing("x", CompanionLevel.Read);
        using (Actor.Use(Actor.Window)) rig.Service.DecidePairing(a.Id, true, null);
        Assert.True(rig.Service.Revoke("x"));
        var b = rig.Service.BeginPairing("x", CompanionLevel.Read);
        var waitB = rig.Service.WaitPairingAsync(b.Id, Ct);
        using (Actor.Use(Actor.Window)) rig.Service.DecidePairing(b.Id, true, null);
        var keyB = (await waitB).Key!;
        while (revoked.TryDequeue(out _)) { }

        // A's pairing is undone later: B's client is not touched.
        rig.Clock.Now += CompanionService.PairingLife + TimeSpan.FromMinutes(2);
        Assert.False(rig.Service.HoldsKey(a.Id));
        Assert.NotNull(rig.Clients.Authenticate("x", keyB));
        await Task.Delay(300, Ct);
        Assert.Empty(revoked);

        // Plain case: the uncollected client is revoked, audited and announced.
        var c = rig.Service.BeginPairing("lonely", CompanionLevel.Read);
        using (Actor.Use(Actor.Window)) rig.Service.DecidePairing(c.Id, true, null);
        rig.Clock.Now += CompanionService.PairingLife + TimeSpan.FromMinutes(2);
        Assert.False(rig.Service.HoldsKey(c.Id));
        Assert.NotNull(rig.Clients.List().Single(x => x.Name == "lonely").RevokedAt);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (revoked.IsEmpty && DateTime.UtcNow < deadline) await Task.Delay(20, Ct);
        Assert.Equal(["lonely"], revoked.ToArray());
        var row = Assert.Single(AuditRows(rig), x => x.Method == "companion.revoke" && x.Target == "name=lonely");
        Assert.Contains("not collected", row.Outcome);
    }

    // ---------------------------------------------------------------- runs after approval, re-paired names, late approvals

    [Fact]
    public async Task AnApprovalAnswersRunningAtOnce_TheRunFinishesByItselfAndIsAnnounced()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnRoute = async (method, _) =>
        {
            if (method != "git.merge") return;
            started.TrySetResult();
            await release.Task;
        };
        var r = await rig.Service.CallAsync(cc, "git_merge_team", new JsonObject { ["team"] = "alpha" }, Ct);
        var id = r.RequestId!;
        var events = new ConcurrentQueue<string>();
        using var subscription = rig.Events.Subscribe(e => { events.Enqueue(e["event"]!.GetValue<string>()); return Task.CompletedTask; });
        try
        {
            // Answered while the run is still blocked inside git.merge.
            var answered = await rig.Decide(id).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(ActionState.Running, answered.State);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.Equal(ActionState.Running, rig.Service.Status(cc, id)!.State);
            Assert.Equal(ActionState.Running, (await rig.Decide(id)).State); // already running: nothing more runs
            Assert.Equal("running", Assert.Single(rig.Service.ListForWindow()["actions"]!.AsArray())!["state"]!.GetValue<string>());
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (events.IsEmpty && DateTime.UtcNow < deadline) await Task.Delay(20, Ct);
            events.Clear();
        }
        finally { release.TrySetResult(); }

        var done = await rig.Service.WaitAsync(cc, id, TimeSpan.FromSeconds(10), Ct);
        Assert.Equal(ActionState.Done, done!.State);
        await rig.Service.RunOf(id)!.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!events.Contains(CompanionService.ChangedEvent) && DateTime.UtcNow < until) await Task.Delay(20, Ct);
        Assert.Contains(CompanionService.ChangedEvent, events);
        Assert.Single(rig.Ui, u => u.Method == "git.merge");
        Assert.Contains(AuditRows(rig), x => x.Method == "companion.git_merge_team" && x.Outcome.StartsWith("approved by", StringComparison.Ordinal) && x.Outcome.EndsWith("done", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DisposingTheServiceCancelsARunningApproval_ItEndsFailed()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.OnRoute = async (method, _) =>
        {
            if (method != "ops.restore") return;
            started.TrySetResult();
            await stopping.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };
        var r = await rig.Service.CallAsync(cc, "backup_restore", new JsonObject { ["backup"] = "daily-20261110.db" }, Ct);
        Assert.Equal(ActionState.Running, (await rig.Decide(r.RequestId!)).State);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        // The run's token is the service's own: disposing cancels it, and the run ends Failed (never left running).
        var routeToken = rig.LastRouteToken;
        Assert.False(routeToken.IsCancellationRequested);
        routeToken.Register(() => stopping.TrySetException(new OperationCanceledException(routeToken)));
        await rig.Service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.True(routeToken.IsCancellationRequested);
        var s = rig.Service.Status(cc, r.RequestId!)!;
        Assert.Equal(ActionState.Failed, s.State);
        Assert.Equal("failed: cancelled while running (it may have partly run; check before asking again)", s.Result);
        Assert.Contains(AuditRows(rig), x => x.Method == "companion.backup_restore" && x.Outcome.Contains("failed: cancelled while running"));
    }

    [Fact]
    public async Task ARePairedNameIsAnotherClient_ItReadsNoOldResultAndInheritsNothing()
    {
        var rig = await MakeRigAsync();
        var a = rig.Client("cc", CompanionLevel.Destructive);
        var done = await rig.Service.CallAsync(a, "backup_restore", new JsonObject { ["backup"] = "daily-20261110.db" }, Ct);
        Assert.Equal(ActionState.Done, (await rig.Approve(done.RequestId!)).State);
        var waiting = await rig.Service.CallAsync(a, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        for (var i = 0; i < CompanionService.MaxPendingPerClient - 1; i++)
            Assert.NotNull((await rig.Service.CallAsync(a, "backup_restore", new JsonObject { ["backup"] = "daily-20261110.db" }, Ct)).RequestId);

        // Revoked behind the service's back (its requests still pending) and paired again under the same name.
        Assert.True(rig.Clients.Revoke("cc"));
        var b = rig.Client("cc", CompanionLevel.Destructive);
        Assert.NotEqual(a.Id, b.Id); // a re-pairing is never the same row id

        foreach (var id in new[] { done.RequestId!, waiting.RequestId! })
        {
            Assert.Null(rig.Service.Status(b, id));
            Assert.Null(await rig.Service.WaitAsync(b, id, TimeSpan.Zero, Ct));
            Assert.True((await rig.Service.CallAsync(b, "request_status", new JsonObject { ["id"] = id }, Ct)).IsError);
        }
        // The old client's waiting requests do not count against the new one's cap...
        var fresh = await rig.Service.CallAsync(b, "backup_restore", new JsonObject { ["backup"] = "daily-20261110.db" }, Ct);
        Assert.NotNull(fresh.RequestId);
        // ...and approving the old client's request runs nothing: it belonged to a revoked client.
        Assert.Equal(ActionState.Denied, (await rig.Approve(waiting.RequestId!)).State);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");

        // Revoking the new client voids its own requests.
        Assert.True(rig.Service.Revoke("cc"));
        Assert.Equal(ActionState.Denied, rig.Service.Status(b, fresh.RequestId!)!.State);
    }

    [Fact]
    public async Task AFollowUpRequestIsNotAttachedWhenTheNameWasPairedAgainDuringTheRun()
    {
        var rig = await MakeRigAsync();
        var a = rig.Client("c4", CompanionLevel.Destructive);
        var env = await rig.Service.CallAsync(a, "team_env_set", new JsonObject { ["team"] = "alpha", ["name"] = "KEEP", ["value"] = "x" }, Ct);
        CompanionClient? b = null;
        rig.OnRoute = (method, _) =>
        {
            if (method == "teams.env" && b is null) { rig.Clients.Revoke("c4"); b = rig.Client("c4", CompanionLevel.Destructive); }
            return Task.CompletedTask;
        };
        var decided = await rig.Approve(env.RequestId!);
        Assert.NotNull(b);
        Assert.Equal(ActionState.Denied, decided.State);
        Assert.Null(decided.NextId);
        Assert.Equal(0, rig.Service.PendingCount);
        Assert.Empty(rig.Service.ListForWindow()["actions"]!.AsArray());
    }

    [Fact]
    public async Task TheAuditNamesOnlyAWellFormedTool()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        foreach (var tool in new[] { "Bad Tool\nforged=1", "team.delete", new string('a', 65), "" })
            Assert.True((await rig.Service.CallAsync(cc, tool, [], Ct)).IsError);
        Assert.True((await rig.Service.CallAsync(cc, "no_such_tool", [], Ct)).IsError);
        var methods = AuditRows(rig).Select(x => x.Method).ToList();
        Assert.Equal(4, methods.Count(m => m == "companion.(unknown)"));
        Assert.Single(methods, m => m == "companion.no_such_tool");
        Assert.DoesNotContain(AuditRows(rig), x => x.Outcome.Contains("forged") || x.Outcome.Contains("team.delete") || x.Outcome.Contains("aaaa"));
        Assert.All(methods, m => Assert.Matches(@"^companion\.([a-z_]{1,64}|\(unknown\))\z", m));
    }

    [Fact]
    public async Task ConcurrentCallsNeverPassTheCapOfPendingRequests()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        rig.OnRoute = async (method, _) =>
        {
            if (method != "git.status") return;
            Interlocked.Increment(ref entered);
            await gate.Task;
        };
        // Each on its own target (a request of the same tool and target would replace the older one instead).
        var calls = Enumerable.Range(0, 30)
            .Select(i => Task.Run(() => rig.Service.CallAsync(cc, "git_push_branch", new JsonObject { ["team"] = "alpha", ["branch"] = $"members/m{i}" }, Ct))).ToList();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Volatile.Read(ref entered) < 30 && DateTime.UtcNow < deadline) await Task.Delay(10, Ct);
        Assert.Equal(30, Volatile.Read(ref entered)); // every call passed the first check while none was stored
        gate.SetResult();
        var results = await Task.WhenAll(calls);
        Assert.Equal(CompanionService.MaxPendingPerClient, results.Count(x => x.RequestId is not null));
        Assert.Equal(10, results.Count(x => x.IsError && x.Text.Contains("the limit of 20 waiting requests per client is reached") && x.Text.Contains("a place frees when one is decided or expires")));
        Assert.Equal(CompanionService.MaxPendingPerClient, rig.Service.PendingCount);
    }

    [Fact]
    public async Task ALateApprovalRunsWhenNothingChanged_TheTokenIsIssuedAtApproval()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);

        // Approved after 10 minutes (past a token's life) and after 2 days: the list is worked out again, it is the same, it runs.
        var archive = await rig.Service.CallAsync(cc, "team_archive", new JsonObject { ["team"] = "alpha" }, Ct);
        rig.Clock.Now += TimeSpan.FromMinutes(10);
        Assert.True(TimeSpan.FromMinutes(10) >= ConfirmationBook.Life);
        Assert.Equal(ActionState.Pending, rig.Service.Status(cc, archive.RequestId!)!.State);
        var ran = await rig.Approve(archive.RequestId!);
        Assert.Equal(ActionState.Done, ran.State);
        Assert.Null(ran.NextId);
        Assert.Single(rig.Ui, u => u.Method == "teams.archive");

        var delete = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        rig.Clock.Now += TimeSpan.FromDays(2);
        Assert.Equal(1, rig.Service.PendingCount);
        var made = 0;
        rig.OnActions = () => Interlocked.Increment(ref made);
        var deleted = await rig.Approve(delete.RequestId!);
        rig.OnActions = null;
        Assert.Equal(2, made); // the approval worked the list out again (its token issued then), then redeemed it in a later turn
        Assert.Equal(ActionState.Done, deleted.State);
        Assert.Null(deleted.NextId);
        Assert.Equal("alpha", Assert.Single(rig.Ui, u => u.Method == "teams.delete").P!["confirm"]!.GetValue<string>());
    }

    [Fact]
    public async Task ALateApprovalAfterTheTeamMovedNeverRunsTheOldPlan_WithoutGit()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        foreach (var wait in new[] { TimeSpan.FromMinutes(10), TimeSpan.FromDays(2) })
        {
            var before = (await rig.Bus.TeamsAsync(Ct)).Single(t => t.Name == "alpha");
            var r = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
            rig.Clock.Now += wait;
            // While it waited, alpha was deleted and a new team of that name made: the plan was for the old team.
            await rig.Bus.DeleteTeamAsync("alpha", Ct);
            await rig.Bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
            Assert.NotEqual(before.Id, (await rig.Bus.TeamsAsync(Ct)).Single(t => t.Name == "alpha").Id);

            var changed = await rig.Approve(r.RequestId!);
            Assert.Equal(ActionState.Changed, changed.State);
            Assert.Equal($"the list changed before approval; request {changed.NextId} shows the new list", changed.Result);
            Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");
            Assert.Equal(ActionState.Pending, rig.Service.Status(cc, changed.NextId!)!.State);
            Assert.NotEqual(rig.Service.ListKeyOf(r.RequestId!), rig.Service.ListKeyOf(changed.NextId!));
            // Denied, so the next round starts clean.
            Assert.Equal(ActionState.Denied, (await rig.Approve(changed.NextId!, approve: false)).State);
        }
    }

    [Fact]
    public async Task ALateApprovalOfAListThatMovedNeverRunsTheOldList_ItBecomesANewRequest()
    {
        var rig = await MakeRigAsync(git: true);
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var n = 0;
        foreach (var wait in new[] { TimeSpan.FromMinutes(10), TimeSpan.FromDays(2) })
        {
            n++;
            Branch($"members/a{n}", merged: true);
            var r = await rig.Service.CallAsync(cc, "git_branches_delete", new JsonObject { ["team"] = "alpha" }, Ct);
            Assert.Contains($"members/a{n}", r.Text);
            rig.Clock.Now += wait;
            Branch($"members/b{n}", merged: true); // the state moved while the request waited

            var changed = await rig.Approve(r.RequestId!);
            Assert.Equal(ActionState.Changed, changed.State);
            Assert.Equal($"the list changed before approval; request {changed.NextId} shows the new list", changed.Result);
            Assert.True(Has($"members/a{n}") && Has($"members/b{n}")); // the old list never ran
            var next = rig.Service.Status(cc, changed.NextId!)!;
            Assert.Equal(ActionState.Pending, next.State);
            Assert.Contains($"members/b{n}", next.Plan);

            // The new request, approved later while nothing moves, runs.
            rig.Clock.Now += wait;
            Assert.Equal(ActionState.Done, (await rig.Approve(changed.NextId!)).State);
            Assert.False(Has($"members/a{n}") || Has($"members/b{n}"));
        }

        // A SHA-bound plan approved 2 days later after its branch moved: a new request, nothing pushed.
        var sha1 = Branch("members/ines", merged: false);
        rig.GitStatus["members"] = new JsonArray(new JsonObject { ["branch"] = "members/ines", ["sha"] = sha1, ["aheadOfBase"] = 1, ["inTeamBranch"] = false });
        var push = await rig.Service.CallAsync(cc, "git_push_branch", new JsonObject { ["team"] = "alpha", ["branch"] = "members/ines" }, Ct);
        rig.Clock.Now += TimeSpan.FromDays(2);
        rig.GitStatus["members"]![0]!["sha"] = "3333333333333333333333333333333333333333";
        var pushed = await rig.Approve(push.RequestId!);
        Assert.Equal(ActionState.Changed, pushed.State);
        Assert.Equal("", Run(Origin, "branch", "--list", "members/ines"));
    }

    [Fact]
    public async Task ANewerRequestOfTheSameToolAndTargetReplacesTheOlder()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var other = rig.Client("other", CompanionLevel.Destructive);
        await rig.Bus.CreateTeamAsync("beta", "Manager", "claude", null, Ct);

        var first = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        var archive = await rig.Service.CallAsync(cc, "team_archive", new JsonObject { ["team"] = "alpha" }, Ct); // another tool
        var beta = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "beta" }, Ct); // another target
        var theirs = await rig.Service.CallAsync(other, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct); // another client
        Assert.Equal(4, rig.Service.PendingCount);

        var second = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "ALPHA" }, Ct);
        Assert.NotNull(second.RequestId);
        var old = rig.Service.Status(cc, first.RequestId!)!;
        Assert.Equal(ActionState.Changed, old.State);
        Assert.Equal($"replaced by {second.RequestId}", old.Result);
        Assert.Equal(second.RequestId, old.NextId);
        Assert.Contains($"the new request is {second.RequestId}", (await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = first.RequestId }, Ct)).Text);
        Assert.Equal(4, rig.Service.PendingCount);
        foreach (var kept in new[] { archive, beta })
            Assert.Equal(ActionState.Pending, rig.Service.Status(cc, kept.RequestId!)!.State);
        Assert.Equal(ActionState.Pending, rig.Service.Status(other, theirs.RequestId!)!.State);
        Assert.Contains(AuditRows(rig), x => x.Method == "companion.team_delete" && x.Outcome == $"replaced (request {first.RequestId}) by request {second.RequestId}");

        // The replaced one cannot be approved into a run; the window's list shows only the newer one.
        Assert.Equal(ActionState.Changed, (await rig.Approve(first.RequestId!)).State);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");
        Assert.DoesNotContain(rig.Service.ListForWindow()["actions"]!.AsArray(), a => a!["id"]!.GetValue<string>() == first.RequestId);

        // At the cap, a call that replaces one of its own is still taken (the cap counts what stays waiting).
        for (var i = 0; i < CompanionService.MaxPendingPerClient - 3; i++)
            Assert.NotNull((await rig.Service.CallAsync(cc, "team_create", new JsonObject { ["name"] = $"g{i}" }, Ct)).RequestId);
        var full = await rig.Service.CallAsync(cc, "team_create", new JsonObject { ["name"] = "gamma" }, Ct);
        Assert.True(full.IsError);
        Assert.Contains("request_cancel", full.Text);
        var third = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.False(third.IsError, third.Text);
        Assert.Equal(second.RequestId, rig.Service.Status(cc, second.RequestId!)!.Id);
        Assert.Equal(third.RequestId, rig.Service.Status(cc, second.RequestId!)!.NextId);
    }

    [Fact]
    public async Task TheClientCancelsItsOwnPendingRequest_NothingRuns()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var other = rig.Client("other", CompanionLevel.Destructive);
        var r = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);

        // Another client cannot cancel it.
        var refused = await rig.Service.CallAsync(other, "request_cancel", new JsonObject { ["id"] = r.RequestId }, Ct);
        Assert.True(refused.IsError);
        Assert.Equal(ActionState.Pending, rig.Service.Status(cc, r.RequestId!)!.State);

        var cancelled = await rig.Service.CallAsync(cc, "request_cancel", new JsonObject { ["id"] = r.RequestId }, Ct);
        Assert.False(cancelled.IsError, cancelled.Text);
        Assert.Contains("denied", cancelled.Text);
        Assert.Contains("cancelled by the client", cancelled.Text);
        Assert.Equal(0, rig.Service.PendingCount);
        Assert.Equal(ActionState.Denied, (await rig.Approve(r.RequestId!)).State);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");
        Assert.Contains(AuditRows(rig), x => x.Method == "companion.team_delete" && x.Client == "cc" && x.Outcome == $"cancelled by the client (request {r.RequestId})");

        // A request already decided is left as it is.
        var done = await rig.Service.CallAsync(cc, "team_archive", new JsonObject { ["team"] = "alpha" }, Ct);
        Assert.Equal(ActionState.Done, (await rig.Approve(done.RequestId!)).State);
        Assert.Contains("done", (await rig.Service.CallAsync(cc, "request_cancel", new JsonObject { ["id"] = done.RequestId }, Ct)).Text);
        Assert.Equal(ActionState.Done, rig.Service.Status(cc, done.RequestId!)!.State);
        // request_cancel is offered at every level (it only withdraws the client's own request).
        Assert.Contains("request_cancel", Names(CompanionTools.Definitions(CompanionLevel.Read)));
    }

    [Fact]
    public async Task CompanionListShowsWhenEachRequestWasAsked_AndAnUnknownIdSaysTheAppRestarted()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var asked = rig.Clock.Now;
        var first = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        rig.Clock.Now += TimeSpan.FromHours(3);
        var later = rig.Clock.Now;
        var second = await rig.Service.CallAsync(cc, "team_archive", new JsonObject { ["team"] = "alpha" }, Ct);
        rig.Clock.Now += TimeSpan.FromDays(1);

        JsonObject listed;
        using (Actor.Use(Actor.Window)) listed = (JsonObject)(await new CompanionRpc(rig.Service, () => []).DispatchAsync("companion.list", null, Ct))!;
        var actions = listed["actions"]!.AsArray();
        Assert.Equal(new[] { first.RequestId, second.RequestId }, actions.Select(a => a!["id"]!.GetValue<string>()));
        string Iso(DateTimeOffset t) => t.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(Iso(asked), actions[0]!["asked"]!.GetValue<string>());
        Assert.Equal(Iso(asked + CompanionService.ActionCap), actions[0]!["expires"]!.GetValue<string>());
        Assert.Equal(Iso(later), actions[1]!["asked"]!.GetValue<string>());
        Assert.All(actions, a => Assert.Equal("pending", a!["state"]!.GetValue<string>()));
        Assert.DoesNotMatch(@"\b[0-9a-f]{16}\b", listed.ToJsonString()); // no key and no hash of one
        Assert.Equal(2, rig.Service.PendingCount); // a day old: still waiting on the person

        // Requests are in memory: after a restart the client is told so.
        var gone = await rig.Service.CallAsync(cc, "request_status", new JsonObject { ["id"] = "r0123456789ab" }, Ct);
        Assert.True(gone.IsError);
        Assert.Contains("ended: the app restarted", gone.Text);
        Assert.Equal(CompanionService.RestartedResult, "ended: the app restarted");
    }

    [Fact]
    public void NoToolDescriptionGivesExpiryAsTheNormalOutcome()
    {
        foreach (var level in new[] { CompanionLevel.Read, CompanionLevel.Destructive })
            foreach (var def in CompanionTools.Definitions(level))
            {
                var description = def!["description"]!.GetValue<string>();
                Assert.DoesNotContain("nobody approved it in time", description);
            }
        var status = CompanionTools.Definitions(CompanionLevel.Read).Single(d => d!["name"]!.GetValue<string>() == "request_status")!["description"]!.GetValue<string>();
        Assert.Contains("pending until the person approves or denies it", status);
        Assert.Contains("7 days", status);
        Assert.Contains("the app restarts", status);
    }

    [Fact]
    public void TellAndAnswerOfferNoImagesOrFollowUp()
    {
        foreach (var level in new[] { CompanionLevel.Act, CompanionLevel.Destructive })
            foreach (var def in CompanionTools.Definitions(level).Where(d => d!["name"]!.GetValue<string>() is "tell" or "answer"))
            {
                var properties = def!["inputSchema"]!["properties"]!.AsObject();
                Assert.False(properties.ContainsKey("images"), def["name"] + " offers images");
                Assert.False(properties.ContainsKey("follow_up"), def["name"] + " offers follow_up");
                Assert.True(properties.ContainsKey("team"));
            }
        Assert.Equal(2, CompanionTools.Definitions(CompanionLevel.Act).Count(d => d!["name"]!.GetValue<string>() is "tell" or "answer"));
    }

    [Fact]
    public async Task ADatabaseErrorAfterTheRunStillFinishesTheRequest_AndDisposeDoesNotFault()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var env = await rig.Service.CallAsync(cc, "team_env_set", new JsonObject { ["team"] = "alpha", ["name"] = "KEEP", ["value"] = "x" }, Ct);
        Assert.NotNull(env.RequestId);
        // During the run the client store breaks: checking whether the client is still paired (to attach the follow-up) throws.
        rig.OnRoute = (method, _) =>
        {
            if (method != "teams.env") return Task.CompletedTask;
            using var c = new SqliteConnection(_db.ConnectionString);
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE companion_clients;";
            cmd.ExecuteNonQuery();
            return Task.CompletedTask;
        };
        var decided = await rig.Approve(env.RequestId!);
        Assert.Equal(ActionState.Denied, decided.State);
        Assert.StartsWith("voided:", decided.Result);
        Assert.Null(decided.NextId);
        Assert.Equal(ActionState.Denied, rig.Service.Status(cc, env.RequestId!)!.State);
        Assert.Equal(0, rig.Service.PendingCount); // nothing left waiting or running (the client list itself is broken here)
        await rig.Service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task TheWindowsActionStatusReadsARequestAndDecidesNothing()
    {
        var rig = await MakeRigAsync();
        var cc = rig.Client("cc", CompanionLevel.Destructive);
        var r = await rig.Service.CallAsync(cc, "team_delete", new JsonObject { ["team"] = "alpha" }, Ct);
        ActionStatus? s;
        using (Actor.Use(Actor.Window)) s = rig.Service.StatusForWindow(r.RequestId!);
        Assert.Equal(ActionState.Pending, s!.State);
        Assert.Equal(ActionState.Pending, rig.Service.Status(cc, r.RequestId!)!.State);
        Assert.Equal(1, rig.Service.PendingCount);
        Assert.DoesNotContain(rig.Methods, m => m == "teams.delete");
        using (Actor.Use(Actor.Window)) Assert.Null(rig.Service.StatusForWindow("nope"));
        foreach (var who in new Actor?[] { null, Actor.ExternalClient("cc"), Actor.CloudViewer("v@example.test"), new(Actor.Concierge, Actor.LocalUser) })
            Assert.Equal("forbidden", Assert.Throws<RpcException>(() => { using (who is null ? null : Actor.Use(who)) rig.Service.StatusForWindow(r.RequestId!); }).Code);
    }
}
