using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Credentials;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Guardrail;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// A Codex terminal session (the TUI) with the app's own wiring (<see cref="HostSignInModes"/>): its sign-in is held by
/// the gateway like a headless run's. The member's CODEX_HOME gets the placeholder auth.json only, never a copy of the
/// person's sign-in. A fake Codex install and a fake host sign-in; a scripted sandbox; nothing real is run or read.
/// </summary>
public class CodexTerminalSignInTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal const string HostAccess = "FAKE-codex-host-access-token";
    internal const string HostRefresh = "FAKE-codex-host-refresh-token";

    private static string Jwt(JsonObject claims) =>
        "eyJhbGciOiJSUzI1NiJ9." + Convert.ToBase64String(Encoding.UTF8.GetBytes(claims.ToJsonString())).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".SIGNATURE";

    /// <summary>The person's (fake) Codex sign-in in the kit's home, and a Codex install that is signed in with it.</summary>
    internal static string SignInCodex(GuardrailKit kit)
    {
        var file = Path.Combine(kit.Home, ".codex", "auth.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, new JsonObject
        {
            ["auth_mode"] = "chatgpt",
            ["OPENAI_API_KEY"] = null,
            ["tokens"] = new JsonObject
            {
                ["id_token"] = Jwt(new JsonObject
                {
                    ["email"] = "person@example.com",
                    ["https://api.openai.com/auth"] = new JsonObject { ["chatgpt_account_id"] = "acct-1", ["chatgpt_plan_type"] = "pro" },
                    ["exp"] = DateTimeOffset.UtcNow.AddDays(9).ToUnixTimeSeconds(),
                }),
                ["access_token"] = HostAccess,
                ["refresh_token"] = HostRefresh,
                ["account_id"] = "acct-1",
            },
            ["last_refresh"] = "2026-11-06T23:16:40Z",
        }.ToJsonString());
        ((FakeCliDetector)kit.Host.Clis).Replace(TestClis.StandIn(kit.Root, kit.Home, "codex") with
        {
            ConfigFolders = [Path.GetDirectoryName(file)!],
            SignIn = new CliSignIn(SignInStatus.SignedIn, "", [new CliSignInFile(file, SignInAccess.CopyIn, true, "Codex's sign-in (auth.json)")],
                new Dictionary<string, string>()),
        });
        return file;
    }

    /// <summary>One terminal session of Codex: its compiled spec, its environment and its auth.json as the sandbox saw it.</summary>
    private static async Task<(RunSpec Spec, Dictionary<string, string> Env, string? AuthInside, LaunchOutcome Outcome)> TerminalSessionAsync(GuardrailKit kit)
    {
        var backend = new ScriptedBackend();
        Dictionary<string, string>? env = null;
        string? inside = null;
        backend.Script = (request, p) =>
        {
            env = LaunchKit.Env(request);
            var auth = Path.Combine(env["CODEX_HOME"], "auth.json");
            inside = File.Exists(auth) ? File.ReadAllText(auth) : null;
            p.Exit(0);
            return Task.CompletedTask;
        };
        var launcher = kit.Launcher(backend, new HostSignInModes());
        var specs = new List<RunSpec>();
        launcher.Compiling = s => { lock (specs) specs.Add(s); };
        var subject = new LaunchMember(0, "_signin", "codex", AgentCli.Codex);
        var outcome = await launcher.RunAsync(
            new LaunchRequest("_signin", "codex", RunKind.Interactive, null, null, new PtySize(40, 120), Subject: subject), Ct);
        Assert.True(outcome.End != RunEnd.StartFailed, outcome.Reason);
        Assert.Equal(RunKind.Interactive, Assert.Single(backend.Requests).Kind);
        return (Assert.Single(specs), env!, inside, outcome);
    }

    private static void AssertNoHostToken(string? text, string what)
    {
        Assert.NotNull(text);
        Assert.False(text!.Contains(HostAccess, StringComparison.Ordinal) || text.Contains(HostRefresh, StringComparison.Ordinal),
            $"{what} holds the person's Codex token");
    }

    [Fact]
    public async Task ATerminalSession_IsHeldByTheGateway_AndItsCodexHomeHasOnlyThePlaceholder()
    {
        await using var kit = GuardrailKit.Create();
        var hostFile = SignInCodex(kit);
        var hostBefore = File.ReadAllText(hostFile);

        var (spec, env, inside, _) = await TerminalSessionAsync(kit);

        Assert.Equal(RunKind.Interactive, spec.Kind);
        Assert.Equal(CredentialMode.CodexGatewaySignIn, spec.Credential);
        Assert.Equal(AgentPresets.SignInHeld, AgentPresets.SignInMode(spec.Credential));
        // The sandbox saw the placeholder only: the run token in the person's sign-in shape.
        AssertNoHostToken(inside, "the member's auth.json");
        Assert.True(CodexHostSession.IsPlaceholderOnly(inside!, spec.RunToken));
        Assert.DoesNotContain(env.Values, v => v.Contains(HostAccess, StringComparison.Ordinal) || v.Contains(HostRefresh, StringComparison.Ordinal));
        // The TUI's model and ChatGPT calls go to the gateway's codex host (plain HTTP); nothing of OpenAI's is reachable by CONNECT.
        var config = File.ReadAllText(Path.Combine(env["CODEX_HOME"], "config.toml"));
        Assert.Contains($"chatgpt_base_url = \"http://{AgentPresets.CodexHost}/backend-api/\"", config);
        Assert.Contains("supports_websockets = false", config);
        Assert.Empty(AgentPresets.PassthroughHosts(spec.Credential));
        // No copy of the sign-in is made, kept or written back: the host's file is as it was, and nothing in the
        // member's folder holds the person's token after the session.
        Assert.Empty(spec.Layout.CliInstall.SignInCopies);
        Assert.Equal(hostBefore, File.ReadAllText(hostFile));
        foreach (var f in Directory.EnumerateFiles(spec.Layout.Workspace, "*", SearchOption.AllDirectories))
            AssertNoHostToken(File.ReadAllText(f), f);
    }

    [Fact]
    public async Task ACopyAnEarlierTerminalSessionLeft_IsReplacedByThePlaceholder()
    {
        await using var kit = GuardrailKit.Create();
        var hostFile = SignInCodex(kit);
        var (first, env, _, _) = await TerminalSessionAsync(kit);
        // What a terminal session left in the member's Codex home when it ran on a copy of the person's sign-in.
        var memberAuth = Path.Combine(env["CODEX_HOME"], "auth.json");
        File.Copy(hostFile, memberAuth, overwrite: true);

        var (second, _, inside, _) = await TerminalSessionAsync(kit);

        Assert.Equal(CredentialMode.CodexGatewaySignIn, second.Credential);
        AssertNoHostToken(inside, "the member's auth.json");
        Assert.True(CodexHostSession.IsPlaceholderOnly(inside!, second.RunToken));
        Assert.NotEqual(first.RunToken, second.RunToken);
    }
}
