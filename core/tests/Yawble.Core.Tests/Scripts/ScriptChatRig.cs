using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Provenance;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// The real pieces behind the Concierge's and a paired program's script tools, with fakes only at the edges: a temporary
/// database, a real bus that is never started (so no trigger fires), the real scripts.* calls (ScriptsRpc), the real
/// script folders on a local git, and a script runner whose launcher is a fake (no Node.js, no sandbox).
/// Teams Photos (agent Dev) and Ops. Each team has the integration "Support Inbox" and no other.
/// </summary>
internal sealed class ScriptChatRig : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public const string GoodMain = "import { log } from 'yawble';\nlog('hi');\n";
    public const string BadMain = "const = 1;\n";

    public readonly TempDb Db = new();
    public readonly FakeLauncher Launcher = new();
    public readonly ConfirmationBook Book = new();
    public BusEngine Bus = null!;
    public ScriptStore Store = null!;
    public ScriptFolders Folders = null!;
    public ScriptRunner Runner = null!;
    public ScriptsRpc Rpc = null!;
    public long Photos, Ops;

    /// <summary>Every call the tools made onto the app's methods, in order, with who made it.</summary>
    public readonly List<(string Method, JsonObject Params, Actor? Actor)> Calls = [];

    public static async Task<ScriptChatRig> StartAsync()
    {
        var r = new ScriptChatRig();
        r.Bus = new BusEngine(r.Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
        r.Photos = await r.Bus.CreateTeamAsync("Photos", ct: Ct);
        await r.Bus.AddMemberAsync(r.Photos, "Dev", "claude", Ct);
        r.Ops = await r.Bus.CreateTeamAsync("Ops", ct: Ct);
        r.Store = new ScriptStore(r.Db.ConnectionString);
        ScriptTestKit.OffsetUseIds(r.Db);
        r.Folders = new ScriptFolders(Path.Combine(r.Db.Dir, "scripts"), new HostGit(Path.Combine(r.Db.Dir, "gitconfig-empty")));
        r.Runner = new ScriptRunner(r.Store, r.Folders, r.Launcher, new FakeNode("/usr/bin/node", new Version(22, 0)), () => 4, Path.Combine(r.Db.Dir, "exports"));
        r.Bus.ScriptMembers = r.Runner;
        static bool Has(string team, string name) => name == "Support Inbox";
        r.Rpc = new ScriptsRpc(r.Bus, r.Store, r.Folders, r.Runner, null, Has);
        r.Bus.ScriptServices = new ScriptServices(r.Store, r.Folders, r.Runner, Has) { RunWait = TimeSpan.FromSeconds(30) };
        return r;
    }

    /// <summary>The app's methods as the Concierge and the companion reach them: scripts.* to the real ScriptsRpc, triggers.save to the bus.</summary>
    public async Task<JsonNode?> Route(string method, JsonObject? p, CancellationToken ct)
    {
        lock (Calls) Calls.Add((method, (JsonObject?)p?.DeepClone() ?? [], Actor.Current));
        if (ScriptsRpc.Handles(method)) return await Rpc.DispatchAsync(method, p, ct);
        if (method == "triggers.save") return new JsonObject { ["id"] = (await Bus.SaveTriggerAsync(TriggerRoutes.TriggerDraftOf(p), ct)).Id };
        throw new RpcException("unknown_method", $"there is no method {method}");
    }

    public int Count(string method) { lock (Calls) return Calls.Count(c => c.Method == method); }

    /// <summary>A new turn of conversation c1 each call (the person's yes is a later turn than the plan).</summary>
    public ConciergeTools Tools(bool remote = false, bool byPerson = true, bool withActions = true)
    {
        var turn = new ConciergeTurn("c1", byPerson, remote);
        var empty = new Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>((_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        var config = Path.Combine(Db.Dir, "empty.gitconfig");
        var actions = withActions
            ? new ConciergeActions(Bus, empty, empty, new ConciergeGit(new HostGit(config), new PersonGitPush(globalConfig: config)),
                (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>([]), Book, turn: turn)
            : null;
        return new ConciergeTools(Bus, new ConciergeStore(Db.ConnectionString), Route, () => null, "c1", null, actions, remote, turn);
    }

    /// <summary>A script the person made at the window, with <paramref name="main"/> as its main file; unsaved.</summary>
    public async Task<ScriptRow> NewScript(string name = "Sorter", long? team = null, string main = GoodMain)
    {
        var made = await Rpc.DispatchAsync("scripts.create", new JsonObject { ["teamId"] = team ?? Photos, ["name"] = name, ["description"] = "Sorts new photos." }, Ct);
        var script = Store.Get(made!["id"]!.GetValue<long>())!;
        Folders.Write(script.Key, "main.js", main);
        return script;
    }

    /// <summary>A team's use of the script (Photos' unless another team is given): its member, setting values and limits.</summary>
    public ScriptUse Use(ScriptRow script, long? team = null) => Store.UseOf(script.Id, team ?? Photos)!;

    /// <summary>The person's own Save at the window.</summary>
    public async Task<ScriptRow> SavedScript(string name = "Sorter")
    {
        var script = await NewScript(name);
        var saved = await Rpc.DispatchAsync("scripts.save", new JsonObject { ["id"] = script.Id }, Ct);
        Assert.True(saved!["saved"]!.GetValue<bool>());
        return Store.Get(script.Id)!;
    }

    /// <summary>The script's saved versions, newest first: who saved each and from where.</summary>
    public async Task<List<(string Kind, string Who)>> History(ScriptRow script) =>
        [.. (await Folders.HistoryAsync(script.Key, 20, Ct)).Select(v => (v.SaverKind, v.Who))];

    public string Read(ScriptRow script, string path) => Folders.Read(script.Key, path);

    public async ValueTask DisposeAsync()
    {
        await Runner.StopAsync();
        await Bus.DisposeAsync();
        Db.Dispose();
    }

    /// <summary>A launcher that runs nothing: it records the request and answers what <see cref="Run"/> says (by default: printed two lines, exit 0).</summary>
    public sealed class FakeLauncher : IScriptLauncher
    {
        public Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> Run { get; set; } = (request, _) =>
        {
            request.Probe!.Output!(Encoding.UTF8.GetBytes("sorting 3 photos\ndone\n"));
            return Task.FromResult(Completed);
        };

        public static LaunchOutcome Completed => new("r-test", RunEnd.Completed, null, new SupervisedExit(RunEnd.Completed, 0, false, TimeSpan.Zero, null, false), []);

        public List<LaunchRequest> Requests { get; } = [];

        public int Count { get { lock (Requests) return Requests.Count; } }

        public Task<LaunchOutcome> RunAsync(LaunchRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            return Run(request, ct);
        }

        public bool Stop(string runKey) => false;
    }
}
