using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Goals;
using Yawble.Core.Scripts;
using Yawble.Core.Tasks;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Scripts;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// No tool of the Concierge or the companion answers a person with a raw UTC time. The tools whose answers carry a time run
/// with seeded data under New York time and their text is scanned; every tool of both lists is either one of those or on a
/// list of exceptions with its reason, so a new tool fails here until it is one or the other.
/// </summary>
public class ToolTimeGuardTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>An ISO time, a clock time with Z or +00:00, or a clock or date followed by "UTC".</summary>
    private static readonly Regex RawUtc = new(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}|\d{2}:\d{2}(:\d{2})?(\.\d+)?(Z|\+00:00)\b|\d{2}:\d{2}(:\d{2})? UTC\b|\d{4}-\d{2}-\d{2} UTC\b", RegexOptions.CultureInvariant);

    /// <summary>The tools run below with seeded data.</summary>
    private static readonly string[] Exercised =
        ["backlog_list", "backlog_item", "board_card", ConciergeReadTools.NeedsYou, "backup_now", ConciergeReadTools.BranchBackups, "scripts_list", "script_runs", "team_deliverables", "system_status"];

    /// <summary>Tools not run here, each with why its answer holds no UTC time.</summary>
    private static readonly Dictionary<string, string> Exceptions = BuildExceptions();

    private static Dictionary<string, string> BuildExceptions()
    {
        var map = new Dictionary<string, string>();
        void Because(string reason, params string[] names) { foreach (var n in names) map[n] = reason; }
        Because("its answer is JSON a caller parses (startedAt, since stay UTC); restart_check also says in words whether a restart is safe, with no time",
            ConciergeReadTools.RestartCheck);
        Because("its answer is the run records as JSON a caller parses and filters by UTC (since, startedAt, endedAt); the instants stay UTC on purpose",
            HostTaskRpc.TestRunsTool, ConciergeHostTasks.PassedRunsTool);
        Because("its answer words every time through ConciergeTime.Text, checked in ConciergeTimeTests and the stall and host run screens tests",
            "team_status", "team_activity", "watch_list", ConciergeHostTasks.ListTool, ConciergeHostTasks.StatusTool, "team_current");
        Because("its answer is a sentence saying what was done or refused, a number or a name; it holds no time",
            "tell", "answer", ConciergeTools.CloseObsoleteTool, "team_create", "watch", "unwatch", "deliverable_nudge", "deliverable_close", "deliverable_extend", "team_pause", "team_resume",
            "backlog_add", "team_repo_add", "team_repo_remove", "team_repos", "team_list", ConciergeHostTasks.RunTool, ConciergeHostTasks.RequestTool, ConciergeReleaseSetup.Tool);
        Because("its answer is the person's own text or a file's text, read back as written (never rewritten); it adds no time",
            "notes_read", "notes_write", ConciergeTools.LessonsWriteTool, ConciergeTools.TeamLessonsTool, "documents_list", "documents_read", "skills_list", "skills_get");
        Because("its answer names branches, commits, files, versions or settings; git and the code tools print no times",
            "team_git", "git_tidy_plan", "git_merge_preview");
        Because("a code tool: it reads a committed file, a folder or a search; it prints no time", ConciergeCodeTools.Names.ToArray());
        Because("its answer is health, connection or usage counts and names; it holds no time", "integrations_status", "usage", "doctor");
        Because("an action: its answer says what was done (or the plan and a token); it holds no time",
            ConciergeActions.ToolNames.ToArray());
        Because("a goal tool: its answer names goals and deliverables; it holds no time", GoalTools.Names.ToArray());
        Because("a script tool whose answer is files, settings or a plan; a run's times (scripts_list, script_runs) are run below",
            ScriptChatTools.Names.Where(n => n is not ("scripts_list" or "script_runs")).ToArray());
        Because("the companion's own tool: a request, backup or network list or answer; it holds no time",
            CompanionTools.Own.ToArray());
        Because("a read that lists boards and branches by name; it holds no time", "board_list");
        return map;
    }

    private static IEnumerable<string> AllTools() =>
        ConciergeTools.ToolNames.Concat(ConciergeActions.ToolNames).Concat(CompanionTools.Read).Concat(CompanionTools.Act).Concat(CompanionTools.Destructive).Distinct();

    [Fact]
    public void EveryToolOfBothLists_IsExercisedOrOnTheExceptionList()
    {
        var unclassified = AllTools().Where(n => !Exercised.Contains(n) && !Exceptions.ContainsKey(n)).ToList();
        Assert.True(unclassified.Count == 0,
            "A tool that is neither run in ToolTimeGuardTests (seed data with a time, check the text) nor on its exception list with a reason: " + string.Join(", ", unclassified));
        var gone = Exceptions.Keys.Where(n => !AllTools().Contains(n)).ToList();
        Assert.True(gone.Count == 0, "Exception entries for tools that no longer exist: " + string.Join(", ", gone));
        Assert.DoesNotContain(Exercised, Exceptions.ContainsKey);
    }

    // ------------------------------------------------------------------ the tools run

    private readonly TempDb _db = new();
    private BusEngine _bus = null!;
    private BoardStore _store = null!;
    private BoardService _board = null!;
    private TimeZoneInfo _ny = null!;
    private IDisposable _zone = null!;

    private sealed class Tick : TimeProvider
    {
        public DateTimeOffset At = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => At;
    }

    public async ValueTask InitializeAsync()
    {
        _ny = TimeZoneInfo.GetSystemTimeZones().First(z => z.Id is "America/New_York" or "Eastern Standard Time");
        _zone = ConciergeTime.Use(_ny);
        _bus = new BusEngine(_db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await _bus.StartAsync(Ct);
        await _bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
        _store = new BoardStore(_db.ConnectionString, new Tick { At = new DateTimeOffset(2026, 12, 24, 22, 14, 0, TimeSpan.Zero) });
        _board = new BoardService(_store, _bus);
    }

    public async ValueTask DisposeAsync()
    {
        _zone.Dispose();
        await _bus.DisposeAsync();
        _db.Dispose();
    }

    private ConciergeReadTools Tools() => new(_bus, (method, p, ct) =>
        BoardService.Handles(method) ? _board.DispatchAsync(method, p, ct) : method switch
        {
            "app.overview" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["alerts"] = new JsonArray(new JsonObject { ["kind"] = "stalled", ["id"] = "12", ["title"] = "Stalled", ["at"] = "2026-12-24T22:14:00.0000000Z", ["fingerprint"] = "stalled:12:v1" }),
            }),
            "alerts.dismissed" => Task.FromResult<JsonNode?>(new JsonArray()),
            "ops.backupNow" => Task.FromResult<JsonNode?>(new JsonObject { ["name"] = "made.db", ["size"] = 10, ["time"] = "2026-12-25T00:30:00.0000000Z" }),
            "git.branchBackups" => Task.FromResult<JsonNode?>(new JsonObject
            {
                ["backups"] = new JsonArray(new JsonObject
                {
                    ["id"] = "b1", ["repo"] = "main", ["branch"] = "work", ["member"] = "Ada", ["at"] = "2026-12-24T22:14:00.0000000Z", ["path"] = "p", ["sizeBytes"] = 5, ["state"] = "kept",
                }),
            }),
            _ => throw new Ipc.RpcException("unknown_method", method),
        }, _db.ConnectionString, remote: false);

    private static void Clean(string tool, string text)
    {
        Assert.True(text.Length > 0, tool);
        Assert.False(RawUtc.IsMatch(text), $"{tool} shows a raw UTC time:\n{text}");
    }

    [Fact]
    public async Task TheBacklogBoardAndAskTools_ShowNoRawUtcTime_UnderNewYorkTime()
    {
        var tools = Tools();
        var item = _store.AddItem("Fix it", "spec", "alpha", BacklogTypes.Fix);
        _store.AddDispatch(item.Id, "alpha", 100, "person");
        _store.SaveItem(_store.Item(item.Id)! with { State = "ready", DispatchedTeam = "alpha", DispatchedDeliverable = 100, DispatchedAt = "2026-12-24T22:14:00.0000000Z" });
        var card = _store.AddCard("alpha", "Ada", item.Label, "Do it", "", "queued", Lanes.Todo, 100);
        _store.AddTrail(card.Id, "Manager", "comment", "planned", "2026-12-25T00:30:00.0000000Z");

        var seen = new Dictionary<string, string>
        {
            ["backlog_list"] = await tools.CallAsync("backlog_list", [], Ct),
            ["backlog_item"] = await tools.CallAsync("backlog_item", new JsonObject { ["item"] = item.Label }, Ct),
            ["board_card"] = await tools.CallAsync("board_card", new JsonObject { ["card"] = card.Id.ToString() }, Ct),
            [ConciergeReadTools.NeedsYou] = await tools.CallAsync(ConciergeReadTools.NeedsYou, [], Ct),
            ["backup_now"] = await tools.CallAsync("backup_now", [], Ct),
            [ConciergeReadTools.BranchBackups] = await tools.CallAsync(ConciergeReadTools.BranchBackups, new JsonObject { ["team"] = "alpha" }, Ct),
        };
        foreach (var (tool, text) in seen) Clean(tool, text);
        // The same instants, in New York's words.
        Assert.Contains($"2026-12-24 17:14 ({_ny.Id})", seen["backlog_item"]);
        Assert.Contains($"2026-12-24 17:14 ({_ny.Id})", seen[ConciergeReadTools.NeedsYou]);
        Assert.Contains($"2026-12-24 19:30 ({_ny.Id})", seen["backup_now"]);
        Assert.Contains($"2026-12-24 17:14 ({_ny.Id})", seen[ConciergeReadTools.BranchBackups]);
        Assert.Contains($"2026-12-24 19:30 ({_ny.Id})", seen["board_card"]);
    }

    [Fact]
    public async Task TeamDeliverablesAndSystemStatus_ShowNoRawUtcTime_UnderNewYorkTime()
    {
        var root = await _bus.PersonTellAsync("alpha", "Manager", "plan the work", ct: Ct);
        await _bus.CloseDeliverableAsync("alpha", root.Seq, "not needed", Ct);
        var tools = new ConciergeTools(_bus, new ConciergeStore(_db.ConnectionString), (m, _, _) => m == "updates.status"
                ? Task.FromResult<JsonNode?>(new JsonObject { ["current"] = "1.4.0", ["latest"] = "1.5.0", ["available"] = true, ["checkedAt"] = "2026-12-24T22:14:00.0000000Z" })
                : throw new Ipc.RpcException("unknown_method", m),
            () => null, "c1", TimeProvider.System, null, false, new ConciergeTurn("c1", byPerson: true, remote: false));
        foreach (var args in new[] { new JsonObject { ["team"] = "alpha" }, new JsonObject { ["team"] = "alpha", ["range"] = "today" } })
        {
            var (list, failed) = await tools.CallToolAsync("team_deliverables", args, Ct);
            Assert.False(failed, list);
            Assert.Contains("closed 20", list);
            Clean("team_deliverables", list);
        }
        var status = await tools.CallToolAsync("system_status", [], Ct);
        Assert.False(status.Item2, status.Item1);
        Clean("system_status", status.Item1);
        Assert.Contains($"last checked 2026-12-24 17:14 ({_ny.Id})", status.Item1);
    }

    [Fact]
    public async Task TheScriptTools_ShowNoRawUtcTime_UnderNewYorkTime()
    {
        await using var rig = await ScriptChatRig.StartAsync();
        var script = await rig.NewScript();
        var tools = rig.Tools();
        var (run, failed) = await tools.CallToolAsync("script_test_run", new JsonObject { ["team"] = "Photos", ["script"] = script.Name }, Ct);
        Assert.False(failed, run);
        foreach (var tool in new[] { "scripts_list", "script_runs" })
        {
            var (text, isError) = await tools.CallToolAsync(tool, new JsonObject { ["team"] = "Photos", ["script"] = script.Name }, Ct);
            Assert.False(isError, text);
            Clean(tool, text);
        }
        var (listed, _) = await tools.CallToolAsync("script_runs", new JsonObject { ["team"] = "Photos", ["script"] = script.Name }, Ct);
        Assert.Contains($"({_ny.Id})", listed);
    }
}
