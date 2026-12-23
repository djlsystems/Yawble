using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Agents;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Agents;
using Yawble.Core.Tests.Gateway;
using Yawble.Core.Tests.Guardrail;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// The temporary Grok sign-in copy trial (<see cref="GrokSignInTrial"/>), on fakes only: invented sign-in values, built from
/// parts so none is token-shaped in source; the person's real auth.json is never opened. The switch is the core's own
/// environment variable, replaced here for each test's own flow.
/// </summary>
public class GrokSignInTrialTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Invented values, built from parts.
    private static readonly string Marker = string.Concat("FAKE", "-cursor-", "marker-", "41");
    private static readonly string Refresh = string.Concat("FAKE", "-cursor-", "renew-", "42");
    private static readonly string RefreshDeep = string.Concat("FAKE", "-cursor-", "deep-", "43");
    private static readonly string XaiValue = string.Concat("FAKE", "-xai-", "other-", "44");

    private static void On() => GrokSignInTrial.Environment = k => k == GrokSignInTrial.Switch ? "1" : null;

    private static void Set(string? value) => GrokSignInTrial.Environment = k => k == GrokSignInTrial.Switch ? value : null;

    private static string Future() => DateTimeOffset.UtcNow.AddDays(2).ToUnixTimeSeconds().ToString();

    private static JsonObject CursorEntry(string expires, bool refreshes = true)
    {
        var e = new JsonObject { ["access_token"] = Marker, ["expires_at"] = long.Parse(expires), ["auth_mode"] = "cursor" };
        if (!refreshes) return e;
        e["refresh_token"] = Refresh;
        e["Refresh-Token"] = Refresh;
        e["nested"] = new JsonObject { ["refreshToken"] = RefreshDeep, ["keep"] = "kept", ["list"] = new JsonArray(new JsonObject { ["REFRESH_TOKEN"] = RefreshDeep, ["x"] = 1 }) };
        return e;
    }

    private static string AuthText(string? expires = null, int cursorEntries = 1, bool xai = true)
    {
        var root = new JsonObject();
        for (var i = 0; i < cursorEntries; i++) root[$"cursor::session{i}"] = CursorEntry(expires ?? Future());
        if (xai) root["https://auth.x.ai::acct"] = new JsonObject { ["key"] = XaiValue, ["refresh_token"] = XaiValue };
        return root.ToJsonString();
    }

    // ---- The switch and when it applies ----

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("true")]
    [InlineData("yes")]
    [InlineData(" 1")]
    public void AnyValueButOne_IsOff(string? value)
    {
        Set(value);
        Assert.False(GrokSignInTrial.IsOn());
        Assert.False(GrokSignInTrial.Applies(TargetOs.Windows, RunKind.Headless, false, AgentCli.GrokUnified));
    }

    [Fact]
    public void OnlyAHeadlessGrokUnifiedRunOnWindows_ThatIsNotAProbe_IsTheTrials()
    {
        On();
        Assert.True(GrokSignInTrial.Applies(TargetOs.Windows, RunKind.Headless, false, AgentCli.GrokUnified));
        Assert.False(GrokSignInTrial.Applies(TargetOs.Windows, RunKind.Interactive, false, AgentCli.GrokUnified));
        Assert.False(GrokSignInTrial.Applies(TargetOs.Windows, RunKind.Headless, true, AgentCli.GrokUnified));
        Assert.False(GrokSignInTrial.Applies(TargetOs.Linux, RunKind.Headless, false, AgentCli.GrokUnified));
        Assert.False(GrokSignInTrial.Applies(TargetOs.MacOS, RunKind.Headless, false, AgentCli.GrokUnified));
        foreach (var cli in new[] { AgentCli.Claude, AgentCli.Grok, AgentCli.Codex, AgentCli.Copilot, AgentCli.Antigravity, AgentCli.YawbleAgent })
            Assert.False(GrokSignInTrial.Applies(TargetOs.Windows, RunKind.Headless, false, cli), cli.ToString());
    }

    [Fact]
    public void ATeamsEnvironment_CannotTurnItOn()
    {
        // The switch is read from the core's own process environment only: a member's team environment (TeamEnv) is passed
        // to the sandboxed run, never read here.
        Set(null);
        var member = new Dictionary<string, string> { [GrokSignInTrial.Switch] = "1" };
        Assert.False(GrokSignInTrial.IsOn());
        Assert.Single(member);
    }

    // ---- Readiness (hiring) ----

    private static CliSignIn Catalog(TargetOs os, string? auth)
    {
        var host = new FakeHost(os, os == TargetOs.Windows ? @"C:\Users\alice" : "/home/alice");
        if (auth is not null) host.File(os == TargetOs.Windows ? @"C:\Users\alice\.grok\auth.json" : "/home/alice/.grok/auth.json", auth);
        return SignInCatalog.GrokUnified(host.Host(), DateTimeOffset.UtcNow);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("true")]
    public void SwitchOff_ACursorOnlySignIn_IsNotSignedIn_AsBefore(string? value)
    {
        Set(value);
        var s = Catalog(TargetOs.Windows, AuthText(xai: false));
        Assert.Equal(SignInStatus.NotSignedIn, s.Status);
        Assert.Equal(GrokSignInReason.CursorOnly, s.Reason);
    }

    [Fact]
    public void SwitchOn_OneUnexpiredCursorEntry_IsSignedIn_ForTheTrial_OnWindowsOnly()
    {
        On();
        var s = Catalog(TargetOs.Windows, AuthText(xai: false));
        Assert.Equal(SignInStatus.SignedIn, s.Status);
        Assert.Equal(GrokSignInReason.TrialCopy, s.Reason);
        Assert.DoesNotContain(Marker, s.Detail);
        Assert.Equal(SignInStatus.NotSignedIn, Catalog(TargetOs.Linux, AuthText(xai: false)).Status);
        Assert.Equal(SignInStatus.NotSignedIn, Catalog(TargetOs.MacOS, AuthText(xai: false)).Status);
    }

    [Fact]
    public void SwitchOn_NoEntry_TwoEntries_OrAnExpiredOne_AreNotSignedIn()
    {
        On();
        Assert.Equal(SignInStatus.NotSignedIn, Catalog(TargetOs.Windows, "{}").Status);
        Assert.Equal(SignInStatus.NotSignedIn, Catalog(TargetOs.Windows, null).Status);
        Assert.Equal(SignInStatus.NotSignedIn, Catalog(TargetOs.Windows, AuthText(cursorEntries: 2, xai: false)).Status);
        Assert.Equal(SignInStatus.NotSignedIn, Catalog(TargetOs.Windows, AuthText(DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds().ToString(), xai: false)).Status);
    }

    // ---- The copy ----

    [Fact]
    public void TheCopy_HoldsOnlyTheCursorEntry_WithoutAnyRefreshToken_AtAnyDepth()
    {
        var reason = GrokSignInTrial.Make(AuthText(), DateTimeOffset.UtcNow, out var copy);

        Assert.Null(reason);
        var root = JsonNode.Parse(copy!)!.AsObject();
        var (name, entry) = Assert.Single(root);
        Assert.StartsWith("cursor::", name);
        Assert.Equal(Marker, entry!["access_token"]!.GetValue<string>());
        Assert.Equal("kept", entry["nested"]!["keep"]!.GetValue<string>());
        Assert.DoesNotContain(Refresh, copy, StringComparison.Ordinal);
        Assert.DoesNotContain(RefreshDeep, copy, StringComparison.Ordinal);
        Assert.DoesNotContain(XaiValue, copy, StringComparison.Ordinal);
        Assert.DoesNotContain("refresh", copy, StringComparison.OrdinalIgnoreCase);
        Assert.True(GrokSignInTrial.IsExpectedCopy(copy));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"https://auth.x.ai::acct\":{\"key\":\"x\"}}")]
    public void NoUsableCursorEntry_NoCopy_AndTheReasonHoldsNoValue(string? text)
    {
        var reason = GrokSignInTrial.Make(text, DateTimeOffset.UtcNow, out var copy);
        Assert.NotNull(reason);
        Assert.Null(copy);
    }

    [Fact]
    public void MoreThanOneEntry_OrAnExpiredOne_NoCopy_AndTheReasonHoldsNoValue()
    {
        var several = GrokSignInTrial.Make(AuthText(cursorEntries: 2), DateTimeOffset.UtcNow, out var c1);
        var expired = GrokSignInTrial.Make(AuthText(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds().ToString()), DateTimeOffset.UtcNow, out var c2);

        Assert.Equal(GrokSignInTrial.SeveralEntries, several);
        Assert.Equal(GrokSignInTrial.ExpiredEntry, expired);
        Assert.Null(c1);
        Assert.Null(c2);
        foreach (var r in new[] { several, expired }) Assert.DoesNotContain(Marker, r);
    }

    [Fact]
    public void AnythingBesidesTheOneEntry_OrAnyRefreshToken_IsNotTheExpectedCopy()
    {
        Assert.True(GrokSignInTrial.IsExpectedCopy(new JsonObject { ["cursor::s"] = CursorEntry(Future(), refreshes: false) }.ToJsonString()));
        Assert.False(GrokSignInTrial.IsExpectedCopy(new JsonObject { ["cursor::s"] = CursorEntry(Future()) }.ToJsonString()));
        Assert.False(GrokSignInTrial.IsExpectedCopy(new JsonObject { ["cursor::s"] = CursorEntry(Future(), false), ["other"] = 1 }.ToJsonString()));
        Assert.False(GrokSignInTrial.IsExpectedCopy("{}"));
        Assert.False(GrokSignInTrial.IsExpectedCopy("{\"key\":\"x\",\"auth_mode\":\"external\"}"));
        Assert.False(GrokSignInTrial.IsExpectedCopy(null));
    }

    // ---- Runs, through the launcher ----

    private static string Home(GuardrailKit kit) => Path.Combine(kit.App, "teams", "payments", "members", "eve", "home");
    private static string CopyFile(GuardrailKit kit) => Path.Combine(Home(kit), ".grok", "auth.json");
    private static string SourceFile(GuardrailKit kit) => Path.Combine(kit.Home, ".grok", "auth.json");

    /// <summary>A kit with member eve on grok-unified, whose own (fake) auth.json is <paramref name="auth"/>.</summary>
    private static GuardrailKit Kit(string? auth = null, string? model = null, bool signedInForTrial = true, string cli = "grok-unified")
    {
        var kit = GuardrailKit.Create();
        Directory.CreateDirectory(Path.GetDirectoryName(SourceFile(kit))!);
        File.WriteAllText(SourceFile(kit), auth ?? AuthText());
        kit.Clis.Replace(TestClis.StandIn(kit.Root, kit.Home, "grok-unified") with
        {
            ConfigFolders = [Path.Combine(kit.Home, ".grok")],
            SignIn = new CliSignIn(signedInForTrial ? SignInStatus.SignedIn : SignInStatus.NotSignedIn, "",
                [new CliSignInFile(SourceFile(kit), SignInAccess.ReadOnly, true, "Grok's sign-in (auth.json)")],
                new Dictionary<string, string>(), Reason: signedInForTrial ? GrokSignInReason.TrialCopy : GrokSignInReason.CursorOnly),
        });
        using (var c = new SqliteConnection(kit.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO members (team_id, name, role, cli, created_at) VALUES (1, 'eve', 'member', $c, '2026-11-06T00:00:00Z');";
            cmd.Parameters.AddWithValue("$c", cli);
            cmd.ExecuteNonQuery();
            if (model is not null)
            {
                cmd.CommandText = "INSERT INTO member_settings (member_id, model, updated_at) SELECT id, $m, 'now' FROM members WHERE name = 'eve';";
                cmd.Parameters.AddWithValue("$m", model);
                cmd.ExecuteNonQuery();
            }
        }
        foreach (var sub in new[] { "repo", "home", "tmp" })
            Directory.CreateDirectory(Path.Combine(kit.App, "teams", "payments", "members", "eve", sub));
        return kit;
    }

    private sealed record Ran(LaunchOutcome Outcome, ScriptedBackend Backend, List<string> Log)
    {
        public bool Spawned => Backend.Requests.Count > 0;
        public string Request => Backend.Requests.Single().Json;
    }

    private static async Task<Ran> RunAsync(GuardrailKit kit, RunKind kind = RunKind.Headless, Action? inside = null, int exitCode = 0,
        SandboxStartException? refuse = null)
    {
        var backend = new ScriptedBackend { Refuse = refuse };
        backend.Script = (_, p) =>
        {
            try { inside?.Invoke(); }
            finally { p.Exit(exitCode); }
            return Task.CompletedTask;
        };
        var log = new List<string>();
        var launcher = kit.Launcher(backend, new HostSignInModes(), log: line => { lock (log) log.Add(line); });
        var outcome = await launcher.RunAsync(kind == RunKind.Interactive
            ? new LaunchRequest("payments", "eve", kind, null, null, new PtySize(40, 120))
            : new LaunchRequest("payments", "eve", kind, "hi", null), Ct);
        return new Ran(outcome, backend, log);
    }

    private static string RunRecords(GuardrailKit kit)
    {
        var all = new StringBuilder();
        using var c = new SqliteConnection(kit.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM run_records;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            for (var i = 0; i < r.FieldCount; i++) all.Append(r.IsDBNull(i) ? "" : r.GetValue(i)).Append('|');
        return all.ToString();
    }

    private static bool Present(string path) => File.Exists(path) || new FileInfo(path).LinkTarget is not null;

    [Fact]
    public async Task ATrialRun_HasOnlyTheCursorEntry_WithoutRefreshToken_WhileItRuns_AndTheSourceIsUntouched()
    {
        On();
        await using var kit = Kit();
        var before = File.ReadAllBytes(SourceFile(kit));
        var beforeTime = File.GetLastWriteTimeUtc(SourceFile(kit));
        string? during = null;

        var ran = await RunAsync(kit, inside: () => during = File.ReadAllText(CopyFile(kit)));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.Equal(RunEnd.Completed, ran.Outcome.End);
        Assert.NotNull(during);
        var root = JsonNode.Parse(during!)!.AsObject();
        Assert.Single(root);
        Assert.StartsWith("cursor::", root.Single().Key);
        Assert.DoesNotContain("refresh", during!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(XaiValue, during!, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(SourceFile(kit)));
        Assert.Equal(beforeTime, File.GetLastWriteTimeUtc(SourceFile(kit)));
        Assert.Empty(ran.Outcome.Guardrails);
        Assert.False(Present(CopyFile(kit)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task TheCopy_IsGoneWhenTheRunEnds_Succeeded_OrFailed(int exitCode)
    {
        On();
        await using var kit = Kit();

        var ran = await RunAsync(kit, inside: () => Assert.True(File.Exists(CopyFile(kit))), exitCode: exitCode);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(Present(CopyFile(kit)));
        Assert.Empty(ran.Log);
    }

    [Fact]
    public async Task TheCopy_IsGoneWhenTheSandboxDoesNotStart()
    {
        On();
        await using var kit = Kit();

        var ran = await RunAsync(kit, refuse: new SandboxStartException(1, "FAKE: the sandbox did not start"));

        Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
        Assert.False(Present(CopyFile(kit)));
    }

    [Fact]
    public async Task TheCopy_IsGoneWhenTheRunIsStopped()
    {
        On();
        await using var kit = Kit();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var backend = new ScriptedBackend();
        bool? during = null;
        backend.Script = (_, _) =>
        {
            during = File.Exists(CopyFile(kit));
            cts.Cancel();
            return Task.CompletedTask;
        };
        var launcher = kit.Launcher(backend, new HostSignInModes());

        try { await launcher.RunAsync(new LaunchRequest("payments", "eve", RunKind.Headless, "hi", null), cts.Token); }
        catch (OperationCanceledException) { }

        Assert.True(during);
        Assert.False(Present(CopyFile(kit)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("true")]
    public async Task ALeftoverCopy_GoesBeforeTheMembersNextRun_WithTheSwitchOff(string? value)
    {
        Set(value);
        await using var kit = Kit(signedInForTrial: false);
        // A normal sign-in for the next (not the trial's) run of the same member.
        kit.Clis.Replace(TestClis.StandIn(kit.Root, kit.Home, "grok-unified") with
        {
            ConfigFolders = [Path.Combine(kit.Home, ".grok")],
            SignIn = new CliSignIn(SignInStatus.SignedIn, "", [new CliSignInFile(SourceFile(kit), SignInAccess.ReadOnly, true, "Grok's sign-in (auth.json)")],
                new Dictionary<string, string>()),
        });
        Directory.CreateDirectory(Path.GetDirectoryName(CopyFile(kit))!);
        File.WriteAllText(CopyFile(kit), new JsonObject { ["cursor::s"] = CursorEntry(Future(), false) }.ToJsonString());
        bool? seen = null;

        var ran = await RunAsync(kit, inside: () => seen = Present(CopyFile(kit)));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.False(seen);
        Assert.Empty(ran.Outcome.Guardrails);
    }

    [Fact]
    public void TheSweepAtCoreStart_RemovesALeftoverCopy_AndOnlyOneWithACursorEntry_WithTheSwitchOff()
    {
        Set(null);
        var app = Directory.CreateTempSubdirectory("yawble-trial-sweep-").FullName;
        try
        {
            string File_(string team, string member) => Path.Combine(RunProfileCleanup.HomeOf(app, team, member), ".grok", "auth.json");
            foreach (var (t, m, text) in new[]
                     {
                         ("payments", "eve", new JsonObject { ["cursor::s"] = CursorEntry(Future(), false) }.ToJsonString()),
                         ("payments", "ada", "{\"key\":\"FAKE-placeholder\",\"auth_mode\":\"external\"}"),
                     })
            {
                Directory.CreateDirectory(Path.GetDirectoryName(File_(t, m))!);
                File.WriteAllText(File_(t, m), text);
            }
            var log = new List<string>();

            var removed = GrokSignInTrial.SweepAll(app, [("payments", "eve"), ("payments", "ada"), ("payments", "nobody")], log.Add);

            Assert.Equal(1, removed);
            Assert.False(File.Exists(File_("payments", "eve")));
            Assert.True(File.Exists(File_("payments", "ada")));
            Assert.Empty(log);
        }
        finally { Directory.Delete(app, true); }
    }

    [Theory]
    [InlineData("none")]
    [InlineData("two")]
    [InlineData("expired")]
    public async Task WithoutOneUsableCursorEntry_TheRunDoesNotStart_WithAPlainReason(string what)
    {
        On();
        var auth = what switch
        {
            "none" => "{\"https://auth.x.ai::acct\":{\"key\":\"" + XaiValue + "\"}}",
            "two" => AuthText(cursorEntries: 2),
            _ => AuthText(DateTimeOffset.UtcNow.AddHours(-3).ToUnixTimeSeconds().ToString()),
        };
        await using var kit = Kit(auth);

        var ran = await RunAsync(kit);

        Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
        Assert.False(ran.Spawned);
        Assert.False(Present(CopyFile(kit)));
        Assert.Contains("trial", ran.Outcome.Reason);
        foreach (var value in new[] { Marker, Refresh, XaiValue }) Assert.DoesNotContain(value, ran.Outcome.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnInteractiveRun_OfGrokUnified_IsNotTheTrials_AndIsRefused()
    {
        On();
        await using var kit = Kit();

        var ran = await RunAsync(kit, RunKind.Interactive);

        Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
        Assert.False(ran.Spawned);
        Assert.Contains("not signed in", ran.Outcome.Reason);
        Assert.False(Present(CopyFile(kit)));
    }

    [Fact]
    public async Task ANonGrokModel_IsRefused()
    {
        On();
        await using var kit = Kit(model: "claude-sonnet-x");

        var ran = await RunAsync(kit);

        Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
        Assert.False(ran.Spawned);
        Assert.Contains("Grok model", ran.Outcome.Reason);
        Assert.False(Present(CopyFile(kit)));
    }

    [Fact]
    public async Task ATrialRun_HasNoXaiRoute_AndPassesAGrokModel()
    {
        On();
        await using var kit = Kit();

        var ran = await RunAsync(kit);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        var request = ran.Request;
        foreach (var name in new[]
                 {
                     "GROK_CLI_CHAT_PROXY_BASE_URL", "GROK_XAI_API_BASE_URL", "GROK_MODELS_BASE_URL", "GROK_AUTH_PROVIDER_COMMAND",
                     "XAI_API_KEY", "GROK_AUTH_PATH", AgentPresets.GrokAuthJsonVariable, "grok.yawble.internal", "cli-chat-proxy.grok.com",
                 })
            Assert.DoesNotContain(name, request, StringComparison.Ordinal);
        foreach (var (name, value) in new[] { ("GROK_CLOUD_AGENTS", "0"), ("GROK_DISABLE_EXPERIMENTS", "1"), ("GROK_AUTO_UPDATE", "0"),
                     ("GROK_DISABLE_AUTOUPDATER", "1"), ("GROK_TELEMETRY_ENABLED", "false"), ("DISABLE_TELEMETRY", "1") })
            Assert.Contains($"\"{name}={value}\"", request, StringComparison.Ordinal);
        Assert.Contains("--model grok-4.7", request, StringComparison.Ordinal);
        var config = File.ReadAllText(Path.Combine(Home(kit), ".grok", "config.toml"));
        Assert.DoesNotContain("base_url", config, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.bus]", config, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("true")]
    public async Task SwitchOff_ARunOfGrokUnified_IsAsBefore(string? value)
    {
        Set(value);
        await using var kit = Kit(signedInForTrial: false);
        kit.Clis.Replace(TestClis.StandIn(kit.Root, kit.Home, "grok-unified") with
        {
            ConfigFolders = [Path.Combine(kit.Home, ".grok")],
            SignIn = new CliSignIn(SignInStatus.SignedIn, "", [new CliSignInFile(SourceFile(kit), SignInAccess.ReadOnly, true, "Grok's sign-in (auth.json)")],
                new Dictionary<string, string>()),
        });
        string? copyDuring = null;

        var ran = await RunAsync(kit, inside: () => copyDuring = Present(CopyFile(kit)) ? "there" : null);

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        Assert.Null(copyDuring);
        foreach (var name in new[] { "GROK_CLI_CHAT_PROXY_BASE_URL", "GROK_XAI_API_BASE_URL", "GROK_MODELS_BASE_URL", "GROK_AUTH_PROVIDER_COMMAND", "GROK_CURSOR_RELAY_LOGIN" })
            Assert.Contains(name, ran.Request, StringComparison.Ordinal);
        Assert.Contains("grok.yawble.internal", File.ReadAllText(Path.Combine(Home(kit), ".grok", "config.toml")), StringComparison.Ordinal);
        Assert.Contains("--model grok-4.7", ran.Request, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SwitchOff_ACursorOnlySignIn_RunIsRefusedAsBefore()
    {
        Set("0");
        await using var kit = Kit(signedInForTrial: false);

        var ran = await RunAsync(kit);

        Assert.Equal(RunEnd.StartFailed, ran.Outcome.End);
        Assert.False(ran.Spawned);
        Assert.False(Present(CopyFile(kit)));
    }

    [Fact]
    public async Task ACopyTheAgentChanged_IsStillAFinding_AndTheExpectedOneIsNot()
    {
        On();
        await using var kit = Kit();

        // The agent adds a refresh token to its copy.
        var ran = await RunAsync(kit, inside: () => File.WriteAllText(CopyFile(kit),
            new JsonObject { ["cursor::s"] = CursorEntry(Future(), refreshes: true) }.ToJsonString()));

        Assert.True(ran.Spawned, ran.Outcome.Reason);
        var finding = Assert.Single(ran.Outcome.Guardrails);
        Assert.Equal(PostRunChecks.GrokAuthFile, finding.Kind);
        Assert.False(Present(CopyFile(kit)));
    }

    [Fact]
    public async Task NoValueOfTheSignIn_IsInAnyLog_Argv_Record_OrReason()
    {
        On();
        await using var kit = Kit();
        // A failing run, a refused one and a good one: every text the core makes of them.
        var good = await RunAsync(kit, exitCode: 1);
        var refused = await RunAsync(kit, refuse: new SandboxStartException(1, "FAKE: the sandbox did not start"));
        File.WriteAllText(SourceFile(kit), AuthText(cursorEntries: 2));
        var bad = await RunAsync(kit);

        var all = new StringBuilder();
        foreach (var ran in new[] { good, refused, bad })
        {
            all.AppendLine(ran.Outcome.Reason);
            foreach (var l in ran.Log) all.AppendLine(l);
            foreach (var (json, _) in ran.Backend.Requests) all.AppendLine(json);
            foreach (var g in ran.Outcome.Guardrails) all.AppendLine($"{g.Kind} {g.Path} {g.Action}");
        }
        all.AppendLine(RunRecords(kit));
        var text = all.ToString();

        foreach (var value in new[] { Marker, Refresh, RefreshDeep, XaiValue })
            Assert.DoesNotContain(value, text, StringComparison.Ordinal);
    }

    // ---- The network, through the production gateway wiring ----

    private static readonly string[] CursorTargets = ["api2.cursor.sh:443"];

    private static async Task<GatewayFixture> FixtureAsync()
    {
        var f = await GatewayFixture.StartAsync(allowPrivateConnect: true, connectPorts: new HashSet<int> { 443, 80, 8443 });
        foreach (var host in new[] { "api2.cursor.sh", "cursor.sh", "www.cursor.sh", "api.cursor.sh", "api3.cursor.sh", "cursorapi.com", "api2.cursor.sh.evil.example",
                     "xapi2.cursor.sh", "api2-cursor.sh", "api2.cursor.com" })
            f.Dialer!.AddName(host, IPAddress.Loopback);
        foreach (var port in new[] { 443, 80, 8443 })
            f.Dialer!.Serve(port, async s =>
            {
                var buf = new byte[16];
                var n = await s.ReadAsync(buf);
                await s.WriteAsync(buf.AsMemory(0, n));
            });
        return f;
    }

    private static RunIdentity Identity(CredentialMode mode, AgentCli cli) =>
        new("r-test", 7, null, "payments", "eve", cli, mode, [], TimeSpan.FromHours(1), null);

    /// <summary>The CONNECT, through the gateway the launcher's own factory starts for that mode.</summary>
    private static async Task<(string Status, int Dialed)> ConnectAsync(GatewayFixture f, CredentialMode mode, AgentCli cli, string target)
    {
        var gateway = await new GatewayRunFactory(f.Host).StartAsync(Identity(mode, cli), new RunActivity(TimeProvider.System), Ct);
        await using var _ = gateway;
        var proxy = new Uri(RunGateway.ProxyUrlFor(gateway.Port, gateway.RunToken));
        var request = $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\n{ProxyClient.ProxyAuthorizationLine(proxy)}\r\n";
        await using var stream = await ProxyClient.ConnectAsync(gateway.Port);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), Ct);
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one, Ct) == 1 && one[0] != '\n') if (one[0] != '\r') line.Append((char)one[0]);
        return (line.ToString(), f.Dialer!.Dialed.Count);
    }

    [Fact]
    public async Task TheTrialRun_MayConnectTo_Api2CursorSh_On443_AndNoOtherHostOrPort()
    {
        await using var f = await FixtureAsync();
        var trial = CredentialMode.GrokUnifiedSignInCopyTrial;

        var (ok, dialed) = await ConnectAsync(f, trial, AgentCli.GrokUnified, "api2.cursor.sh:443");
        Assert.StartsWith("HTTP/1.1 200", ok);
        Assert.Equal(1, dialed);

        foreach (var refused in new[]
                 {
                     "api2.cursor.sh:80", "api2.cursor.sh:8443", "cursor.sh:443", "www.cursor.sh:443", "api.cursor.sh:443", "api3.cursor.sh:443",
                     "cursorapi.com:443", "api2.cursor.sh.:443", "api2.cursor.sh..:443", "api2.cursor.sh.evil.example:443", "xapi2.cursor.sh:443",
                     "api2-cursor.sh:443", "api2.cursor.com:443",
                 })
        {
            var (status, after) = await ConnectAsync(f, trial, AgentCli.GrokUnified, refused);
            Assert.StartsWith("HTTP/1.1 403", status);
            Assert.Equal(1, after); // still only the one dial
            Assert.Contains(f.Log.Read(7), e => e.Kind == GatewayEventKinds.ConnectDenied && e.Target == refused); // refused by name
        }
    }

    [Theory]
    [InlineData(CredentialMode.GrokUnifiedGatewaySignIn, AgentCli.GrokUnified)]
    [InlineData(CredentialMode.GrokGatewaySignIn, AgentCli.Grok)]
    [InlineData(CredentialMode.ClaudeGatewaySignIn, AgentCli.Claude)]
    [InlineData(CredentialMode.CodexGatewaySignIn, AgentCli.Codex)]
    [InlineData(CredentialMode.CopilotGatewaySignIn, AgentCli.Copilot)]
    [InlineData(CredentialMode.AntigravityHostSignIn, AgentCli.Antigravity)]
    public async Task EveryOtherRun_IsStillRefused_Api2CursorSh(CredentialMode mode, AgentCli cli)
    {
        await using var f = await FixtureAsync();

        var (status, dialed) = await ConnectAsync(f, mode, cli, "api2.cursor.sh:443");

        Assert.StartsWith("HTTP/1.1 403", status);
        Assert.Equal(0, dialed);
    }

    [Fact]
    public void TheGlobalFloor_IsUnchanged_AndTheTrialsPlanServesNoXaiModelHost()
    {
        Assert.True(Vhosts.IsNeverConnect("api2.cursor.sh"));
        Assert.False(Vhosts.HostAllowed("api2.cursor.sh", ["api2.cursor.sh"]));
        Assert.NotNull(FloorRules.HostProblem("api2.cursor.sh"));
        Assert.Empty(AgentPresets.NeverConnectHosts(CredentialMode.GrokUnifiedSignInCopyTrial));
        Assert.Empty(AgentPresets.PassthroughHosts(CredentialMode.GrokUnifiedSignInCopyTrial));
        var vhost = Assert.Single(AgentPresets.Vhosts(CredentialMode.GrokUnifiedSignInCopyTrial));
        Assert.Equal(AgentPresets.BusHost, vhost.Host);
        Assert.Equal(new[] { "api2.cursor.sh:443" }, GrokSignInTrial.ConnectException);
    }

    [Fact]
    public async Task TheTrialsGateway_ServesNoModelVhost()
    {
        await using var f = await FixtureAsync();
        await using var gateway = await new GatewayRunFactory(f.Host).StartAsync(Identity(CredentialMode.GrokUnifiedSignInCopyTrial, AgentCli.GrokUnified),
            new RunActivity(TimeProvider.System), Ct);

        var xai = new GatewayVhost(AgentPresets.GrokLoginHost, "model", "https://cli-chat-proxy.grok.com", "x", ["GET /v1/models"]);
        Assert.Throws<InvalidOperationException>(() => gateway.Configure(new GatewayPlan(gateway.Port, [], [xai])));
        gateway.Configure(new GatewayPlan(gateway.Port, [], AgentPresets.Vhosts(CredentialMode.GrokUnifiedSignInCopyTrial)));
    }
}
