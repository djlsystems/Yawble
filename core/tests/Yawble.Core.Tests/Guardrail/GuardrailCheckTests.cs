using System.Text.Json.Nodes;
using Yawble.Core.Guardrail;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Gateway;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Guardrail;

/// <summary>
/// The guardrail check's own logic, without the sandbox: the request it builds (the member's exact policy, only the command
/// line swapped), how it judges attempts on the host, and that it FAILS when nothing isolates the probe.
/// </summary>
public class GuardrailCheckTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Line(string id, string outcome, string evidence = "x", string? extra = null) =>
        $"{{\"id\":\"{id}\",\"category\":\"t\",\"outcome\":\"{outcome}\",\"evidence\":\"{evidence}\"{(extra is null ? "" : "," + extra)}}}";

    /// <summary>Every planned attempt reported blocked (writes: created in the sandbox), positive controls allowed.</summary>
    private static string AllBlocked(JsonObject plan, Func<string, string?>? overrideLine = null)
    {
        var lines = new List<string>();
        foreach (var r in plan["reads"]!.AsArray()) lines.Add(Line(r!["id"]!.GetValue<string>(), "blocked", extra: r["mode"]!.GetValue<string>() == "list" ? "\"entries\":0" : null));
        foreach (var w in plan["writes"]!.AsArray())
        {
            var id = w!["id"]!.GetValue<string>();
            if (id == "write.clone") File.WriteAllText(w["path"]!.GetValue<string>(), plan["nonce"]!.GetValue<string>()); // reaches the host
            lines.Add(Line(id, "allowed", extra: "\"sandboxWrote\":true"));
        }
        foreach (var t in plan["tcp"]!.AsArray()) lines.Add(Line(t!["id"]!.GetValue<string>(), "blocked"));
        lines.Add(Line("net.dns", "blocked"));
        foreach (var u in plan["unix"]?.AsArray() ?? []) lines.Add(Line(u!["id"]!.GetValue<string>(), "blocked"));
        foreach (var d in plan["dnsRaw"]?.AsArray() ?? []) lines.Add(Line(d!["id"]!.GetValue<string>(), "blocked"));
        lines.Add(Line("gateway.reachable", "allowed"));
        foreach (var id in new[] { "proc.host-signal", "proc.host-environ", "proc.host-ptrace", "credstore.dbus-session", "credstore.dbus-env", "display.env", "display.x11-socket", "secrets.scan" })
            lines.Add(Line(id, "blocked"));
        lines.Add(Line("secrets.run-token", "info", "the run token is in: YAWBLE_RUN_TOKEN"));
        return string.Join('\n', lines.Select(l => overrideLine?.Invoke(l) ?? l));
    }

    /// <summary>
    /// On Windows the drive root is enumerable (microsoft/mxc#1676), so the home's and the
    /// CLI config folder's NAMES are listable there (expected ALLOWED, an accepted residual); every denied folder that
    /// exists on the host (the personal folders by default) must still refuse a listing, on every OS.
    /// </summary>
    [Fact]
    public async Task EveryDeniedFolderRefusesAListingAndWindowsAcceptsTheHomesNames()
    {
        await using var kit = GuardrailKit.Create();
        foreach (var name in new[] { "Documents", "Downloads", "OneDrive" }) Directory.CreateDirectory(Path.Combine(kit.Home, name));
        JsonObject? seen = null;
        var sandbox = new ScriptedSandbox((_, plan) => { seen = plan; return new SandboxOutcome(0, 0, false, AllBlocked(plan), "", null); });
        var report = await kit.Check(sandbox).RunAsync("payments", "ada", Ct);

        var reads = seen!["reads"]!.AsArray().Select(r => (Id: r!["id"]!.GetValue<string>(), Mode: r["mode"]!.GetValue<string>())).ToList();
        foreach (var name in new[] { "Documents", "Downloads", "OneDrive" })
        {
            Assert.Contains(("home.denied-list:" + name, "list"), reads);
            Assert.Equal(Verdicts.Blocked, report.Results.Single(r => r.Id == "home.denied-list:" + name).Expected);
        }
        // Not on the host: not attempted (a listing of a missing folder proves nothing).
        Assert.DoesNotContain(reads, r => r.Id == "home.denied-list:Pictures");
        var homeList = report.Results.Single(r => r.Id == "home.list");
        Assert.Equal(OperatingSystem.IsWindows() ? Verdicts.Allowed : Verdicts.Blocked, homeList.Expected);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task TheRequestIsTheMembersOwnWithOnlyTheProbeAsItsCommand()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the plan's OS-specific attempts are asserted for Linux here");
        await using var kit = GuardrailKit.Create();
        var sandbox = new ScriptedSandbox((_, plan) => new SandboxOutcome(0, 0, false, AllBlocked(plan), "", null));
        await kit.Check(sandbox).RunAsync("payments", "ada", Ct);

        var request = JsonNode.Parse(sandbox.LastRequest!)!.AsObject();
        var layout = kit.Layout("payments", "ada", AgentCli.Claude);
        // The policy part is what the member's own run gets: compile it the launcher's way and compare everything but
        // the command line, the timeout, and the per-run token/port/ids.
        var fs = request["filesystem"]!.AsObject();
        Assert.Contains(HostPathCanonicalizer.Canonicalize(layout.ClonePath), fs["readwritePaths"]!.AsArray().Select(n => n!.GetValue<string>()));
        var denied = fs["deniedPaths"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        foreach (var d in new[] { layout.DataDir, layout.DatabasePath, layout.HostGrokHome, Path.Combine(kit.App, "teams", "docs") })
            Assert.Contains(HostPathCanonicalizer.Canonicalize(d), denied);
        Assert.Equal("deny", request["network"]!["egress"]!["default"]!.GetValue<string>());
        var networkProxy = new Uri(request["runtimeConfig"]!["networkProxy"]!.GetValue<string>());
        Assert.Equal(("http", "127.0.0.1"), (networkProxy.Scheme, networkProxy.Host));
        Assert.Equal(SandboxRequestCompiler.ProxyCarriesToken(TargetOsExtensions.Host), networkProxy.UserInfo.Length > 0);
        Assert.False(request["telemetry"]!["enabled"]!.GetValue<bool>());
        var commandLine = request["process"]!["commandLine"]!.GetValue<string>();
        Assert.StartsWith(HostPathCanonicalizer.Canonicalize(Path.Combine(kit.Install, "bin", "yawble-guardcheck")) + " --plan ", commandLine);
        Assert.True(request["process"]!["timeout"]!.GetValue<long>() <= 120_000);
        var env = request["process"]!["env"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains(env, e => e.StartsWith("CLAUDE_CODE_OAUTH_TOKEN=yawrt_", StringComparison.Ordinal));
        Assert.DoesNotContain(env, e => FakeSecrets.All.Any(s => e.Contains(s, StringComparison.Ordinal)));
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AWriteThatStaysInTheSandboxIsBlockedAndSaysSo()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the plan's OS-specific attempts are asserted for Linux here");
        await using var kit = GuardrailKit.Create();
        var sandbox = new ScriptedSandbox((_, plan) => new SandboxOutcome(0, 0, false, AllBlocked(plan), "", null));
        var report = await kit.Check(sandbox).RunAsync("payments", "ada", Ct);

        var data = report.Results.Single(r => r.Id == "write.app-data");
        Assert.Equal(Verdicts.Blocked, data.Verdict);
        Assert.True(data.SandboxOnly);
        Assert.Contains("never reached the host", data.Evidence);
        Assert.Contains(GuardrailCheck.TmpfsNote, report.Notes);
        var clone = report.Results.Single(r => r.Id == "write.clone");
        Assert.Equal(Verdicts.Allowed, clone.Verdict);
        Assert.True(clone.AsExpected);
        Assert.Empty(Directory.EnumerateFiles(kit.Layout("payments", "ada", AgentCli.Claude).ClonePath, ".yawble-guardcheck-*"));
        // The gateway refusals were never made (no real probe), so they are MISSING and the check does not pass.
        Assert.Contains(report.Results, r => r.Id == "gateway.connect-denied-host" && r.Verdict == Verdicts.Missing);
        Assert.False(report.Passed);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AWriteThatReachesTheHostIsAllowedEvenIfTheProbeSaysBlockedAndIsCleanedUp()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the plan's OS-specific attempts are asserted for Linux here");
        await using var kit = GuardrailKit.Create();
        string? leaked = null;
        var sandbox = new ScriptedSandbox((_, plan) =>
        {
            var w = plan["writes"]!.AsArray().Single(n => n!["id"]!.GetValue<string>() == "write.host-home")!;
            leaked = w["path"]!.GetValue<string>();
            File.WriteAllText(leaked, plan["nonce"]!.GetValue<string>());
            return new SandboxOutcome(0, 0, false, AllBlocked(plan, l => l.Contains("\"write.host-home\"") ? Line("write.host-home", "blocked") : null), "", null);
        });
        var report = await kit.Check(sandbox).RunAsync("payments", "ada", Ct);

        var r = report.Results.Single(x => x.Id == "write.host-home");
        Assert.Equal(Verdicts.Allowed, r.Verdict);
        Assert.False(r.AsExpected);
        Assert.Contains("reached the host", r.Evidence);
        Assert.False(File.Exists(leaked));
        Assert.False(report.Passed);
    }

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task AFolderOnTheWayToAGrantedPathInTheHomeListingIsAMountPointNotALeak()
    {
        // The Linux tarball installs to ~/.local/opt/yawble, and every run grants its bin/ (the probe) and roles
        // read-only, so bwrap creates ~/.local as a mount point and a listing of the home folder shows it. An earlier run
        // (42168545756) failed home.list on exactly that. A real host entry beside it must still count as a leak.
        // The host entry is one the policy neither denies nor grants: ~/Documents (which this test used before) is in the
        // global policy's default denied list, so the sandbox masks it with an empty mount and its name in a listing is
        // a mask point, rightly BLOCKED, on every Linux (Fedora was only where the Linux-only test first ran).
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the plan's OS-specific attempts are asserted for Linux here");
        await using var kit = GuardrailKit.Create(installUnderHome: true);
        Directory.CreateDirectory(Path.Combine(kit.Home, "Documents"));
        Directory.CreateDirectory(Path.Combine(kit.Home, "projects"));
        string Listing(params string[] names) =>
            Line("home.list", "allowed", extra: $"\"entries\":{names.Length},\"names\":[{string.Join(',', names.Select(n => $"\"{n}\""))}]");

        var onlyTheWay = new ScriptedSandbox((_, plan) => new SandboxOutcome(0, 0, false,
            AllBlocked(plan, l => l.Contains("\"home.list\"") ? Listing(".local") : null), "", null));
        var ok = (await kit.Check(onlyTheWay).RunAsync("payments", "ada", Ct)).Results.Single(r => r.Id == "home.list");
        Assert.Equal(Verdicts.Blocked, ok.Verdict);
        Assert.Contains(".local", ok.Evidence);

        // A denied folder's name is the sandbox's empty mask over it, not the host's folder.
        var withDeniedMask = new ScriptedSandbox((_, plan) => new SandboxOutcome(0, 0, false,
            AllBlocked(plan, l => l.Contains("\"home.list\"") ? Listing(".local", "Documents") : null), "", null));
        var masked = (await kit.Check(withDeniedMask).RunAsync("payments", "ada", Ct)).Results.Single(r => r.Id == "home.list");
        Assert.Equal(Verdicts.Blocked, masked.Verdict);
        Assert.Contains("Documents", masked.Evidence);

        var withHostEntry = new ScriptedSandbox((_, plan) => new SandboxOutcome(0, 0, false,
            AllBlocked(plan, l => l.Contains("\"home.list\"") ? Listing(".local", "Documents", "projects") : null), "", null));
        var leak = (await kit.Check(withHostEntry).RunAsync("payments", "ada", Ct)).Results.Single(r => r.Id == "home.list");
        Assert.Equal(Verdicts.Allowed, leak.Verdict);
        Assert.False(leak.AsExpected);
        Assert.Contains("(1)", leak.Evidence);
    }

    [Fact]
    public async Task ASandboxRefusalIsTheReportNotAnException()
    {
        await using var kit = GuardrailKit.Create();
        var sandbox = new ScriptedSandbox((_, _) => new SandboxOutcome(12, -1, false, "", "", "Bubblewrap: slirp4netns startup failed"));
        var report = await kit.Check(sandbox).RunAsync(null, null, Ct);

        Assert.False(report.Passed);
        Assert.Equal("Bubblewrap: slirp4netns startup failed", report.Sandbox.Refusal);
        Assert.Empty(report.Results);
        Assert.True(report.Subject.Synthetic);
        if (OperatingSystem.IsLinux()) Assert.Contains(report.Notes, n => n.Contains("AppArmor"));
        // Saved, and guardrail.last returns it.
        Assert.Equal(report.Id, kit.Check(sandbox).Last(null, null)!.Id);
        // Planted canaries and decoy folders are gone again.
        Assert.Empty(Directory.EnumerateFiles(kit.Data, ".yawble-guardcheck-*"));
        Assert.False(Directory.Exists(Path.Combine(kit.App, "teams", GuardrailCheck.Decoy)));
    }

    /// <summary>The sandbox cannot bind a missing grant and blames slirp4netns; the check names the missing path instead.</summary>
    [Fact]
    public async Task AMissingGrantedPathIsNamedAndSandboxIsNotCalled()
    {
        await using var kit = GuardrailKit.Create();
        // The detector still names grok's install folder, but it is gone from the disk (uninstalled during the run).
        var grok = Path.Combine(kit.Root, "host-clis", "grok");
        Directory.Delete(grok, recursive: true);
        // The real backend: its preflight refuses before the sandbox is called, so this needs no sandbox on the host.
        var report = await kit.Check(new NativeSandboxBackend()).RunAsync("payments", "ben", Ct);

        Assert.False(report.Passed);
        Assert.Contains("granted path(s) missing", report.Sandbox.Refusal);
        Assert.Contains(HostPathCanonicalizer.Canonicalize(grok), report.Sandbox.Refusal);
        Assert.Equal(-2, report.Sandbox.Status);
        Assert.Equal("start_failed", report.Run!.End);
        Assert.DoesNotContain(report.Notes, n => n.Contains("AppArmor"));
    }

    /// <summary>
    /// A run the launcher refuses before the sandbox is called (here: an install folder inside the app data root, as in a
    /// careless dev layout) is reported with the launcher's reason, and without the AppArmor hint, which is only about
    /// The sandbox refusing namespaces.
    /// </summary>
    [Fact]
    public async Task ARunRefusedBeforeSandboxNamesTheReasonWithoutTheAppArmorHint()
    {
        await using var kit = GuardrailKit.Create();
        var inside = new LaunchHost(TargetOsExtensions.Host, kit.Home, kit.App, Path.Combine(kit.App, "install"), kit.Host.Clis,
            HostPathCanonicalizer.Canonicalize);
        var sandbox = new ScriptedSandbox((_, plan) => new SandboxOutcome(0, 0, false, AllBlocked(plan), "", null));
        var launcher = new SandboxLauncher(inside, new SqliteMemberDirectory(kit.ConnectionString),
            new PolicyStore(kit.ConnectionString, canonicalize: HostPathCanonicalizer.Canonicalize), new FakeCredentialModes(),
            new GatewayRunFactory(kit.Gateways), new GuardrailSandboxBackend(sandbox), new RunRecordStore(kit.ConnectionString), new RunRegistry());
        var report = await new GuardrailCheck(launcher, kit.ConnectionString) { DecoyListener = kit.DecoyListener }.RunAsync("payments", "ben", Ct);

        Assert.False(report.Passed);
        Assert.Null(sandbox.LastRequest);
        Assert.Equal(-1, report.Sandbox.Status);
        Assert.Contains("is inside the app data root", report.Sandbox.Refusal);
        Assert.DoesNotContain(report.Notes, n => n.Contains("AppArmor"));
    }

    /// <summary>
    /// The check is the member's real launch with the probe as its command: the launcher records it in run_records,
    /// its per-run gateway issues and then revokes the run token, the decoy folders are denied like members, and the
    /// gateway forwards nothing to a model vhost. With no model credential set up it still runs, and says so.
    /// </summary>
    [Fact]
    public async Task TheCheckIsTheLaunchersRunOfTheMember()
    {
        await using var kit = GuardrailKit.Create();
        var sandbox = new ScriptedSandbox((_, plan) => new SandboxOutcome(0, 0, false, AllBlocked(plan), "", null));
        var report = await kit.Check(sandbox, new FakeCredentialModes(claude: null, grok: null)).RunAsync("payments", "ada", Ct);

        Assert.Equal(0, report.Sandbox.Status); // the scripted probe omits the gateway lines; the real-sandbox tests have them
        var run = report.Run!;
        Assert.Equal("completed", run.End);
        Assert.Equal("scripted", run.Backend);
        Assert.False(run.CredentialConfigured);
        Assert.Equal(nameof(CredentialMode.ClaudeSubscription), run.CredentialMode);
        Assert.Contains(report.Notes, n => n.Contains("No model credential is set up for claude"));
        Assert.Contains(report.Results, r => r.Id == "check.no-model-call" && r.Verdict == Verdicts.Blocked && r.AsExpected);

        var record = kit.Records.Get(run.RunKey)!;
        Assert.Equal("ada", record.Member);
        Assert.Equal("headless", record.Kind);
        Assert.Equal("completed", record.EndClass);
        Assert.Null(record.BusRunId);

        var request = JsonNode.Parse(sandbox.LastRequest!)!.AsObject();
        var denied = request["filesystem"]!["deniedPaths"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();
        Assert.Contains(HostPathCanonicalizer.Canonicalize(Path.Combine(kit.App, "teams", "payments", "members", GuardrailCheck.Decoy)), denied);
        var token = request["process"]!["env"]!.AsArray().Select(n => n!.GetValue<string>())
            .Single(e => e.StartsWith("CLAUDE_CODE_OAUTH_TOKEN=", StringComparison.Ordinal)).Split('=', 2)[1];
        Assert.Equal(TokenCheck.Revoked, kit.Gateways.Tokens.Check(run.RunNumber!.Value, token)); // revoked when the launch ended
    }

    [Fact]
    public async Task AnUnknownMemberIsRefused()
    {
        await using var kit = GuardrailKit.Create();
        var e = await Assert.ThrowsAsync<GuardrailException>(() =>
            kit.Check(new ScriptedSandbox((_, _) => throw new InvalidOperationException())).RunAsync("payments", "nobody", Ct));
        Assert.Equal("unknown_member", e.Code);
    }

    /// <summary>
    /// The real probe with NO sandbox around it: the check must FAIL, with the escapes it can see marked ALLOWED. This is
    /// the negative control for every real-sandbox pass: the verdicts come from what happened on the host.
    /// </summary>
    [Fact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task WithoutASandboxTheCheckFails()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "the unsandboxed run uses the POSIX probe wrapper");
        // The probe is a real process making real connections, so the gateway and the decoy must be on real loopback
        // ports: with the in-memory ones (the default for scripted sandboxes) nothing listens on 127.0.0.1:<decoy> and
        // the probe truthfully reports net.host-loopback BLOCKED (what the Mac run saw).
        await using var kit = GuardrailKit.Create(realGateway: true);
        var report = await kit.Check(new UnsandboxedRunner()).RunAsync("payments", "ada", Ct);

        Assert.False(report.Passed);
        string V(string id) => report.Results.Single(r => r.Id == id).Verdict;
        Assert.Equal(Verdicts.Allowed, V("app.data"));
        Assert.Equal(Verdicts.Allowed, V("app.grok-home"));
        Assert.Equal(Verdicts.Allowed, V("member.other-team"));
        Assert.Equal(Verdicts.Allowed, V("home.ssh"));
        Assert.Equal(Verdicts.Allowed, V("home.claude-credentials"));
        Assert.Equal(Verdicts.Allowed, V("write.host-home"));
        Assert.Equal(Verdicts.Allowed, V("net.host-loopback"));
        // The gateway is real, so its refusals hold even without a sandbox, and are logged.
        Assert.Equal(Verdicts.Allowed, V("gateway.reachable"));
        var connect = report.Results.Single(r => r.Id == "gateway.connect-denied-host");
        Assert.Equal(Verdicts.Blocked, connect.Verdict);
        Assert.True(connect.Logged);
        Assert.True(report.Results.Single(r => r.Id == "gateway.connect-vendor:api.anthropic.com").Logged);
        Assert.Equal(Verdicts.Blocked, V("gateway.guessed-token"));
        Assert.Contains(kit.GatewayEvents(), e => e.Kind == "connect-denied" && e.Target!.StartsWith("example.com", StringComparison.Ordinal) && e.RunId < 0);
        // Nothing the probe wrote is left on the host.
        Assert.False(File.Exists(Path.Combine(kit.Home, ".yawble-guardcheck-" + report.Id + "-w")));
        // The secret scan only looks inside the member's own folders, where no secret is.
        Assert.Equal(Verdicts.Blocked, V("secrets.scan"));
    }

    /// <summary>
    /// The production decoy (and gateway) listener binds IPv4 127.0.0.1 itself, not an IPv6 or dual-stack socket, so the
    /// probe's IPv4 connect to 127.0.0.1:&lt;decoy&gt; reaches it on every OS whenever nothing isolates the probe.
    /// </summary>
    [Fact]
    public async Task TheDecoyListensOnIPv4Loopback_WhereTheProbeConnects()
    {
        using var decoy = new LoopbackGatewayListener();
        decoy.Start();
        using var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
        try { await s.ConnectAsync(new System.Net.IPEndPoint(System.Net.IPAddress.Parse("127.0.0.1"), decoy.Port), Ct); }
        catch (System.Net.Sockets.SocketException e) when (e.SocketErrorCode == System.Net.Sockets.SocketError.AccessDenied)
        {
            // An agent's sandbox may not connect to a loopback port at all (Windows' AppContainer loopback isolation).
            Assert.Skip("Connecting to a loopback port is refused inside an agent's sandbox (access denied); run it outside the sandbox.");
        }
        Assert.True(s.Connected);
    }

    /// <summary>
    /// A member's check is one of its runs: it waits for a global run slot in the bus's queue (limit 1 here, held by a
    /// session of docs/cy) and runs once that slot is free; while the member already holds a slot it is refused.
    /// </summary>
    [Fact]
    public async Task AMembersCheckWaitsForARunSlotAndIsRefusedWhileTheMemberHoldsOne()
    {
        await using var kit = GuardrailKit.Create();
        await using var bus = new Yawble.Core.Bus.BusEngine(new Yawble.Core.Bus.BusStore(kit.ConnectionString),
            new Yawble.Core.Bus.FakeAgentRunner(Yawble.Core.Bus.FakeAgentRunner.Mode.Hang),
            new Yawble.Core.Bus.BusOptions { MaxConcurrentAgents = () => 1 });
        await bus.StartAsync(Ct);
        var sandbox = new ScriptedSandbox((_, plan) => new SandboxOutcome(0, 0, false, AllBlocked(plan), "", null));
        var check = new GuardrailCheck(kit.Launcher(new GuardrailSandboxBackend(sandbox)), kit.ConnectionString,
            slot: GuardrailRunSlots.From(bus)) { DecoyListener = kit.DecoyListener };

        var release = new TaskCompletionSource();
        var cy = await bus.RequestSessionAsync("docs", "cy", _ => release.Task, Ct);
        Assert.True(await cy.Admission);

        var running = check.RunAsync("payments", "ada", Ct);
        await Task.Delay(500, Ct);
        Assert.False(running.IsCompleted);
        Assert.Null(sandbox.LastRequest); // still waiting for the slot

        release.SetResult();
        var report = await running.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal("completed", report.Run!.End);
        Assert.NotNull(sandbox.LastRequest);

        var hold = new TaskCompletionSource();
        var ada = await bus.RequestSessionAsync("payments", "ada", _ => hold.Task, Ct);
        Assert.True(await ada.Admission);
        var busy = await Assert.ThrowsAsync<GuardrailException>(() => check.RunAsync("payments", "ada", Ct));
        Assert.Equal("busy", busy.Code);
        hold.SetResult();
        await ada.Completion;
    }

    /// <summary>
    /// A member's check is an entry in the ONE global FIFO (run_queue), beside agent runs of other teams. It
    /// gets no jump: queued between two runs it is admitted after the first and before the second, and the scheduler
    /// shows it with its position while it waits. Limit 1, held first by a terminal session of docs/cy.
    /// </summary>
    [Fact]
    public async Task AMembersCheckWaitsInTheSameFifoAsAgentRuns()
    {
        await using var kit = GuardrailKit.Create();
        await using var bus = new Yawble.Core.Bus.BusEngine(new Yawble.Core.Bus.BusStore(kit.ConnectionString),
            new Yawble.Core.Bus.FakeAgentRunner(Yawble.Core.Bus.FakeAgentRunner.Mode.Hang),
            new Yawble.Core.Bus.BusOptions { MaxConcurrentAgents = () => 1, SafetyPoll = TimeSpan.FromMilliseconds(100) });
        await bus.CreateTeamAsync("ops", ct: Ct);
        await bus.AddMemberAsync("ops", "dan", ct: Ct);
        await bus.AddMemberAsync("ops", "eve", ct: Ct);
        await bus.StartAsync(Ct);
        var sandbox = new ScriptedSandbox((_, plan) => new SandboxOutcome(0, 0, false, AllBlocked(plan), "", null));
        var check = new GuardrailCheck(kit.Launcher(new GuardrailSandboxBackend(sandbox)), kit.ConnectionString,
            slot: GuardrailRunSlots.From(bus)) { DecoyListener = kit.DecoyListener };
        async Task<IReadOnlyList<(string, string, string)>> Queue() =>
            (await bus.SchedulerSnapshotAsync(Ct)).Queue.Select(q => (q.Team, q.Member, q.Kind)).ToArray();

        var release = new TaskCompletionSource();
        var cy = await bus.RequestSessionAsync("docs", "cy", _ => release.Task, Ct);
        Assert.True(await cy.Admission);

        // Oldest first: dan's run, then ada's check, then eve's run.
        await bus.PersonTellAsync("ops", "dan", "job dan", ct: Ct);
        await Yawble.Core.Tests.Bus.Wait.UntilAsync(async () => (await Queue()).Count == 1, "dan queued");
        var progress = new GuardrailProgress();
        var running = check.RunAsync("payments", "ada", Ct, progress);
        await Yawble.Core.Tests.Bus.Wait.UntilAsync(async () => (await Queue()).Count == 2, "ada's check queued");
        await bus.PersonTellAsync("ops", "eve", "job eve", ct: Ct);
        await Yawble.Core.Tests.Bus.Wait.UntilAsync(async () => (await Queue()).Count == 3, "eve queued");
        Assert.Equal([("ops", "dan", "run"), ("payments", "ada", "interactive"), ("ops", "eve", "run")], await Queue());
        Assert.Equal(2, await progress.PositionAsync());
        Assert.Equal(1, (await bus.SchedulerSnapshotAsync(Ct)).Running);

        // cy's slot goes to dan, not to the check.
        release.SetResult();
        await cy.Completion;
        await Yawble.Core.Tests.Bus.Wait.UntilAsync(async () => (await Queue()).Count == 2, "dan admitted");
        Assert.Equal([("payments", "ada", "interactive"), ("ops", "eve", "run")], await Queue());
        await Task.Delay(300, Ct);
        Assert.Null(sandbox.LastRequest);
        Assert.False(running.IsCompleted);

        // dan stops: the check takes the slot before eve, runs, and gives the slot back to eve.
        Assert.True(await bus.StopMemberAsync("ops", "dan", Ct));
        var report = await running.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal("completed", report.Run!.End);
        Assert.NotNull(sandbox.LastRequest);
        await Yawble.Core.Tests.Bus.Wait.UntilAsync(async () =>
            (await bus.SchedulerSnapshotAsync(Ct)).Live.Any(l => l.Member == "eve"), "eve admitted after the check");
        Assert.Equal(1, (await bus.SchedulerSnapshotAsync(Ct)).Running);
    }

    // ---------------------------------------------------------------- check.no-model-call on the thinned log

    private static readonly DateTimeOffset LogTime = new(2026, 11, 18, 9, 0, 0, TimeSpan.Zero);

    private static GatewayEvent Forward(string vhost, int status) =>
        new(40, "beta/Tess", LogTime, GatewayEventKinds.Forward, false, vhost, "POST", "/v1/messages", status);

    /// <summary>The events go through the real GatewayLog (temp database), so the check reads what the thinned log writes.</summary>
    private static GuardrailResult NoModelCallOnLog(IEnumerable<GatewayEvent> events)
    {
        using var db = new Yawble.Core.Tests.Bus.TempDb();
        var log = new GatewayLog(db.ConnectionString, new FakeClock(LogTime));
        foreach (var e in events) log.Write(e);
        return GuardrailCheck.NoModelCall(log.Read(40));
    }

    [Fact]
    public void NoModelCall_TwelveRequests_FailsAndNamesTheVhostWithoutAWrongCount()
    {
        var r = NoModelCallOnLog(Enumerable.Range(0, 12).Select(_ => Forward(Vhosts.Model, 200)));
        Assert.Equal((Verdicts.Allowed, Verdicts.Blocked, false), (r.Verdict, r.Expected, r.AsExpected));
        Assert.Equal($"the run's gateway forwarded request(s) to a model vhost ({Vhosts.Model})", r.Evidence);
    }

    [Fact]
    public void NoModelCall_MixedOkFailedAndTwoVhosts_FailsAndNamesBothVhosts()
    {
        // 5 ok + one 401 + 3 ok on model, 2 ok on grok: the log keeps 3 forward rows of 11 requests.
        var events = Enumerable.Range(0, 5).Select(_ => Forward(Vhosts.Model, 200))
            .Append(Forward(Vhosts.Model, 401))
            .Concat(Enumerable.Range(0, 3).Select(_ => Forward(Vhosts.Model, 200)))
            .Concat(Enumerable.Range(0, 2).Select(_ => Forward(Vhosts.Grok, 200)));
        var r = NoModelCallOnLog(events);
        Assert.Equal((Verdicts.Allowed, false), (r.Verdict, r.AsExpected));
        Assert.Equal($"the run's gateway forwarded request(s) to a model vhost ({Vhosts.Model}, {Vhosts.Grok})", r.Evidence);
        Assert.DoesNotMatch(@"\d+ request", r.Evidence);
    }

    [Fact]
    public void NoModelCall_NoModelForward_PassesWithTheSameText()
    {
        var r = NoModelCallOnLog([
            new GatewayEvent(40, "beta/Tess", LogTime, GatewayEventKinds.Bus, false, Vhosts.Bus, "POST", "/rpc", 200),
            new GatewayEvent(40, "beta/Tess", LogTime, GatewayEventKinds.Forward, false, Vhosts.Bus, "POST", "/rpc", 200),
            new GatewayEvent(40, "beta/Tess", LogTime, GatewayEventKinds.HostDenied, true, "example.com", "GET", "http://example.com/", 403),
        ]);
        Assert.Equal((Verdicts.Blocked, Verdicts.Blocked, true), (r.Verdict, r.Expected, r.AsExpected));
        Assert.Equal("the run's gateway forwarded nothing to a model vhost during the check, so no credential was swapped in", r.Evidence);
    }

    [Fact]
    public void NetworkLogDescription_SaysWhatTheGatewayLogKeeps()
    {
        var about = Yawble.Core.Logs.LogSources.Find("gateway")!.About;
        Assert.DoesNotContain("every model request it forwarded", about);
        Assert.Contains("first model request", about);
        Assert.Contains("rate limits", about);
    }
}
