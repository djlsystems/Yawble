using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Link;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Ui;

/// <summary>
/// A terminal's output goes only to the subscribers that follow its channel: a connection follows from its
/// terminal.attach to its terminal.detach, the Cloud Link from a viewer's allowed attach until nobody views. Every
/// other event, a terminal's state included, goes to every subscriber.
/// </summary>
public class TerminalOutputFollowersTests
{
    private const string Token = "0123456789abcdef0123456789abcdef-test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A subscriber that keeps what it is sent.</summary>
    private sealed class Seen
    {
        private readonly List<JsonObject> _events = [];
        public Task Take(JsonObject message)
        {
            lock (_events) _events.Add(message);
            return Task.CompletedTask;
        }

        public string[] Names
        {
            get { lock (_events) return [.. _events.Select(e => e["event"]!.GetValue<string>())]; }
        }

        public string Output(string channel)
        {
            lock (_events)
            {
                return string.Concat(_events
                    .Where(e => e["event"]!.GetValue<string>() == TerminalHub.OutputEvent && e["data"]!["channel"]!.GetValue<string>() == channel)
                    .Select(e => Encoding.UTF8.GetString(Convert.FromBase64String(e["data"]!["data"]!.GetValue<string>()))));
            }
        }

        public Task Until(string name) => Wait.UntilAsync(() => Names.Contains(name), $"the event {name}");
    }

    [Fact]
    public async Task AnEventForAKey_ReachesOnlyTheSubscribersThatFollowIt()
    {
        var events = new AppEvents();
        var following = new HashSet<string> { "a" };
        Seen follower = new(), other = new(), everything = new();
        using var s1 = events.Subscribe(follower.Take, key => following.Contains(key));
        using var s2 = events.Subscribe(other.Take, _ => false);
        using var s3 = events.Subscribe(everything.Take);

        Assert.True(events.HasFollower("a"));
        events.PublishTo("a", "keyed", new JsonObject { ["n"] = 1 });
        events.PublishTo("b", "keyed-b", new JsonObject { ["n"] = 2 });
        events.Publish("end", null);

        await follower.Until("end");
        await other.Until("end");
        await everything.Until("end");
        Assert.Equal(["keyed", "end"], follower.Names);
        Assert.Equal(["end"], other.Names);
        Assert.Equal(["keyed", "keyed-b", "end"], everything.Names);
    }

    [Fact]
    public void NobodyFollowsAKey_WithoutSubscribers_OrWhenAllDecline()
    {
        var events = new AppEvents();
        Assert.False(events.HasFollower("a"));
        using var s = events.Subscribe(_ => Task.CompletedTask, key => key == "b");
        Assert.False(events.HasFollower("a"));
        Assert.True(events.HasFollower("b"));
    }

    [Fact]
    public async Task TheHub_SendsOutputToFollowersOfTheChannel_AndStateToEveryone()
    {
        var events = new AppEvents();
        var hub = new TerminalHub(events);
        Seen follower = new(), other = new();
        using var s1 = events.Subscribe(follower.Take, key => key == "member:1");
        using var s2 = events.Subscribe(other.Take, _ => false);

        hub.Begin("member:1", new TerminalSession("headless", 1, "2030-01-01T00:00:00Z", false, "fake"), null);
        hub.Write("member:1", "one ");
        hub.Write("member:2", "elsewhere");
        hub.Write("member:1", "two");
        hub.End("member:1", 0, null);

        await Wait.UntilAsync(() => follower.Names.Count(n => n == TerminalHub.StateEvent) == 2, "the follower's two state events");
        await Wait.UntilAsync(() => other.Names.Count(n => n == TerminalHub.StateEvent) == 2, "the other's two state events");
        Assert.Equal("one two", follower.Output("member:1"));
        Assert.Equal("", follower.Output("member:2"));
        Assert.DoesNotContain(TerminalHub.OutputEvent, other.Names);
        // What nobody followed is still in the replay, for a window that attaches later.
        Assert.Equal("elsewhere", Encoding.UTF8.GetString(Convert.FromBase64String(hub.Attach("member:2")["replay"]!.GetValue<string>())));
    }

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Engine { get; private set; } = null!;
        public TerminalHub Terminals { get; private set; } = null!;
        public IpcServer Server { get; private set; } = null!;
        private readonly List<TestIpcClient> _clients = [];

        public static Rig Start()
        {
            var rig = new Rig();
            rig.Engine = new BusEngine(rig.Db.OpenStore(), new ScriptedRunner(), new BusOptions { IdleOffer = false });
            rig.Terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(rig.Engine, new PolicyStore(rig.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(rig.Terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(rig.Terminals, rig.Engine), rig.Terminals, 16_384);
            var dispatcher = new RpcDispatcher(new SandboxPlatformInfo(), () => ["0001_baseline"], ui: ui);
            rig.Server = IpcServer.Start(IpcEndpoint.Create(IpcEndpoint.NewAddress(Path.GetTempPath())), Token, dispatcher, rig.Terminals.Events);
            return rig;
        }

        /// <summary>A connection that has signed in: the server pushes events to it from here on.</summary>
        public async Task<TestIpcClient> ConnectAsync()
        {
            var client = await TestIpcClient.ConnectAsync(Server.Address, Ct);
            _clients.Add(client);
            Assert.True((await client.AuthAsync(Token, Ct))!["result"]!["authenticated"]!.GetValue<bool>());
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in _clients) await client.DisposeAsync();
            await Server.DisposeAsync();
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    /// <summary>The terminal output a connection is pushed, as "channel=text" each, up to the event named <paramref name="until"/>.</summary>
    private static async Task<List<string>> OutputUntil(TestIpcClient client, string until)
    {
        var output = new List<string>();
        while (true)
        {
            var e = await client.ReadEventAsync(Ct);
            Assert.NotNull(e);
            var name = e["event"]!.GetValue<string>();
            if (name == until) return output;
            if (name == TerminalHub.OutputEvent)
                output.Add($"{e["data"]!["channel"]!.GetValue<string>()}={Encoding.UTF8.GetString(Convert.FromBase64String(e["data"]!["data"]!.GetValue<string>()))}");
        }
    }

    [Fact]
    public async Task AConnection_GetsATerminalsOutput_FromItsAttachToItsDetach_AndNoOtherConnectionDoes()
    {
        await using var rig = Rig.Start();
        var window = await rig.ConnectAsync();
        var bridge = await rig.ConnectAsync(); // a connection that shows no terminal

        rig.Terminals.Write("member:1", "before ");
        var snapshot = (await window.CallAsync("terminal.attach", new JsonObject { ["channel"] = "member:1" }, Ct))!["result"]!;
        Assert.Equal("before ", Encoding.UTF8.GetString(Convert.FromBase64String(snapshot["replay"]!.GetValue<string>())));

        rig.Terminals.Write("member:1", "shown");
        rig.Terminals.Write("member:2", "not attached");
        rig.Terminals.Events.Publish("test.mark1", null);
        Assert.Equal(["member:1=shown"], await OutputUntil(window, "test.mark1"));
        Assert.Empty(await OutputUntil(bridge, "test.mark1"));

        var detached = await window.CallAsync(IpcServer.DetachMethod, new JsonObject { ["channel"] = "member:1" }, Ct);
        Assert.Null(detached!["error"]);
        rig.Terminals.Write("member:1", " later");
        rig.Terminals.Events.Publish("test.mark2", null);
        Assert.Empty(await OutputUntil(window, "test.mark2"));

        // Attaching again reads what was printed meanwhile from the replay, and streams from there.
        var again = (await window.CallAsync("terminal.attach", new JsonObject { ["channel"] = "member:1" }, Ct))!["result"]!;
        Assert.Equal("before shown later", Encoding.UTF8.GetString(Convert.FromBase64String(again["replay"]!.GetValue<string>())));
        rig.Terminals.Write("member:1", "!");
        rig.Terminals.Events.Publish("test.mark3", null);
        Assert.Equal(["member:1=!"], await OutputUntil(window, "test.mark3"));
    }

    [Fact]
    public async Task TheCloudLink_SendsUpATerminalsOutput_OnlyAfterAViewersAllowedAttach_UntilNobodyViews()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-link-terminals-").FullName;
        var link = new CloudLink(dir, (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()), new AppEvents());
        try
        {
            async Task<JsonObject> Remote(string method, string channel, string access)
            {
                JsonObject? sent = null;
                await link.AnswerAsync(new JsonObject
                {
                    ["type"] = "call", ["session"] = "v1", ["id"] = 1, ["method"] = method, ["params"] = new JsonObject { ["channel"] = channel },
                    ["user"] = "viewer@example.com", ["access"] = access,
                }, m => { sent = m; return Task.CompletedTask; }, Ct);
                return sent!;
            }

            Assert.False(link.ViewsTerminal("member:1"));
            // A call on the channel that is not an attach follows nothing.
            Assert.Null((await Remote("terminal.resize", "member:1", "full"))["error"]);
            Assert.False(link.ViewsTerminal("member:1"));

            Assert.Null((await Remote("terminal.attach", "member:1", "full"))["error"]);
            Assert.True(link.ViewsTerminal("member:1"));
            Assert.False(link.ViewsTerminal("member:2"));

            // A Visitor's attach is refused and follows nothing, whatever the terminal.
            var testSession = Yawble.Core.Agents.AgentTestSessions.ChannelPrefix + "claude";
            Assert.NotNull((await Remote("terminal.attach", "member:2", "read"))["error"]);
            Assert.NotNull((await Remote("terminal.attach", "host:claude", "read"))["error"]);
            Assert.NotNull((await Remote("terminal.attach", testSession, "read"))["error"]);
            Assert.False(link.ViewsTerminal("member:2"));
            Assert.False(link.ViewsTerminal("host:claude"));
            Assert.False(link.ViewsTerminal(testSession));

            // A full viewer may attach a host terminal and an agent's Test session, and then follows them.
            Assert.Null((await Remote("terminal.attach", "host:claude", "full"))["error"]);
            Assert.Null((await Remote("terminal.attach", testSession, "full"))["error"]);
            Assert.True(link.ViewsTerminal("host:claude"));
            Assert.True(link.ViewsTerminal(testSession));

            link.NobodyViews();
            Assert.False(link.ViewsTerminal("member:1"));
            Assert.False(link.ViewsTerminal("host:claude"));
            Assert.False(link.ViewsTerminal(testSession));
        }
        finally
        {
            await link.DisposeAsync();
            Directory.Delete(dir, recursive: true);
        }
    }
}
