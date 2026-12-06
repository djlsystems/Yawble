using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Guardrail;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The Agents screen's Terminal for Codex, through the whole terminal path: AgentTestSessions, the real launcher with the
/// app's own sign-in modes, RunTerminalBridge and the hub's channel. The sandbox is a fake PTY running a fake Codex TUI
/// that starts the way Codex 0.163.0's does: with a ChatGPT sign-in it first reads the account, which needs an https
/// chatgpt_base_url, and exits with Codex's error when it cannot; otherwise it draws its composer and echoes what is typed.
/// A fake Codex install and a fake host sign-in; nothing real is run or read.
/// </summary>
public class CodexTerminalStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Composer = "› Ask Codex to do anything";
    private const string AccountReadError = "Error: account/read failed during TUI bootstrap: account/read failed: workspace backend must use an HTTPS origin without credentials (code -32603)";

    private static string Replay(TerminalHub hub, string channel) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(hub.Attach(channel)["replay"]!.GetValue<string>()));

    /// <summary>The fake Codex TUI's start, from the auth.json and config.toml in its CODEX_HOME.</summary>
    private static async Task FakeCodexTuiAsync(JsonObject request, PtyProcess p)
    {
        var env = LaunchKit.Env(request);
        var home = env["CODEX_HOME"];
        var auth = JsonNode.Parse(File.ReadAllText(Path.Combine(home, "auth.json"))) as JsonObject;
        var config = File.ReadAllText(Path.Combine(home, "config.toml"));
        if (auth?["tokens"] is JsonObject)
        {
            // A ChatGPT sign-in: the account is read before the composer opens; its workspace backend is chatgpt_base_url.
            var baseUrl = config.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("chatgpt_base_url", StringComparison.Ordinal));
            if (baseUrl is null || !baseUrl.Contains("\"https://", StringComparison.Ordinal))
            {
                await p.WriteAsync("\x1b[?1049h\x1b[H\x1b[?1049l" + AccountReadError + "\r\n");
                p.Exit(1);
                return;
            }
        }
        else if (auth?["OPENAI_API_KEY"]?.GetValue<string>() is not { Length: > 0 })
        {
            await p.WriteAsync("Error: not signed in\r\n");
            p.Exit(1);
            return;
        }
        await p.WriteAsync("\x1b[?1049h\x1b[H" + Composer + "\r\n");
        await p.EchoUntilKilledAsync();
    }

    private static async Task<(TerminalHub Hub, string Channel, PtyBackend Backend, AgentTestSessions Tests, GuardrailKit Kit, RunTerminalBridge Bridge)> StartAsync(
        Func<JsonObject, PtyProcess, Task> script)
    {
        var kit = GuardrailKit.Create();
        CodexTerminalSignInTests.SignInCodex(kit);
        var backend = new PtyBackend { Script = script };
        var registry = new RunRegistry();
        var hub = new TerminalHub(new AppEvents());
        var bridge = new RunTerminalBridge(registry, hub, (_, _) => null, AgentTestSessions.ChannelFor);
        var tests = new AgentTestSessions(kit.Launcher(backend, new HostSignInModes(), registry), null, hub, kit.Clis);
        var channel = AgentTestSessions.Channel("codex");
        await tests.StartAsync("codex", diagnostic: false, Ct);
        return (hub, channel, backend, tests, kit, bridge);
    }

    [Fact]
    public async Task TheCodexTerminal_DrawsItsComposer_AndTakesInput()
    {
        var (hub, channel, backend, tests, kit, bridge) = await StartAsync(FakeCodexTuiAsync);
        await using var _ = kit;
        using var __ = bridge;

        await Wait.UntilAsync(() => Replay(hub, channel).Contains(Composer) || hub.SessionOf(channel) is { Ended: true }, "the composer or the end");
        Assert.True(hub.SessionOf(channel) is { Kind: "interactive", Ended: false, InputEnabled: true },
            "the session ended before its composer opened: " + Replay(hub, channel));
        Assert.DoesNotContain("account/read failed", Replay(hub, channel));
        Assert.Contains(Composer, Replay(hub, channel));

        // What is typed reaches the TUI and comes back on the screen.
        Assert.True(hub.Input(channel, "hi"u8));
        await Wait.UntilAsync(() => Replay(hub, channel).Contains("echo:hi"), "the typed text echoed in the terminal");

        // The session ran on the run token as Codex's API key, never on the person's token.
        var inside = backend.AuthJsonAtStart!;
        Assert.DoesNotContain(CodexTerminalSignInTests.HostAccess, inside);
        Assert.DoesNotContain(CodexTerminalSignInTests.HostRefresh, inside);
        var auth = JsonNode.Parse(inside)!.AsObject();
        Assert.Equal("apikey", auth["auth_mode"]!.GetValue<string>());
        Assert.StartsWith(Yawble.Core.Gateway.RunTokenRegistry.Prefix, auth["OPENAI_API_KEY"]!.GetValue<string>());
        Assert.Equal(2, auth.Count);

        Assert.True(await tests.StopAsync("codex"));
        await Wait.UntilAsync(() => hub.SessionOf(channel) is { Ended: true }, "the session ended");
    }

    [Fact]
    public async Task ACodexThatExitsAtStart_LeavesItsOwnErrorAndTheEndInThePane()
    {
        const string why = "Error: codex could not start: FAKE startup failure";
        var (hub, channel, _, _, kit, bridge) = await StartAsync(async (_, p) =>
        {
            await p.WriteAsync(why + "\r\n");
            p.Exit(1);
        });
        await using var _ = kit;
        using var __ = bridge;

        await Wait.UntilAsync(() => hub.SessionOf(channel) is { Ended: true }, "the session ended");
        var shown = Replay(hub, channel);
        Assert.Contains(why, shown);
        Assert.Contains("sandbox ended", shown);
        Assert.True(shown.IndexOf(why, StringComparison.Ordinal) < shown.IndexOf("sandbox ended", StringComparison.Ordinal), shown);
        Assert.False(hub.Input(channel, "x"u8)); // nothing left to type into
    }

    [Fact]
    public void TheTerminalPlaceholder_IsTheRunTokenAsAnApiKey_AndOnlyThisRunsPassesThePostRunCheck()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-codex-auth-").FullName;
        try
        {
            var hostFile = Path.Combine(dir, "auth.json");
            var session = new CodexHostSession(hostFile, () => null);
            Assert.Null(session.TerminalPlaceholderAuthJson("yawrt_run")); // not signed in: no placeholder
            File.WriteAllText(hostFile, "{\"OPENAI_API_KEY\":\"sk-FAKE\"}");
            Assert.Null(session.TerminalPlaceholderAuthJson("yawrt_run")); // an API key on the host is not a ChatGPT sign-in
            File.WriteAllText(hostFile, new JsonObject
            {
                ["auth_mode"] = "chatgpt",
                ["tokens"] = new JsonObject
                {
                    ["id_token"] = "eyJhbGciOiJub25lIn0." + Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"email\":\"p@example.com\"}")).TrimEnd('=') + ".sig",
                    ["access_token"] = CodexTerminalSignInTests.HostAccess,
                    ["refresh_token"] = CodexTerminalSignInTests.HostRefresh,
                    ["account_id"] = "acct-1",
                },
            }.ToJsonString());

            var json = session.TerminalPlaceholderAuthJson("yawrt_run")!;
            Assert.Equal("{\"auth_mode\":\"apikey\",\"OPENAI_API_KEY\":\"yawrt_run\"}", json);
            Assert.True(CodexHostSession.IsPlaceholderOnly(json, "yawrt_run"));
            Assert.False(CodexHostSession.IsPlaceholderOnly(json, "yawrt_other")); // another run's token
            Assert.False(CodexHostSession.IsPlaceholderOnly("{\"auth_mode\":\"apikey\",\"OPENAI_API_KEY\":\"yawrt_run\",\"tokens\":null}", "yawrt_run"));
            Assert.False(CodexHostSession.IsPlaceholderOnly("{\"auth_mode\":\"apikey\",\"OPENAI_API_KEY\":\"sk-REAL\"}", "yawrt_run"));
            Assert.False(CodexHostSession.IsPlaceholderOnly("{\"auth_mode\":\"apikey\",\"OPENAI_API_KEY\":null}", "yawrt_run"));
            Assert.False(CodexHostSession.IsPlaceholderOnly("{\"auth_mode\":\"chatgpt\",\"OPENAI_API_KEY\":\"yawrt_run\"}", "yawrt_run"));
            Assert.False(CodexHostSession.IsPlaceholderOnly("{\"auth_mode\":\"apikey\",\"OPENAI_API_KEY\":7}", "yawrt_run"));
            Assert.False(CodexHostSession.IsPlaceholderOnly("[\"apikey\"]", "yawrt_run"));
            // A headless run's ChatGPT-shaped placeholder still passes.
            Assert.True(CodexHostSession.IsPlaceholderOnly(session.PlaceholderAuthJson("yawrt_run")!, "yawrt_run"));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    /// <summary>A backend whose interactive sandbox is a fake PTY: output and input are pipes the script writes and reads.</summary>
    internal sealed class PtyBackend : ISandboxBackend
    {
        public string Name => "fake-pty";
        public required Func<JsonObject, PtyProcess, Task> Script { get; init; }

        /// <summary>The member's auth.json as the sandbox saw it when it started.</summary>
        public string? AuthJsonAtStart { get; private set; }

        public ISandboxProcess Spawn(string requestJson) => throw new NotSupportedException("the Terminal is an interactive session");

        public ISandboxProcess SpawnWithPty(string requestJson, PtySize size)
        {
            var request = (JsonObject)JsonNode.Parse(requestJson)!;
            var file = Path.Combine(LaunchKit.Env(request)["CODEX_HOME"], "auth.json");
            AuthJsonAtStart = File.Exists(file) ? File.ReadAllText(file) : null;
            var p = new PtyProcess();
            _ = Task.Run(async () =>
            {
                try { await Script(request, p); }
                catch (Exception e) when (e is IOException or ObjectDisposedException) { p.Exit(137); } // killed while writing
            });
            return p;
        }
    }

    /// <summary>An interactive sandbox process: what the script writes is the terminal's output; typed bytes are its input.</summary>
    internal sealed class PtyProcess : ISandboxProcess
    {
        private static int s_pid = 47000;
        private readonly AnonymousPipeServerStream _outRead = new(PipeDirection.In);
        private readonly AnonymousPipeClientStream _outWrite;
        private readonly AnonymousPipeServerStream _inWrite = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _inRead;
        private readonly Lock _lock = new();
        private SandboxExit? _exit;

        public PtyProcess()
        {
            _outWrite = new AnonymousPipeClientStream(PipeDirection.Out, _outRead.ClientSafePipeHandle);
            _inRead = new AnonymousPipeClientStream(PipeDirection.In, _inWrite.ClientSafePipeHandle);
        }

        public int Id { get; } = Interlocked.Increment(ref s_pid);
        public Stream? Output => _outRead;
        public Stream? Error => null;
        public Stream? Input => _inWrite;

        public async Task WriteAsync(string text)
        {
            await _outWrite.WriteAsync(Encoding.UTF8.GetBytes(text));
            await _outWrite.FlushAsync();
        }

        /// <summary>Echoes each chunk of input as "echo:&lt;bytes&gt;" until the input is closed (the process is killed).</summary>
        public async Task EchoUntilKilledAsync()
        {
            var buffer = new byte[256];
            int n;
            while ((n = await _inRead.ReadAsync(buffer)) > 0)
                await WriteAsync("echo:" + Encoding.UTF8.GetString(buffer, 0, n));
        }

        /// <summary>The process ends: its output closes, so the pump drains what it wrote and stops.</summary>
        public void Exit(int code)
        {
            lock (_lock) _exit ??= new SandboxExit(code, false);
            _outWrite.Dispose();
        }

        public SandboxExit? TryWait()
        {
            lock (_lock) return _exit;
        }

        public void Kill()
        {
            _inWrite.Dispose(); // the TUI's read ends
            Exit(137);
        }

        public void KillForTimeout() => Kill();

        public void Resize(PtySize size) { }

        public void Dispose()
        {
            Kill();
            _inRead.Dispose();
            _outRead.Dispose();
        }
    }
}
